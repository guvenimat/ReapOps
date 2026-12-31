namespace ReapOps.Domain.GitOps;

public sealed record CodePolicy(IReadOnlyList<string> SourcePaths, IReadOnlyList<string> TestPaths, IReadOnlyList<string> DeniedSegments,
    IReadOnlyList<string> Extensions, int MaxFiles, int MaxChangedLines)
{
    public bool IsTest(string path) => TestPaths.Any(p => path.StartsWith(p, StringComparison.Ordinal));

    public bool CanRead(string path) => IsClean(path) && Extensions.Any(e => path.EndsWith(e, StringComparison.Ordinal))
        && (IsTest(path) || SourcePaths.Any(p => path.StartsWith(p, StringComparison.Ordinal)));

    public bool CanWrite(string path) => CanRead(path) && !path.Split('/').Any(s => DeniedSegments.Contains(s, StringComparer.OrdinalIgnoreCase));

    static bool IsClean(string path) => path.Length is > 0 and <= 300 && !path.Contains('\\') && !path.Any(char.IsControl)
        && path.Split('/').All(s => s.Length > 0 && s != "." && s != "..");
}

public sealed record FileChange(string Path, string Content);

public sealed class CodeWorkspace(IReadOnlyDictionary<string, string> original, IReadOnlyDictionary<string, string> current, CodePolicy policy)
{
    readonly Dictionary<string, string> _files = current.Where(f => policy.CanRead(f.Key)).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
    readonly HashSet<string> _touched = new(StringComparer.Ordinal);

    public IReadOnlyList<string> Paths => [.. _files.Keys.Order(StringComparer.Ordinal)];

    public string? Read(string path) => _files.GetValueOrDefault(path);

    public IReadOnlyList<(string Path, int Line, string Text)> Search(string text, string pathPrefix, int limit)
    {
        var found = new List<(string, int, string)>();
        foreach (var path in Paths.Where(p => p.StartsWith(pathPrefix, StringComparison.Ordinal)))
        {
            var lines = Lines(_files[path]);
            for (var i = 0; i < lines.Length; i++)
            {
                if (!lines[i].Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
                found.Add((path, i + 1, lines[i].Trim()));
                if (found.Count == limit) return found;
            }
        }
        return found;
    }

    public string? Edit(string path, string oldText, string newText)
    {
        if (!policy.CanWrite(path)) return $"{path} may not be changed";
        if (_files.GetValueOrDefault(path) is not { } content) return $"{path} does not exist";
        var crlf = content.Contains("\r\n", StringComparison.Ordinal);
        var text = Normalize(content);
        var from = Normalize(oldText);
        if (from.Length == 0) return "old_text is empty";
        var at = text.IndexOf(from, StringComparison.Ordinal);
        if (at < 0) return $"old_text was not found in {path}; read the file again and copy the text exactly";
        if (text.IndexOf(from, at + 1, StringComparison.Ordinal) >= 0) return $"old_text occurs more than once in {path}; include more lines";
        var edited = string.Concat(text.AsSpan(0, at), Normalize(newText), text.AsSpan(at + from.Length));
        return Put(path, crlf ? edited.Replace("\n", "\r\n", StringComparison.Ordinal) : edited);
    }

    public string? Create(string path, string content)
    {
        if (!policy.CanWrite(path)) return $"{path} may not be created";
        return _files.ContainsKey(path) ? $"{path} already exists; edit it instead" : Put(path, Normalize(content).TrimEnd('\n') + "\n");
    }

    string? Put(string path, string content)
    {
        if (policy.IsTest(path) && original.GetValueOrDefault(path) is { } before && Missing(before, content) is { } removed)
            return $"existing tests may not be removed or weakened; this line has to stay in {path}: {removed.Trim()}";
        _files[path] = content;
        _touched.Add(path);
        return null;
    }

    public IReadOnlyList<FileChange> Changes => [.. _touched.Order(StringComparer.Ordinal).Where(p => _files[p] != current.GetValueOrDefault(p))
        .Select(p => new FileChange(p, _files[p]))];

    public string? Problem()
    {
        var changed = _files.Where(f => original.GetValueOrDefault(f.Key) != f.Value).Select(f => f.Key).ToList();
        if (Changes.Count == 0) return "nothing was changed";
        if (changed.All(policy.IsTest)) return "only tests were changed; change the code that causes the incident";
        if (!changed.Any(policy.IsTest)) return "no test was changed; add a test that fails without the fix";
        if (changed.Count > policy.MaxFiles) return $"{changed.Count} files were changed; the maximum is {policy.MaxFiles}";
        var lines = changed.Sum(p => ChangedLines(original.GetValueOrDefault(p) ?? "", _files[p]));
        return lines > policy.MaxChangedLines ? $"{lines} lines were changed; the maximum is {policy.MaxChangedLines}" : null;
    }

    static int ChangedLines(string before, string after)
    {
        var counts = Count(before);
        var added = 0;
        foreach (var line in Lines(after))
            if (counts.TryGetValue(line, out var n) && n > 0) counts[line] = n - 1;
            else added++;
        return added + counts.Values.Sum();
    }

    static string? Missing(string before, string after)
    {
        var counts = Count(after);
        foreach (var line in Lines(before))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (!counts.TryGetValue(line, out var n) || n == 0) return line;
            counts[line] = n - 1;
        }
        return null;
    }

    static Dictionary<string, int> Count(string text) => Lines(text).GroupBy(l => l, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

    static string[] Lines(string text) => Normalize(text).Split('\n');

    static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);
}
