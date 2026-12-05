using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Security;
using Windows.Win32.Storage.FileSystem;
using Windows.Win32.System.Com;

namespace Pbs.Core.Native;

public static unsafe class Win32
{
    /// <summary>
    /// Enables SeBackupPrivilege / SeRestorePrivilege for this process (they exist, disabled, in
    /// administrator and LocalSystem tokens). Together with backup-semantics handles this lets the
    /// backup read files whose ACL does not grant access, the way Windows Server Backup does.
    /// </summary>
    public static bool EnableBackupPrivileges()
    {
        bool ok = true;
        foreach (var name in new[] { PInvoke.SE_BACKUP_NAME, PInvoke.SE_RESTORE_NAME })
            ok &= EnablePrivilege(name);
        return ok;
    }

    private static bool EnablePrivilege(string name)
    {
        using var process = new SafeProcessHandle(PInvoke.GetCurrentProcess(), ownsHandle: false);
        if (!PInvoke.OpenProcessToken(process, TOKEN_ACCESS_MASK.TOKEN_ADJUST_PRIVILEGES | TOKEN_ACCESS_MASK.TOKEN_QUERY, out var token))
            return false;
        using (token)
        {
            if (!PInvoke.LookupPrivilegeValue(null, name, out LUID luid)) return false;
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1 };
            tp.Privileges[0] = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = TOKEN_PRIVILEGES_ATTRIBUTES.SE_PRIVILEGE_ENABLED };
            if (!PInvoke.AdjustTokenPrivileges(token, false, &tp, default, out _)) return false;
            return Marshal.GetLastPInvokeError() == 0;   // ERROR_NOT_ALL_ASSIGNED means not held
        }
    }

    /// <summary>
    /// Opens a file for sequential reading with FILE_FLAG_BACKUP_SEMANTICS and full sharing,
    /// so files open in other programs (and, with SeBackupPrivilege, ACL-protected files) can be read.
    /// </summary>
    public static SafeFileHandle OpenForBackup(string path)
    {
        var handle = PInvoke.CreateFile(
            LongPath(path),
            0x80000000u, // GENERIC_READ
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null,
            FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_SEQUENTIAL_SCAN,
            null);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException(new Win32Exception(error).Message, unchecked((int)0x80070000 | error));
        }
        return handle;
    }

    /// <summary>Adds the \\?\ prefix so paths longer than MAX_PATH work with raw Win32 calls.</summary>
    public static string LongPath(string path)
    {
        if (path.StartsWith(@"\\?\") || path.StartsWith(@"\\.\")) return path;
        if (path.StartsWith(@"\\")) return @"\\?\UNC\" + path[2..];
        return @"\\?\" + Path.GetFullPath(path);
    }

    /// <summary>
    /// VSS requesters must allow writers to call back into the process. Call once, early,
    /// before any other COM activity (the service does this in Main).
    /// </summary>
    public static void InitializeComSecurityForVss()
    {
        HRESULT hr = PInvoke.CoInitializeSecurity(
            (PSECURITY_DESCRIPTOR)null, -1, null, null,
            RPC_C_AUTHN_LEVEL.RPC_C_AUTHN_LEVEL_PKT_PRIVACY,
            RPC_C_IMP_LEVEL.RPC_C_IMP_LEVEL_IDENTIFY,
            null, EOLE_AUTHENTICATION_CAPABILITIES.EOAC_DYNAMIC_CLOAKING, null);
        const int RPC_E_TOO_LATE = unchecked((int)0x80010119);
        if (hr.Failed && hr.Value != RPC_E_TOO_LATE) Marshal.ThrowExceptionForHR(hr.Value);
    }
}
