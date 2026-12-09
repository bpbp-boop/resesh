using CsCheck;
using Resesh.App.ViewModels;
using Resesh.Core.Credentials;
using Resesh.Core.Models;
using Resesh.Core.Storage;

namespace Resesh.AppLogic.Tests;

/// <summary>
/// Stateful CsCheck model test for MainViewModel group ownership, background parking,
/// tab transfers, and focus-flag consistency.
/// </summary>
public sealed class GroupOwnershipPropertyTests
{
    private enum Op
    {
        AddGroup,
        RemoveGroup,
        ParkGroup,
        UnparkGroup,
        AddTab,
        RemoveTab,
        MoveTab,
        FocusGroup,
        SelectTab,
    }

    [Fact]
    public void MainViewModel_PreservesGroupTabAndFocusInvariantsAcrossRandomSequences()
    {
        var dir = Directory.CreateTempSubdirectory("vm-prop-tests").FullName;
        try
        {
            var sessions = new SessionStore(Path.Combine(dir, "sessions.json"));
            var env = new ViewModelEnvironment
            {
                CurrentTheme = () => "dark",
                ResolveTheme = theme => theme,
                ShowAgentIcons = () => true,
                IsSessionVisible = _ => true,
                ApplySessionSettings = _ => { },
                ReportError = exception => throw exception,
                RecentSessionIds = () => [],
                SaveRecentSessionIds = _ => { },
                RecordingDirectory = () => dir,
            };

            Gen.Select(Gen.Enum<Op>(), Gen.Int[0, 50], Gen.Int[0, 50]).Array[1, 35].Sample(ops =>
            {
                var vm = new MainViewModel(sessions, new Credentials(), env, new FakeMainWindowServices());
                var nextTab = 1;

                foreach (var (op, a, b) in ops)
                {
                    switch (op)
                    {
                        case Op.AddGroup when vm.Groups.Count < 5:
                            vm.Groups.Add(new TabGroupViewModel());
                            break;

                        case Op.RemoveGroup when vm.Groups.Count > 1:
                            vm.Groups.RemoveAt(a % vm.Groups.Count);
                            break;

                        case Op.ParkGroup when vm.Groups.Count > 1:
                        {
                            var group = vm.Groups[a % vm.Groups.Count];
                            vm.Groups.Remove(group);
                            vm.BackgroundGroups.Add(group);
                            break;
                        }

                        case Op.UnparkGroup when vm.BackgroundGroups.Count > 0:
                        {
                            var group = vm.BackgroundGroups[a % vm.BackgroundGroups.Count];
                            vm.BackgroundGroups.Remove(group);
                            vm.Groups.Add(group);
                            break;
                        }

                        case Op.AddTab:
                        {
                            var target = vm.Groups[a % vm.Groups.Count];
                            var tab = new TabViewModel(
                                new Session { Name = $"t{nextTab++}", Host = "10.0.0.1", Username = "ops" },
                                env);
                            target.Tabs.Add(tab);
                            break;
                        }

                        case Op.RemoveTab:
                        {
                            var target = vm.Groups[a % vm.Groups.Count];
                            if (target.Tabs.Count > 0)
                                target.RemoveTab(target.Tabs[b % target.Tabs.Count]);
                            break;
                        }

                        case Op.MoveTab when vm.Groups.Count > 1:
                        {
                            var source = vm.Groups[a % vm.Groups.Count];
                            var dest = vm.Groups[(a + 1 + (b % (vm.Groups.Count - 1))) % vm.Groups.Count];
                            if (source.Tabs.Count > 0)
                            {
                                var tab = source.Tabs[b % source.Tabs.Count];
                                source.RemoveTab(tab);
                                dest.Tabs.Add(tab);
                            }
                            break;
                        }

                        case Op.FocusGroup:
                            vm.FocusedGroup = vm.Groups[a % vm.Groups.Count];
                            break;

                        case Op.SelectTab:
                        {
                            var target = vm.Groups[a % vm.Groups.Count];
                            if (target.Tabs.Count > 0)
                                target.SelectedTab = target.Tabs[b % target.Tabs.Count];
                            break;
                        }
                    }

                    AssertInvariants(vm);
                }
            }, iter: 150);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private static void AssertInvariants(MainViewModel vm)
    {
        Assert.NotEmpty(vm.Groups);
        Assert.Contains(vm.FocusedGroup, vm.Groups);
        Assert.DoesNotContain(vm.FocusedGroup, vm.BackgroundGroups);
        Assert.Same(vm.FocusedGroup.SelectedTab, vm.ActiveTab);

        var shownSet = new HashSet<TabGroupViewModel>(vm.Groups, ReferenceEqualityComparer.Instance);
        Assert.Equal(vm.Groups.Count, shownSet.Count);
        foreach (var bg in vm.BackgroundGroups)
            Assert.DoesNotContain(bg, shownSet);

        var seenTabs = new HashSet<TabViewModel>(ReferenceEqualityComparer.Instance);
        foreach (var group in vm.Groups)
        {
            Assert.Same(vm, group.Window);
            var isFocused = ReferenceEquals(group, vm.FocusedGroup);
            foreach (var tab in group.Tabs)
            {
                Assert.True(seenTabs.Add(tab), "Tab belongs to more than one group.");
                Assert.Same(group, tab.Group);
                Assert.Equal(isFocused, tab.IsGroupFocused);
            }
        }

        foreach (var group in vm.BackgroundGroups)
        {
            Assert.Same(vm, group.Window);
            foreach (var tab in group.Tabs)
            {
                Assert.True(seenTabs.Add(tab), "Tab belongs to both shown and background groups.");
                Assert.Same(group, tab.Group);
                Assert.False(tab.IsGroupFocused);
            }
        }
    }

    private sealed class Credentials : ICredentialService
    {
        public string? Read(Guid sessionId) => null;
        public void Write(Guid sessionId, string secret) { }
        public void Delete(Guid sessionId) { }
    }
}
