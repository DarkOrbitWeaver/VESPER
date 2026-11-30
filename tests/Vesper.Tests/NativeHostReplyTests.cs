using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Vesper.Engine;

namespace Vesper.Tests;

/// <summary>
/// The browser's helper must answer every request it accepts. These tests drive the real
/// helper binary over its stdio framing rather than a stand-in for it.
/// </summary>
public sealed class NativeHostReplyTests
{
    [Fact]
    public void Every_relay_failure_maps_to_one_typed_reply()
    {
        var privileges = BridgeFailure.FromException("request-0001", new UnauthorizedAccessException());
        Assert.Equal(("request-0001", false, "app-unavailable"), (privileges.Id, privileges.Ok, privileges.Code));
        Assert.Equal(BridgeFailure.PrivilegeMismatch, privileges.Message);

        foreach (Exception transport in new Exception[] { new IOException(), new InvalidDataException(), new OperationCanceledException(), new TimeoutException() })
            Assert.Equal("error", BridgeFailure.FromException("request-0001", transport).Code);

        var unexpected = BridgeFailure.FromException("request-0001", new InvalidOperationException("internal detail"));
        Assert.Equal(("request-0001", false, "error"), (unexpected.Id, unexpected.Ok, unexpected.Code));
        Assert.DoesNotContain("internal detail", unexpected.Message);
    }

    [Fact]
    public async Task A_lost_reply_is_not_a_retryable_connection_failure()
    {
        string pipe = "vesper-host-test-" + Guid.NewGuid().ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await using (server)
        {
            string message = JsonSerializer.Serialize(new { v = 2, id = NewId(), type = "hello" });
            Task<string?> request = Vesper.NativeHost.Program.TryRequestAsync(pipe, message, deadline.Token, false);
            await server.WaitForConnectionAsync(deadline.Token);
            Assert.Equal(message, await BridgeProtocol.ReadFrameAsync(server, deadline.Token));
            await server.DisposeAsync(); // The desktop received the request, but the reply was lost.
            var error = await Record.ExceptionAsync(async () => { await request; });
            Assert.True(error is IOException or InvalidDataException, error?.ToString() ?? "The helper would retry an accepted request.");
        }
    }

    public sealed class UnixTheoryAttribute : TheoryAttribute
    {
        public UnixTheoryAttribute() { if (OperatingSystem.IsWindows()) Skip = "Requires Unix socket permission fault injection."; }
    }

    // The refusal is produced by an unsearchable socket directory, which exists only on Unix: the
    // connect fails with a fault that is neither an I/O error nor a timeout. Windows produces the
    // same class of fault when the desktop runs elevated; that mapping is covered above.
    [UnixTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Helper_answers_when_the_desktop_connection_is_refused(bool session)
    {
        if (OperatingSystem.IsWindows()) return; // Discovery skips this; guard also satisfies platform analysis.
        string blocked = Directory.CreateTempSubdirectory("vesper-host-").FullName;
        File.SetUnixFileMode(blocked, UnixFileMode.None);
        var start = new ProcessStartInfo(Muxer()) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add(HelperPath());
        start.Environment["TMPDIR"] = blocked;
        start.Environment["DOTNET_EnableDiagnostics"] = "0";
        using var helper = Process.Start(start)!;
        try
        {
            Stream input = helper.StandardInput.BaseStream, output = helper.StandardOutput.BaseStream;
            if (session)
            {
                await SendAsync(input, new { v = 2, id = NewId(), type = "session-open" });
                Assert.Contains("\"mux\":true", await ReplyAsync(output));
            }
            // A session serves a second request after the failed one: it must survive the fault.
            for (int request = 0; request < (session ? 2 : 1); request++)
            {
                string id = NewId();
                await SendAsync(input, new { v = 2, id, type = "hello" });
                using var reply = JsonDocument.Parse(await ReplyAsync(output));
                Assert.Equal(id, reply.RootElement.GetProperty("id").GetString());
                Assert.False(reply.RootElement.GetProperty("ok").GetBoolean());
            }
            if (session) Assert.False(helper.HasExited);
            else
            {
                Assert.True(helper.WaitForExit(10_000), "A one-shot helper exits after its reply.");
                // An unhandled fault reports 134 (SIGABRT) here and 0xE0434352 on Windows.
                Assert.InRange(helper.ExitCode, 0, 1);
            }
        }
        finally
        {
            try { helper.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            File.SetUnixFileMode(blocked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(blocked, recursive: true);
        }
    }

    private static string NewId() => Guid.NewGuid().ToString("D");

    private static async Task SendAsync(Stream input, object message)
    {
        await BridgeProtocol.WriteFrameAsync(input, JsonSerializer.Serialize(message), CancellationToken.None);
        await input.FlushAsync();
    }

    // Reading a process pipe is not reliably cancellable, so the wait is bounded from outside.
    private static async Task<string> ReplyAsync(Stream output)
    {
        Task<string?> read = BridgeProtocol.ReadFrameAsync(output, CancellationToken.None);
        Assert.True(await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(15))) == read,
            "The helper accepted a request and never answered it.");
        return Assert.IsType<string>(await read);
    }

    private static string Muxer() =>
        Environment.ProcessPath is { } path && Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? path : "dotnet";

    private static string HelperPath()
    {
        var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string framework = output.Name, configuration = output.Parent!.Name;
        for (DirectoryInfo? directory = output; directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "src", "Vesper.NativeHost", "bin", configuration, framework, "vesper-host.dll");
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("The native helper was not built beside the tests.");
    }
}
