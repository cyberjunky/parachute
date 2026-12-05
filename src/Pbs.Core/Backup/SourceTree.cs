namespace Pbs.Core.Backup;

/// <summary>
/// The archive layout: one top-level folder per drive letter, with the selected paths below it,
/// e.g. sources <c>C:\Users\ana\Documents</c> and <c>D:\Data</c> become
/// <c>/C/Users/ana/Documents</c> and <c>/D/Data</c> in files.pxar.
/// Intermediate folders exist only to hold the selected paths.
/// </summary>
public sealed class SourceTree
{
    public SourceNode Root { get; } = new("", null);

    public static SourceTree Build(IEnumerable<string> sources)
    {
        var tree = new SourceTree();
        foreach (var raw in sources)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string full = Path.GetFullPath(raw.Trim());
            if (full.StartsWith(@"\\")) throw new NotSupportedException($"Network paths are not supported as backup sources: {raw}");
            if (full.Length < 3 || full[1] != ':') throw new ArgumentException($"Not an absolute local path: {raw}");

            var parts = new List<string> { char.ToUpperInvariant(full[0]).ToString() };
            parts.AddRange(full[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries));

            var node = tree.Root;
            bool covered = false;
            foreach (var part in parts)
            {
                if (node.Included) { covered = true; break; }
                node = node.GetOrAdd(part);
            }
            if (covered) continue;
            node.Included = true;
            node.Children.Clear();     // everything below is included anyway
        }
        return tree;
    }

    /// <summary>All included paths, in original form (C:\...).</summary>
    public IEnumerable<string> IncludedPaths() => Walk(Root).Where(n => n.Included).Select(n => n.OriginalPath);

    /// <summary>Drive roots (C:\) touched by the sources.</summary>
    public IEnumerable<string> Volumes() => Root.Children.Values.Select(n => n.Name + @":\");

    private static IEnumerable<SourceNode> Walk(SourceNode n)
    {
        foreach (var c in n.Children.Values)
        {
            yield return c;
            foreach (var d in Walk(c)) yield return d;
        }
    }
}

public sealed class SourceNode(string name, SourceNode? parent)
{
    public string Name { get; } = name;
    public SourceNode? Parent { get; } = parent;
    public bool Included { get; set; }
    public SortedDictionary<string, SourceNode> Children { get; } = new(StringComparer.OrdinalIgnoreCase);

    public SourceNode GetOrAdd(string name)
    {
        if (!Children.TryGetValue(name, out var child))
            Children[name] = child = new SourceNode(name, this);
        return child;
    }

    /// <summary>The Windows path this node stands for (C:\Users\...).</summary>
    public string OriginalPath
    {
        get
        {
            var parts = new Stack<string>();
            for (var n = this; n is not null && n.Parent is not null; n = n.Parent) parts.Push(n.Name);
            if (parts.Count == 0) return "";
            string drive = parts.Pop() + @":\";
            return parts.Count == 0 ? drive : drive + string.Join('\\', parts);
        }
    }
}
