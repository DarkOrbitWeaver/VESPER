using System.IO.Pipes;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using VESPER;
using Vesper.Engine;

namespace Vesper.Windows.Tests;

[Collection("Main window UI")]
public sealed class ParallelStartupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartupJoinsEngineBeforeExposingBridge(bool hidden)
    {
        WithIsolatedSta((root, prefs) =>
        {
            string pipe = "vesper-qa-" + Guid.NewGuid().ToString("N");
            int uiThread = Environment.CurrentManagedThreadId;
            int workerThread = 0;
            int callbacks = 0;
            DownloadEngine? opened = null;
            using var form = Form1.StartWithEngine(prefs, hidden, () =>
            {
                workerThread = Environment.CurrentManagedThreadId;
                return opened = Start(root);
            }, beforeAttach: engine =>
            {
                callbacks++;
                Assert.Equal(uiThread, Environment.CurrentManagedThreadId);
                Assert.Same(opened, engine);
                using var probe = new NamedPipeClientStream(".", pipe, PipeDirection.InOut);
                Assert.Throws<TimeoutException>(() => probe.Connect(50));
            }, bridgeName: pipe);
            Assert.NotEqual(uiThread, workerThread);
            Assert.Equal(1, callbacks);
            Assert.False(form.Visible);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            client.ConnectAsync(timeout.Token).GetAwaiter().GetResult();
            BridgeProtocol.WriteFrameAsync(client, """{"v":2,"id":"startup-test-hello","type":"hello"}""", timeout.Token).GetAwaiter().GetResult();
            using var reply = JsonDocument.Parse(BridgeProtocol.ReadFrameAsync(client, timeout.Token).GetAwaiter().GetResult()!);
            Assert.True(reply.RootElement.GetProperty("ok").GetBoolean());
            form.Close();
            opened!.Dispose();
        });
    }

    [Fact]
    public void FailedStartupPropagatesOriginalErrorAndDoesNotExposeBridge()
    {
        WithIsolatedSta((root, prefs) =>
        {
            string pipe = "vesper-qa-" + Guid.NewGuid().ToString("N");
            var expected = new IOException("fixture startup failure");
            var actual = Assert.Throws<IOException>(() => Form1.StartWithEngine(prefs, false,
                () => throw expected, bridgeName: pipe));
            Assert.Same(expected, actual);
            using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut);
            Assert.Throws<TimeoutException>(() => client.Connect(50));
        });
    }

    [Fact]
    public void FailureAfterOpeningStoreDisposesEngineBeforeReturning()
    {
        WithIsolatedSta((root, prefs) =>
        {
            var expected = new IOException("fixture recovery callback failure");
            var actual = Assert.Throws<IOException>(() => Form1.StartWithEngine(prefs, false,
                () => Start(root), beforeAttach: _ => throw expected, bridgeName: "vesper-qa-" + Guid.NewGuid().ToString("N")));
            Assert.Same(expected, actual);
            using var reopened = Start(root);
            Assert.Empty(reopened.Snapshots());
        });
    }

    private static DownloadEngine Start(string root) => DownloadEngine.Start(new EngineOptions
    {
        DataDirectory = root, DefaultFolder = Path.Combine(root, "downloads"), Proxy = ProxyMode.Direct
    });

    private static void WithIsolatedSta(Action<string, VesperPreferences> run)
    {
        string root = Directory.CreateTempSubdirectory("vesper-parallel-startup-").FullName;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            string? old = Environment.GetEnvironmentVariable("VESPER_TEST_DATA_DIRECTORY");
            Environment.SetEnvironmentVariable("VESPER_TEST_DATA_DIRECTORY", root);
            try
            {
                string downloads = Path.Combine(root, "downloads");
                Directory.CreateDirectory(downloads);
                run(root, new VesperPreferences { DefaultFolder = downloads, CloseToTray = false, WatchClipboard = false });
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            finally { Environment.SetEnvironmentVariable("VESPER_TEST_DATA_DIRECTORY", old); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        try
        {
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "Startup UI test timed out.");
            failure?.Throw();
        }
        finally { Directory.Delete(root, true); }
    }
}
