using System.Net;
using System.Text;
using System.Text.Json;
using Vesper.Engine;

namespace Vesper.Tests;

public class ExtentSetTests
{
    [Fact]
    public void Adding_adjacent_and_overlapping_ranges_merges_them()
    {
        var set = new ExtentSet();
        set.Add(new ByteRange(0, 10));
        set.Add(new ByteRange(20, 30));
        set.Add(new ByteRange(10, 20));
        Assert.Equal("0-30", set.Serialize());
        Assert.Equal(30, set.TotalBytes);
    }

    [Fact]
    public void Owned_range_insertion_matches_copying_reference_and_avoids_hot_path_allocations()
    {
        var owned = new ExtentSet();
        var reference = new ExtentSet();
        var random = new Random(123);
        for (int i = 0; i < 10_000; i++)
        {
            long start = random.Next(0, 100_000);
            var range = new ByteRange(start, start + random.Next(0, 100));
            if (i % 7 == 0) { owned.Remove(range); reference.Remove(range); }
            else { owned.AddOwned(range); reference.Add(range); }
            Assert.Equal(reference.TotalBytes, owned.TotalBytes);
            Assert.Equal(reference.Ranges, owned.Ranges);
        }
        var sequential = new ExtentSet();
        sequential.AddOwned(new ByteRange(0, 1));
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (long i = 1; i < 10_000; i++) sequential.AddOwned(new ByteRange(i, i + 1));
        Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(10_000L, sequential.TotalBytes);
        Assert.Single(sequential.Ranges);
    }

    [Theory]
    [InlineData(0, 2000, 0, true, false)]
    [InlineData(4, 200, 0, true, false)]
    [InlineData(16, 200, 0, true, false)]
    [InlineData(128, 200, 0, true, true)]
    [InlineData(4, 500, 0, true, true)]
    [InlineData(4, 1000, 100, true, false)]
    [InlineData(1, 2000, 100, true, true)]
    [InlineData(128, 1000, 100, true, true)]
    [InlineData(4, 200, 0, false, true)]
    public void Checkpoint_policy_has_explicit_time_and_byte_triggers(int pendingMiB, int elapsedMs,
        int rateMiB, bool coalesce, bool expected)
    {
        const long MiB = 1024 * 1024;
        Assert.Equal(expected, JobSession.IsCheckpointDue(pendingMiB * MiB,
            TimeSpan.FromMilliseconds(elapsedMs), 4 * MiB, TimeSpan.FromSeconds(2),
            rateMiB * MiB, coalesce));
    }

    [Fact]
    public void Gaps_are_the_uncovered_parts()
    {
        var set = new ExtentSet();
        set.Add(new ByteRange(10, 20));
        set.Add(new ByteRange(40, 50));
        Assert.Equal(["0-10", "20-40", "50-100"], set.Gaps(100).Select(g => g.ToString()));
    }

    [Fact]
    public void Remove_splits_a_range()
    {
        var set = new ExtentSet();
        set.Add(new ByteRange(0, 100));
        set.Remove(new ByteRange(40, 60));
        Assert.Equal("0-40,60-100", set.Serialize());
    }

    [Theory]
    [InlineData("5-3")] [InlineData("abc")] [InlineData("-5-10")] [InlineData("1-")]
    public void Parsing_rejects_garbage(string text) => Assert.False(ExtentSet.TryParse(text, out _));

    [Fact]
    public void Random_operations_always_match_a_bitmap_model()
    {
        // Property-style check: the set must agree with a plain bit array after any sequence of adds/removes.
        var random = new Random(42);
        for (int round = 0; round < 200; round++)
        {
            var set = new ExtentSet();
            var model = new bool[500];
            for (int op = 0; op < 30; op++)
            {
                int a = random.Next(0, 500), b = random.Next(a, 501);
                bool add = random.Next(3) != 0;
                if (add) set.Add(new ByteRange(a, b)); else set.Remove(new ByteRange(a, b));
                for (int i = a; i < b; i++) model[i] = add;
            }
            Assert.Equal(model.Count(x => x), set.TotalBytes);
            long previousEnd = -1;
            foreach (ByteRange r in set.Ranges)
            {
                Assert.True(r.Start > previousEnd, "ranges must be sorted and non-adjacent");
                for (long i = r.Start; i < r.End; i++) Assert.True(model[i]);
                previousEnd = r.End;
            }
            Assert.True(ExtentSet.TryParse(set.Serialize(), out ExtentSet again));
            Assert.Equal(set.Serialize(), again.Serialize());
        }
    }
}

public class FileNameTests
{
    [Theory]
    [InlineData("..\\..\\evil.txt", "evil.txt")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Windows\\system32\\calc.exe", "calc.exe")]
    [InlineData("report.pdf:hidden", "report.pdf_hidden")]
    [InlineData("trailing. . .", "trailing")]
    public void Names_never_contain_directories_or_streams(string raw, string expected) =>
        Assert.Equal(expected, FileNames.Sanitize(raw));

    [Theory]
    [InlineData("CON")] [InlineData("nul.txt")] [InlineData("COM1.zip")]
    public void Reserved_device_names_are_defused(string raw) => Assert.StartsWith("_", FileNames.Sanitize(raw));

    [Theory]
    [InlineData("")] [InlineData("..")] [InlineData("...")] [InlineData("   ")]
    public void Empty_or_dot_names_fall_back(string raw) => Assert.Equal("download", FileNames.Sanitize(raw));

    // VES-001: a server-chosen name must not hide its real extension or carry invisible characters.
    [Theory]
    [InlineData("Invoice\u202Egpj.exe", "Invoicegpj.exe")]            // right-to-left override would display "Invoiceexe.jpg"
    [InlineData("a\u2066b\u2069c.txt", "abc.txt")]                   // bidi isolates
    [InlineData("re\u200Bport\uFEFF.pdf", "report.pdf")]            // zero-width space, byte order mark
    [InlineData("line\u2028break\u2029.txt", "linebreak.txt")]      // line and paragraph separators
    [InlineData("soft\u00ADhyphen.txt", "softhyphen.txt")]
    [InlineData("tag\U000E0041.txt", "tag.txt")]                     // language tag character outside the BMP
    [InlineData("tab\there\u0007.txt", "tabhere.txt")]
    public void Hidden_and_direction_changing_characters_are_removed(string raw, string expected) =>
        Assert.Equal(expected, FileNames.Sanitize(raw));

    // Windows rules apply on every platform, so Linux test runs check what Windows users get.
    [Theory]
    [InlineData("a<b>c\"d|e?f*g.txt", "a_b_c_d_e_f_g.txt")]
    [InlineData("caf\u00E9 \U0001F3B5 mix.mp3", "caf\u00E9 \U0001F3B5 mix.mp3")]   // real text and emoji survive
    public void Windows_invalid_characters_are_replaced_on_every_platform(string raw, string expected) =>
        Assert.Equal(expected, FileNames.Sanitize(raw));

    [Fact]
    public void Long_names_are_never_cut_in_the_middle_of_an_emoji()
    {
        string name = FileNames.Sanitize(new string('a', 145) + string.Concat(Enumerable.Repeat("\U0001F3B5", 10)) + ".mp3");
        Assert.True(name.Length <= 150);
        Assert.EndsWith(".mp3", name);
        Assert.DoesNotContain('\uFFFD', name);
        for (int i = 0; i < name.Length; i++)
            if (char.IsHighSurrogate(name[i])) Assert.True(i + 1 < name.Length && char.IsLowSurrogate(name[i + 1]));
    }

    [Fact]
    public void A_lone_surrogate_cannot_reach_a_file_name()
    {
        string name = FileNames.Sanitize("bad\uD83Cname.txt");
        Assert.DoesNotContain(name, char.IsSurrogate);
    }

    [Fact]
    public void Very_long_names_keep_their_extension()
    {
        string name = FileNames.Sanitize(new string('a', 400) + ".mkv");
        Assert.True(name.Length <= 150);
        Assert.EndsWith(".mkv", name);
    }

    [Fact]
    public void Unique_path_never_returns_an_existing_name()
    {
        var taken = new HashSet<string> { Path.Combine("d", "a.zip"), Path.Combine("d", "a (1).zip") };
        Assert.Equal(Path.Combine("d", "a (2).zip"), FileNames.UniquePath("d", "a.zip", taken.Contains));
    }
}

public class PathSafetyTests
{
    [Fact]
    public void Temporary_file_cleanup_removes_an_unlinked_file()
    {
        string folder = Path.Combine(Path.GetTempPath(), "vesper-path-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "owned.vmeta");
        File.WriteAllText(path, "temporary data");
        try
        {
            Assert.True(PathSafety.TryDeleteTemporaryFile(path, out string error), error);
            Assert.False(File.Exists(path));
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Destination_paths_expand_environment_variables_before_validation()
    {
        string variable = "VESPER_TEST_PATH_" + Guid.NewGuid().ToString("N");
        string? previous = Environment.GetEnvironmentVariable(variable);
        string root = Path.Combine(Path.GetTempPath(), "vesper-path-" + Guid.NewGuid().ToString("N"));
        try
        {
            Environment.SetEnvironmentVariable(variable, root);
            string tokenPath = $"%{variable}%{Path.DirectorySeparatorChar}Downloads";

            Assert.True(PathSafety.TryGetFullPath(tokenPath, out string full, out string error), error);
            Assert.Equal(Path.GetFullPath(Path.Combine(root, "Downloads")), full);
            Assert.Equal(full, PathSafety.ForDisplay(tokenPath));
            Assert.False(Directory.Exists(full));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    [Fact]
    public void Destination_paths_still_reject_parent_segments()
    {
        string path = Path.Combine(Path.GetTempPath(), "..", "outside");

        Assert.False(PathSafety.TryGetFullPath(path, out _, out string error));
        Assert.Contains("cannot contain", error);
    }
}

public class BridgePipeTests
{
    [WindowsFact]
    public async Task Server_bounds_concurrent_connections_and_recovers_capacity()
    {
        string pipe = "vesper-cap-" + Guid.NewGuid().ToString("N");
        using var server = new BridgeServer(pipe, (request, _) =>
            Task.FromResult(BridgeResponse.Success(request.Id)));
        server.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var clients = new List<System.IO.Pipes.NamedPipeClientStream>();
        try
        {
            for (int i = 0; i < BridgeServer.MaxConnections; i++)
                clients.Add(await BridgePipe.ConnectAsync(pipe, TimeSpan.FromSeconds(2), deadline.Token));
            await Assert.ThrowsAsync<TimeoutException>(() =>
                BridgePipe.ConnectAsync(pipe, TimeSpan.FromMilliseconds(150), deadline.Token));
            clients[0].Dispose();
            string json = "{\"v\":2,\"id\":\"cap-test-1234\",\"type\":\"hello\"}";
            string reply = await BridgePipe.RequestAsync(pipe, json, TimeSpan.FromSeconds(2),
                TimeSpan.FromSeconds(2), deadline.Token);
            Assert.Contains("\"ok\":true", reply);
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
            await server.StopAsync();
        }
    }

    [Fact]
    public void Named_object_scopes_differ_by_user_and_purpose()
    {
        string firstMutex = BridgePipe.NameForIdentity("VESPER.SingleInstance", "S-1-5-21-test-user-a");
        string secondMutex = BridgePipe.NameForIdentity("VESPER.SingleInstance", "S-1-5-21-test-user-b");
        string firstShowEvent = BridgePipe.NameForIdentity("VESPER.Show", "S-1-5-21-test-user-a");

        Assert.NotEqual(firstMutex, secondMutex);
        Assert.NotEqual(firstMutex, firstShowEvent);
        Assert.StartsWith("VESPER.SingleInstance-", firstMutex);
    }
}

public class UrlPolicyTests
{
    [Theory]
    [InlineData("file:///C:/secret.txt")] [InlineData("ftp://host/file")] [InlineData("javascript:alert(1)")]
    [InlineData("https://user:pass@host/file")] [InlineData("not a url")] [InlineData("")]
    public void Unsafe_or_unsupported_links_are_rejected(string url) => Assert.False(UrlPolicy.TryParse(url, out _, out _));

    [Theory]
    [InlineData("127.0.0.1", false)] [InlineData("10.1.2.3", false)] [InlineData("192.168.0.9", false)] [InlineData("172.20.0.1", false)]
    [InlineData("169.254.1.1", false)] [InlineData("100.64.0.1", false)] [InlineData("::1", false)] [InlineData("fe80::1", false)]
    [InlineData("fc00::1", false)] [InlineData("::ffff:10.0.0.1", false)] [InlineData("8.8.8.8", true)] [InlineData("2606:4700:4700::1111", true)]
    public void Address_classification(string address, bool isPublic) =>
        Assert.Equal(isPublic, UrlPolicy.IsPublicAddress(IPAddress.Parse(address)));

    // VES-001: IPv6 forms that wrap an IPv4 address are judged by the address inside them.
    [Theory]
    [InlineData("64:ff9b::7f00:1", false)]          // NAT64 -> 127.0.0.1
    [InlineData("64:ff9b::a00:1", false)]           // NAT64 -> 10.0.0.1
    [InlineData("64:ff9b::c0a8:101", false)]        // NAT64 -> 192.168.1.1
    [InlineData("64:ff9b::808:808", true)]          // NAT64 -> 8.8.8.8, how an IPv6-only network reaches the IPv4 internet
    [InlineData("64:ff9b:1::a00:1", false)]         // local-use NAT64
    [InlineData("2002:7f00:1::1", false)]           // 6to4 -> 127.0.0.1
    [InlineData("2002:c0a8:101::1", false)]         // 6to4 -> 192.168.1.1
    [InlineData("2002:808:808::1", true)]           // 6to4 -> 8.8.8.8
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2", false)]   // Teredo
    [InlineData("::ffff:0:7f00:1", false)]          // IPv4-translated -> 127.0.0.1
    [InlineData("::7f00:1", false)]                 // IPv4-compatible -> 127.0.0.1
    [InlineData("::", false)] [InlineData("fec0::1", false)] [InlineData("ff02::1", false)]
    [InlineData("2001:db8::1", false)] [InlineData("100::1", false)]
    [InlineData("100:0:0:1::1", false)] [InlineData("2001:2::1", false)]
    [InlineData("2001:10::1", false)] [InlineData("2001:1f::1", false)]
    [InlineData("3fff:fff::1", false)] [InlineData("5f00::1", false)]
    [InlineData("0.0.0.0", false)] [InlineData("198.18.0.1", false)] [InlineData("198.19.255.255", false)]
    [InlineData("192.0.0.8", false)] [InlineData("192.0.2.1", false)] [InlineData("198.51.100.7", false)]
    [InlineData("203.0.113.9", false)] [InlineData("192.88.99.1", false)] [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)] [InlineData("172.32.0.1", true)] [InlineData("100.128.0.1", true)]
    [InlineData("198.20.0.1", true)] [InlineData("1.1.1.1", true)] [InlineData("2a00:1450:4001:81b::200e", true)]
    public void Tunnelled_and_reserved_addresses_are_not_public(string address, bool isPublic) =>
        Assert.Equal(isPublic, UrlPolicy.IsPublicAddress(IPAddress.Parse(address)));

    [Theory]
    [InlineData("http://[64:ff9b::7f00:1]/admin")]
    [InlineData("http://[2002:7f00:1::1]/admin")]
    [InlineData("http://198.18.0.1/file.zip")]
    public void Links_to_disguised_private_addresses_are_blocked_before_connecting(string url)
    {
        Assert.True(UrlPolicy.TryParse(url, out Uri uri, out _));
        Assert.Throws<BlockedAddressException>(() => UrlPolicy.EnsureAllowed(uri, allowPrivate: false));
        UrlPolicy.EnsureAllowed(uri, allowPrivate: true);   // the user's "allow private networks" choice still works
    }

    [Theory]
    [InlineData("http://localhost/x")]
    [InlineData("http://localhost./x")]
    [InlineData("http://printer.local./x")]
    [InlineData("http://service.home.arpa./x")]
    [InlineData("http://192.168.1.1/x")]
    [InlineData("http://printer.local/x")]
    [InlineData("http://service.home.arpa/x")]
    public void Private_targets_are_blocked_unless_allowed(string url)
    {
        var uri = new Uri(url);
        Assert.Throws<BlockedAddressException>(() => UrlPolicy.EnsureAllowed(uri, allowPrivate: false));
        UrlPolicy.EnsureAllowed(uri, allowPrivate: true);
    }

    [Fact]
    public void Redaction_drops_query_strings()
    {
        string redacted = UrlPolicy.Redact("https://cdn.example.com/a/b.zip?token=SECRET&sig=abc");
        Assert.DoesNotContain("SECRET", redacted);
        Assert.Contains("cdn.example.com/a/b.zip", redacted);
    }
}

public class PacingTests
{
    [Fact]
    public async Task Rate_change_recalculates_a_waiting_reservation()
    {
        var clock = new ManualTimeProvider();
        var limiter = new RateLimiter(clock);
        limiter.SetRate(100);
        Task waiting = limiter.AcquireAsync(10_000, CancellationToken.None).AsTask();
        TimeSpan oldDelay = await clock.NextDelayAsync();

        limiter.SetRate(1_000);
        TimeSpan newDelay = await clock.NextDelayAsync();
        Assert.True(newDelay < oldDelay / 5, $"Rate change left {newDelay} of the old {oldDelay} wait.");

        clock.Advance(newDelay - TimeSpan.FromMilliseconds(1));
        Assert.False(waiting.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(2));
        await waiting.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Disabling_and_reenabling_rate_drops_stale_waits()
    {
        var clock = new ManualTimeProvider();
        var limiter = new RateLimiter(clock);
        limiter.SetRate(10);
        Task first = limiter.AcquireAsync(1_000, CancellationToken.None).AsTask();
        TimeSpan originalDelay = await clock.NextDelayAsync();

        limiter.SetRate(0);
        await first.WaitAsync(TimeSpan.FromSeconds(1));
        limiter.SetRate(10);
        Task second = limiter.AcquireAsync(1_000, CancellationToken.None).AsTask();
        TimeSpan newDelay = await clock.NextDelayAsync();

        Assert.InRange(newDelay.TotalSeconds, 90, originalDelay.TotalSeconds + 1);
        clock.Advance(newDelay);
        await second.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Cancelling_a_waiting_reservation_does_not_charge_the_next_caller()
    {
        var clock = new ManualTimeProvider();
        var limiter = new RateLimiter(clock);
        limiter.SetRate(100);
        using var cancel = new CancellationTokenSource();
        Task canceled = limiter.AcquireAsync(1_000, cancel.Token).AsTask();
        TimeSpan canceledDelay = await clock.NextDelayAsync();
        Task next = limiter.AcquireAsync(500, CancellationToken.None).AsTask();

        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        TimeSpan nextDelay = await clock.NextDelayAsync();
        Assert.True(nextDelay < canceledDelay, "The cancelled bytes remained in the global reservation.");

        clock.Advance(nextDelay);
        await next.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Small_reservations_cannot_reuse_the_full_burst_credit()
    {
        var clock = new ManualTimeProvider();
        var limiter = new RateLimiter(clock);
        limiter.SetRate(4);
        await limiter.AcquireAsync(1, CancellationToken.None);
        Task waiting = limiter.AcquireAsync(1, CancellationToken.None).AsTask();
        Assert.False(waiting.IsCompleted);

        TimeSpan delay = await clock.NextDelayAsync();
        Assert.InRange(delay.TotalMilliseconds, 249, 251);
        clock.Advance(delay);
        await waiting.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Rate_limiter_enforces_the_configured_speed()
    {
        var limiter = new RateLimiter();
        limiter.SetRate(200_000);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 10; i++) await limiter.AcquireAsync(50_000, CancellationToken.None);   // 500 kB
        Assert.InRange(watch.Elapsed.TotalSeconds, 2.0, 3.5);   // ≈2.5 s at 200 kB/s, minus 250 ms burst credit
    }

    [Fact]
    public async Task Unlimited_rate_does_not_wait()
    {
        var limiter = new RateLimiter();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++) await limiter.AcquireAsync(1_000_000, CancellationToken.None);
        Assert.True(watch.Elapsed.TotalMilliseconds < 500);
    }

    [Fact]
    public async Task Unlimited_fast_path_respects_cancellation_and_rate_transitions()
    {
        var clock = new ManualTimeProvider();
        var limiter = new RateLimiter(clock);
        Assert.True(limiter.AcquireAsync(1_000, CancellationToken.None).IsCompletedSuccessfully);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => { _ = limiter.AcquireAsync(1, canceled.Token); });
        limiter.SetRate(4);
        await limiter.AcquireAsync(1, CancellationToken.None);
        Task first = limiter.AcquireAsync(1, CancellationToken.None).AsTask();
        await clock.NextDelayAsync();
        Task second = limiter.AcquireAsync(1, CancellationToken.None).AsTask();
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        limiter.SetRate(0);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(1));
        Assert.True(limiter.AcquireAsync(1_000, CancellationToken.None).IsCompletedSuccessfully);
        limiter.SetRate(4);
        await limiter.AcquireAsync(1, CancellationToken.None);
        Task third = limiter.AcquireAsync(1, CancellationToken.None).AsTask();
        Assert.False(third.IsCompleted);
        clock.Advance(await clock.NextDelayAsync());
        await third.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void Backoff_grows_is_capped_and_honours_retry_after()
    {
        var policy = new RetryPolicy(new RetryOptions { BaseDelay = TimeSpan.FromSeconds(1), MaxDelay = TimeSpan.FromSeconds(30), MaxAttempts = 5 }, new Random(1));
        Assert.InRange(policy.Delay(0).TotalSeconds, 0.5, 1.0);
        Assert.InRange(policy.Delay(3).TotalSeconds, 4.0, 8.0);
        Assert.InRange(policy.Delay(15).TotalSeconds, 15.0, 30.0);
        Assert.True(policy.Delay(0, TimeSpan.FromSeconds(90)).TotalSeconds >= 90);
        Assert.True(policy.ShouldGiveUp(5));
        Assert.False(policy.ShouldGiveUp(4));
    }

    [Fact]
    public void Advisor_ramps_up_while_it_helps_and_stops_when_it_does_not()
    {
        var advisor = new ConnectionAdvisor(6);
        TimeSpan ramp = TimeSpan.FromSeconds(3), enough = TimeSpan.FromSeconds(4);
        int n = advisor.Recommend(1, 1_000_000, enough, ramp);
        Assert.Equal(2, n);
        n = advisor.Recommend(n, 1_800_000, enough, ramp);
        Assert.Equal(4, n);
        n = advisor.Recommend(n, 1_850_000, enough, ramp);
        Assert.Equal(2, n); // extra workers added almost no throughput
        Assert.Equal(2, advisor.Recommend(n, 1_900_000, enough, ramp));
        Assert.Equal(2, advisor.OnThrottled(4));
    }

    [Fact]
    public void Advisor_rejects_flat_or_degraded_bandwidth_probes()
    {
        var interval = TimeSpan.FromSeconds(1);
        foreach (double rate in new[] { 1_020_000d, 800_000d })
        {
            var advisor = new ConnectionAdvisor(8);
            Assert.Equal(2, advisor.Recommend(1, 1_000_000, interval, interval));
            Assert.Equal(1, advisor.Recommend(2, rate, interval, interval));
            Assert.Equal(1, advisor.Recommend(1, 1_000_000, interval, interval));
            advisor.ResetMeasurement();
            Assert.Equal(2, advisor.Recommend(1, 1_000_000, interval, interval));
        }
    }

    [Fact]
    public void Advisor_measures_the_actual_initial_population_and_ignores_invalid_samples()
    {
        var interval = TimeSpan.FromSeconds(1);
        var advisor = new ConnectionAdvisor(8);
        Assert.Equal(2, advisor.Recommend(2, double.NaN, interval, interval));
        Assert.Equal(3, advisor.Recommend(2, 1_000_000, interval, interval));
        Assert.Equal(2, advisor.Recommend(3, 1_000_000, interval, interval));
    }

    [Fact]
    public void Advisor_reclaims_connections_on_a_shared_bandwidth_plateau()
    {
        var clock = new ManualTimeProvider();
        var interval = TimeSpan.FromSeconds(1);
        var advisor = new ConnectionAdvisor(8, clock);
        Assert.Equal(3, advisor.Recommend(2, 1_000_000, interval, interval));
        Assert.Equal(2, advisor.Recommend(3, 1_010_000, interval, interval));
        Assert.Equal(2, advisor.Recommend(2, 1_000_000, interval, interval));
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(1, advisor.Recommend(2, 1_000_000, interval, interval));
        Assert.Equal(1, advisor.Recommend(1, 990_000, interval, interval));
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(2, advisor.Recommend(1, 990_000, interval, interval));
        Assert.Equal(4, advisor.Recommend(2, 1_900_000, interval, interval));
    }

    [Fact]
    public void Advisor_preserves_fast_responses_and_scales_wire_windows()
    {
        const long MiB = 1024 * 1024;
        Assert.False(ConnectionAdvisor.WorthParallelProbe(1, 200 * MiB, 500 * MiB));
        Assert.True(ConnectionAdvisor.WorthParallelProbe(1, MiB, 6 * MiB));
        Assert.True(ConnectionAdvisor.WorthParallelProbe(1, 200 * MiB, 2048 * MiB));
        Assert.False(ConnectionAdvisor.WorthParallelProbe(1, double.NaN, 2048 * MiB));
        Assert.True(ConnectionAdvisor.WorthEarlyRangeProbe(8 * MiB, 32 * MiB));
        Assert.False(ConnectionAdvisor.WorthEarlyRangeProbe(200 * MiB, 2048 * MiB));
        Assert.False(ConnectionAdvisor.WorthEarlyRangeProbe(8 * MiB, 8 * MiB));
        Assert.False(ConnectionAdvisor.WorthEarlyRangeProbe(double.NaN, 32 * MiB));
        Assert.Equal(16 * MiB, ConnectionAdvisor.ResponseWindowBytes(0));
        Assert.Equal(8 * MiB, ConnectionAdvisor.ResponseWindowBytes(MiB));
        Assert.Equal(64 * MiB, ConnectionAdvisor.ResponseWindowBytes(16 * MiB));
        Assert.Equal(128 * MiB, ConnectionAdvisor.ResponseWindowBytes(200 * MiB));
    }

    [Fact]
    public void Advisor_never_changes_faster_than_the_ramp_interval() =>
        Assert.Equal(1, new ConnectionAdvisor(8).Recommend(1, 5_000_000, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)));

    [Fact]
    public void Schedule_window_wraps_midnight()
    {
        var window = new SchedulePolicy(true, new TimeOnly(23, 0), new TimeOnly(6, 0));
        Assert.True(window.IsOpen(new DateTime(2025, 1, 1, 23, 30, 0)));
        Assert.True(window.IsOpen(new DateTime(2025, 1, 2, 5, 59, 0)));
        Assert.False(window.IsOpen(new DateTime(2025, 1, 2, 12, 0, 0)));
        Assert.Equal(new DateTime(2025, 1, 2, 23, 0, 0), window.NextBoundary(new DateTime(2025, 1, 2, 12, 0, 0)));
    }

    internal sealed class ManualTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private readonly Queue<TimeSpan> _delays = [];
        private readonly Queue<TaskCompletionSource<TimeSpan>> _delayWaiters = [];
        private long _timestamp;
        private DateTimeOffset _utcNow = new(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (_gate) return _timestamp;
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate) return _utcNow;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_gate) _timers.Add(timer);
            Change(timer, dueTime, period);
            return timer;
        }

        public Task<TimeSpan> NextDelayAsync()
        {
            lock (_gate)
            {
                if (_delays.TryDequeue(out TimeSpan delay)) return Task.FromResult(delay);
                var waiter = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
                _delayWaiters.Enqueue(waiter);
                return waiter.Task;
            }
        }

        public void Advance(TimeSpan amount)
        {
            List<(TimerCallback Callback, object? State)> callbacks = [];
            lock (_gate)
            {
                _timestamp = checked(_timestamp + amount.Ticks);
                _utcNow += amount;
                foreach (ManualTimer timer in _timers)
                {
                    if (timer.Disposed || timer.DueTimestamp is not long due || due > _timestamp) continue;
                    if (timer.PeriodTicks > 0) timer.DueTimestamp = checked(_timestamp + timer.PeriodTicks);
                    else timer.DueTimestamp = null;
                    callbacks.Add((timer.Callback, timer.State));
                }
            }

            foreach ((TimerCallback callback, object? state) in callbacks) callback(state);
        }

        private bool Change(ManualTimer timer, TimeSpan dueTime, TimeSpan period)
        {
            lock (_gate)
            {
                if (timer.Disposed) return false;
                timer.DueTimestamp = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : checked(_timestamp + Math.Max(0, dueTime.Ticks));
                timer.PeriodTicks = period == Timeout.InfiniteTimeSpan ? 0 : Math.Max(0, period.Ticks);
                if (dueTime > TimeSpan.FromMilliseconds(2)) RecordDelayLocked(dueTime);
                return true;
            }
        }

        private void Dispose(ManualTimer timer)
        {
            lock (_gate)
            {
                timer.Disposed = true;
                _timers.Remove(timer);
            }
        }

        private void RecordDelayLocked(TimeSpan delay)
        {
            if (_delayWaiters.TryDequeue(out var waiter))
                waiter.TrySetResult(delay);
            else
                _delays.Enqueue(delay);
        }

        private sealed class ManualTimer(ManualTimeProvider owner, TimerCallback callback, object? state) : ITimer
        {
            internal TimerCallback Callback { get; } = callback;
            internal object? State { get; } = state;
            internal long? DueTimestamp;
            internal long PeriodTicks;
            internal bool Disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period) => owner.Change(this, dueTime, period);
            public void Dispose() => owner.Dispose(this);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}

public sealed class HttpBodyFramingTests
{
    [Fact]
    public void Segmented_body_requires_framing_or_an_independent_size_proof()
    {
        using var closeDelimited = Response(HttpVersion.Version11);
        Assert.False(HttpFacts.HasTrustworthyBodyBoundary(closeDelimited));
        Assert.True(HttpFacts.HasTrustworthyBodyBoundary(closeDelimited, expectedLength: 188));

        using var chunked = Response(HttpVersion.Version11);
        chunked.Headers.TransferEncodingChunked = true;
        Assert.True(HttpFacts.HasTrustworthyBodyBoundary(chunked));

        using var http2 = Response(HttpVersion.Version20);
        Assert.True(HttpFacts.HasTrustworthyBodyBoundary(http2));
    }

    private static HttpResponseMessage Response(Version version) => new(HttpStatusCode.OK)
    {
        Version = version,
        Content = new UnknownLengthContent()
    };

    private sealed class UnknownLengthContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}

public class SegmentBoardTests
{
    [Fact]
    public void Splitting_never_hands_out_overlapping_bytes()
    {
        var board = new SegmentBoard(minSplitBytes: 128 * 1024);
        board.Add(new Segment(0, 10_000_000));
        Segment first = board.Acquire()!;
        Assert.Equal(0, first.Start);
        board.ClaimChunk(first, 65536);          // owner is about to write the first 64 KiB

        Segment second = board.Acquire()!;
        Assert.True(second.Start >= 65536, "a split must not cut below bytes already claimed");
        Assert.Equal(second.Start, first.End);
        Assert.Equal(10_000_000, second.End);
        Assert.Equal(0, second.Start % 65536);
    }

    [Fact]
    public void Logical_splits_do_not_change_inflight_wire_boundaries()
    {
        const long mib = 1024 * 1024;
        var board = new SegmentBoard(mib, rateAware: true);
        board.Add(new Segment(0, 32 * mib));
        Segment first = board.Acquire()!;
        Assert.Equal(32 * mib, board.PlanWireWindowEnd(first, 32 * mib, true));
        var sibling = board.Acquire()!;
        Assert.Equal(sibling.Start, first.End);
        Assert.True(first.End < first.WireEnd);
        Assert.Equal(32 * mib, first.WireEnd);
        // A shorter, valid response changes the real wire boundary.
        board.ObserveWireWindow(first, 4 * mib);
        Assert.Equal(4 * mib, first.WireEnd);
        board.Advance(first, 128 * 1024);
        board.ClearWireWindow(first);
        Assert.Equal(first.Next, first.WireEnd);
        Assert.Equal(32 * mib - 128 * 1024, board.RemainingBytes);
    }

    [Fact]
    public void Rate_aware_stealing_prefers_the_longest_estimated_tail()
    {
        var board = new SegmentBoard(128 * 1024, rateAware: true);
        board.Add(new Segment(0, 4 * 1024 * 1024));
        board.Add(new Segment(4 * 1024 * 1024, 12 * 1024 * 1024));
        Segment slow = board.Acquire()!, fast = board.Acquire()!;
        slow.Rate = 100_000;
        fast.Rate = 4_000_000;
        board.ClaimChunk(slow, 65536);
        Segment stolen = board.Acquire()!;
        Assert.Equal(slow.End, stolen.Start);
        Assert.Equal(4 * 1024 * 1024, stolen.End);
        Assert.True(stolen.Start >= slow.Claimed);
        Assert.True(stolen.End - stolen.Start > 2 * 1024 * 1024);
        Assert.Equal(12 * 1024 * 1024, fast.End);
    }

    private sealed class BoardClock : TimeProvider
    {
        private long _stamp = 1;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _stamp;
        public void Advance(TimeSpan duration) => _stamp += duration.Ticks;
    }

    [Fact]
    public void Stalled_formerly_fast_range_is_reclaimed_before_currently_progressing_range()
    {
        var clock = new BoardClock();
        var board = new SegmentBoard(128 * 1024, rateAware: true, clock: clock);
        board.Add(new Segment(0, 4 * 1024 * 1024));
        board.Add(new Segment(4 * 1024 * 1024, 8 * 1024 * 1024));
        Segment stalled = board.Acquire()!, current = board.Acquire()!;
        stalled.Rate = 4_000_000;
        current.Rate = 1_000_000;
        board.ClaimChunk(stalled, 65536);
        clock.Advance(TimeSpan.FromSeconds(8));
        board.Advance(current, 65536);
        Segment stolen = board.Acquire(1_000_000)!;
        Assert.Equal(4 * 1024 * 1024, stolen.End);
        Assert.Equal(stalled.End, stolen.Start);
        Assert.True(stolen.Start >= stalled.Claimed);
        Assert.Equal(8 * 1024 * 1024, current.End);
    }

    [Fact]
    public void Adjacent_range_reuse_requires_free_untouched_bytes_inside_response()
    {
        var board = new SegmentBoard(1000);
        board.Add(new Segment(0, 1000));
        board.Add(new Segment(1000, 2000));
        Segment first = board.Acquire()!;
        Segment second = board.Acquire()!;
        board.Advance(first, 1000);
        Assert.False(board.TryExtend(first, 2000));
        board.Release(second);
        Assert.False(board.TryExtend(first, 1000));
        Assert.True(board.TryExtend(first, 1750));
        Assert.Equal(1000, first.Next);
        Assert.Equal(1750, first.End);
        Assert.Equal(1000, board.RemainingBytes);
        var tail = board.Acquire()!;
        Assert.Equal(1750, tail.Start);
        Assert.Equal(2000, tail.End);
        board.Advance(first, 750);
        Assert.False(board.TryExtend(first, 2000)); // tail is owned
        board.Release(tail);
        Assert.True(board.TryExtend(first, 2000));
        board.Advance(first, 250);
        Assert.False(board.HasWork);
    }

    [Fact]
    public void Small_remainders_are_not_split()
    {
        var board = new SegmentBoard(minSplitBytes: 1_000_000);
        board.Add(new Segment(0, 1_500_000));
        Assert.NotNull(board.Acquire());
        Assert.Null(board.Acquire());
    }

    [Fact]
    public void Setup_delay_declines_unprofitable_fast_tail_steal_and_agrees_with_HasAssignableWork()
    {
        var clock = new BoardClock();
        var board = new SegmentBoard(minSplitBytes: 128 * 1024, rateAware: true, totalBytes: 16 * 1024 * 1024, clock: clock, setupDelayAware: true);
        board.ObserveSetupDelay(0.25);
        board.ObserveSetupDelay(0.25);
        board.Add(new Segment(0, 1_000_000));
        Segment fast = board.Acquire(5_000_000)!;
        fast.Rate = 5_000_000; // remaining 1 MB finishes in 0.20s, shorter than 0.25s helper setup delay
        board.PlanWireWindowEnd(fast, 1_000_000, true);
        Assert.False(board.HasAssignableWork);
        Assert.Null(board.Acquire());
    }

    [Fact]
    public void Setup_delay_steals_slow_or_stalled_tail_when_net_finish_time_improves()
    {
        var clock = new BoardClock();
        var board = new SegmentBoard(minSplitBytes: 128 * 1024, rateAware: true, totalBytes: 32 * 1024 * 1024, clock: clock, setupDelayAware: true);
        board.ObserveSetupDelay(0.25);
        board.ObserveSetupDelay(0.25);
        board.Add(new Segment(0, 4 * 1024 * 1024));
        Segment slow = board.Acquire(2_000_000)!;
        slow.Rate = 500_000; // 4 MB at 0.5 MB/s = 8s remaining; helper at 2 MB/s with 0.25s setup cuts finish time dramatically
        board.PlanWireWindowEnd(slow, 4 * 1024 * 1024, true);
        Assert.True(board.HasAssignableWork);
        Segment? helper = board.Acquire(2_000_000);
        Assert.NotNull(helper);
        Assert.True(helper!.End - helper.Start > 2 * 1024 * 1024); // helper takes proportional majority minus setup delay
    }
}

public class RescueEvaluatorTests
{
    private static DownloadJob Job(IdentityLevel level = IdentityLevel.StrongEtag, string? etag = "\"p1\"") => new()
    {
        SourceUrl = "https://cdn.example.com/f/file.iso?token=old", TotalBytes = 1000, Identity = level, ETag = etag,
        LastModified = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
        FinalResourceIdentity = HttpTransport.ResourceIdentity(new Uri("https://cdn.example.com/f/file.iso?token=old"))
    };
    private static readonly Uri New = new("https://cdn.example.com/f/file.iso?token=old");
    private static ProbeFacts Probe(string? etag = "\"p1\"", long total = 1000, bool rangeOk = true, DateTimeOffset? lm = null, Uri? resource = null, bool strongDate = true) =>
        new(rangeOk ? 206 : 200, rangeOk, total, etag, lm, true, HttpTransport.ResourceIdentity(resource ?? New), strongDate);

    [Fact] public void R0_matching_strong_etag_is_accepted() =>
        Assert.Equal(RescueMode.R0, RescueEvaluator.Evaluate(Job(), New, Probe(), null, null).Mode);

    [Theory]
    [InlineData("https://cdn.example.com/f/file.iso?token=new")]
    [InlineData("https://mirror.example.net/f/file.iso?token=new")]
    [InlineData("https://cdn.example.com/f/other.iso?token=new")]
    [InlineData("http://cdn.example.com/f/file.iso?token=new")]
    public void Matching_etag_does_not_authorize_reuse_from_another_resource(string url)
    {
        RescueDecision result = RescueEvaluator.Evaluate(Job(), new Uri(url), Probe(resource: new Uri(url)), null, null);
        Assert.False(result.Accepted);
        Assert.Equal(RescueMode.R4, result.Mode);
    }

    [Fact] public void Different_etag_without_trusted_hash_is_rejected()
    {
        RescueDecision d = RescueEvaluator.Evaluate(Job(), New, Probe("\"other\""), null, null);
        Assert.False(d.Accepted);
        Assert.Equal(RescueMode.R4, d.Mode);
    }

    [Fact] public void Different_etag_with_trusted_hash_becomes_candidate_recovery()
    {
        RescueDecision d = RescueEvaluator.Evaluate(Job(), New, Probe("\"other\""), new string('a', 64), null);
        Assert.True(d.Accepted);
        Assert.Equal(RescueMode.R1, d.Mode);
    }

    [Fact] public void Last_modified_identity_needs_same_resource_and_time()
    {
        var lm = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        DownloadJob job = Job(IdentityLevel.LastModified, null);
        Assert.Equal(RescueMode.R0, RescueEvaluator.Evaluate(job, New, Probe(null, lm: lm), null, null).Mode);
        Assert.False(RescueEvaluator.Evaluate(job, new Uri("https://mirror.example.net/other.iso"), Probe(null, lm: lm, resource: new Uri("https://mirror.example.net/other.iso")), null, null).Accepted);
        Assert.False(RescueEvaluator.Evaluate(job, New, Probe(null, lm: lm.AddHours(1)), null, null).Accepted);
    }

    [Fact] public void Size_mismatch_is_always_rejected_even_with_a_hash() =>
        Assert.False(RescueEvaluator.Evaluate(Job(), New, Probe(total: 999), new string('a', 64), null).Accepted);

    [Fact] public void A_link_without_range_support_is_rejected() =>
        Assert.False(RescueEvaluator.Evaluate(Job(), New, Probe(rangeOk: false), null, null).Accepted);

    [Fact] public void Trusted_piece_hashes_select_R1b()
    {
        var map = new PieceMap(16384, 1000, [new string('a', 64)]);
        Assert.Equal(RescueMode.R1b, RescueEvaluator.Evaluate(Job(IdentityLevel.None, null), New, Probe(null), null, map).Mode);
    }
}

public class PieceMapTests
{
    [Fact]
    public void Valid_json_round_trips()
    {
        string json = JsonSerializer.Serialize(new { pieceLength = 16384, totalLength = 20000, sha256 = new[] { new string('a', 64), new string('B', 64) } });
        Assert.True(PieceMap.TryParse(json, out PieceMap map, out _));
        Assert.Equal(2, map.PieceCount);
        Assert.Equal(new ByteRange(16384, 20000), map.RangeOf(1));
        Assert.True(PieceMap.TryParse(map.ToJson(), out _, out _));
    }

    [Theory]
    [InlineData("{}")] [InlineData("not json")] [InlineData("{\"pieceLength\":100,\"totalLength\":1000,\"sha256\":[]}")]
    public void Invalid_maps_are_rejected(string json) => Assert.False(PieceMap.TryParse(json, out _, out _));
}

public class BridgeProtocolTests
{
    private static string Msg(string body) => "{\"v\":2,\"id\":\"req-12345678\"," + body + "}";

    [Theory]
    [InlineData("AQID", 0L, true)]
    [InlineData("AQ==", 0L, true)]
    [InlineData("AB==", 0L, true)]
    [InlineData(" A Q = = \n", 0L, true)]
    [InlineData("AQ==", 17179869183L, true)]
    [InlineData("AQID", 17179869183L, false)]
    [InlineData("AQ==", 17179869184L, false)]
    [InlineData("", 0L, false)]
    [InlineData("    ", 0L, false)]
    [InlineData("A===", 0L, false)]
    [InlineData("AQ?=", 0L, false)]
    [InlineData("AQ", 0L, false)]
    public void Relay_body_validation_matches_desktop_without_materializing_bytes(string chunk, long offset, bool valid)
    {
        string json = System.Text.Json.JsonSerializer.Serialize(new
        {
            v = BridgeProtocol.Version, id = "relay-parity-1", type = "browser-body",
            operation = "append", transferId = "transfer-parity", session = true,
            offset, chunk, digest = new string('a', 64)
        });
        Assert.Equal(valid, BridgeProtocol.TryParseRelay(json, out var relay, out _));
        Assert.Equal(valid, BridgeProtocol.TryParse(json, out var desktop, out _));
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(json);
        Assert.Equal(valid, BridgeProtocol.TryParseRelay(utf8, out var rawRelay, out _));
        Assert.Equal(valid, BridgeProtocol.TryParse(utf8, out var rawDesktop, out _));
        if (valid)
        {
            Assert.Null(relay.BrowserBody!.Bytes);
            Assert.Equal(Convert.FromBase64String(chunk), desktop.BrowserBody!.Bytes);
            Assert.Equal(relay.BrowserBody, rawRelay.BrowserBody);
            Assert.Equal(desktop.BrowserBody.Bytes, rawDesktop.BrowserBody!.Bytes);
        }
    }

    [Fact]
    public void Relay_rejects_oversize_decoded_body_and_skips_large_byte_array()
    {
        string Frame(int size) => System.Text.Json.JsonSerializer.Serialize(new
        {
            v = BridgeProtocol.Version, id = "relay-large-1", type = "browser-body",
            operation = "append", transferId = "transfer-parity", session = true,
            offset = 0, chunk = Convert.ToBase64String(new byte[size]), digest = new string('a', 64)
        });
        string valid = Frame(512 * 1024);
        Assert.True(BridgeProtocol.TryParseRelay(valid, out var relay, out _));
        Assert.Null(relay.BrowserBody!.Bytes);
        Assert.True(BridgeProtocol.TryParse(valid, out var desktop, out _));
        Assert.Equal(512 * 1024, desktop.BrowserBody!.Bytes!.Length);
        Assert.True(BridgeProtocol.TryParseRelay(System.Text.Encoding.UTF8.GetBytes(valid), out var raw, out _));
        Assert.Null(raw.BrowserBody!.Bytes);
        string oversized = Frame(512 * 1024 + 1);
        Assert.False(BridgeProtocol.TryParseRelay(oversized, out _, out _));
        Assert.False(BridgeProtocol.TryParse(oversized, out _, out _));
        Assert.False(BridgeProtocol.TryParseRelay(System.Text.Encoding.UTF8.GetBytes(oversized), out _, out _));
        Assert.False(BridgeProtocol.TryParse(System.Text.Encoding.UTF8.GetBytes(oversized), out _, out _));
    }

    [Fact]
    public void Host_cookie_scopes_require_consent_and_a_clean_https_path()
    {
        const string json = """
            {"v":2,"id":"credential-fixture","type":"media-options","url":"https://page.example/watch",
             "authorized":true,"hostCredentials":[{"url":"https://cdn.example/private/clip.mp4","cookie":"sid=123"}]}
            """;
        Assert.True(BridgeProtocol.TryParse(json, out var request, out string error), error);
        Assert.Equal("https://cdn.example/private/clip.mp4", Assert.Single(request.HostCredentials!).Url);
        Assert.False(BridgeProtocol.TryParse(json.Replace(":true", ":false"), out _, out _));
        Assert.False(BridgeProtocol.TryParse(json.Replace("clip.mp4", "clip.mp4?token=x"), out _, out _));
        Assert.False(BridgeProtocol.TryParse(json.Replace("https://cdn", "http://cdn"), out _, out _));
    }

    [Fact] public void Hello_is_accepted() => Assert.True(BridgeProtocol.TryParse(Msg("\"type\":\"hello\""), out BridgeRequest r, out _) && r.Type == "hello");

    [Fact]
    public void Capture_preflight_is_an_address_free_native_command()
    {
        string request = Msg("\"type\":\"capture-preflight\"");
        Assert.True(BridgeProtocol.TryParse(request, out BridgeRequest parsed, out string error), error);
        Assert.Equal("capture-preflight", parsed.Type);
        Assert.Null(parsed.Url);
        Assert.Empty(parsed.Items);
    }

    [Theory]
    [InlineData("{\"id\":\"req-12345678\",\"type\":\"hello\"}")]                                  // no version
    [InlineData("{\"v\":1,\"id\":\"req-12345678\",\"type\":\"hello\"}")]                          // wrong version
    [InlineData("{\"v\":2,\"id\":\"x\",\"type\":\"hello\"}")]                                     // bad id
    [InlineData("{\"v\":2,\"id\":\"req-12345678\",\"type\":\"format-disk\"}")]                    // unknown type
    [InlineData("[]")] [InlineData("garbage")]
    public void Malformed_requests_are_rejected(string json) => Assert.False(BridgeProtocol.TryParse(json, out _, out _));

    [Theory]
    [InlineData("file:///C:/Windows/win.ini")] [InlineData("javascript:alert(1)")] [InlineData("ftp://x/y")]
    public void Submit_refuses_non_http_urls(string url) =>
        Assert.False(BridgeProtocol.TryParse(Msg($"\"type\":\"submit\",\"items\":[{{\"url\":\"{url}\"}}]"), out _, out _));

    [Fact]
    public void Browser_checksum_proposals_are_validated_and_normalized()
    {
        string hash = new('A', 64);
        string request = Msg($"\"type\":\"batch-review\",\"items\":[{{\"url\":\"https://example.com/file.zip\",\"sha256\":\"{hash}\"}}]");

        Assert.True(BridgeProtocol.TryParse(request, out BridgeRequest parsed, out string error), error);
        Assert.Equal(hash.ToLowerInvariant(), Assert.Single(parsed.Items).Sha256);
        Assert.False(BridgeProtocol.TryParse(Msg("\"type\":\"batch-review\",\"items\":[{\"url\":\"https://example.com/file.zip\",\"sha256\":\"abc\"}]"), out _, out _));
    }

    [Theory]
    [InlineData("browser-submit")]
    [InlineData("browser-capture")]
    public void Browser_handoff_parses_the_response_proof_and_always_waits_for_confirmation(string type)
    {
        string request = Msg($$"""
            "type":"{{type}}","mode":"download","items":[{"url":"https://example.com/archive"}],
            "browserProof":{"length":200,"etag":"\"p1\"","contentType":"application/zip","awaitingConfirmation":false}
            """);
        Assert.True(BridgeProtocol.TryParse(request, out BridgeRequest parsed, out string error), error);
        Assert.True(parsed.ConfirmTransfer);
        Assert.Equal(new BrowserTransferProof(200, "\"p1\"", "application/zip"), parsed.BrowserProof);
    }

    [Theory]
    [InlineData("\"authorized\":true,", "")]
    [InlineData("", ",\"cookie\":\"session=sample\"")]
    [InlineData("", ",\"authorization\":\"Bearer sample\"")]
    public void Unsigned_browser_capture_rejects_credentials(string flag, string credential)
    {
        string request = Msg($$"""
            "type":"browser-capture",{{flag}}
            "items":[{"url":"https://example.com/archive"{{credential}} }],
            "browserProof":{"length":200,"etag":"\"p1\"","contentType":"application/zip"}
            """);

        Assert.False(BridgeProtocol.TryParse(request, out _, out _));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"length\":-1}")]
    [InlineData("{\"etag\":\"W/\\\"p1\\\"\"}")]
    public void Browser_handoff_rejects_an_invalid_response_proof(string proof)
    {
        string request = Msg($$"""
            "type":"browser-submit","items":[{"url":"https://example.com/archive"}],"browserProof":{{proof}}
            """);
        Assert.False(BridgeProtocol.TryParse(request, out _, out _));
    }

    [Fact]
    public void Browser_media_picker_accepts_bounded_hints_without_paths_or_credentials()
    {
        string request = Msg("\"type\":\"media-picker\",\"url\":\"https://video.example.com/watch/123\"," +
            "\"pageTitle\":\"Sample clip\",\"candidates\":[{" +
            "\"url\":\"https://cdn.example.com/clip.m3u8\",\"kind\":\"hls\",\"mimeType\":\"application/vnd.apple.mpegurl\"}]");
        Assert.True(BridgeProtocol.TryParse(request, out BridgeRequest parsed, out string why), why);
        Assert.Equal("media-picker", parsed.Type);
        Assert.Equal("Sample clip", parsed.PageTitle);
        Assert.Empty(parsed.Items);
        Assert.Equal("hls", Assert.Single(parsed.Candidates!).Kind);
        Assert.DoesNotContain(typeof(BridgeRequest).GetProperties(), p => p.Name.Contains("Destination", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("[{\"url\":\"file:///C:/secrets\"}]")]
    [InlineData("[{\"url\":\"https://example.com/a\",\"kind\":\"execute\"}]")]
    public void Browser_media_picker_rejects_malformed_or_dangerous_hints(string hints)
    {
        string request = Msg("\"type\":\"media-picker\",\"url\":\"https://example.com/watch\",\"candidates\":" + hints);
        Assert.False(BridgeProtocol.TryParse(request, out _, out string error));
        Assert.NotEmpty(error);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(",\"candidates\":[]", false)]
    [InlineData(",\"candidates\":[{\"url\":\"https://cdn.example.com/a.m3u8\"}]", true)]
    [InlineData(",\"candidates\":[{\"url\":\"https://cdn.example.com/a.m3u8\"},{\"url\":\"https://cdn.example.com/b.m3u8\"}]", false)]
    public void Exact_media_lookup_requires_one_source(string hints, bool valid)
    {
        string request = Msg("\"type\":\"media-source-options\",\"url\":\"https://example.com/watch\"" + hints);
        Assert.Equal(valid, BridgeProtocol.TryParse(request, out BridgeRequest parsed, out _));
        if (valid) Assert.Single(parsed.Candidates!);
    }

    [Fact]
    public void Playback_payload_fingerprints_are_bounded_and_exact_lookup_only()
    {
        string digest = new('a', 64);
        string good = System.Text.Json.JsonSerializer.Serialize(new[] { digest, digest.ToUpperInvariant() });
        const string lookup = "\"type\":\"media-source-options\",\"url\":\"https://example.com/watch\",\"candidates\":[{\"url\":\"https://cdn.example.com/a.mp4\"}],";
        Assert.True(BridgeProtocol.TryParse(Msg(lookup + "\"playbackPayloadFingerprints\":" + good), out var parsed, out string why), why);
        Assert.Equal(digest, Assert.Single(parsed.PlaybackPayloadFingerprints!));
        foreach (string bad in new[] { "null", "[1]", "[\"not-a-digest\"]",
            System.Text.Json.JsonSerializer.Serialize(Enumerable.Repeat(digest, 17)) })
            Assert.False(BridgeProtocol.TryParse(Msg(lookup + "\"playbackPayloadFingerprints\":" + bad), out _, out _));
        Assert.False(BridgeProtocol.TryParse(Msg("\"type\":\"media-options\",\"url\":\"https://example.com/watch\",\"playbackPayloadFingerprints\":" + good), out _, out _));
    }

    [Fact]
    public void Playback_fingerprints_are_bounded_deduplicated_and_media_only()
    {
        string digest = new('a', 64);
        string good = System.Text.Json.JsonSerializer.Serialize(new[] { digest, digest.ToUpperInvariant() });
        const string lookup = "\"type\":\"media-source-options\",\"url\":\"https://example.com/watch\",\"candidates\":[{\"url\":\"https://cdn.example.com/a.m3u8\"}],";
        Assert.True(BridgeProtocol.TryParse(Msg(lookup + "\"playbackFingerprints\":" + good), out var parsed, out string why), why);
        Assert.Equal(digest, Assert.Single(parsed.PlaybackFingerprints!));
        foreach (string bad in new[] { "null", "[1]", "[\"not-a-digest\"]",
            System.Text.Json.JsonSerializer.Serialize(Enumerable.Repeat(digest, 25)) })
            Assert.False(BridgeProtocol.TryParse(Msg(lookup + "\"playbackFingerprints\":" + bad), out _, out _));
        Assert.False(BridgeProtocol.TryParse(Msg("\"type\":\"hello\",\"playbackFingerprints\":" + good), out _, out _));
    }

    [Theory]
    [InlineData("queue", 2, true)]
    [InlineData("download", 63, true)]
    [InlineData("ask", 2, false)]
    [InlineData("queue", 64, false)]
    public void Browser_media_selection_accepts_only_a_session_and_valid_choice(string mode, int index, bool valid)
    {
        const string session = "edc1604be3d34136a798fca8addbcbcd";
        string request = Msg($$"""
            "type":"media-select","mode":"{{mode}}","mediaSession":"{{session}}","formatChoice":{{index}},
            "url":"https://example.com/unrelated"
            """);
        Assert.Equal(valid, BridgeProtocol.TryParse(request, out BridgeRequest parsed, out _));
        if (!valid) return;
        Assert.Equal(Guid.ParseExact(session, "N"), parsed.MediaSession);
        Assert.Equal(index, parsed.FormatChoice);
        Assert.Null(parsed.Url);
        Assert.Empty(parsed.Items);
    }

    [Fact]
    public void The_browser_cannot_choose_a_destination_or_a_program()
    {
        string json = Msg("\"type\":\"submit\",\"destination\":\"C:\\\\Windows\\\\System32\",\"run\":\"cmd.exe\"," +
            "\"items\":[{\"url\":\"https://example.com/a.zip\",\"destination\":\"C:\\\\evil\",\"exec\":\"calc\"}]");
        Assert.True(BridgeProtocol.TryParse(json, out BridgeRequest request, out _));
        BridgeItem item = Assert.Single(request.Items);
        Assert.Equal("https://example.com/a.zip", item.Url);
        Assert.DoesNotContain(typeof(BridgeItem).GetProperties(), p => p.Name.Contains("Destination", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Credentials_are_only_taken_with_explicit_consent_and_never_with_line_breaks()
    {
        string item = "\"items\":[{\"url\":\"https://example.com/a.zip\",\"cookie\":\"a=b\"}]";
        Assert.True(BridgeProtocol.TryParse(Msg("\"type\":\"submit\"," + item), out BridgeRequest plain, out _));
        Assert.Null(plain.Items[0].Cookie);

        Assert.True(BridgeProtocol.TryParse(Msg("\"type\":\"submit\",\"authorized\":true," + item), out BridgeRequest authorized, out _));
        Assert.Equal("a=b", authorized.Items[0].Cookie);

        string injected = "\"items\":[{\"url\":\"https://example.com/a.zip\",\"referer\":\"https://x/\\r\\nX-Evil: 1\"}]";
        Assert.True(BridgeProtocol.TryParse(Msg("\"type\":\"submit\"," + injected), out BridgeRequest safe, out _));
        Assert.Null(safe.Items[0].Referer);
    }

    [Fact]
    public void Item_names_are_sanitized()
    {
        Assert.True(BridgeProtocol.TryParse(Msg("\"type\":\"submit\",\"items\":[{\"url\":\"https://e.com/a\",\"fileName\":\"..\\\\..\\\\x.exe\"}]"), out BridgeRequest r, out _));
        Assert.Equal("x.exe", r.Items[0].FileName);
    }

    [Fact]
    public async Task Frames_round_trip_and_oversized_frames_are_refused()
    {
        using var stream = new MemoryStream();
        await BridgeProtocol.WriteFrameAsync(stream, "{\"v\":2}", CancellationToken.None);
        stream.Position = 0;
        Assert.Equal("{\"v\":2}", await BridgeProtocol.ReadFrameAsync(stream, CancellationToken.None));

        using var hostile = new MemoryStream(BitConverter.GetBytes(BridgeProtocol.MaxMessageBytes + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => BridgeProtocol.ReadFrameAsync(hostile, CancellationToken.None));
        using var empty = new MemoryStream();
        Assert.Null(await BridgeProtocol.ReadFrameAsync(empty, CancellationToken.None));

        // UTF-8 byte limit, not UTF-16 character count; ensure a large rented
        // bucket never exposes bytes beyond the encoded payload.
        string large = new string('é', BridgeProtocol.MaxMessageBytes / 2);
        using var exact = new MemoryStream();
        await BridgeProtocol.WriteFrameAsync(exact, large, CancellationToken.None);
        Assert.Equal(BridgeProtocol.MaxMessageBytes + 4L, exact.Length);
        exact.Position = 0;
        Assert.Equal(large, await BridgeProtocol.ReadFrameAsync(exact, CancellationToken.None));
        Assert.Null(await BridgeProtocol.ReadFrameAsync(exact, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BridgeProtocol.WriteFrameAsync(exact, large + "x", CancellationToken.None));
        using var shortBody = new MemoryStream([4, 0, 0, 0, 65, 66]);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            BridgeProtocol.ReadFrameAsync(shortBody, CancellationToken.None));
    }
    [Fact]
    public async Task DiscoveryCancellationJoinsCleanupWithoutCancellingSubmissionOrOtherLookup()
    {
        string pipe = "vesper-test-" + Guid.NewGuid().ToString("N");
        string target = Guid.NewGuid().ToString("D"), other = Guid.NewGuid().ToString("D"), submission = Guid.NewGuid().ToString("D");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var submitEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishOthers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = new BridgeServer(pipe, async (request, ct) =>
        {
            if (request.Id == target)
            {
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); await release.Task.WaitAsync(limit.Token); throw; }
            }
            if (request.Id == other || request.Id == submission)
            {
                (request.Id == other ? otherEntered : submitEntered).TrySetResult();
                await finishOthers.Task.WaitAsync(ct);
            }
            return BridgeResponse.Success(request.Id);
        });
        server.Start();
        Task<string> Send(string id, string fields) => BridgePipe.RequestAsync(pipe,
            Msg(fields).Replace("req-12345678", id), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(8), limit.Token);
        const string lookup = "\"type\":\"media-options\",\"url\":\"https://example.test/video\"";
        var first = Send(target, lookup);
        var parallel = Send(other, lookup);
        var submit = Send(submission, "\"type\":\"media-select\",\"mode\":\"queue\",\"mediaSession\":\"" + Guid.NewGuid().ToString("N") + "\",\"formatChoice\":0");
        await Task.WhenAll(entered.Task, otherEntered.Task, submitEntered.Task).WaitAsync(limit.Token);
        Task<string> Cancel(string id) => Send(Guid.NewGuid().ToString("D"), "\"type\":\"media-discovery-cancel\",\"operationId\":\"" + id + "\"");
        var ack = Cancel(target);
        await cancelled.Task.WaitAsync(limit.Token);
        Assert.False(ack.IsCompleted);
        var secondAck = Cancel(target);
        Assert.Contains("\"ok\":true", await Cancel(submission));
        Assert.False(submit.IsCompleted);
        Assert.False(parallel.IsCompleted);
        release.TrySetResult();
        Assert.Contains("\"code\":\"cancelled\"", await first);
        Assert.Contains("\"ok\":true", await ack);
        Assert.Contains("\"ok\":true", await secondAck);
        finishOthers.TrySetResult();
        Assert.Contains("\"ok\":true", await parallel);
        Assert.Contains("\"ok\":true", await submit);
        string overtaken = Guid.NewGuid().ToString("D");
        Assert.Contains("\"ok\":true", await Cancel(overtaken));
        Assert.Contains("\"code\":\"cancelled\"", await Send(overtaken, lookup));
    }


    [Fact]
    public async Task Many_simultaneous_browser_requests_are_all_answered()
    {
        string pipe = "vesper-test-" + Guid.NewGuid().ToString("N")[..8];
        using var server = new BridgeServer(pipe, async (request, ct) => { await Task.Delay(300, ct); return BridgeResponse.Success(request.Id, "hi"); });
        server.Start();
        string[] replies = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => BridgePipe.RequestAsync(
            pipe, Msg("\"type\":\"hello\"").Replace("req-12345678", $"req-{i:D8}"), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), CancellationToken.None)));
        Assert.All(replies, r => Assert.Contains("\"ok\":true", r));
    }

    [Fact]
    public async Task Handler_failure_returns_a_safe_error_and_keeps_the_bridge_alive()
    {
        string pipe = "vesper-test-" + Guid.NewGuid().ToString("N")[..8];
        int attempts = 0;
        using var server = new BridgeServer(pipe, (request, _) =>
        {
            if (Interlocked.Increment(ref attempts) == 1) throw new IOException("PRIVATE-SECRET");
            return Task.FromResult(BridgeResponse.Success(request.Id, "hi"));
        });
        server.Start();
        string request = Msg("\"type\":\"hello\"");
        string failure = await BridgePipe.RequestAsync(pipe, request, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Contains("\"code\":\"internal-error\"", failure);
        Assert.DoesNotContain("PRIVATE-SECRET", failure);
        string success = await BridgePipe.RequestAsync(pipe, request, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Contains("\"ok\":true", success);
    }

    [Fact]
    public async Task The_pipe_server_answers_validated_requests_and_rejects_bad_ones()
    {
        string pipe = "vesper-test-" + Guid.NewGuid().ToString("N")[..8];
        using var server = new BridgeServer(pipe, (request, _) => Task.FromResult(BridgeResponse.Success(request.Id, "hi")));
        server.Start();

        string good = await BridgePipe.RequestAsync(pipe, Msg("\"type\":\"hello\""), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Contains("\"ok\":true", good);
        string bad = await BridgePipe.RequestAsync(pipe, "{\"v\":9}", TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Contains("\"code\":\"invalid\"", bad);
    }
}

public class HlsParserTests
{
    private static readonly Uri Base = new("https://cdn.example.com/video/master.m3u8");

    [Fact]
    public void Master_playlist_lists_variants_and_flags_separate_audio()
    {
        const string text = """
            #EXTM3U
            #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="en",URI="audio/en.m3u8"
            #EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1280x720,CODECS="avc1.4d401f,mp4a.40.2",AUDIO="aud"
            720/index.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=900000,RESOLUTION=640x360,CODECS="avc1.4d401e,mp4a.40.2"
            360/index.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=128000,CODECS="mp4a.40.2"
            audio/index.m3u8
            """;
        var variants = HlsParser.ParseMaster(text, Base);
        Assert.Equal(3, variants.Count);
        Assert.True(variants[0].NeedsSeparateAudio);
        Assert.False(variants[1].NeedsSeparateAudio);
        Assert.True(variants[2].AudioOnly);
        Assert.Equal("https://cdn.example.com/video/360/index.m3u8", variants[1].Uri);
    }

    [Fact]
    public void Clear_key_AES128_is_supported_but_sample_aes_is_refused()
    {
        const string clear = "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"k.bin\"\n#EXTINF:4,\ns1.ts\n#EXT-X-ENDLIST\n";
        HlsMedia ok = HlsParser.ParseMedia(clear, Base);
        Assert.Null(ok.Unsupported);
        Assert.NotNull(ok.Segments[0].Key);
        Assert.True(ok.IsVod);

        const string drm = "#EXTM3U\n#EXT-X-KEY:METHOD=SAMPLE-AES,URI=\"skd://x\",KEYFORMAT=\"com.apple.streamingkeydelivery\"\n#EXTINF:4,\ns1.ts\n#EXT-X-ENDLIST\n";
        Assert.NotNull(HlsParser.ParseMedia(drm, Base).Unsupported);
    }

    [Fact]
    public void Live_playlists_are_not_vod_and_fmp4_init_segments_are_tracked()
    {
        Assert.False(HlsParser.ParseMedia("#EXTM3U\n#EXTINF:4,\ns1.ts\n", Base).IsVod);
        HlsMedia media = HlsParser.ParseMedia("#EXTM3U\n#EXT-X-MAP:URI=\"init.mp4\"\n#EXTINF:4,\ns1.m4s\n#EXT-X-ENDLIST\n", Base);
        Assert.Equal("https://cdn.example.com/video/init.mp4", media.Segments[0].Map!.Uri);
    }
}

public class JobStoreTests
{
    private static string TempDb() => Path.Combine(Path.GetTempPath(), "vesper-db-" + Guid.NewGuid().ToString("N")[..8], "t.db");

    [Fact]
    public void Jobs_round_trip_including_extents_and_identity()
    {
        string path = TempDb();
        using (JobStore store = JobStore.Open(path))
        {
            var job = new DownloadJob { SourceUrl = "https://e.com/a", FileName = "a.zip", DestinationFolder = "C:\\d", PartialPath = "C:\\d\\a.vpart", ETag = "\"x\"", Identity = IdentityLevel.StrongEtag, TotalBytes = 100 };
            job.Extents.Add(new ByteRange(0, 40));
            store.Save(job);
            DownloadJob loaded = Assert.Single(store.LoadAll());
            Assert.Equal(job.Id, loaded.Id);
            Assert.Equal("0-40", loaded.Extents.Serialize());
            Assert.Equal(IdentityLevel.StrongEtag, loaded.Identity);
        }
        Directory.Delete(Path.GetDirectoryName(path)!, true);
    }

    [Fact]
    public void Phase_update_is_narrow_durable_and_rejects_stale_rows()
    {
        string path = TempDb();
        try
        {
            using JobStore store = JobStore.Open(path);
            var job = new DownloadJob
            {
                SourceUrl = "https://example.test/phase",
                State = JobState.Resolving,
                Reason = "retained-reason",
                Message = "retained-message",
                MediaState = "{\"cursor\":1}",
                Generation = 7
            };
            job.Extents.Add(new ByteRange(0, 40));
            store.Save(job);
            using var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
            raw.Open();
            using var command = raw.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER reject_unowned BEFORE UPDATE OF source_url, extents, generation,
                    media_state, reason, message, partial_identity ON jobs
                BEGIN SELECT RAISE(ABORT, 'unexpected column update'); END;
                """;
            command.ExecuteNonQuery();
            store.SavePhase(job, JobState.Downloading);
            DownloadJob loaded = Assert.Single(store.LoadAll());
            Assert.Equal(JobState.Downloading, loaded.State);
            Assert.Equal(job.SourceUrl, loaded.SourceUrl);
            Assert.Equal(job.Extents.Serialize(), loaded.Extents.Serialize());
            Assert.Equal(job.MediaState, loaded.MediaState);
            Assert.Equal(job.Reason, loaded.Reason);
            Assert.Equal(job.Message, loaded.Message);
            Assert.Equal(job.Generation, loaded.Generation);
            Assert.Equal(JobState.Resolving, job.State);
            Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => store.SavePhase(job, JobState.Verifying));
            loaded.Generation--;
            Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => store.SavePhase(loaded, JobState.Verifying));
            Assert.Equal(JobState.Downloading, Assert.Single(store.LoadAll()).State);
            Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
                store.SavePhase(new DownloadJob { State = JobState.Resolving }, JobState.Downloading));
            Assert.Single(store.LoadAll());
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [WindowsFact]
    public void Checkpoint_updates_only_its_owned_columns_and_rejects_stale_generations()
    {
        string path = TempDb();
        try
        {
            using JobStore store = JobStore.Open(path);
            var job = new DownloadJob
            {
                SourceUrl = "https://example.com/file?signature=secret",
                PreviousUrls = "https://example.com/previous",
                Referer = "https://example.com/page",
                MediaState = "{\"cursor\":1}",
                MediaPlanJson = "{\"plan\":1}",
                State = JobState.Downloading,
                TotalBytes = 100
            };
            store.Save(job);
            using var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
            raw.Open();
            string[] ReadProtectedColumns()
            {
                using var command = raw.CreateCommand();
                command.CommandText = "SELECT source_url, previous_urls, referer, media_plan_json, media_state FROM jobs";
                using var reader = command.ExecuteReader();
                Assert.True(reader.Read());
                return Enumerable.Range(0, 5).Select(reader.GetString).ToArray();
            }

            string[] before = ReadProtectedColumns();
            var extents = new ExtentSet();
            extents.Add(new ByteRange(0, 40));
            var first = job.CloneForCommit(extents, job.MediaState);
            store.SaveCheckpoint(first, 0, mediaChanged: false);
            Assert.Equal(before, ReadProtectedColumns());
            DownloadJob loaded = Assert.Single(store.LoadAll());
            Assert.Equal(1L, loaded.Generation);
            Assert.Equal("0-40", loaded.Extents.Serialize());
            Assert.Equal(job.SourceUrl, loaded.SourceUrl);
            Assert.Equal(job.State, loaded.State);

            var second = first.CloneForCommit(extents, "{\"cursor\":2}");
            second.TotalBytes = 120;
            second.PartialIdentity = new string('A', 64);
            store.SaveCheckpoint(second, 1, mediaChanged: true);
            string[] after = ReadProtectedColumns();
            Assert.Equal(before[..4], after[..4]);
            Assert.NotEqual(before[4], after[4]);
            loaded = Assert.Single(store.LoadAll());
            Assert.Equal(second.MediaState, loaded.MediaState);
            Assert.Equal(120L, loaded.TotalBytes);
            Assert.Equal(second.PartialIdentity, loaded.PartialIdentity);
            Assert.Equal(2L, loaded.Generation);
            Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => store.SaveCheckpoint(first, 0, mediaChanged: false));
            Assert.Equal(2L, Assert.Single(store.LoadAll()).Generation);
            var missing = new DownloadJob().CloneForCommit(extents, null);
            Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() => store.SaveCheckpoint(missing, 0, mediaChanged: false));
            Assert.Single(store.LoadAll());
        }
        finally { Directory.Delete(Path.GetDirectoryName(path)!, true); }
    }

    [Fact]
    public void A_damaged_database_is_quarantined_not_deleted()
    {
        string path = TempDb();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes("this is definitely not an sqlite database, just noise " + new string('x', 5000)));

        using JobStore store = JobStore.Open(path);
        Assert.True(store.RecoveredFromCorruption);
        Assert.True(File.Exists(store.CorruptBackupPath));
        Assert.Empty(store.LoadAll());
    }

    [Fact]
    public void A_database_from_a_newer_version_is_left_untouched()
    {
        string path = TempDb();
        using (JobStore.Open(path)) { }
        using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 999;";
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<StoreTooNewException>(() => JobStore.Open(path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.corrupt-*"));
    }

    [Fact]
    public void Submissions_are_idempotent()
    {
        string path = TempDb();
        using JobStore store = JobStore.Open(path);
        Guid id = Guid.NewGuid();
        store.RecordSubmission("req-abc", id);
        store.RecordSubmission("req-abc", Guid.NewGuid());
        Assert.True(store.TryGetSubmission("req-abc", out Guid found));
        Assert.Equal(id, found);
    }
}

public class JobSnapshotTests
{
    [Fact]
    public void Snapshot_preserves_the_selected_output_container()
    {
        using var harness = new Harness(tweak: options => options.MaxConcurrentJobs = 0);
        AddResult added = harness.Engine.Add(new AddRequest("https://cdn.example.test/audio.mp3",
            FileName: "audio.mp3", StartNow: false, MediaProvider: "test", Output: MediaOutput.Wav));

        Assert.True(added.Ok, added.Message);
        Assert.Equal(MediaOutput.Wav, harness.Engine.Snapshot(added.JobId)!.Output);
    }
}

public class MediaPageLinkTests
{
    [Theory]
    [InlineData("https://www.youtube.com/watch?v=EK3tCffac5k&list=RDEK3tCffac5k&start_radio=1&pp=oAcB", "YouTube")]
    [InlineData("https://www.youtube.com/playlist?list=PL123456789", "YouTube")]
    [InlineData("https://www.dailymotion.com/video/x123456", "Dailymotion")]
    [InlineData("https://www.facebook.com/watch/?v=123456", "Facebook")]
    [InlineData("https://x.com/example/status/123456789", "X")]
    [InlineData("https://www.reddit.com/r/example/comments/abc123/title/", "Reddit")]
    [InlineData("https://www.bilibili.com/video/BV123456789", "Bilibili")]
    [InlineData("https://www.twitch.tv/videos/12345678", "Twitch")]
    [InlineData("https://archive.org/details/examplevideo", "Internet Archive")]
    [InlineData("https://artist.bandcamp.com/track/example", "Bandcamp")]
    [InlineData("https://youtu.be/EK3tCffac5k", "YouTube")]
    [InlineData("https://www.youtube.com/shorts/123", "YouTube")]
    [InlineData("https://www.tiktok.com/@creator/video/123456", "TikTok")]
    [InlineData("https://www.instagram.com/reel/abc123/", "Instagram")]
    [InlineData("https://www.instagram.com/reels/DgY9ukQzYh9/", "Instagram")]
    [InlineData("https://vimeo.com/12345", "Vimeo")]
    public void Known_video_pages_are_not_direct_file_links(string address, string site)
    {
        Assert.True(MediaPageLinks.TryGetSite(new Uri(address), out string actual));
        Assert.Equal(site, actual);
    }

    [Fact]
    public void Engine_rejects_a_video_watch_page_before_creating_a_job()
    {
        using var h = new Harness();
        AddResult result = h.Engine.Add(new AddRequest("https://www.youtube.com/watch?v=EK3tCffac5k&list=RDEK3tCffac5k&start_radio=1&pp=oAcB"));
        Assert.False(result.Ok);
        Assert.Contains("choose Find media", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(h.Engine.Snapshots());
    }

    [Fact]
    public async Task Rescue_rejects_a_video_page_without_changing_the_existing_link()
    {
        using var h = new Harness(tweak: options => options.MaxConcurrentJobs = 0);
        Guid id = h.Add("https://download.example.com/file.zip", "file.zip", startNow: false);
        RescueResult result = await h.Engine.ReplaceLinkAsync(id, "https://www.youtube.com/watch?v=EK3tCffac5k");
        Assert.False(result.Accepted);
        Assert.Equal("https://download.example.com/file.zip", h.Engine.Snapshot(id)!.SourceUrl);
    }

    [Theory]
    [InlineData("https://v16-webapp-prime.us.tiktok.com/video/tos/useast2a/encoded/?signature=fixture")]
    [InlineData("https://www.tiktok.com/aweme/v1/play/?video_id=fixture")]
    [InlineData("https://cdn.example.com/movie.mp4")]
    [InlineData("https://download.example.com/download?id=1")]
    [InlineData("https://www.youtube.com/assets/video.mp4")]
    [InlineData("https://notyoutube.com/watch?v=abc")]
    [InlineData("https://www.youtube.com/")]
    public void Ordinary_and_direct_file_links_are_not_mistaken_for_video_pages(string address) =>
        Assert.False(MediaPageLinks.TryGetSite(new Uri(address), out _));
}
