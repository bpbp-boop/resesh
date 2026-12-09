using System.Text.RegularExpressions;
using Resesh.Core.Models;
using Resesh.Core.Storage;

namespace Resesh.Core.Tests;

public sealed class HighlightsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "sessions-tests-" + Guid.NewGuid());
    private string StorePath => Path.Combine(_dir, "highlights.json");

    private HighlightsStore NewStore()
    {
        var store = new HighlightsStore(StorePath);
        store.Load();
        return store;
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---- defaults ----

    [Fact]
    public void DraftEdits_DoNotChangeLiveStateOrDisk_WhenDiscarded()
    {
        var store = NewStore();
        store.SetEnabled("number", true);
        var saved = File.ReadAllText(StorePath);
        var draft = store.CreateDraft();
        draft.SetEnabled("state-negative", false);
        draft.SaveCustom(new HighlightRule { Id = "draft-only", Name = "Draft", Pattern = "draft" });
        draft.SaveBuiltinOverride(draft.AllRules.First(r => r.Id == "ipv4") with { Color = "#123456" });

        Assert.False(draft.AllRules.First(r => r.Id == "state-negative").Enabled);
        Assert.True(store.AllRules.First(r => r.Id == "state-negative").Enabled);
        Assert.DoesNotContain(store.AllRules, r => r.Id == "draft-only");
        Assert.False(store.IsOverridden("ipv4"));
        Assert.Equal(saved, File.ReadAllText(StorePath));
    }

    [Fact]
    public void CommitDraft_Repeatedly_SavesEachEditOnce_WithoutRevertingOtherWindowEdits()
    {
        var store = NewStore();
        var draft = store.CreateDraft();
        draft.SetEnabled("state-negative", false);
        store.CommitDraft(draft);

        // Another window turns the rule back on; the next commit must not undo that,
        // because this draft's first edit is already saved.
        store.SetEnabled("state-negative", true);
        draft.SaveCustom(new HighlightRule { Id = "second", Name = "Second", Pattern = "second" });
        store.CommitDraft(draft);

        var reloaded = NewStore();
        Assert.True(reloaded.AllRules.First(r => r.Id == "state-negative").Enabled);
        Assert.Contains(reloaded.AllRules, r => r.Id == "second");
    }

    [Fact]
    public void CommitDraft_PersistsAddsDeletesResetsAndToggles_WithoutLosingOtherWindowEdits()
    {
        var store = NewStore();
        store.SaveCustom(new HighlightRule { Id = "remove-me", Name = "Remove", Pattern = "old" });
        store.SaveBuiltinOverride(store.AllRules.First(r => r.Id == "ipv4") with { Color = "#123456" });
        var draft = store.CreateDraft();
        draft.RemoveCustom("remove-me");
        draft.ResetBuiltin("ipv4");
        draft.SetEnabled("state-negative", false);
        draft.SaveCustom(new HighlightRule { Id = "new-rule", Name = "New", Pattern = "new" });
        // A second window changes a different toggle and adds a rule while Settings is open.
        store.SetEnabled("number", true);
        store.SaveCustom(new HighlightRule { Id = "other-window", Name = "Other", Pattern = "other" });

        store.CommitDraft(draft);
        var reloaded = NewStore();
        Assert.False(reloaded.AllRules.First(r => r.Id == "state-negative").Enabled);
        Assert.True(reloaded.AllRules.First(r => r.Id == "number").Enabled);
        Assert.False(reloaded.IsOverridden("ipv4"));
        Assert.DoesNotContain(reloaded.AllRules, r => r.Id == "remove-me");
        Assert.Contains(reloaded.AllRules, r => r.Id == "new-rule");
        Assert.Contains(reloaded.AllRules, r => r.Id == "other-window");
    }

    [Theory]
    [InlineData("enable-builtin")]
    [InlineData("reset-enabled-builtin")]
    [InlineData("enable-custom")]
    [InlineData("add-custom")]
    [InlineData("replace-custom")]
    [InlineData("remove-custom")]
    [InlineData("add-override")]
    [InlineData("replace-override")]
    [InlineData("normalize-override")]
    [InlineData("reset-builtin")]
    [InlineData("merge-backup")]
    [InlineData("commit-draft")]
    public void Mutation_WhenSaveFails_KeepsStateAndLaterPersistsOnlySuccessfulChanges(string mutation)
    {
        var store = NewStore();
        var custom = new HighlightRule { Id = "existing", Name = "Existing", Pattern = "existing" };
        var builtin = BuiltinHighlights.Rules.Single(r => r.Id == "ipv4");
        store.SetEnabled("number", true);
        store.SaveCustom(custom);
        store.SaveBuiltinOverride(builtin with { Color = "#123456" });
        var before = store.ExportBackup();
        var rulesBefore = store.AllRules;
        var primaryBefore = File.ReadAllText(StorePath);
        var backupBefore = File.ReadAllText(StorePath + ".bak");
        var draft = store.CreateDraft();
        draft.SetEnabled("state-negative", false);
        draft.RemoveCustom(custom.Id);
        draft.ResetBuiltin(builtin.Id);
        draft.SaveCustom(new HighlightRule { Id = "draft-only", Name = "Draft", Pattern = "draft" });
        var draftBefore = draft.ExportBackup();
        Exception? error;
        using (new FileStream(StorePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            error = Record.Exception(() =>
            {
                switch (mutation)
                {
                    case "enable-builtin":
                        store.SetEnabled("state-negative", false);
                        break;
                    case "reset-enabled-builtin":
                        store.SetEnabled("number", false);
                        break;
                    case "enable-custom":
                        store.SetEnabled(custom.Id, false);
                        break;
                    case "add-custom":
                        store.SaveCustom(new HighlightRule { Id = "failed", Name = "Failed", Pattern = "failed" });
                        break;
                    case "replace-custom":
                        store.SaveCustom(custom with { Name = "Failed replacement", Pattern = "failed" });
                        break;
                    case "remove-custom":
                        store.RemoveCustom(custom.Id);
                        break;
                    case "add-override":
                        store.SaveBuiltinOverride(BuiltinHighlights.Rules.Single(r => r.Id == "mac") with { Color = "#abcdef" });
                        break;
                    case "replace-override":
                        store.SaveBuiltinOverride(builtin with { Color = "#abcdef" });
                        break;
                    case "normalize-override":
                        store.SaveBuiltinOverride(builtin);
                        break;
                    case "reset-builtin":
                        store.ResetBuiltin(builtin.Id);
                        break;
                    case "merge-backup":
                        store.MergeBackup(new HighlightBackupData
                        {
                            EnabledRules = ["ipv4"],
                            DisabledRules = ["number"],
                            CustomRules = [custom with { Name = "Failed import" },
                                new HighlightRule { Id = "failed", Name = "Failed", Pattern = "failed" }],
                            BuiltinOverrides = [builtin, BuiltinHighlights.Rules.Single(r => r.Id == "mac") with { Color = "#abcdef" }],
                        });
                        break;
                    case "commit-draft":
                        store.CommitDraft(draft);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(mutation));
                }
            });
        }

        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        AssertStateEqual(before, store.ExportBackup());
        Assert.Equal(rulesBefore, store.AllRules);
        AssertStateEqual(draftBefore, draft.ExportBackup());
        Assert.Equal(primaryBefore, File.ReadAllText(StorePath));
        Assert.Equal(backupBefore, File.ReadAllText(StorePath + ".bak"));

        var intended = new HighlightRule { Id = "intended", Name = "Intended", Pattern = "intended" };
        store.SaveCustom(intended);
        var expected = before with { CustomRules = [.. before.CustomRules, intended with { Pack = "custom" }] };
        AssertStateEqual(expected, store.ExportBackup());
        AssertStateEqual(expected, NewStore().ExportBackup());
    }

    [Fact]
    public void CommitDraft_WhenSaveFails_RetryStillCommitsEditsAndPreservesUnrelatedChanges()
    {
        var store = NewStore();
        store.SetEnabled("number", true);
        var draft = store.CreateDraft();
        draft.SetEnabled("state-negative", false);
        draft.SaveCustom(new HighlightRule { Id = "draft-only", Name = "Draft", Pattern = "draft" });
        var before = store.ExportBackup();
        Exception? error;
        using (new FileStream(StorePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            error = Record.Exception(() => store.CommitDraft(draft));

        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        AssertStateEqual(before, store.ExportBackup());
        store.SaveCustom(new HighlightRule { Id = "other-window", Name = "Other", Pattern = "other" });
        store.CommitDraft(draft);

        var reloaded = NewStore();
        Assert.False(reloaded.AllRules.Single(r => r.Id == "state-negative").Enabled);
        Assert.True(reloaded.AllRules.Single(r => r.Id == "number").Enabled);
        Assert.Contains(reloaded.AllRules, r => r.Id == "draft-only");
        Assert.Contains(reloaded.AllRules, r => r.Id == "other-window");

        store.SetEnabled("state-negative", true);
        draft.SaveCustom(new HighlightRule { Id = "next-edit", Name = "Next", Pattern = "next" });
        store.CommitDraft(draft);
        Assert.True(NewStore().AllRules.Single(r => r.Id == "state-negative").Enabled);
    }

    [Fact]
    public void RecoveredBackup_WhenSaveFails_PreservesBackupUntilSuccessfulSave()
    {
        var store = NewStore();
        store.SaveCustom(new HighlightRule { Id = "recovered", Name = "Recovered", Pattern = "recovered" });
        store.SetEnabled("number", true);
        var backupBefore = File.ReadAllText(StorePath + ".bak");
        File.WriteAllText(StorePath, "{ not json");
        store = NewStore();
        Assert.NotNull(store.LoadWarning);
        var before = store.ExportBackup();
        Exception? error;
        using (new FileStream(StorePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            error = Record.Exception(() => store.SetEnabled("state-negative", false));

        Assert.True(error is IOException or UnauthorizedAccessException, error?.ToString());
        AssertStateEqual(before, store.ExportBackup());
        Assert.Equal("{ not json", File.ReadAllText(StorePath));
        Assert.Equal(backupBefore, File.ReadAllText(StorePath + ".bak"));
        store.SetEnabled("number", true);
        Assert.Equal(backupBefore, File.ReadAllText(StorePath + ".bak"));
        Assert.True(NewStore().AllRules.Single(r => r.Id == "state-negative").Enabled);

        var firstSuccessfulSave = File.ReadAllText(StorePath);
        store.SetEnabled("number", false);
        Assert.Equal(firstSuccessfulSave, File.ReadAllText(StorePath + ".bak"));
    }

    private static void AssertStateEqual(HighlightBackupData expected, HighlightBackupData actual)
    {
        Assert.Equal(expected.EnabledRules, actual.EnabledRules);
        Assert.Equal(expected.DisabledRules, actual.DisabledRules);
        Assert.Equal(expected.CustomRules, actual.CustomRules);
        Assert.Equal(expected.BuiltinOverrides, actual.BuiltinOverrides);
    }

    [Fact]
    public void FreshStore_ExposesBuiltinsWithDefaults()
    {
        var store = NewStore();
        Assert.Equal(BuiltinHighlights.Rules.Count, store.AllRules.Count);
        Assert.True(store.AllRules.First(r => r.Id == "state-negative").Enabled);
        Assert.False(store.AllRules.First(r => r.Id == "number").Enabled); // noisy pack off by default
    }

    [Fact]
    public void BuiltinIds_AreUnique()
    {
        Assert.Equal(
            BuiltinHighlights.Rules.Count,
            BuiltinHighlights.Rules.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count());
    }

    // ---- global deltas ----

    [Fact]
    public void SetEnabled_Builtin_PersistsAsDeltaAndReloads()
    {
        var store = NewStore();
        store.SetEnabled("state-negative", false); // default-on -> disabled delta
        store.SetEnabled("number", true);          // default-off -> enabled delta

        var reloaded = NewStore();
        Assert.False(reloaded.AllRules.First(r => r.Id == "state-negative").Enabled);
        Assert.True(reloaded.AllRules.First(r => r.Id == "number").Enabled);
    }

    [Fact]
    public void SetEnabled_BackToDefault_RemovesDelta()
    {
        var store = NewStore();
        store.SetEnabled("ipv4", false);
        store.SetEnabled("ipv4", true); // matches the shipped default again

        var json = File.ReadAllText(StorePath);
        Assert.DoesNotContain("ipv4", json);
    }

    [Fact]
    public void SetEnabled_UnknownId_IsIgnored()
    {
        var store = NewStore();
        store.SetEnabled("no-such-rule", false);
        Assert.False(File.Exists(StorePath)); // nothing changed, nothing saved
    }

    // ---- custom rules ----

    [Fact]
    public void CustomRules_RoundTrip()
    {
        var store = NewStore();
        store.SaveCustom(new HighlightRule
        {
            Id = "custom-1", Name = "VRF names", Pattern = @"\bVRF-\w+\b",
            Color = "#ff00ff", Bold = true, Underline = true, MatchCase = true,
        });

        var reloaded = NewStore();
        var rule = reloaded.AllRules.Single(r => r.Id == "custom-1");
        Assert.Equal("VRF names", rule.Name);
        Assert.Equal("custom", rule.Pack);
        Assert.True(rule.Bold);
        Assert.True(rule.Underline);
        Assert.True(rule.MatchCase);
        Assert.True(rule.Enabled);
        Assert.False(rule.IsBuiltin);
    }

    [Fact]
    public void SaveCustom_SameId_Replaces()
    {
        var store = NewStore();
        store.SaveCustom(new HighlightRule { Id = "custom-1", Name = "old", Pattern = "a" });
        store.SaveCustom(new HighlightRule { Id = "custom-1", Name = "new", Pattern = "b" });
        Assert.Equal("new", store.AllRules.Single(r => r.Id == "custom-1").Name);
    }

    [Fact]
    public void RemoveCustom_Removes()
    {
        var store = NewStore();
        store.SaveCustom(new HighlightRule { Id = "custom-1", Name = "x", Pattern = "x" });
        Assert.True(store.RemoveCustom("custom-1"));
        Assert.False(store.RemoveCustom("custom-1"));
        Assert.DoesNotContain(NewStore().AllRules, r => r.Id == "custom-1");
    }

    [Fact]
    public void SetEnabled_CustomRule_RewritesRule()
    {
        var store = NewStore();
        store.SaveCustom(new HighlightRule { Id = "custom-1", Name = "x", Pattern = "x" });
        store.SetEnabled("custom-1", false);
        Assert.False(NewStore().AllRules.Single(r => r.Id == "custom-1").Enabled);
    }

    // ---- builtin definition overrides ----

    [Fact]
    public void SaveBuiltinOverride_ChangesDefinition_AndReloads()
    {
        var store = NewStore();
        var shipped = BuiltinHighlights.Rules.Single(r => r.Id == "ipv4");
        store.SaveBuiltinOverride(shipped with { Name = "IPs", Color = "#ff0000" });

        var reloaded = NewStore();
        var rule = reloaded.AllRules.Single(r => r.Id == "ipv4");
        Assert.Equal("IPs", rule.Name);
        Assert.Equal("#ff0000", rule.Color);
        Assert.Equal(shipped.Pack, rule.Pack);
        Assert.True(rule.IsBuiltin);
        Assert.True(reloaded.IsOverridden("ipv4"));
        Assert.Equal(BuiltinHighlights.Rules.Count, reloaded.AllRules.Count(r => r.IsBuiltin));
    }

    [Fact]
    public void SaveBuiltinOverride_LeavesEnabledWithTheDeltaSystem()
    {
        var store = NewStore();
        store.SetEnabled("ipv4", false);
        var shipped = BuiltinHighlights.Rules.Single(r => r.Id == "ipv4");
        store.SaveBuiltinOverride(shipped with { Color = "#ff0000", Enabled = true });

        Assert.False(store.AllRules.Single(r => r.Id == "ipv4").Enabled); // delta wins
        store.SetEnabled("ipv4", true);
        var rule = store.AllRules.Single(r => r.Id == "ipv4");
        Assert.True(rule.Enabled);
        Assert.Equal("#ff0000", rule.Color); // override survives the toggle
    }

    [Fact]
    public void SaveBuiltinOverride_MatchingShippedDefault_RemovesOverride()
    {
        var store = NewStore();
        var shipped = BuiltinHighlights.Rules.Single(r => r.Id == "ipv4");
        store.SaveBuiltinOverride(shipped with { Color = "#ff0000" });
        store.SaveBuiltinOverride(shipped); // back to the shipped definition

        Assert.False(store.IsOverridden("ipv4"));
        Assert.DoesNotContain("#ff0000", File.ReadAllText(StorePath));
    }

    [Fact]
    public void ResetBuiltin_RestoresShippedDefinition()
    {
        var store = NewStore();
        var shipped = BuiltinHighlights.Rules.Single(r => r.Id == "mac");
        store.SaveBuiltinOverride(shipped with { Color = "#123456" });

        Assert.True(store.ResetBuiltin("mac"));
        Assert.False(store.ResetBuiltin("mac"));
        Assert.False(store.IsOverridden("mac"));
        Assert.Equal(shipped.Color, NewStore().AllRules.Single(r => r.Id == "mac").Color);
    }

    [Fact]
    public void SaveBuiltinOverride_UnknownId_Throws()
    {
        var store = NewStore();
        Assert.Throws<ArgumentException>(() =>
            store.SaveBuiltinOverride(new HighlightRule { Id = "no-such-rule", Name = "x", Pattern = "x" }));
    }

    [Fact]
    public void BuiltinOverrides_RoundTripThroughBackup()
    {
        var store = NewStore();
        var shipped = BuiltinHighlights.Rules.Single(r => r.Id == "ipv4");
        store.MergeBackup(new HighlightBackupData
        {
            BuiltinOverrides = [shipped with { Color = "#123456" }],
        });
        Assert.Equal("#123456", store.AllRules.Single(r => r.Id == "ipv4").Color);
        Assert.Contains(store.ExportBackup().BuiltinOverrides, r => r.Id == "ipv4");

        // An imported override identical to the shipped definition normalizes away.
        store.MergeBackup(new HighlightBackupData { BuiltinOverrides = [shipped] });
        Assert.False(store.IsOverridden("ipv4"));
    }

    // ---- corrupt file ----

    [Fact]
    public void CorruptFile_FallsBackToDefaults()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(StorePath, "{ not json");
        var store = NewStore();
        Assert.Equal(BuiltinHighlights.Rules.Count, store.AllRules.Count);
    }

    // ---- per-session resolution ----

    [Fact]
    public void ResolveForSession_NoOverrides_ReturnsGloballyEnabled()
    {
        var store = NewStore();
        var resolved = store.ResolveForSession(null);
        Assert.Contains(resolved, r => r.Id == "state-negative");
        Assert.DoesNotContain(resolved, r => r.Id == "number");
    }

    [Fact]
    public void ResolveForSession_DeltasWinOverGlobal()
    {
        var store = NewStore();
        store.SetEnabled("ipv4", false); // globally off now

        var overrides = new TerminalOverrides
        {
            EnabledRules = ["ipv4", "number"],
            DisabledRules = ["state-negative"],
        };
        var resolved = store.ResolveForSession(overrides);

        Assert.Contains(resolved, r => r.Id == "ipv4");            // session re-enables
        Assert.Contains(resolved, r => r.Id == "number");          // session enables default-off
        Assert.DoesNotContain(resolved, r => r.Id == "state-negative"); // session disables
        Assert.Contains(resolved, r => r.Id == "state-positive");  // untouched rules inherit
    }

    [Fact]
    public void OverridesIsEmpty_TracksHighlightDeltas()
    {
        Assert.True(new TerminalOverrides { EnabledRules = [], DisabledRules = [] }.IsEmpty);
        Assert.False(new TerminalOverrides { DisabledRules = ["ipv4"] }.IsEmpty);
    }

    // ---- builtin pattern sanity (compiled with .NET; the page runs the same subset in JS) ----

    private static IEnumerable<string> MatchesOf(string ruleId, string input)
    {
        var rule = BuiltinHighlights.Rules.Single(r => r.Id == ruleId);
        var options = rule.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase;
        return new Regex(rule.Pattern, options, TimeSpan.FromSeconds(1))
            .Matches(input).Select(m => m.Value);
    }

    [Fact]
    public void AllBuiltinPatterns_CompileInDotNet()
    {
        foreach (var rule in BuiltinHighlights.Rules)
            _ = new Regex(rule.Pattern, RegexOptions.None, TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData("iface-cisco", "GigabitEthernet0/0/1 is up", "GigabitEthernet0/0/1")]
    [InlineData("iface-cisco", "int Gi0/0/1.100", "Gi0/0/1.100")]
    [InlineData("iface-cisco", "Port-channel1 Vlan100", "Port-channel1")]
    [InlineData("iface-linux", "inet on eth0 and ens192", "eth0")]
    [InlineData("ipv4", "src 10.1.2.3/24 dst 192.168.0.1", "10.1.2.3/24")]
    [InlineData("ipv6", "addr 2001:db8:0:1::1/64", "2001:db8:0:1::1/64")]
    [InlineData("ipv6", "gateway fe80::1", "fe80::1")]
    [InlineData("mac", "bia 00:1a:2b:3c:4d:5e", "00:1a:2b:3c:4d:5e")]
    [InlineData("mac", "cisco 001a.2b3c.4d5e", "001a.2b3c.4d5e")]
    [InlineData("state-positive", "line protocol is up", "up")]
    [InlineData("state-negative", "administratively down", "down")]
    [InlineData("state-negative", "port is err-disabled", "err-disabled")]
    [InlineData("proto-routing", "router ospf 10", "ospf")]
    [InlineData("services", "sshd[1234]: accepted", "sshd")]
    [InlineData("duration", "uptime is 1w2d3h", "1w2d3h")]
    [InlineData("duration", "elapsed 01:23:45", "01:23:45")]
    public void BuiltinPatterns_MatchExpected(string ruleId, string input, string expected)
    {
        Assert.Contains(expected, MatchesOf(ruleId, input));
    }

    [Theory]
    [InlineData("ipv6", "std::vector and boost::asio")] // C++ scope tokens are not addresses
    [InlineData("ipv6", "log at 12:34:56 today")]       // hh:mm:ss is a duration, not IPv6
    public void BuiltinPatterns_AvoidFalsePositives(string ruleId, string input)
    {
        Assert.Empty(MatchesOf(ruleId, input));
    }

    [Fact]
    public void Changed_IsRaisedByLiveWritesAndCommitsButNeverByADraft()
    {
        var store = NewStore();
        var raised = 0;
        store.Changed += () => raised++;

        store.SetEnabled("number", true);
        Assert.Equal(1, raised);

        var draft = store.CreateDraft();
        var draftRaised = 0;
        draft.Changed += () => draftRaised++;
        draft.SetEnabled("state-negative", false);
        Assert.Equal(0, draftRaised);
        Assert.Equal(1, raised);

        store.CommitDraft(draft);
        Assert.Equal(2, raised);
    }
}
