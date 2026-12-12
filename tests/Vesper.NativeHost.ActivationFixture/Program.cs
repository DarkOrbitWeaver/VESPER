using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vesper.Engine;

// Never connect to the installed application or use its data. This fixture
// implements only hello on a disposable, uniquely named pipe and instance gate.
string? pipe = Environment.GetEnvironmentVariable("VESPER_QA_PIPE");
string root = AppContext.BaseDirectory;
if (pipe is null || !pipe.StartsWith("vesper-qa-", StringComparison.Ordinal)
    || !Guid.TryParseExact(pipe["vesper-qa-".Length..], "N", out _)
    || !Path.GetFileName(Path.TrimEndingDirectorySeparator(root)).StartsWith("vesper-activation-qa-", StringComparison.Ordinal)
    || !File.Exists(Path.Combine(root, "fixture.marker"))
    || !int.TryParse(Environment.GetEnvironmentVariable("VESPER_QA_ACTIVATION_COUNT"), out int count)
    || count is < 1 or > 32) return 2;

File.WriteAllText(Path.Combine(root, $"launch-{Environment.ProcessId}.txt"), "fixture");
using var mutex = new Mutex(true, @"Local\" + pipe + ".VESPER.SingleInstance", out bool first);
if (!first) return 0;
try
{
    File.WriteAllText(Path.Combine(root, "primary"), Environment.ProcessId.ToString());
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    if (int.TryParse(Environment.GetEnvironmentVariable("VESPER_QA_ACTIVATION_DELAY"), out int delay)
        && delay is > 0 and <= 2000) Thread.Sleep(delay);
    for (int i = 0; i < count; i++)
    {
        using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        File.WriteAllText(Path.Combine(root, "ready"), "ready");
        server.WaitForConnectionAsync(deadline.Token).GetAwaiter().GetResult();
        string? raw = BridgeProtocol.ReadFrameAsync(server, deadline.Token).GetAwaiter().GetResult();
        if (raw is null || !BridgeProtocol.TryParse(raw, out var request, out _) || request.Type != "hello") return 3;
        File.AppendAllText(Path.Combine(root, "requests"), request.Id + Environment.NewLine);
        string reply = JsonSerializer.Serialize(BridgeResponse.Success(request.Id, "fixture"), ActivationJson.Default.BridgeResponse);
        BridgeProtocol.WriteFrameAsync(server, reply, deadline.Token).GetAwaiter().GetResult();
    }
    File.WriteAllText(Path.Combine(root, "done"), "done");
    return 0;
}
finally { mutex.ReleaseMutex(); }

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(BridgeResponse))]
internal sealed partial class ActivationJson : JsonSerializerContext { }
