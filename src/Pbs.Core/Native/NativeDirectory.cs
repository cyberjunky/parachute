using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Pbs.Core.Native;

/// <summary>One directory entry as returned by FindFirstFileEx.</summary>
public readonly record struct NativeEntry(string Name, FileAttributes Attributes, long Length, DateTime LastWriteUtc, uint ReparseTag)
{
    public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;
}

/// <summary>
/// File-system access that works on every path the backup reads, including the root of a shadow
/// copy (<c>\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopyN\</c>). .NET's Directory.Exists,
/// DirectoryInfo and FileSystemEnumerable remove the trailing backslash of such a root, which turns
/// "the root folder of the volume" into "the volume device": they report it missing and list nothing.
/// </summary>
public static unsafe partial class NativeDirectory
{
    public const uint ReparseTagMountPoint = 0xA0000003;   // junction or mounted volume
    public const uint ReparseTagSymlink = 0xA000000C;
    public const uint ReparseTagAppExecLink = 0x8000001B;  // app execution alias (WindowsApps)
    public const uint ReparseTagUnixSocket = 0x80000023;   // AF_UNIX socket, e.g. of Docker

    private const int FindExInfoBasic = 1;
    private const int FindExSearchNameMatch = 0;
    private const int FindFirstExLargeFetch = 2;
    private const int ErrorFileNotFound = 2, ErrorPathNotFound = 3, ErrorAccessDenied = 5, ErrorNoMoreFiles = 18;

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32FindData
    {
        public uint Attributes;
        public uint CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint SizeHigh, SizeLow;
        public uint Reserved0;   // reparse tag when FILE_ATTRIBUTE_REPARSE_POINT is set
        public uint Reserved1;
        public fixed char FileName[260];
        public fixed char AlternateFileName[14];
    }

    [LibraryImport("kernel32.dll", EntryPoint = "FindFirstFileExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial nint FindFirstFileEx(string fileName, int infoLevel, Win32FindData* data, int searchOp, nint filter, int flags);

    [LibraryImport("kernel32.dll", EntryPoint = "FindNextFileW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindNextFile(nint handle, Win32FindData* data);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FindClose(nint handle);

    /// <summary>Lists a directory (without "." and ".."), sorted by ordinal name.</summary>
    public static List<NativeEntry> List(string directory)
    {
        string pattern = Win32.LongPath(directory.EndsWith('\\') ? directory : directory + @"\") + "*";
        var result = new List<NativeEntry>();
        Win32FindData data;
        nint handle = FindFirstFileEx(pattern, FindExInfoBasic, &data, FindExSearchNameMatch, 0, FindFirstExLargeFetch);
        if (handle == -1)
        {
            int error = Marshal.GetLastPInvokeError();
            if (error == ErrorFileNotFound) return result;   // empty directory
            throw ToException(error, directory);
        }
        try
        {
            do
            {
                string name = new string(data.FileName);
                if (name is "." or "..") continue;
                var attributes = (FileAttributes)data.Attributes;
                long length = (long)(((ulong)data.SizeHigh << 32) | data.SizeLow);
                long ticks = (long)(((ulong)data.WriteHigh << 32) | data.WriteLow);
                var modified = ticks > 0 ? DateTime.FromFileTimeUtc(ticks) : DateTime.UnixEpoch;
                uint tag = (attributes & FileAttributes.ReparsePoint) != 0 ? data.Reserved0 : 0;
                result.Add(new NativeEntry(name, attributes, (attributes & FileAttributes.Directory) != 0 ? 0 : length, modified, tag));
            }
            while (FindNextFile(handle, &data));

            int last = Marshal.GetLastPInvokeError();
            if (last != ErrorNoMoreFiles) throw ToException(last, directory);
        }
        finally
        {
            FindClose(handle);
        }
        result.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));
        return result;
    }

    /// <summary>
    /// Attributes, size and modification time read from the item itself (via a backup-semantics handle),
    /// or null if it does not exist.
    /// </summary>
    public static NativeEntry? Stat(string path)
    {
        Microsoft.Win32.SafeHandles.SafeFileHandle handle;
        try
        {
            handle = Win32.OpenForBackup(path);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is ErrorFileNotFound or ErrorPathNotFound)
        {
            return null;
        }
        using (handle)
        {
            var attributes = File.GetAttributes(handle);
            bool dir = (attributes & FileAttributes.Directory) != 0;
            string name = Path.GetFileName(path.TrimEnd('\\'));
            return new NativeEntry(name, attributes, dir ? 0 : RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(handle), 0);
        }
    }

    private static Exception ToException(int error, string path)
    {
        string message = $"{new Win32Exception(error).Message} ({path})";
        return error == ErrorAccessDenied ? new UnauthorizedAccessException(message) : new IOException(message, unchecked((int)0x80070000 | error));
    }
}
