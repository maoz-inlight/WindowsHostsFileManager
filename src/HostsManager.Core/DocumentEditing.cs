namespace HostsManager.Core;

public sealed record DuplicateMapping(string Host, bool IPv6, IReadOnlyList<HostsLine> Lines)
{
    public string Label => $"{Host}   ·   {(IPv6 ? "IPv6" : "IPv4")}";
}

public sealed partial class HostsDocument
{
    internal HostsLine[] Snapshot() => _lines.Select(line => line.Snapshot()).ToArray();

    internal void RestoreSnapshot(HostsLine[] lines)
    {
        _lines.Clear();
        _lines.AddRange(lines.Select(line => line.Snapshot()));
    }

    private HashSet<HostsLine> EditableSelection(IEnumerable<HostsLine> selection)
    {
        var targets = selection.ToHashSet();
        if (targets.Any(line => line.IsReadOnly || !line.IsEntry) || !targets.IsSubsetOf(_lines))
            throw new InvalidOperationException("Select editable entries in this file.");
        return targets;
    }

    public int SetEntriesEnabled(IEnumerable<HostsLine> selection, bool enabled)
    {
        var targets = EditableSelection(selection.Where(line => line.IsEnabled != enabled));
        foreach (var line in targets) line.Kind = enabled ? LineKind.Entry : LineKind.DisabledEntry;
        return targets.Count;
    }

    public void RemoveEntries(IEnumerable<HostsLine> selection)
    {
        var targets = EditableSelection(selection);
        if (targets.Count == 0) return;
        var ending = _lines[^1].Terminator;
        _lines.RemoveAll(targets.Contains);
        if (_lines.Count > 0) _lines[^1].Terminator = ending;
        if (targets.Any(line => line.GroupName != null)) RebuildGroupMarkers();
        SettleIfUnchanged();
    }

    public IReadOnlyList<DuplicateMapping> Duplicates() => Entries
        .Where(line => line.IsEnabled)
        .SelectMany(line => line.Hostnames.Select(name => (Line: line, Host: NormalizeHostname(name))))
        .GroupBy(item => (Host: item.Host.ToUpperInvariant(), IPv6: item.Line.Ip!.Contains(':')))
        .Where(group => group.Count() > 1)
        .Select(group => new DuplicateMapping(group.First().Host, group.Key.IPv6,
            group.Select(item => item.Line).Distinct().ToArray())).ToArray();

    public void ResolveDuplicate(DuplicateMapping duplicate, HostsLine keep)
    {
        var current = Duplicates().SingleOrDefault(d => d.Host == duplicate.Host && d.IPv6 == duplicate.IPv6);
        if (current == null || !current.Lines.SequenceEqual(duplicate.Lines) || !current.Lines.Contains(keep))
            throw new InvalidOperationException("The mappings changed. Review this domain again.");

        var changes = new List<(HostsLine Line, string[] Names)>();
        foreach (var line in current.Lines)
        {
            var retain = line == keep;
            var names = new List<string>();
            foreach (var name in line.Hostnames)
            {
                if (!NormalizeHostname(name).Equals(current.Host, StringComparison.OrdinalIgnoreCase))
                    names.Add(name);
                else if (retain)
                {
                    names.Add(name);
                    retain = false;
                }
            }
            if (names.Count == line.Hostnames.Count) continue;
            Guard(line);
            if (names.Count > 0) ValidateMapping(line.Ip!, names, line.InlineComment);
            changes.Add((line, names.ToArray()));
        }
        foreach (var (line, names) in changes)
        {
            if (names.Length == 0) SetEnabled(line, false);
            else EditEntry(line, line.Ip!, names, line.InlineComment);
        }
    }
}

/// <summary>One checkpoint per user action. A save or reload starts a new history.</summary>
public sealed class EditHistory
{
    private readonly HostsDocument _document;
    private readonly List<HostsLine[]> _states = new();
    private int _position;

    public EditHistory(HostsDocument document)
    {
        _document = document;
        _states.Add(document.Snapshot());
    }

    public bool CanUndo => _position > 0;
    public void RestoreCurrent() => _document.RestoreSnapshot(_states[_position]);
    public bool CanRedo => _position + 1 < _states.Count;

    public void Record()
    {
        var previous = _states[_position];
        if (_document.Lines.Count == previous.Length && previous.Zip(_document.Lines)
            .All(pair => pair.First.Render() == pair.Second.Render() &&
                         pair.First.Terminator == pair.Second.Terminator)) return;
        _states.RemoveRange(_position + 1, _states.Count - _position - 1);
        _states.Add(_document.Snapshot());
        _position++;
        // Bound memory for unusually large hosts files, retaining at least one undo.
        while (_states.Count > 2 && (_states.Count > 51 || _states.Sum(s => (long)s.Length) > 200_000))
        {
            _states.RemoveAt(0);
            _position--;
        }
    }

    public void Undo()
    {
        if (CanUndo) _document.RestoreSnapshot(_states[--_position]);
    }

    public void Redo()
    {
        if (CanRedo) _document.RestoreSnapshot(_states[++_position]);
    }
}
