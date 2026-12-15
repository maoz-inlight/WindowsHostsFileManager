using HostsManager.Core;

namespace HostsManager.Tests;

public class EnvironmentSwitchTests
{
    private static HostsDocument Parse(string text) => HostsFileParser.Parse(text, FileFormat.Default);

    [Fact]
    public void ProfileSwitchOnlyTouchesCheckedGroups()
    {
        var doc = Parse("127.0.0.1 api.test\n#10.0.0.1 api.test\n127.0.0.1 other.test\n::1 localhost\n");
        var rows = doc.Entries.ToArray();
        doc.AssignGroup([rows[0]], "Local");
        doc.AssignGroup([rows[1]], "Stage");
        doc.AssignGroup([rows[2]], "Independent");
        var scope = new[] { "Local", "Stage" };
        var plan = EnvironmentSwitch.Plan(doc, scope, "Stage");
        Assert.Equal(2, plan.Length);
        Assert.True(rows[0].IsEnabled);
        EnvironmentSwitch.Apply(doc, plan);
        Assert.Empty(doc.FindShadowedEntries());
        Assert.False(rows[0].IsEnabled);
        Assert.True(rows[1].IsEnabled);
        Assert.Empty(EnvironmentSwitch.Plan(doc, scope, "Stage"));
        EnvironmentSwitch.Apply(doc, EnvironmentSwitch.Plan(doc, scope, null));
        Assert.False(rows[1].IsEnabled);
        Assert.True(rows[2].IsEnabled);
        Assert.True(rows[3].IsEnabled);
        HostsFileVerifier.Verify(doc, doc.Render());
    }

    [Fact]
    public void InvalidOrOutdatedPlanLeavesFileAlone()
    {
        var doc = Parse("127.0.0.1 api.test\n");
        Assert.Throws<ArgumentException>(() => EnvironmentSwitch.Plan(doc, ["Local"], "Stage"));
        Assert.Throws<InvalidOperationException>(() => EnvironmentSwitch.Apply(doc, [new(doc.Lines[0], true)]));
        Assert.False(doc.IsDirty);
    }

    [Fact]
    public void RecoveryRestoresOriginalPrefixesAndLineEndings()
    {
        var doc = Parse("#  127.0.0.1 api.test # note\r\n#::1 other.test");
        var until = DateTimeOffset.UtcNow.AddMinutes(15);
        var session = TemporarySession.Start(doc, doc.Entries, until);
        Assert.False(session.Due(until.AddSeconds(-1)));
        Assert.True(session.Due(until));
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            session.Store(path);
            var loaded = Parse(doc.Render());
            Assert.All(loaded.Entries, line => Assert.True(line.IsEnabled));
            TemporarySession.Read(path)!.End(loaded);
            Assert.Equal(doc.OriginalText, loaded.Render());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void EditedFileIsNeverOverwrittenOnRecovery()
    {
        var doc = Parse("#127.0.0.1 api.test\n");
        var session = TemporarySession.Start(doc, doc.Entries, null);
        Assert.False(session.Due(DateTimeOffset.MaxValue));
        var changed = Parse(doc.Render() + "# outside edit\n");
        Assert.Throws<InvalidOperationException>(() => session.End(changed));
        Assert.False(changed.IsDirty);
    }

    [Fact]
    public void RejectedSelectionIsAtomic()
    {
        var doc = Parse("#127.0.0.1 api.test\n::1 localhost\n");
        Assert.Throws<InvalidOperationException>(() => TemporarySession.Start(doc, doc.Entries, null));
        Assert.False(doc.IsDirty);
    }
}
