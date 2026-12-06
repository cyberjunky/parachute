namespace Pbs.Core.Config;

/// <summary>Rules for jobs that write to the same backup group (host/&lt;BackupId&gt;).</summary>
public static class JobGroups
{
    /// <summary>
    /// True when two jobs back up the same data, so they can share a backup group: same folders, same excludes
    /// and no conflicting retention. A typical case is one scheduled job plus a disabled copy for manual runs.
    /// Jobs with different data must not share a group: each backup would compare against the other job's
    /// snapshot and read everything again, and one job's retention would remove the other's snapshots.
    /// </summary>
    public static bool SameData(JobConfig a, JobConfig b) =>
        SameSet(a.Sources, b.Sources, NormalizePath)
        && SameSet(a.Excludes, b.Excludes, x => x.Trim())
        && a.UseDefaultExcludes == b.UseDefaultExcludes
        && (a.Retention is null || b.Retention is null || a.Retention == b.Retention);

    private static bool SameSet(IEnumerable<string> a, IEnumerable<string> b, Func<string, string> normalize) =>
        a.Select(normalize).ToHashSet(StringComparer.OrdinalIgnoreCase)
            .SetEquals(b.Select(normalize));

    private static string NormalizePath(string path)
    {
        string p = path.Trim().Replace('/', '\\');
        return p.Length > 3 ? p.TrimEnd('\\') : p;   // keep "C:\"
    }
}
