using System.Text.RegularExpressions;

namespace Pbs.Core.Updates;

/// <summary>One released version in CHANGELOG.md. <paramref name="Text"/> is the Markdown below its heading.</summary>
public sealed record ChangelogEntry(Version Version, string Date, string Text);

/// <summary>Reads CHANGELOG.md (Keep a Changelog format). Sections without a version, such as Unreleased, are left out.</summary>
public static partial class Changelog
{
    /// <summary>The released versions, newest first.</summary>
    public static List<ChangelogEntry> Parse(string markdown) =>
        [.. Section().Matches(markdown.Replace("\r\n", "\n"))
            .Select(m => new ChangelogEntry(Version.Parse(m.Groups[1].Value), m.Groups[2].Value, m.Groups[3].Value.Trim()))
            .OrderByDescending(e => e.Version)];

    /// <summary>What changed for someone who had version <paramref name="from"/> and now gets <paramref name="to"/>.</summary>
    public static List<ChangelogEntry> Between(IEnumerable<ChangelogEntry> entries, Version from, Version to) =>
        [.. entries.Where(e => e.Version > from && e.Version <= to)];

    [GeneratedRegex(@"^## \[(\d+\.\d+\.\d+)\](?: - ([\d-]+))?[^\n]*\n(.*?)(?=^## |\z)", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Section();
}
