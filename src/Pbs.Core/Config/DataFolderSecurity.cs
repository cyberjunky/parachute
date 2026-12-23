using System.Security.AccessControl;
using System.Security.Principal;

namespace Pbs.Core.Config;

/// <summary>
/// Decides whether an existing data folder may be used by a privileged process. %ProgramData% lets every user
/// create folders, so %ProgramData%\Parachute may have been made by someone else before the first install, with
/// a planted config.json (jobs that run as LocalSystem) or a junction that redirects our writes.
/// </summary>
public static class DataFolderSecurity
{
    private static readonly SecurityIdentifier LocalSystem = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>True for administrators and LocalSystem: the processes this check protects.</summary>
    public static bool IsPrivileged { get; } =
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public static bool IsTrustedOwner(SecurityIdentifier? owner) => owner == LocalSystem || owner == Administrators;

    /// <summary>The protected ACL of the data folder: SYSTEM and Administrators only, inherited by everything inside.</summary>
    public static DirectorySecurity ProtectedAcl()
    {
        var security = new DirectorySecurity();
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { LocalSystem, Administrators })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit,
                PropagationFlags.None, AccessControlType.Allow));
        return security;
    }

    /// <summary>Attributes of the item itself (links are not followed); null when nothing is there.</summary>
    public static FileAttributes? GetAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    /// <summary>
    /// A folder is trusted when it is a real folder (no reparse point anywhere inside), owned by SYSTEM or
    /// Administrators, and either already carries our protected ACL (then only administrators can have written
    /// to it) or everything inside is owned by SYSTEM or Administrators too.
    /// </summary>
    public static bool IsTrusted(string path, out string reason)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return Check(path, out reason); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException)
            {
                // The app and the service both work in this folder, so a file can change during the check. An untrusted
                // folder is moved aside with all jobs in it: only conclude that when the problem stays.
                if (attempt < CheckAttempts) { Thread.Sleep(50); continue; }
                reason = $"it cannot be checked ({ex.Message})";
                return false;
            }
        }
    }

    private const int CheckAttempts = 5;

    private static bool Check(string path, out string reason)
    {
        var attrs = GetAttributes(path);
        if (attrs is null) { reason = "it does not exist"; return false; }
        if ((attrs.Value & FileAttributes.Directory) == 0) { reason = "it is a file, not a folder"; return false; }

        var root = new DirectoryInfo(path);
        if (FindReparsePoint(root) is { } link) { reason = $"it contains a link ({link})"; return false; }

        var security = root.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        if (!IsTrustedOwner(owner)) { reason = $"it is owned by {Describe(owner)}"; return false; }
        if (HasProtectedAcl(security)) { reason = ""; return true; }

        foreach (var item in Walk(root))
        {
            var itemOwner = item switch
            {
                DirectoryInfo d => d.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)),
                FileInfo f => f.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)),
                _ => null,
            } as SecurityIdentifier;
            if (!IsTrustedOwner(itemOwner))
            {
                reason = $"{item.FullName} is owned by {Describe(itemOwner)}";
                return false;
            }
        }
        reason = "";
        return true;
    }

    /// <summary>The first reparse point (junction, symbolic link, mount point) at or below the folder, if any.</summary>
    public static string? FindReparsePoint(DirectoryInfo root)
    {
        if ((root.Attributes & FileAttributes.ReparsePoint) != 0) return root.FullName;
        foreach (var item in Walk(root))
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0) return item.FullName;
        return null;
    }

    /// <summary>
    /// Takes away explicit permissions inside the folder, so everything inherits the protected ACL. On
    /// <paramref name="readableFolder"/> (the logs) explicit read-only grants are kept: see <see cref="GrantRead"/>.
    /// </summary>
    public static void ResetChildAcls(DirectoryInfo root, string? readableFolder = null)
    {
        foreach (var item in Walk(root))
        {
            UnlessDeleted(() => { ResetAcl(item, readableFolder); return true; });
        }
    }

    private static void ResetAcl(FileSystemInfo item, string? readableFolder)
    {
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0) return;
        FileSystemSecurity security = item is DirectoryInfo d
            ? d.GetAccessControl(AccessControlSections.Access)
            : ((FileInfo)item).GetAccessControl(AccessControlSections.Access);
        bool readable = readableFolder is not null && item is DirectoryInfo
            && string.Equals(item.FullName.TrimEnd('\\'), readableFolder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        var remove = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Where(rule => !(readable && IsReadOnlyGrant(rule)))
            .ToList();
        if (!security.AreAccessRulesProtected && remove.Count == 0) return;

        security.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
        foreach (var rule in remove) security.RemoveAccessRuleSpecific(rule);
        if (item is DirectoryInfo dir) dir.SetAccessControl((DirectorySecurity)security);
        else ((FileInfo)item).SetAccessControl((FileSecurity)security);
    }

    private const FileSystemRights ReadRights = FileSystemRights.ReadAndExecute | FileSystemRights.Synchronize;

    private static bool IsReadOnlyGrant(FileSystemAccessRule rule) =>
        rule.AccessControlType == AccessControlType.Allow && (rule.FileSystemRights & ~ReadRights) == 0;

    /// <summary>
    /// Lets one account read a folder and everything in it (never write). Used for the logs, so the user can open
    /// them in Explorer and Notepad, which never run elevated: the Administrators group only counts when elevated.
    /// </summary>
    public static void GrantRead(string folder, SecurityIdentifier account)
    {
        var dir = new DirectoryInfo(folder);
        var security = dir.GetAccessControl(AccessControlSections.Access);
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, false, typeof(SecurityIdentifier)))
            if (account.Equals(rule.IdentityReference) && IsReadOnlyGrant(rule) && (rule.FileSystemRights & ReadRights) == ReadRights) return;
        security.AddAccessRule(new FileSystemAccessRule(account, ReadRights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        dir.SetAccessControl(security);
    }

    private static bool HasProtectedAcl(DirectorySecurity security)
    {
        if (!security.AreAccessRulesProtected) return false;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && !IsTrustedOwner(rule.IdentityReference as SecurityIdentifier))
                return false;
        return true;
    }

    /// <summary>Everything below the folder. Unlike recursive enumeration this never descends into a link.</summary>
    private static IEnumerable<FileSystemInfo> Walk(DirectoryInfo root)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(root);
        while (pending.TryPop(out var dir))
        {
            var items = dir == root ? dir.GetFileSystemInfos("*", OneLevel) : UnlessDeleted(() => dir.GetFileSystemInfos("*", OneLevel));
            foreach (var item in items ?? [])
            {
                yield return item;
                if (item is DirectoryInfo sub && (item.Attributes & FileAttributes.ReparsePoint) == 0) pending.Push(sub);
            }
        }
    }

    /// <summary>
    /// Runs something on an item inside the folder; default when the item was deleted meanwhile, such as a .tmp file or an
    /// old logs folder. While Windows is still deleting it, access is denied: only when that stays is it a real problem.
    /// </summary>
    private static T? UnlessDeleted<T>(Func<T> action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try { return action(); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return default; }
            catch (UnauthorizedAccessException) when (attempt < CheckAttempts) { Thread.Sleep(20); }
        }
    }

    private static readonly EnumerationOptions OneLevel = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        ReturnSpecialDirectories = false,
    };

    private static string Describe(SecurityIdentifier? sid)
    {
        if (sid is null) return "nobody";
        try { return sid.Translate(typeof(NTAccount)).Value; }
        catch (IdentityNotMappedException) { return sid.Value; }
    }
}
