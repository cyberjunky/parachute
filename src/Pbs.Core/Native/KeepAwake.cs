using System.Runtime.InteropServices;

namespace Pbs.Core.Native;

/// <summary>
/// Asks Windows not to go to standby by itself while work is in progress (shown by "powercfg /requests").
/// It cannot prevent standby by closing the lid or pressing the power button, and on battery Windows
/// ends the request a few minutes after the screen turns off. Dispose to end the request.
/// </summary>
public sealed partial class KeepAwake : IDisposable
{
    private const int SystemRequired = 1;      // PowerRequestSystemRequired: no automatic sleep
    private const int ExecutionRequired = 3;   // PowerRequestExecutionRequired: keep running in modern standby
    private nint _handle;

    /// <summary>Never fails: without the request the backup simply runs unprotected.</summary>
    public KeepAwake(string reason)
    {
        nint text = Marshal.StringToHGlobalUni(reason);
        try
        {
            var context = new ReasonContext { Version = 0, Flags = 1 /* simple string */, Reason = text };
            _handle = PowerCreateRequest(in context);
        }
        finally { Marshal.FreeHGlobal(text); }
        if (_handle is 0 or -1) { _handle = 0; return; }
        IsActive = PowerSetRequest(_handle, SystemRequired);
        PowerSetRequest(_handle, ExecutionRequired);
    }

    public bool IsActive { get; }

    public void Dispose()
    {
        nint handle = Interlocked.Exchange(ref _handle, 0);
        if (handle != 0) CloseHandle(handle);   // ends its requests too
    }

    /// <summary>REASON_CONTEXT; the trailing fields pad the union to its full size.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        public nint Reason;
        private readonly nint _pad1;
        private readonly nint _pad2;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint PowerCreateRequest(in ReasonContext context);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PowerSetRequest(nint request, int type);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
