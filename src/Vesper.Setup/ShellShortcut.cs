using System.Runtime.InteropServices;

namespace Vesper.Setup;

// Explicit Windows SDK COM ABI, rather than late-bound WScript.Shell/IDispatch.
// IShellLinkW and IPersistFile slots were checked against ShObjIdl_core.h and ObjIdl.h.
// Every acquired reference and successful apartment initialization is balanced.
internal static unsafe class ShellShortcut
{
    private static readonly Guid ShellLinkClass = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid ShellLinkInterface = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid PersistFileInterface = new("0000010B-0000-0000-C000-000000000046");
    private const int ChangedMode = unchecked((int)0x80010106);

    internal static void Create(string file, string target, string workingDirectory)
    {
        WithLink((link, persist) =>
        {
            fixed (char* path = target, work = workingDirectory, output = file)
            {
                Check(((delegate* unmanaged[Stdcall]<nint, char*, int>)Slot(link, 20))(link, path), "set shortcut target");
                Check(((delegate* unmanaged[Stdcall]<nint, char*, int>)Slot(link, 9))(link, work), "set shortcut working directory");
                Check(((delegate* unmanaged[Stdcall]<nint, char*, int, int>)Slot(link, 17))(link, path, 0), "set shortcut icon");
                Check(((delegate* unmanaged[Stdcall]<nint, char*, int, int>)Slot(persist, 6))(persist, output, 1), "save shortcut");
            }
        });
    }

    // Package self-test: reopen the real .lnk through Windows, not a mock.
    internal static void Verify(string file, string target, string workingDirectory)
    {
        WithLink((link, persist) =>
        {
            char[] buffer = new char[32768];
            fixed (char* path = file, value = buffer)
            {
                Check(((delegate* unmanaged[Stdcall]<nint, char*, uint, int>)Slot(persist, 5))(persist, path, 0), "load shortcut");
                Check(((delegate* unmanaged[Stdcall]<nint, char*, int, nint, uint, int>)Slot(link, 3))(link, value, buffer.Length, 0, 4), "read shortcut target");
                Match(new string(value), target);
                buffer.AsSpan().Clear();
                Check(((delegate* unmanaged[Stdcall]<nint, char*, int, int>)Slot(link, 8))(link, value, buffer.Length), "read shortcut working directory");
                Match(new string(value), workingDirectory);
                buffer.AsSpan().Clear();
                int index = -1;
                Check(((delegate* unmanaged[Stdcall]<nint, char*, int, int*, int>)Slot(link, 16))(link, value, buffer.Length, &index), "read shortcut icon");
                Match(new string(value), target);
                if (index != 0) throw new IOException("Unexpected shortcut icon index.");
            }
        });
    }

    private static void Match(string actual, string expected)
    {
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The Windows shortcut did not preserve its expected path.");
    }

    private static void WithLink(Action<nint, nint> action)
    {
        // Setup work normally runs in the MTA. The same code also supports
        // callers already initialized as STA; do not uninitialize their apartment.
        int initialized = CoInitializeEx(0, 0);
        if (initialized != ChangedMode) Check(initialized, "initialize Windows COM");
        nint link = 0, persist = 0;
        try
        {
            Check(CoCreateInstance(in ShellLinkClass, 0, 1, in ShellLinkInterface, out link), "create Windows shortcut");
            Guid iid = PersistFileInterface;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(link, 0))(link, &iid, &persist), "open shortcut persistence");
            action(link, persist);
        }
        finally
        {
            Release(persist);
            Release(link);
            if (initialized >= 0) CoUninitialize();
        }
    }

    private static nint Slot(nint instance, int index) => (*(nint**)instance)[index];
    private static void Release(nint instance)
    {
        if (instance != 0) _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(instance, 2))(instance);
    }

    private static void Check(int hr, string operation)
    {
        if (hr < 0) throw new IOException($"Setup could not {operation} (0x{hr:X8}).");
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(nint reserved, uint flags);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);
}
