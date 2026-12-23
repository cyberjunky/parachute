using System.IO.Enumeration;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Pbs.Core.Backup;

/// <summary>
/// Decides which paths are left out of a backup.
/// <list type="bullet">
/// <item>Patterns without a backslash match the entry name anywhere (e.g. <c>*.tmp</c>, <c>node_modules</c>).</item>
/// <item>Patterns with a backslash match the full path; <c>*</c> stays within one folder, <c>**</c> spans folders.
/// A pattern without a drive (<c>\Temp\*</c>) applies to every drive.</item>
/// <item>Optionally Windows' own list in HKLM\...\BackupRestore\FilesNotToBackup and a set of built-in defaults.</item>
/// </list>
/// Matching is case-insensitive and uses the original (not shadow copy) path.
/// </summary>
public sealed class ExcludeFilter
{
    /// <summary>Always-sensible exclusions on Windows.</summary>
    public static readonly IReadOnlyList<string> DefaultPatterns =
    [
        "pagefile.sys",
        "hiberfil.sys",
        "swapfile.sys",
        "DumpStack.log.tmp",
        "$Recycle.Bin",
        "System Volume Information",
        "$WinREAgent",
        @"\Windows\SoftwareDistribution\Download",
        @"\ProgramData\Microsoft\Windows Defender\Scans",
        @"\Users\*\AppData\Local\Temp",
        @"\Users\*\AppData\Local\Microsoft\Windows\INetCache",
        @"\Users\*\AppData\Local\Microsoft\Windows\WebCache",
        @"\Users\*\AppData\Local\CrashDumps",
    ];

    /// <summary>
    /// Suggested user exclusions: folders of AI assistants and developer tools that hold caches,
    /// sessions and downloads which are recreated when needed. Unlike <see cref="DefaultPatterns"/>,
    /// these are copied into a job's own, editable exclusion list. Lines starting with # are comments.
    /// </summary>
    public static readonly IReadOnlyList<string> SuggestedPatterns =
    [
        "# AI assistants and coding agents",
        @"\Users\*\.agents",
        @"\Users\*\.antigravity",
        @"\Users\*\.claude",
        @"\Users\*\.codex",
        @"\Users\*\.copilot",
        @"\Users\*\.cursor",
        @"\Users\*\.gemini",
        @"\Users\*\.grokbot",
        @"\Users\*\.kimi-code",
        @"\Users\*\.ollama\models",
        @"\Users\*\.lmstudio\models",
        "# Developer tool caches (downloaded again when needed)",
        @"\Users\*\.cache",
        @"\Users\*\.dotnet",
        @"\Users\*\.nuget\packages",
        @"\Users\*\.npm",
        @"\Users\*\.gradle\caches",
        @"\Users\*\.m2\repository",
        @"\Users\*\.cargo\registry",
        @"\Users\*\.vscode\extensions",
        @"\Users\*\AppData\Local\npm-cache",
        @"\Users\*\AppData\Local\pip\Cache",
        @"\Users\*\AppData\Local\NuGet",
        @"\Users\*\AppData\Local\Docker",
        "node_modules",
    ];

    /// <summary>
    /// Returns <paramref name="current"/> plus the suggested patterns it does not contain yet (with
    /// their section comments). Existing lines, including the user's own edits, are kept as they are.
    /// </summary>
    public static List<string> MergeSuggested(IEnumerable<string> current, out int added)
    {
        var result = current.ToList();
        var present = new HashSet<string>(result.Select(l => l.Trim()), StringComparer.OrdinalIgnoreCase);
        added = 0;
        string? pendingComment = null;
        foreach (var line in SuggestedPatterns)
        {
            if (line.StartsWith('#')) { pendingComment = line; continue; }
            if (present.Contains(line)) continue;
            if (pendingComment is not null && !present.Contains(pendingComment)) result.Add(pendingComment);
            pendingComment = null;
            result.Add(line);
            added++;
        }
        return result;
    }

    /// <summary>
    /// Replaces variables such as %USERPROFILE% with the folders of the signed-in user. Done when a job is saved:
    /// backups run in the service, where these variables point to the folders of the SYSTEM account.
    /// </summary>
    public static string ExpandVariables(string line) =>
        line.TrimStart().StartsWith('#') ? line : Environment.ExpandEnvironmentVariables(line);

    /// <summary>True when a pattern has a variable that differs per user, so that it cannot work in the service.</summary>
    public static bool UsesUserVariable(string line) =>
        !line.TrimStart().StartsWith('#') && Regex.IsMatch(line,
            "%(USERPROFILE|USERNAME|HOMEPATH|APPDATA|LOCALAPPDATA|TEMP|TMP|OneDrive[A-Za-z]*)%", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly List<string> _namePatterns = [];
    private readonly List<Regex> _pathPatterns = [];

    public ExcludeFilter(IEnumerable<string> userPatterns, bool includeDefaults = true, bool includeFilesNotToBackup = true)
    {
        var all = new List<string>();
        if (includeDefaults) all.AddRange(DefaultPatterns);
        all.AddRange(userPatterns);
        foreach (var raw in all) Add(raw);

        if (includeFilesNotToBackup)
            foreach (var regex in FilesNotToBackup.Load())
                _pathPatterns.Add(regex);
    }

    public int Count => _namePatterns.Count + _pathPatterns.Count;

    private void Add(string raw)
    {
        string p = raw.Trim().Replace('/', '\\');
        if (p.Length == 0 || p.StartsWith('#')) return;
        p = Environment.ExpandEnvironmentVariables(p).TrimEnd('\\');
        if (p.Length == 0) return;

        if (!p.Contains('\\'))
        {
            _namePatterns.Add(p);
            return;
        }
        _pathPatterns.Add(GlobToRegex(p));
    }

    public bool IsExcluded(string fullPath, string name)
    {
        foreach (var pattern in _namePatterns)
            if (FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true))
                return true;
        foreach (var regex in _pathPatterns)
            if (regex.IsMatch(fullPath))
                return true;
        return false;
    }

    /// <summary>
    /// Converts a Windows path glob to an anchored regex. A pattern starting with "\" (no drive)
    /// matches on any drive. A trailing "\**" or a match on a folder excludes everything below it,
    /// since the walker never descends into excluded folders.
    /// </summary>
    internal static Regex GlobToRegex(string glob, string? suffixRegex = null)
    {
        var sb = new StringBuilder("^");
        string g = glob;
        if (g.StartsWith(@"\\")) { }                 // UNC: literal
        else if (g.StartsWith('\\')) sb.Append("[A-Za-z]:");
        else if (!(g.Length >= 2 && g[1] == ':')) sb.Append(@"(?:.*\\)?");  // relative: anywhere

        for (int i = 0; i < g.Length; i++)
        {
            char c = g[i];
            if (c == '*')
            {
                if (i + 1 < g.Length && g[i + 1] == '*')
                {
                    sb.Append(".*");
                    i++;
                }
                else sb.Append(@"[^\\]*");
            }
            else if (c == '?') sb.Append(@"[^\\]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append(suffixRegex ?? "");
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }
}

/// <summary>
/// Reads HKLM\SYSTEM\CurrentControlSet\Control\BackupRestore\FilesNotToBackup, the list every
/// Windows backup application is expected to honour (temp folders, page files, caches, ...).
/// Entry syntax: <c>[drive]path\filespec [/s]</c>; <c>$UserProfile$</c> means every profile.
/// </summary>
internal static class FilesNotToBackup
{
    public static List<Regex> Load()
    {
        var result = new List<Regex>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\BackupRestore\FilesNotToBackup");
            if (key is null) return result;
            foreach (var valueName in key.GetValueNames())
            {
                var values = key.GetValue(valueName) switch
                {
                    string[] multi => multi,
                    string single => [single],
                    _ => [],
                };
                foreach (var spec in values)
                    if (TryParse(spec) is { } regex) result.Add(regex);
            }
        }
        catch (Exception) { /* unreadable registry: ignore the optional list */ }
        return result;
    }

    internal static Regex? TryParse(string spec)
    {
        string s = spec.Trim();
        if (s.Length == 0) return null;
        bool recursive = false;
        if (s.EndsWith("/s", StringComparison.OrdinalIgnoreCase))
        {
            recursive = true;
            s = s[..^2].TrimEnd();
        }
        s = s.Replace("$UserProfile$", @"\Users\*", StringComparison.OrdinalIgnoreCase);
        s = Environment.ExpandEnvironmentVariables(s);
        if (s.Contains('%') || s.Contains('$')) return null;   // unresolved variable
        if (s.Length >= 2 && s[1] == ':' && s.Length > 2 && s[2] != '\\') return null;

        int slash = s.LastIndexOf('\\');
        if (slash < 0) return null;
        string dir = s[..slash];
        string file = s[(slash + 1)..];
        if (file is "*.*") file = "*";

        if (file.Length == 0 || (dir.Length == 0 && file == "*")) return null;

        // Without /s: "<dir>\<file>". With /s: anywhere below <dir>. For "*" it is enough to match
        // the direct children, because the walker never descends into an excluded folder.
        string glob = !recursive ? dir + @"\" + file
            : file == "*" ? dir + @"\*"
            : dir + @"\**" + file;

        try { return ExcludeFilter.GlobToRegex(glob); }
        catch (ArgumentException) { return null; }
    }
}
