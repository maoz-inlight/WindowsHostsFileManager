using HostsManager.Core;

namespace HostsManager.Tests;

public class DocumentEditingTests
{
    private static HostsDocument Parse(string text) => HostsFileParser.Parse(text, FileFormat.Default);

    [Fact]
    public void UndoPreservesOriginalFormattingAndSavedBaseline()
    {
        var doc = Parse("#   127.0.0.1\tdev.test # note\r\n::1 dev.test");
        var history = new EditHistory(doc);
        doc.Toggle(doc.Lines[0]);
        history.Record();
        var enabled = doc.Render();
        doc.AssignGroup(doc.Entries, "Work");
        history.Record();
        var grouped = doc.Render();
        history.Undo();
        Assert.Equal(enabled, doc.Render());
        Assert.Equal(1, doc.ModifiedCount);
        history.Undo();
        Assert.False(doc.IsDirty);
        Assert.False(history.CanUndo);
        history.Redo();
        history.Redo();
        Assert.Equal(grouped, doc.Render());
        HostsFileVerifier.Verify(doc, grouped);
    }

    [Fact]
    public void OnlyRealEditsReplaceRedo()
    {
        var doc = Parse("127.0.0.1 dev.test\n");
        var history = new EditHistory(doc);
        doc.Remove(doc.Lines[0]);
        history.Record();
        history.Undo();
        history.Record();
        Assert.True(history.CanRedo);
        doc.AddEntry("::1", ["dev.test"]);
        history.Record();
        Assert.False(history.CanRedo);
        history.Undo();
        Assert.False(doc.IsDirty);
    }

    [Fact]
    public void BulkRemovalPreservesFinalNewlineAndUndoRestoresAllRows()
    {
        var doc = Parse("127.0.0.1 a.test\r\n# keep\r\n127.0.0.1 b.test");
        var history = new EditHistory(doc);
        doc.RemoveEntries(doc.Entries);
        history.Record();
        Assert.Equal("# keep", doc.Render());
        Assert.Equal(2, doc.ModifiedCount);
        history.Undo();
        Assert.Equal(doc.OriginalText, doc.Render());
    }

    [Fact]
    public void ResolvingOnlyTouchesTheSelectedNameAndAddressFamily()
    {
        var doc = Parse("127.0.0.1 A.test. keep.test # note\n127.0.0.2 a.test\n127.0.0.3 a.test\n::1 a.test\n#127.0.0.4 a.test\n");
        doc.ResolveDuplicate(doc.Duplicates().Single(), doc.Lines[1]);
        Assert.Equal("127.0.0.1 keep.test # note\n127.0.0.2 a.test\n#127.0.0.3 a.test\n::1 a.test\n#127.0.0.4 a.test\n", doc.Render());
        Assert.Empty(doc.Duplicates());
        HostsFileVerifier.Verify(doc, doc.Render());
    }

    [Fact]
    public void SameRowDuplicateKeepsFirstSpelling()
    {
        var doc = Parse("127.0.0.1 a.test A.test\n");
        doc.ResolveDuplicate(doc.Duplicates().Single(), doc.Lines[0]);
        Assert.Equal("127.0.0.1 a.test\n", doc.Render());
    }

    [Fact]
    public void ProtectedConflictsAreRejectedBeforeAnyChanges()
    {
        var doc = Parse("127.0.0.1 a.test\n127.0.0.2 a.test\n# Added by Docker Desktop\n127.0.0.3 a.test\n# End of section\n");
        var duplicate = doc.Duplicates().Single();
        Assert.Throws<InvalidOperationException>(() => doc.RemoveEntries(doc.Entries));
        Assert.Throws<InvalidOperationException>(() => doc.ResolveDuplicate(duplicate, doc.Lines[1]));
        Assert.False(doc.IsDirty);
        doc.ResolveDuplicate(duplicate, doc.Lines[3]);
        Assert.Single(doc.Entries.Where(line => line.IsEnabled));
        Assert.True(doc.Lines[3].IsReadOnly);
    }

    [Fact]
    public void BulkTogglePreservesDisabledPrefixesAndDoesNotChangeOtherRows()
    {
        var doc = Parse("#  127.0.0.1 a.test\n127.0.0.2 b.test\n#127.0.0.3 c.test\n");
        Assert.Equal(1, doc.SetEntriesEnabled(doc.Entries.Take(2), true));
        Assert.False(doc.Lines[2].IsEnabled);
        Assert.Equal(1, doc.SetEntriesEnabled(doc.Entries.Take(1), false));
        Assert.False(doc.IsDirty);
    }

    [Fact]
    public void ReviewIgnoresUnchangedSuffixWhenAnEditCreatesADuplicate()
    {
        var doc = Parse("127.0.0.1 a.test\n# keep\n127.0.0.1 b.test\n");
        doc.EditEntry(doc.Lines[0], "127.0.0.1", ["b.test"]);
        Assert.Equal(new[] { 1, 1 }, ChangeReview.Compare(doc).Select(change => change.Number));
    }

    [Fact]
    public void ReviewTracksLineNumbersCommentsAndEndings()
    {
        var doc = Parse("127.0.0.1 a.test # note\r\n# unchanged\n127.0.0.2 b.test\n");
        doc.Toggle(doc.Lines[0]);
        doc.Remove(doc.Lines[2]);
        Assert.Equal(new LineChange[] {
            new(false, 1, "127.0.0.1 a.test # note", "\r\n"),
            new(true, 1, "#127.0.0.1 a.test # note", "\r\n"),
            new(false, 3, "127.0.0.2 b.test", "\n")
        }, ChangeReview.Compare(doc));
    }
}
