using System.Text;
using HostsManager.Core;

namespace HostsManager.Tests;

public class MappingReliabilityTests
{
    private static HostsDocument Parse(string text) => HostsFileParser.Parse(text, FileFormat.Default);

    [Fact]
    public void DeletionsCountOnceAndCommitResetsTheBaseline()
    {
        var doc = Parse("127.0.0.1 a.test\r\n127.0.0.1 b.test\r\ninvalid line\r\n");
        doc.Toggle(doc.Lines[0]);
        doc.Remove(doc.Lines[0]);
        Assert.Equal(1, doc.ModifiedCount);
        doc.Remove(doc.UnparseableLines.Single());
        Assert.Equal(2, doc.ModifiedCount);
        doc.Commit();
        Assert.Equal(0, doc.ModifiedCount);
        var added = doc.AddEntry("127.0.0.1", ["c.test"], null);
        doc.Remove(added);
        Assert.Equal(0, doc.ModifiedCount);
    }

    [Fact]
    public void GroupChangesCountMappingsWithoutCountingDelimiters()
    {
        var doc = Parse("127.0.0.1 a.test\r\n127.0.0.1 b.test\r\n");
        doc.AssignGroup(doc.Entries, "Demo");
        Assert.Equal(2, doc.ModifiedCount);
        doc.Commit();
        doc.Remove(doc.Entries.First());
        Assert.Equal(1, doc.ModifiedCount);
    }

    [Fact]
    public void ShorterImportsCountRemovedRowsAndKeepIdenticalRowsClean()
    {
        var doc = Parse("127.0.0.1 a.test\r\n127.0.0.1 b.test\r\n127.0.0.1 c.test\r\n");
        var imported = HostsImportReader.Parse(Encoding.UTF8.GetBytes("127.0.0.1 a.test\r\n"));
        doc.ReplaceUserEntries(imported.Entries);
        Assert.False(doc.Entries.Single().IsModified);
        Assert.Equal(2, doc.ModifiedCount);
    }

    [Fact]
    public void LeadingDisabledMappingsSurviveSaveAndReload()
    {
        var doc = Parse("# Local development\r\n#127.0.0.1 a.test\r\n#127.0.0.1 b.test\r\n127.0.0.1 c.test\r\n\r\n");
        doc.Toggle(doc.Entries.Last());
        var loaded = Parse(doc.Render());
        Assert.Equal(3, loaded.Entries.Count());
        Assert.All(loaded.Entries, line => Assert.False(line.IsEnabled));
        HostsFileVerifier.Verify(loaded, loaded.Render());
    }

    [Fact]
    public void UserMappingDirectlyAfterWindowsExamplesIsVisible()
    {
        var doc = Parse("# Microsoft Corp.\n# For example:\n# 102.54.94.97 rhino.acme.com\n# 38.25.63.10 x.acme.com\n#127.0.0.1 my.test\n\n");
        Assert.Equal("my.test", doc.Entries.Single().PrimaryHostname);
    }

    [Fact]
    public void DualStackNamesAreIndependentAndEveryAliasIsChecked()
    {
        var doc = Parse("127.0.0.1 localhost\n::1 localhost\n127.0.0.2 LOCALHOST. api.test\n127.0.0.3 api.test\n::2 api.test\n::3 API.test\n");
        Assert.Equal(new[] { 3, 4, 6 }, doc.FindShadowedEntries().Select(line => line.LineNumber));
    }
}
