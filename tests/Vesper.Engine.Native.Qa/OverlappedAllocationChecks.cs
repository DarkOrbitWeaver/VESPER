using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static unsafe partial class OverlappedAllocationChecks
{
    // Isolated QA only. Tests the runtime allocator without issuing any I/O
    // or involving VESPER's engine, HTTP stack, or user profile.
    // See dotnet/runtime#137737 for the reported Windows free-list race.
    internal static void Run(int seconds, int threadCount)
    {
        const int slots = 8;
        string path = Path.Combine(Path.GetTempPath(), $"vesper-overlapped-qa-{Guid.NewGuid():N}.tmp");
        using var file = CreateFile(path, 0xC0000000, 0, IntPtr.Zero, 1, 0x44000000, IntPtr.Zero);
        if (file.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        using var bound = ThreadPoolBoundHandle.BindHandle(file);
        using var start = new ManualResetEventSlim();
        using var stop = new ManualResetEventSlim();
        long allocations = 0;
        int failed = 0;
        IOCompletionCallback callback = static (_, _, _) => { };

        void Fail(string reason)
        {
            if (Interlocked.Exchange(ref failed, 1) != 0) return;
            Console.Error.WriteLine($"OVERLAPPED failure allocations={Interlocked.Read(ref allocations)} reason={reason}");
            // An ownership violation means freeing these pointers is unsafe.
            // No I/O has been submitted. End only this isolated QA process.
            Environment.Exit(2);
        }

        void Worker()
        {
            var pointers = new NativeOverlapped*[slots];
            var owners = Enumerable.Range(0, slots).Select(_ => new object()).ToArray();
            var order = Enumerable.Range(0, slots).ToArray();
            var random = new Random(Environment.CurrentManagedThreadId);
            start.Wait();
            try
            {
                while (!stop.IsSet)
                {
                    for (int i = 0; i < slots; i++)
                        pointers[i] = bound.AllocateNativeOverlapped(callback, owners[i], null);
                    for (int i = 0; i < slots; i++)
                        if (!ReferenceEquals(ThreadPoolBoundHandle.GetNativeOverlappedState(pointers[i]), owners[i]))
                        {
                            Fail("Runtime returned an overlapped pointer owned by another operation.");
                            return;
                        }
                    random.Shuffle(order.AsSpan());
                    foreach (int i in order) bound.FreeNativeOverlapped(pointers[i]);
                    Interlocked.Add(ref allocations, slots);
                }
            }
            catch (Exception ex) { Fail(ex.GetType().Name + ": " + ex.Message); }
        }

        var threads = Enumerable.Range(0, threadCount).Select(_ => new Thread(Worker) { IsBackground = true }).ToArray();
        foreach (var thread in threads) thread.Start();
        Console.WriteLine($"OVERLAPPED start runtime={Environment.Version} threads={threadCount} seconds={seconds}");
        var watch = Stopwatch.StartNew();
        start.Set();
        stop.Wait(TimeSpan.FromSeconds(seconds));
        stop.Set();
        foreach (var thread in threads)
            if (!thread.Join(TimeSpan.FromSeconds(5))) Fail("Allocator worker failed to drain.");
        Console.WriteLine($"OVERLAPPED pass allocations={allocations} elapsedMs={watch.Elapsed.TotalMilliseconds:F2}");
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);
}
