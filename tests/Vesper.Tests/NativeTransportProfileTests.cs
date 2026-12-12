using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Xunit.Abstractions;

namespace Vesper.Tests;

public sealed class NativeTransportProfileTests(ITestOutputHelper output)
{
    public sealed class NativeProfileFactAttribute : FactAttribute
    {
        public NativeProfileFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("VESPER_NATIVE_PROFILE_EXE")))
                Skip = "Set VESPER_NATIVE_PROFILE_EXE to the isolated Native AOT QA executable.";
        }
    }

    [NativeProfileFact]
    public async Task Profile_http1_and_http2_windows_on_independent_native_client()
    {
        byte[] block = new byte[64 * 1024];
        new Random(531).NextBytes(block);
        foreach (bool h2 in new[] { false, true })
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0,
                listener => listener.Protocols = h2 ? HttpProtocols.Http2 : HttpProtocols.Http1));
            await using var app = builder.Build();
            var connections = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>();
            app.MapGet("/{mode}", async (HttpContext context, string mode) =>
            {
                connections.TryAdd(context.Connection.Id, 0);
                if (mode == "paced") await Task.Delay(80, context.RequestAborted);
                context.Response.ContentLength = 2 * 1024 * 1024;
                for (int i = 0; i < 32; i++)
                {
                    await context.Response.Body.WriteAsync(block, context.RequestAborted);
                    if (mode == "paced") await Task.Delay(4, context.RequestAborted);
                }
            });
            await app.StartAsync();
            foreach (string mode in new[] { "fast", "paced" })
            {
                for (int trial = 0; trial < 3; trial++)
                {
                    int[] windows = h2 ? [65535, 262144, 1048576] : [0];
                    if (trial % 2 != 0) Array.Reverse(windows);
                    foreach (int window in windows)
                    {
                        connections.Clear();
                        string result = await RunNative("--profile-http", app.Urls.Single() + "/" + mode,
                            window.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        Assert.Contains("verified=true", result);
                        Assert.InRange(connections.Count, 1, h2 ? 1 : 8);
                        output.WriteLine($"ORIGIN mode={mode} trial={trial} sockets={connections.Count} {result.Trim()}");
                    }
                }
            }
        }
    }

    internal static async Task<string> RunNative(params string[] args)
    {
        string exe = Environment.GetEnvironmentVariable("VESPER_NATIVE_PROFILE_EXE")!;
        var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Native profile launch failed.");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            var stdout = child.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderr = child.StandardError.ReadToEndAsync(deadline.Token);
            await child.WaitForExitAsync(deadline.Token);
            string result = await stdout, errors = await stderr;
            Assert.True(child.ExitCode == 0, $"Native profile exit {child.ExitCode}: {errors}\n{result}");
            return result;
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
        }
    }
}
