using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Resesh.Core.Credentials;
using Resesh.Core.Models;
using Resesh.Core.Search;
using Resesh.Core.Storage;

namespace Resesh.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly ViewModelEnvironment _environment;
    private readonly SessionStore _store;
    private readonly IdentityStore? _identities;
    private readonly ICredentialService _credentials;
    private readonly IMainWindowServices? _services;

    private readonly SessionTreeProjection _tree;
    private string _searchText = "";
    private TabGroupViewModel? _focusedGroup;

    public ObservableCollection<TreeNodeViewModel> RootNodes => _tree.RootNodes;

    /// <summary>All tab groups in visual traversal order.</summary>
    public ObservableCollection<TabGroupViewModel> Groups { get; }

    /// <summary>Tab groups of the window's other open workspaces. Their tabs stay connected
    /// and belong to this window, but they are not laid out until their workspace is shown.</summary>
    public ObservableCollection<TabGroupViewModel> BackgroundGroups { get; }

    /// <summary>Raised when a property of any tab in the window changes.</summary>
    public event Action<TabViewModel, string?>? TabChanged;

    public MainViewModel(
        SessionStore store,
        ICredentialService credentials,
        ViewModelEnvironment environment,
        IMainWindowServices? services = null,
        IdentityStore? identities = null)
    {
        _environment = environment;
        _store = store;
        _tree = new SessionTreeProjection(store);
        _identities = identities;
        _credentials = credentials;
        _services = services;
        Groups = new GroupCollection(this, background: false);
        BackgroundGroups = new GroupCollection(this, background: true);
        TreeSelection = new((node, selected) => node.IsSelected = selected);
        var initial = new TabGroupViewModel();
        Groups.Add(initial);
        _focusedGroup = initial;
        RebuildTree();
        Commands = new AppCommandCatalog(this);
        _store.Changed += Store_Changed;
        if (_identities is not null)
            _identities.Changed += Store_Changed;
    }

    /// <summary>Stops following the stores. The window calls this when it closes.</summary>
    public void Dispose()
    {
        _store.Changed -= Store_Changed;
        if (_identities is not null)
            _identities.Changed -= Store_Changed;
    }

    // Every saved change reaches every window, whoever made it: a dialog, another window,
    // a connect prompt or an import. The tree, tabs and Recent re-read the store here. An
    // identity's username shows in tabs and the tree without any session changing.
    private void Store_Changed() => _environment.RunOnUiThread(RefreshSessions);

    /// <summary>The window that carries out commands. Only commands need it.</summary>
    private IMainWindowServices Services =>
        _services ?? throw new InvalidOperationException("This view model has no window services.");

    /// <summary>Window state the palette reads for titles such as Show/Hide.</summary>
    internal IMainWindowServices WindowServices => Services;

    /// <summary>Every command with its palette text and shortcut, for the palette and keys.</summary>
    public AppCommandCatalog Commands { get; }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
                RebuildTree();
        }
    }

    public bool IsSearching => !string.IsNullOrWhiteSpace(_searchText);

    public bool IsFiltering => IsSearching;

    /// <summary>How many sessions the unfiltered tree shows. Every count the user reads (the
    /// status bar, the filter summary, the empty tree) uses this one, so hidden built-in
    /// profiles are never counted in one place and not another.</summary>
    /// <summary>Counted when the tree is built from the store, which every store change does.
    /// The status bar reads it on every tab title change, and the store copies each session.</summary>
    public int TotalSessionCount => _tree.TotalSessionCount;

    public int MatchCount => _tree.MatchCount;

    public string MatchSummary => MatchCount == 0
        ? "No matching sessions"
        : $"{MatchCount} of {TotalSessionCount} sessions";

    /// <summary>The group that receives sessions opened from the tree (last-focused).</summary>
    public TabGroupViewModel FocusedGroup
    {
        get => _focusedGroup ?? throw new InvalidOperationException("The window has no shown group.");
        set
        {
            if (value is null || !Groups.Contains(value))
                throw new ArgumentException("The focused group must be shown in this window.", nameof(value));
            if (SetProperty(ref _focusedGroup, value))
            {
                OnPropertyChanged(nameof(StatusText));
                OnActiveTabStateChanged();
                SyncGroupFocus();
            }
        }
    }

    /// <summary>Pushes group focus onto every tab: only the focused group's selected tab
    /// renders as "active" in split view. Call after moving tabs between groups (the
    /// FocusedGroup setter no-ops when the target group was already focused).</summary>
    public void SyncGroupFocus()
    {
        foreach (var group in Groups)
        {
            foreach (var tab in group.Tabs)
                tab.IsGroupFocused = group == _focusedGroup;
        }
    }

    public bool IsSplit => Groups.Count > 1;

    private bool _isZoomed;

    /// <summary>One tab fills the window while the split layout waits to come back.</summary>
    public bool IsZoomed
    {
        get => _isZoomed;
        set
        {
            if (SetProperty(ref _isZoomed, value))
                OnGroupsChanged();
        }
    }

    public void OnGroupsChanged()
    {
        OnPropertyChanged(nameof(IsSplit));
        OnPropertyChanged(nameof(ZoomTabTitle));
        OnPropertyChanged(nameof(StatusText));
        OnActiveTabStateChanged();
    }

    /// <summary>The focused group's selected tab — what the status bar describes.</summary>
    public TabViewModel? ActiveTab => _focusedGroup?.SelectedTab;

    /// <summary>The active tab's session theme override, if any. The focused pane's border
    /// takes this theme so a session such as production is flagged where keystrokes go.</summary>
    public string? ActiveSessionTheme => ActiveTab?.Session.Overrides?.Theme;

    /// <summary>The active tab's colour tag, if any. The focused pane is framed in it, so a
    /// tagged session is flagged where keystrokes go even when it shares the app theme.</summary>
    public string? ActiveColorTag => ActiveTab?.Session.ColorTag;

    public void NotifyActiveTabChanged()
    {
        OnPropertyChanged(nameof(StatusText));
        OnActiveTabStateChanged();
    }

    public string StatusText
    {
        get
        {
            var baseText = $"{TotalSessionCount} sessions";
            var tab = ActiveTab;
            if (tab is null)
                return baseText;
            if (tab.IsAppPage)
                return $"{baseText}  •  {tab.Header} — {tab.StateText}";
            var status = $"{baseText}  •  {tab.Header} — {tab.Endpoint} • {tab.StateText}";
            return tab.ConnectionSummary.Length > 0 ? $"{status} • {tab.ConnectionSummary}" : status;
        }
    }

    /// <summary>The status bar's tooltip: the active tab's connection details while it is
    /// connected, otherwise none.</summary>
    public string? StatusDetails => ActiveTab is { AcceptsCommands: true, ConnectionDetails.Length: > 0 } tab
        ? tab.ConnectionDetails
        : null;

    // Every change to the status text can change its tooltip too.
    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName == nameof(StatusText))
            base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(StatusDetails)));
    }

    public IReadOnlyList<string> FolderPathsForPicker => _store.Folders;

    public IReadOnlyList<string> LocalFolderPathsForPicker => _store.FoldersOf(SessionKind.Local);

    /// <summary>Built-in local profiles whose shell is not installed right now are hidden
    /// everywhere (tree, search, quick connect) but never deleted.</summary>
    private bool IsVisible(Session session) => _environment.IsSessionVisible(session);

    public IEnumerable<Session> VisibleSessions => _store.Sessions.Where(IsVisible);

    public IReadOnlyList<Session> RankedMatches(string query) => SessionSearch.Rank(VisibleSessions, query);

    // ---- Tabs / groups ----

    /// <summary>Every tab the window owns, in every open workspace.</summary>
    public IEnumerable<TabViewModel> AllTabs => Groups.Concat(BackgroundGroups).SelectMany(g => g.Tabs);

    /// <summary>The tabs of the workspace the window is showing.</summary>
    public IEnumerable<TabViewModel> ShownTabs => Groups.SelectMany(g => g.Tabs);

    public bool IsBackgroundGroup(TabGroupViewModel group) => BackgroundGroups.Contains(group);

    /// <summary>This window's tabs as one indicator, for its taskbar button.</summary>
    public TerminalProgress Progress => TerminalProgress.Combine(AllTabs.Select(tab => tab.Progress));

    /// <summary>The tab already hosting this app page, so opening it again reuses the tab.</summary>
    public TabViewModel? FindAppPage(AppPage page) => AllTabs.FirstOrDefault(tab => tab.Page == page);

    public TabGroupViewModel GroupOf(TabViewModel tab) =>
        Groups.Concat(BackgroundGroups).First(g => g.Tabs.Contains(tab));

    /// <summary>Creates a tab in the given group (or the focused one) and selects it.</summary>
    public TabViewModel Connect(Session session, TabGroupViewModel? group = null, TabViewModel? insertAfter = null)
    {
        group ??= insertAfter is null ? FocusedGroup : GroupOf(insertAfter);
        var insertionIndex = group.Tabs.Count;
        if (insertAfter is not null)
        {
            var sourceIndex = group.Tabs.IndexOf(insertAfter);
            if (sourceIndex < 0)
                throw new ArgumentException("The source tab must belong to the target group.", nameof(insertAfter));
            // Clones are unpinned, so they must follow the complete pinned prefix.
            insertionIndex = Math.Max(sourceIndex + 1, group.Tabs.Count(t => t.IsPinned));
        }
        var tab = new TabViewModel(session, _environment);
        AttachTab(tab, group, insertionIndex);
        return tab;
    }

    /// <summary>Attaches a live tab that was detached from another window.</summary>
    public void AttachTab(TabViewModel tab, TabGroupViewModel group, int index)
    {
        if (group.Window != this)
            throw new ArgumentException("The target group must belong to this window.", nameof(group));
        group.Tabs.Insert(Math.Clamp(index, 0, group.Tabs.Count), tab);
        group.SelectedTab = tab;
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(Progress));
        OnActiveTabStateChanged();
    }

    /// <summary>Detaches a live tab without disposing its terminal session.</summary>
    public TabGroupViewModel DetachTab(TabViewModel tab)
    {
        var group = GroupOf(tab);
        group.RemoveTab(tab);
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(Progress));
        OnActiveTabStateChanged();
        return group;
    }

    private void Tab_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TabViewModel.State) or nameof(TabViewModel.ConnectionSummary)
            or nameof(TabViewModel.ConnectionDetails) or nameof(TabViewModel.Header) or nameof(TabViewModel.IsLocked))
        {
            OnPropertyChanged(nameof(StatusText));
        }
        else if (e.PropertyName == nameof(TabViewModel.Progress))
        {
            OnPropertyChanged(nameof(Progress));
        }
        if (sender is TabViewModel changed)
            TabChanged?.Invoke(changed, e.PropertyName);

        // Tab commands target the active tab by default, so its state decides what they allow.
        if (e.PropertyName is nameof(TabViewModel.State) or nameof(TabViewModel.IsLocked)
            or nameof(TabViewModel.IsPinned) or nameof(TabViewModel.IsPlayback)
            or nameof(TabViewModel.View) or nameof(TabViewModel.CanNotifyCommandCompletion))
        {
            OnActiveTabStateChanged();
        }
    }

    /// <summary>Applies a Rename prompt's answer, trimmed. The prompt starts from the shown
    /// header, so accepting it unchanged (or empty, or cancelled) changes nothing: setting the
    /// override then would freeze a header that otherwise follows the session's name.</summary>
    public static void RenameTab(TabViewModel tab, string? title)
    {
        title = title?.Trim();
        if (string.IsNullOrEmpty(title) || title == tab.Header)
            return;
        tab.TitleOverride = title;
    }

    public void CloseAllTabs()
    {
        foreach (var group in Groups.Concat(BackgroundGroups))
        {
            foreach (var tab in group.Tabs.ToList())
            {
                Resesh.Core.Backend.CleanupActions.Run(_environment.ReportError,
                    () => (tab.View as IDisposable)?.Dispose());
                tab.View = null;
            }
            group.Tabs.Clear();
            group.SelectedTab = null;
        }
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(Progress));
        OnActiveTabStateChanged();
    }

    // ---- Session CRUD ----
    // Each change is one store write. The tree, tabs and Recent of every window follow it
    // through the store's Changed event (RefreshSessions), not through these methods.

    public void AddSession(Session session, string? password)
    {
        _store.Add(session);
        if (!string.IsNullOrEmpty(password))
            _credentials.Write(session.Id, password);
    }

    public void UpdateSession(Session session, string? password)
    {
        var previous = _store.Find(session.Id);
        _store.Update(session);
        if (!string.IsNullOrEmpty(password))
            _credentials.Write(session.Id, password);
        else if (UsesOwnPassword(previous) && !UsesOwnPassword(session))
            _credentials.Delete(session.Id);
    }

    /// <summary>Saves a login chosen at a connect prompt. Only the login fields come from
    /// <paramref name="login"/>, which is the tab's copy of the session; everything else is
    /// the saved record, so a copy taken before other edits cannot write them back.</summary>
    public void UpdateLogin(Session login, string? password)
    {
        if (_store.Find(login.Id) is not { } current)
            return;
        UpdateSession(current with
        {
            Username = login.Username,
            AuthMethod = login.AuthMethod,
            PrivateKeyId = login.PrivateKeyId,
            PrivateKeyPath = login.PrivateKeyPath,
            IdentityId = login.IdentityId,
            InheritLogin = login.InheritLogin,
        }, password);
    }

    private static bool UsesOwnPassword(Session? session) => session?.UsesOwnPassword == true;

    public void DeleteSession(Session session)
    {
        _store.Remove(session.Id);
        ForgetDeleted([session.Id]);
    }

    public void MoveSessionsToFolder(IEnumerable<Guid> sessionIds, string folderPath) =>
        _store.MoveToFolder(sessionIds, folderPath);

    /// <summary>Cleans up after deleted sessions: their saved passwords, and their tabs in
    /// saved workspaces. Every delete path ends here.</summary>
    private void ForgetDeleted(IReadOnlyCollection<Guid> sessionIds)
    {
        foreach (var id in sessionIds)
        {
            _credentials.Delete(id);
            _credentials.DeleteProxy(id);
        }
        if (sessionIds.Count > 0)
            _environment.SessionsDeleted(sessionIds);
    }

    /// <summary>The saved record of a session shown somewhere as a copy (a tree node, a
    /// Recent entry), or null once it is deleted or hidden. Actions read this at the moment
    /// they run, so they never act on details that changed since the copy was taken.</summary>
    public Session? CurrentSession(Guid id) =>
        _store.Find(id) is { } session && IsVisible(session) ? session : null;

    // ---- Bulk session changes (Settings > Sessions): one store write per action ----

    /// <summary>Saves already-edited sessions. A session that stops using its own password
    /// loses the stored copy, as it does when edited one at a time.</summary>
    public void UpdateSessions(IReadOnlyList<Session> sessions)
    {
        if (sessions.Count == 0)
            return;
        var dropsPassword = sessions
            .Where(session => UsesOwnPassword(_store.Find(session.Id)) && !UsesOwnPassword(session))
            .ToList();
        _store.UpdateMany(sessions);
        foreach (var session in dropsPassword)
            _credentials.Delete(session.Id);
    }

    /// <summary>Applies a bulk edit to the saved records of these sessions, not to copies a
    /// table showed earlier, so a change made meanwhile (in another window, say) is kept.
    /// Returns the sessions the edit changed.</summary>
    public IReadOnlyList<Session> EditSessions(IEnumerable<Guid> sessionIds, SessionBulkEdit edit)
    {
        var changed = edit.ApplyTo(sessionIds.Distinct().Select(_store.Find).OfType<Session>().ToList());
        UpdateSessions(changed);
        return changed;
    }

    public void DeleteSessions(IEnumerable<Session> sessions) =>
        ForgetDeleted(_store.RemoveMany(sessions.Select(session => session.Id)).Select(removed => removed.Id).ToList());

    /// <summary>Copies the sessions beside the originals, saved passwords included. Copies
    /// are made from the saved records, not from the copies passed in.</summary>
    public IReadOnlyList<Session> DuplicateSessions(IEnumerable<Session> sessions)
    {
        var sources = sessions.Select(session => _store.Find(session.Id)).OfType<Session>().ToList();
        var copies = SessionDuplicator.Duplicate(sources, _store.Sessions);
        _store.AddMany(copies.Select(pair => pair.Copy));
        foreach (var (source, copy) in copies)
        {
            if (source.Proxy is not null && _credentials.ReadProxy(source.Id) is { Length: > 0 } proxyPassword)
                _credentials.WriteProxy(copy.Id, proxyPassword);
            if (UsesOwnPassword(source) && _credentials.Read(source.Id) is { Length: > 0 } password)
                _credentials.Write(copy.Id, password);
        }
        return copies.Select(pair => pair.Copy).ToList();
    }

    // ---- Folder CRUD (SSH and Local folders are separate namespaces) ----

    public void CreateFolder(string path, SessionKind kind = SessionKind.Ssh)
    {
        path = FolderPaths.Normalize(path);
        if (path.Length == 0 || _store.FoldersOf(kind).Contains(path, StringComparer.OrdinalIgnoreCase))
            return;

        _store.CreateFolder(path, kind);
    }

    public void RenameFolder(string oldPath, string newPath, SessionKind kind = SessionKind.Ssh) =>
        _tree.RenameFolder(oldPath, newPath, kind);

    /// <summary>The number of sessions deleting this folder removes: the store's own answer,
    /// so telnet and serial sessions in the folder are counted too.</summary>
    public int CountSessionsUnder(string folderPath, SessionKind kind = SessionKind.Ssh) =>
        _store.SessionsInFolder(folderPath, kind).Count;

    public void DeleteFolder(string path, SessionKind kind = SessionKind.Ssh)
    {
        var removed = _store.DeleteFolder(path, kind);
        _tree.ForgetFolder(path, kind);
        ForgetDeleted(removed.Select(session => session.Id).ToList());
    }

    /// <summary>Deletes folders and sessions in one store write, so a failed save deletes
    /// none of them rather than the ones before the failure.</summary>
    public void DeleteFoldersAndSessions(IReadOnlyList<(string Path, SessionKind Kind)> folders, IEnumerable<Guid> sessionIds)
    {
        var removed = _store.DeleteMany(folders, sessionIds);
        foreach (var (path, kind) in folders)
        {
            _tree.ForgetFolder(path, kind);
        }
        ForgetDeleted(removed.Select(session => session.Id).ToList());
    }

    /// <summary>Brings the window up to date with the store: tabs take their session's
    /// saved record, the tree is patched in place or rebuilt,
    /// and Recent is re-read.</summary>
    public void RefreshSessions()
    {
        foreach (var tab in AllTabs)
        {
            if (_store.Find(tab.Session.Id) is { } session && !SessionMerge.SameValue(session, tab.Session))
            {
                tab.Session = session;
                // Appearance overrides take effect immediately; connection fields apply on next connect.
                _environment.ApplySessionSettings(tab);
            }
            else
            {
                // A folder identity can change the login without changing the session record.
                tab.NotifyLoginChanged();
            }
        }
        if (_tree.Refresh(VisibleSessions.ToList()))
            NotifyTreeRebuilt();
        OnPropertyChanged(nameof(ActiveSessionTheme));
        OnPropertyChanged(nameof(ActiveColorTag));
        OnPropertyChanged(nameof(StatusText)); // the session count, and the login in the endpoint
        OnActiveTabStateChanged();
        RefreshRecentSessions();
    }

    public bool IsInTree(TreeNodeViewModel node) => _tree.IsInTree(node);
    public void NoteExpansion(TreeNodeViewModel node, bool expanded) => _tree.NoteExpansion(node, expanded);
    public void SetExpansionUnder(TreeNodeViewModel node, bool expanded) => _tree.SetExpansionUnder(node, expanded);
    public void SetExpansionAll(bool expanded) => _tree.SetExpansionAll(expanded);

    /// <summary>Raised after the tree collections are repopulated so the view can re-apply expansion.</summary>
    public event Action? TreeRebuilt;

    public void RebuildTree()
    {
        _tree.Rebuild(VisibleSessions.ToList(), _searchText);
        NotifyTreeRebuilt();
    }

    private void NotifyTreeRebuilt()
    {
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsSearching));
        OnPropertyChanged(nameof(IsFiltering));
        OnPropertyChanged(nameof(MatchCount));
        OnPropertyChanged(nameof(MatchSummary));
        TreeRebuilt?.Invoke();
    }
}
