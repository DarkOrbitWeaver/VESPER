using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using VESPER;
using Vesper.Engine;

namespace Vesper.NativeUiProbe;

// Deliberately a feasibility slice, not a replacement desktop. Uses the real
// preference loader, engine and framed pipe server with a hello-only handler.
// Stock native controls measure a lower bound before botanical art, menus,
// torrent/media presentation and the full desktop bridge are ported.
internal static unsafe class Program
{
    private static nint _list, _status, _filter;
    private static BotanicalSurface? _surface;
    private static JobSnapshot[] _history = [];
    private static Exception? _dispatchFailure;
    private static JobSnapshot[] _rows = [];
    private static bool _selectionVerified;

    [STAThread]
    private static int Main(string[] args)
    {
        long entered = Stopwatch.GetTimestamp();
        try
        {
            if (args is not [string command, string directory] || command is not ("--measure" or "--measure-styled" or "--capture-styled" or "--measure-dib" or "--capture-dib")) throw new ArgumentException("Expected isolated fixture.");
            bool styled = command != "--measure";
            bool dib = command.EndsWith("-dib", StringComparison.Ordinal);
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            string temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (!string.Equals(Path.GetDirectoryName(root), temp, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(root).StartsWith("vesper-startup-qa-", StringComparison.Ordinal)
                || !Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Expected a private seeded startup fixture.");
            int expected = File.ReadAllText(Path.Combine(root, "startup-fixture")) switch
            {
                "VESPER startup fixture v1" => 0,
                "VESPER startup fixture v1 populated" => 250,
                _ => throw new InvalidOperationException("Unknown fixture.")
            };
            Environment.SetEnvironmentVariable("VESPER_TEST_DATA_DIRECTORY", root);
            using var process = Process.GetCurrentProcess();
            double entry = (DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalMilliseconds
                - Stopwatch.GetElapsedTime(entered).TotalMilliseconds;
            double Ms() => Stopwatch.GetElapsedTime(entered).TotalMilliseconds;
            _ = SetProcessDpiAwarenessContext(-4);
            var prefs = SettingsStore.Load();
            if (SettingsStore.LoadWarning is not null) throw new IOException(SettingsStore.LoadWarning);
            prefs.DefaultFolder = Path.Combine(root, "downloads");
            prefs.CloseToTray = false;
            prefs.WatchClipboard = false;
            double settings = Ms();
            var engineTask = Task.Run(() => EngineHost.Start(prefs));
            using var surface = styled ? new BotanicalSurface(prefs.Theme == ThemeChoice.Dark, dib) : null;
            _surface = surface;
            nint instance = GetModuleHandleW(null);
            const string name = "VesperNativeUiQualification";
            fixed (char* className = name)
            {
                var cls = new WindowClass
                {
                    Size = (uint)sizeof(WindowClass), Instance = instance,
                    Procedure = (nint)(delegate* unmanaged<nint, uint, nint, nint, nint>)&WindowProc,
                    Background = 6, Cursor = LoadCursorW(0, 32512), ClassName = (nint)className
                };
                if (RegisterClassExW(in cls) == 0) throw new System.ComponentModel.Win32Exception();
            }
            nint window = Window(0, name, "VESPER — native UI qualification", styled ? 0x02CF0000u : 0x00CF0000u, 100, 100, 1000, 650, 0, 0, instance);
            try
            {
                nint font = GetStockObject(17);
                nint heading = styled ? 0 : Window(0, "STATIC", "VESPER   |   Downloads", 0x50000000, 24, 20, 900, 30, window, 0, instance);
                nint inspect = Window(0, "BUTTON", "Inspect selected download", 0x50010000, styled ? 735 : 24, styled ? 78 : 62, 220, 32, window, 101, instance);
                _status = Window(0, "STATIC", "Loading history…", 0x50000000, styled ? 24 : 260, styled ? 555 : 68, styled ? 370 : 650, 30, window, 0, instance);
                if (styled)
                {
                    _filter = Window(0x200, "EDIT", "", 0x50810080, 24, 80, 510, 28, window, 103, instance);
                    SendText(_filter, 0x1501, 0, "Search downloads");
                }
                _list = Window(styled ? 0u : 0x200u, "LISTBOX", "", styled ? 0x50A10051u : 0x50A10001u, 24, styled ? 148 : 112, 930, styled ? 402 : 440, window, 102, instance);
                foreach (nint control in new[] { heading, inspect, _status, _list, _filter })
                    if (control != 0) SendMessageW(control, 0x30, font, 0);
                if (styled) SendMessageW(_list, 0x1A0, 0, 44);
                using var engine = engineTask.GetAwaiter().GetResult();
                double engineMs = Ms();
                _history = engine.Snapshots().ToArray();
                if (_history.Length != expected || engine.RecoveredFromCorruptDatabase || _history.Any(r => r.State != JobState.Paused))
                    throw new InvalidOperationException("History mismatch.");
                Populate("");
                if (SendMessageW(_list, 0x18B, 0, 0) != expected) throw new IOException("List count mismatch.");
                SetWindowTextW(_status, $"{expected} saved downloads");
                string pipe = "vesper-startup-qa-" + Guid.NewGuid().ToString("N");
                using var bridge = new BridgeServer(pipe, (request, _) => Task.FromResult(
                    request.Type == "hello" ? BridgeResponse.Success(request.Id) :
                    BridgeResponse.Fail(request.Id, "probe-only", "Qualification only.")));
                bridge.Start();
                double constructed = Ms();
                ShowWindow(window, 5);
                UpdateWindow(window);
                UpdateWindow(_list);
                DrainMessages();
                double paint = Ms();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
                Task<string?> handshake = ProbeWire.Handshake(client, timeout.Token);
                _ = handshake.ContinueWith(_ => PostMessageW(window, 0x8001, 0, 0),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                // Keep dispatching real window messages until the pipe replies.
                while (!handshake.IsCompleted)
                {
                    int received = GetMessageW(out var message, 0, 0, 0);
                    if (received <= 0) throw new IOException("Message loop interrupted.");
                    TranslateMessage(in message);
                    DispatchMessageW(in message);
                }
                DrainMessages();
                string? reply = handshake.GetAwaiter().GetResult();
                using var json = JsonDocument.Parse(reply ?? throw new IOException("No bridge response."));
                if (!json.RootElement.GetProperty("ok").GetBoolean()) throw new IOException("Hello refused.");
                if (_dispatchFailure is { } dispatchError) throw new IOException("Native dispatch failed.", dispatchError);
                double ready = Ms();
                process.Refresh();
                var result = new Metrics(entry, settings, engineMs, constructed, paint, ready, entry + ready,
                    process.PrivateMemorySize64, process.WorkingSet64, expected);
                if (expected > 0)
                {
                    SendMessageW(_list, 0x186, 0, 0);
                    SendMessageW(inspect, 0x00F5, 0, 0); // actual button notification
                    if (!_selectionVerified) throw new IOException("Native selection failed.");
                }
                if (styled && expected > 0)
                {
                    SetWindowTextW(_filter, _history[0].FileName);
                    DrainMessages();
                    if (SendMessageW(_list, 0x18B, 0, 0) != 1) throw new IOException("Native search failed.");
                    SetWindowTextW(_filter, "");
                    if (SendMessageW(_list, 0x18B, 0, 0) != expected) throw new IOException("Native search reset failed.");
                }
                if (_dispatchFailure is { } afterInput) throw new IOException("Native dispatch failed.", afterInput);
                if (command is "--capture-styled" or "--capture-dib")
                    surface!.Capture(window, Path.Combine(root, "native-ui.png"));
                Console.WriteLine(JsonSerializer.Serialize(result, ProbeJson.Default.Metrics));
                return 0;
            }
            finally { DestroyWindow(window); }
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    [UnmanagedCallersOnly]
    private static nint WindowProc(nint hwnd, uint message, nint wParam, nint lParam)
    {
        try
        {
        if (_surface is not null && _surface.Handle(hwnd, message, wParam, lParam, _rows, out nint value)) return value;
        if (message == 0x111 && (wParam.ToInt64() & 0xffff) == 103 && ((wParam.ToInt64() >> 16) & 0xffff) == 0x300 && _list != 0)
        {
            var text = new char[1024];
            fixed (char* p = text)
            {
                int count = GetWindowTextW(_filter, p, text.Length);
                Populate(new string(p, 0, Math.Max(0, count)));
            }
            return 0;
        }
        if (message == 0x111 && (wParam.ToInt64() & 0xffff) == 101)
        {
            int index = (int)SendMessageW(_list, 0x188, 0, 0);
            if ((uint)index < (uint)_rows.Length)
            {
                SetWindowTextW(_status, _rows[index].FileName);
                _selectionVerified = true;
            }
            return 0;
        }
        return DefWindowProcW(hwnd, message, wParam, lParam);
        }
        catch (Exception ex) { _dispatchFailure = ex; return DefWindowProcW(hwnd, message, wParam, lParam); }
    }

    private static void Populate(string query)
    {
        _rows = query.Length == 0 ? _history : _history.Where(row => row.FileName.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        SendMessageW(_list, 0x0B, 0, 0);
        try
        {
            SendMessageW(_list, 0x184, 0, 0);
            foreach (var row in _rows)
            {
                string label = $"{row.FileName}    |    {row.State}";
                if (SendText(_list, 0x180, 0, label) < 0) throw new IOException("List insert failed.");
            }
        }
        finally { SendMessageW(_list, 0x0B, 1, 0); }
        InvalidateRect(_list, 0, true);
    }

    private static void DrainMessages()
    {
        while (PeekMessageW(out var message, 0, 0, 0, 1))
        {
            TranslateMessage(in message);
            DispatchMessageW(in message);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nint WParam, LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }
    [DllImport("user32", ExactSpelling = true)] private static extern int GetMessageW(out Message message, nint window, uint min, uint max);
    [DllImport("user32", ExactSpelling = true)] private static extern bool PeekMessageW(out Message message, nint window, uint min, uint max, uint remove);
    [DllImport("user32", ExactSpelling = true)] private static extern bool TranslateMessage(in Message message);
    [DllImport("user32", ExactSpelling = true)] private static extern nint DispatchMessageW(in Message message);
    [DllImport("user32", ExactSpelling = true)] private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);
    [DllImport("user32", ExactSpelling = true)] private static extern bool InvalidateRect(nint window, nint rect, bool erase);
    [DllImport("user32", ExactSpelling = true)] private static extern int GetWindowTextW(nint window, char* text, int max);


    private static nint Window(uint ex, string cls, string title, uint style, int x, int y, int width, int height, nint parent, nint id, nint instance)
    {
        nint result = CreateWindowExW(ex, cls, title, style, x, y, width, height, parent, id, instance, 0);
        return result != 0 ? result : throw new System.ComponentModel.Win32Exception();
    }

    private static nint SendText(nint window, uint message, nint value, string text)
    {
        fixed (char* p = text) return SendMessageW(window, message, value, (nint)p);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowClass
    {
        public uint Size, Style;
        public nint Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background, MenuName, ClassName, SmallIcon;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern nint GetModuleHandleW(string? name);
    [DllImport("user32", ExactSpelling = true)] private static extern nint LoadCursorW(nint instance, nint name);
    [DllImport("user32", ExactSpelling = true, SetLastError = true)] private static extern ushort RegisterClassExW(in WindowClass cls);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)] private static extern nint CreateWindowExW(uint ex, string cls, string title, uint style, int x, int y, int width, int height, nint parent, nint id, nint instance, nint param);
    [DllImport("user32", ExactSpelling = true)] private static extern nint DefWindowProcW(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32", ExactSpelling = true)] private static extern nint SendMessageW(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool SetWindowTextW(nint hwnd, string text);
    [DllImport("user32", ExactSpelling = true)] private static extern bool ShowWindow(nint hwnd, int show);
    [DllImport("user32", ExactSpelling = true)] private static extern bool UpdateWindow(nint hwnd);
    [DllImport("user32", ExactSpelling = true)] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32", ExactSpelling = true)] private static extern bool SetProcessDpiAwarenessContext(nint value);
    [DllImport("gdi32", ExactSpelling = true)] private static extern nint GetStockObject(int index);
}

internal sealed record Hello(int V, string Id, string Type);
internal sealed record Metrics(double EntryMs, double SettingsMs, double EngineMs, double ConstructionMs, double PaintMs,
    double ReadyMs, double WallReadyMs, long PrivateBytes, long WorkingSetBytes, int Rows);
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Hello))]
[JsonSerializable(typeof(Metrics))]
internal partial class ProbeJson : JsonSerializerContext;
internal static class ProbeWire
{
    internal static async Task<string?> Handshake(NamedPipeClientStream client, CancellationToken token)
    {
        await client.ConnectAsync(token).ConfigureAwait(false);
        await BridgeProtocol.WriteFrameAsync(client, JsonSerializer.Serialize(new Hello(BridgeProtocol.Version, "startup-qa-hello", "hello"), ProbeJson.Default.Hello), token).ConfigureAwait(false);
        return await BridgeProtocol.ReadFrameAsync(client, token).ConfigureAwait(false);
    }
}
