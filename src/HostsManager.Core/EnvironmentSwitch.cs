using System.Text.Json;

namespace HostsManager.Core;

public sealed record MappingSwitch(HostsLine Line, bool Enable)
{
    public string Action => Enable ? "Enable" : "Disable";
    public string Mapping => Line.Body;
}

public static class EnvironmentSwitch
{
    public static MappingSwitch[] Plan(HostsDocument doc, IEnumerable<string> groups, string? active)
    {
        var scope = groups.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (active != null && !scope.Contains(active))
            throw new ArgumentException("Include the target group in this environment.");
        return doc.Entries.Where(l => !l.IsReadOnly && l.GroupName != null && scope.Contains(l.GroupName))
            .Select(l => new MappingSwitch(l, string.Equals(l.GroupName, active, StringComparison.OrdinalIgnoreCase)))
            .Where(change => change.Enable != change.Line.IsEnabled).ToArray();
    }

    public static void Apply(HostsDocument doc, IReadOnlyList<MappingSwitch> changes)
    {
        if (changes.Any(c => !doc.Lines.Contains(c.Line) || !c.Line.IsEntry || c.Line.IsReadOnly || c.Line.IsEnabled == c.Enable))
            throw new InvalidOperationException("The entries changed. Preview the switch again.");
        foreach (var change in changes) doc.SetEnabled(change.Line, change.Enable);
    }
}

public sealed record TemporaryRow(int Index, string Prefix);
public sealed record TemporarySession(string Before, string Active, DateTimeOffset? Until, TemporaryRow[] Rows)
{
    public bool Due(DateTimeOffset now) => Until is { } end && now >= end;

    public static TemporarySession Start(HostsDocument doc, IEnumerable<HostsLine> lines, DateTimeOffset? until)
    {
        var chosen = lines.ToHashSet();
        var rows = doc.Lines.Select((line, i) => (line, i)).Where(p => chosen.Contains(p.line))
            .Select(p => new TemporaryRow(p.i, p.line.DisablePrefix)).ToArray();
        if (doc.IsDirty || rows.Length == 0 || rows.Length != chosen.Count ||
            chosen.Any(l => l.Kind != LineKind.DisabledEntry || l.IsReadOnly))
            throw new InvalidOperationException("Save pending changes and select only disabled, editable entries.");
        var before = Hash(doc);
        doc.SetEntriesEnabled(chosen, true);
        return new(before, Hash(doc), until, rows);
    }

    private static string Hash(HostsDocument doc) => HostsDocument.Sha256(doc.Format.Encode(doc.Render()));

    public void End(HostsDocument doc)
    {
        if (Hash(doc) != Active) throw new InvalidOperationException("The file changed. Review the temporary mappings manually.");
        var snapshot = doc.Snapshot();
        try
        {
            foreach (var item in Rows)
            {
                var line = doc.Lines[item.Index];
                doc.SetEnabled(line, false);
                line.DisablePrefix = item.Prefix;
            }
            if (Hash(doc) != Before) throw new InvalidOperationException("Could not reproduce the original hosts file.");
        }
        catch
        {
            doc.RestoreSnapshot(snapshot);
            throw;
        }
    }

    public void Store(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        File.WriteAllText(temp, JsonSerializer.Serialize(this));
        File.Move(temp, path, false);
    }

    public static TemporarySession? Read(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<TemporarySession>(File.ReadAllText(path)) ?? throw new InvalidDataException("Invalid session.")
        : null;
}
