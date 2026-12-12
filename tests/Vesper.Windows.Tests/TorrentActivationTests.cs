using VESPER;
using Vesper.Engine;

namespace Vesper.Windows.Tests;

public sealed class TorrentActivationTests
{
    [Fact]
    public async Task Current_user_activation_accepts_torrent_operands_and_rejects_other_commands()
    {
        string pipe = "vesper-torrent-qa-" + Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var received = new List<string>();
        Task server = TorrentShellActivation.ServeAsync(pipe, value => { lock (received) received.Add(value); return true; }, stop.Token);
        try
        {
            string local = Path.Combine(Path.GetTempPath(), "my file.torrent");
            string magnet = "magnet:?xt=urn:btih:0123456789012345678901234567890123456789";
            Assert.True(await TorrentShellActivation.ForwardAsync(pipe, local, stop.Token));
            Assert.True(await TorrentShellActivation.ForwardAsync(pipe, magnet, stop.Token));
            Assert.False(await TorrentShellActivation.ForwardAsync(pipe, "https://example.com/private.torrent", stop.Token));
            Assert.False(await TorrentShellActivation.ForwardAsync(pipe, @"relative.torrent", stop.Token));
            Assert.False(await TorrentShellActivation.ForwardAsync(pipe, @"\\server\share\test.torrent", stop.Token));
            Assert.False(await TorrentShellActivation.ForwardAsync(pipe, @"C:\test.exe", stop.Token));
            Assert.Equal("rejected", await BridgePipe.RequestAsync(pipe, "--uninstall", TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), stop.Token));
            Assert.Equal(new[] { local, magnet }, received);
        }
        finally
        {
            stop.Cancel();
            try { await server; } catch (OperationCanceledException) { }
        }
    }
}
