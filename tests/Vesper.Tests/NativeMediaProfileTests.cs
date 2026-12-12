using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Xunit.Abstractions;

namespace Vesper.Tests;

public sealed class NativeMediaProfileTests(ITestOutputHelper output)
{
    [NativeTransportProfileTests.NativeProfileFact]
    public async Task Profile_framed_and_unknown_length_media_in_separate_native_process()
    {
        const int padding = 8 * 1024 * 1024;
        string folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Media");
        string[] names = ["av-init.mp4", "av-1.m4s", "av-2.m4s", "av-3.m4s"];
        var files = new Dictionary<string, byte[]>();
        foreach (string name in names)
        {
            byte[] data = File.ReadAllBytes(Path.Combine(folder, name));
            if (name.EndsWith(".m4s", StringComparison.Ordinal))
            {
                int offset = data.Length;
                Array.Resize(ref data, offset + padding);
                BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset), padding);
                "free"u8.CopyTo(data.AsSpan(offset + 4));
            }
            files[name] = data;
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string name in names) hash.AppendData(files[name]);
        string digest = Convert.ToHexString(hash.GetHashAndReset());
        long length = files.Values.Sum(x => (long)x.Length);
        files["index.m3u8"] = Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-VERSION:7\n#EXT-X-TARGETDURATION:1\n" +
            "#EXT-X-MAP:URI=\"av-init.mp4\"\n" +
            string.Concat(names.Skip(1).Select(name => $"#EXTINF:1,\n{name}\n")) + "#EXT-X-ENDLIST\n");

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapGet("/{mode}/{name}", async (HttpContext context, string mode, string name) =>
        {
            if (!files.TryGetValue(name, out var data)) { context.Response.StatusCode = 404; return; }
            context.Response.ContentType = name.EndsWith(".m3u8", StringComparison.Ordinal)
                ? "application/vnd.apple.mpegurl" : "video/mp4";
            if (mode == "known" || !name.EndsWith(".m4s", StringComparison.Ordinal))
                context.Response.ContentLength = data.Length;
            for (int offset = 0; offset < data.Length; offset += 64 * 1024)
            {
                await context.Response.Body.WriteAsync(data.AsMemory(offset, Math.Min(64 * 1024, data.Length - offset)),
                    context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
        });
        await app.StartAsync();

        foreach (string protocol in new[] { "hls", "dash" })
        {
            for (int trial = 0; trial < 3; trial++)
            {
                string[] modes = trial % 2 == 0 ? ["known", "chunked"] : ["chunked", "known"];
                foreach (string mode in modes)
                {
                    string result = await NativeTransportProfileTests.RunNative("--profile-media",
                        app.Urls.Single() + "/" + mode + "/", protocol,
                        length.ToString(System.Globalization.CultureInfo.InvariantCulture), digest);
                    Assert.Contains("verified=true", result);
                    output.WriteLine($"MEDIA_ORIGIN mode={mode} trial={trial} {result.Trim()}");
                }
            }
        }
    }
}
