namespace HostsManager.Core;

public sealed record LineChange(bool Added, int Number, string Text, string Terminator)
{
    public string Action => Added ? "+  After" : "−  Before";
    public string Ending => Terminator switch { "\r\n" => "CRLF", "\n" => "LF", "\r" => "CR", _ => "EOF" };
}

public static class ChangeReview
{
    // Match unchanged physical lines in order without a quadratic comparison table.
    public static IReadOnlyList<LineChange> Compare(HostsDocument document)
    {
        var before = HostsFileParser.SplitLines(document.OriginalText);
        var after = HostsFileParser.SplitLines(document.Render());
        var changes = new List<LineChange>();
        int endBefore = before.Count, endAfter = after.Count;
        int old = 0, pending = 0;
        while (old < endBefore && pending < endAfter && before[old] == after[pending])
        {
            old++;
            pending++;
        }
        // Repeated mappings should not pull an unchanged suffix into the diff.
        while (endBefore > old && endAfter > pending && before[endBefore - 1] == after[endAfter - 1])
        {
            endBefore--;
            endAfter--;
        }
        var positions = Enumerable.Range(old, endBefore - old).Select(index => (line: before[index], index)).GroupBy(p => p.line)
            .ToDictionary(g => g.Key, g => new Queue<int>(g.Select(p => p.index)));
        void Emit(int oldEnd, int newEnd)
        {
            for (; old < oldEnd; old++)
                changes.Add(new(false, old + 1, before[old].Raw, before[old].Terminator));
            for (; pending < newEnd; pending++)
                changes.Add(new(true, pending + 1, after[pending].Raw, after[pending].Terminator));
        }

        for (int i = pending; i < endAfter; i++)
        {
            if (!positions.TryGetValue(after[i], out var matches)) continue;
            while (matches.Count > 0 && matches.Peek() < old) matches.Dequeue();
            if (!matches.TryDequeue(out var anchor)) continue;
            Emit(anchor, i);
            old = anchor + 1;
            pending = i + 1;
        }
        Emit(endBefore, endAfter);
        return changes;
    }
}
