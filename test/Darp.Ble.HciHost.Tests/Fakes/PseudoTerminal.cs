using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Darp.Ble.HciHost.Tests.Fakes;

/// <summary> A serial port without hardware, seen from the far end; not on Windows </summary>
internal sealed partial class PseudoTerminal : IDisposable
{
    private const int ReadWrite = 2;
    private readonly SafeFileHandle _farEnd;

    public PseudoTerminal()
    {
        _farEnd = OpenTerminal(ReadWrite);
        try
        {
            ThrowUnless(!_farEnd.IsInvalid);
            ThrowUnless(Grant(_farEnd) == 0);
            ThrowUnless(Unlock(_farEnd) == 0);
            var name = new byte[128];
            ThrowUnless(GetName(_farEnd, name, name.Length) == 0);
            PortName = Encoding.ASCII.GetString(name.AsSpan(0, name.AsSpan().IndexOf((byte)0)));
        }
        catch
        {
            _farEnd.Dispose();
            throw;
        }
    }

    /// <summary> The port the library opens </summary>
    public string PortName { get; }

    public void Write(byte[] bytes) => ThrowUnless(Write(_farEnd, bytes, bytes.Length) == bytes.Length);

    /// <summary> Waits for a byte the library wrote and takes it </summary>
    public void ReadByte() => ThrowUnless(Read(_farEnd, new byte[1], count: 1) == 1);

    /// <summary> Closes the far end, as if the device was unplugged </summary>
    public void Dispose() => _farEnd.Dispose();

    private static void ThrowUnless(bool succeeded, [CallerArgumentExpression(nameof(succeeded))] string call = "")
    {
        if (!succeeded)
            throw new IOException($"The pseudo terminal failed at {call}, last error {Marshal.GetLastPInvokeError()}");
    }

    [LibraryImport("libc", EntryPoint = "posix_openpt", SetLastError = true)]
    private static partial SafeFileHandle OpenTerminal(int flags);

    [LibraryImport("libc", EntryPoint = "grantpt", SetLastError = true)]
    private static partial int Grant(SafeFileHandle terminal);

    [LibraryImport("libc", EntryPoint = "unlockpt", SetLastError = true)]
    private static partial int Unlock(SafeFileHandle terminal);

    [LibraryImport("libc", EntryPoint = "ptsname_r", SetLastError = true)]
    private static partial int GetName(SafeFileHandle terminal, [Out] byte[] name, nint length);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static partial nint Read(SafeFileHandle terminal, [Out] byte[] bytes, nint count);

    [LibraryImport("libc", EntryPoint = "write", SetLastError = true)]
    private static partial nint Write(SafeFileHandle terminal, byte[] bytes, nint count);
}
