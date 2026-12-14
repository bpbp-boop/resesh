using System.Collections.ObjectModel;
using Resesh.Core.Models;
using Resesh.Core.Search;
using Resesh.Core.Storage;

namespace Resesh.App.ViewModels;

/// <summary>Maintains one window's visible session tree. Reuse the bound nodes across
/// store edits, but keep expansion during searches independent of normal browsing.</summary>
internal sealed class SessionTreeProjection(SessionStore store)
{
    private string _searchText = "";
    private bool IsSearching => !string.IsNullOrWhiteSpace(_searchText);
    public ObservableCollection<TreeNodeViewModel> RootNodes { get; } = [];
    public int TotalSessionCount { get; private set; }
    public int MatchCount { get; private set; }

    // Folder expansion is keyed by TreeNodeViewModel.ExpansionKey (path, with a reserved
    // prefix for the Local scope) so it survives tree rebuilds. Default: expanded.
    private readonly Dictionary<string, bool> _expansion = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, bool> _filterExpansion = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, TreeNodeViewModel> _sessionNodes = [];
    private readonly Dictionary<string, TreeNodeViewModel> _folderNodes = new(StringComparer.Ordinal);

    private static string ExpansionKeyFor(string folderPath, SessionKind kind) =>
        kind == SessionKind.Local ? "\u0000local\u0000" + folderPath : folderPath;

    public void RenameFolder(string oldPath, string newPath, SessionKind kind = SessionKind.Ssh)
    {
        // The save rebuilds the tree, so the expansion of the folder and the folders beneath
        // it moves first, and moves back if the save fails.
        var expansion = new Dictionary<string, bool>(_expansion, _expansion.Comparer);
        var filterExpansion = new Dictionary<string, bool>(_filterExpansion, _filterExpansion.Comparer);
        MoveExpansion(_expansion, oldPath, newPath, kind);
        MoveExpansion(_filterExpansion, oldPath, newPath, kind);
        try
        {
            store.RenameFolder(oldPath, newPath, kind);
        }
        catch
        {
            Restore(_expansion, expansion);
            Restore(_filterExpansion, filterExpansion);
            throw;
        }

        static void Restore(Dictionary<string, bool> target, Dictionary<string, bool> saved)
        {
            target.Clear();
            foreach (var (key, value) in saved)
                target[key] = value;
        }
    }

    public void ForgetFolder(string path, SessionKind kind)
    {
        ForgetExpansion(_expansion, path, kind);
        ForgetExpansion(_filterExpansion, path, kind);
    }

    /// <summary>Moves the expansion state of a folder and every folder beneath it to their new paths.</summary>
    private static void MoveExpansion(Dictionary<string, bool> expansion, string oldPath, string newPath, SessionKind kind)
    {
        oldPath = FolderPaths.Normalize(oldPath);
        newPath = FolderPaths.Normalize(newPath);
        if (oldPath.Length == 0 || newPath.Length == 0)
            return;
        var moved = FolderKeys(expansion, kind)
            .Select(item => (item.Key, Path: FolderPaths.Reparent(item.Path, oldPath, newPath)))
            .Where(item => item.Path is not null)
            .Select(item => (item.Key, NewKey: ExpansionKeyFor(item.Path!, kind), Expanded: expansion[item.Key]))
            .ToList();
        foreach (var (key, _, _) in moved)
            expansion.Remove(key);
        foreach (var (_, newKey, expanded) in moved)
            expansion[newKey] = expanded;
    }

    private static void ForgetExpansion(Dictionary<string, bool> expansion, string folderPath, SessionKind kind)
    {
        folderPath = FolderPaths.Normalize(folderPath);
        if (folderPath.Length == 0)
            return;
        foreach (var (key, path) in FolderKeys(expansion, kind))
        {
            if (FolderPaths.IsSelfOrDescendant(path, folderPath))
                expansion.Remove(key);
        }
    }

    /// <summary>The expansion keys of one folder namespace with their paths, as a snapshot
    /// the caller may change the map under.</summary>
    private static List<(string Key, string Path)> FolderKeys(Dictionary<string, bool> expansion, SessionKind kind)
    {
        var localPrefix = ExpansionKeyFor("", SessionKind.Local);
        var local = kind == SessionKind.Local;
        return expansion.Keys
            .Where(key => key.StartsWith(localPrefix, StringComparison.Ordinal) == local)
            .Select(key => (key, local ? key[localPrefix.Length..] : key))
            .ToList();
    }

    // What the displayed tree was built from, so a store change can tell an edit that only
    // changes how a leaf looks (patched in place, keeping realized containers) from one
    // that adds, removes, moves, reorders or re-filters nodes (rebuilt).
    private Dictionary<Guid, Session> _treeSessions = [];
    private IReadOnlyList<string> _treeSshFolders = [];
    private IReadOnlyList<string> _treeLocalFolders = [];

    /// <returns>True if the view needs to reapply expansion after a structural change.</returns>
    public bool Refresh(List<Session> visible)
    {
        TotalSessionCount = visible.Count;
        if (TreeShapeChanged(visible))
        {
            Rebuild(visible, _searchText);
            return true;
        }
        foreach (var session in visible)
        {
            if (SessionMerge.SameValue(_treeSessions[session.Id], session))
                continue;
            _treeSessions[session.Id] = session;
            // A session the filter hides has no node, and the edit did not make it match.
            if (_sessionNodes.TryGetValue(session.Id, out var node))
                node.UpdateSession(session);
        }
        return false;
    }

    /// <summary>Whether the tree must be rebuilt rather than patched: sessions or folders
    /// came or went, a session moved, changed kind or was renamed (ordering), or an edit
    /// changed whether it matches the filter. The filter question goes to
    /// <see cref="SessionSearch"/> itself, so it covers every field the search reads.</summary>
    private bool TreeShapeChanged(IReadOnlyList<Session> visible)
    {
        if (visible.Count != _treeSessions.Count
            || !store.FoldersOf(SessionKind.Ssh).SequenceEqual(_treeSshFolders, StringComparer.Ordinal)
            || !store.FoldersOf(SessionKind.Local).SequenceEqual(_treeLocalFolders, StringComparer.Ordinal))
        {
            return true;
        }
        var query = _searchText.Trim();
        foreach (var session in visible)
        {
            if (!_treeSessions.TryGetValue(session.Id, out var previous))
                return true;
            if (SessionMerge.SameValue(previous, session))
                continue;
            if (previous.Kind != session.Kind
                || !previous.FolderPath.Equals(session.FolderPath, StringComparison.Ordinal)
                || !previous.Name.Equals(session.Name, StringComparison.OrdinalIgnoreCase)
                || (IsSearching && SessionSearch.Matches(previous, query) != SessionSearch.Matches(session, query)))
            {
                return true;
            }
        }
        return false;
    }

    // Nodes belonging to the tree currently displayed. The TreeView raises Collapsed
    // for nodes being removed during a rebuild — sometimes after the rebuild returns —
    // so expansion changes are only recorded for nodes of the current generation.
    private readonly HashSet<TreeNodeViewModel> _currentNodes = [];

    /// <summary>True while the node is part of the displayed tree (rebuilds reuse nodes).</summary>
    public bool IsInTree(TreeNodeViewModel node) => _currentNodes.Contains(node);

    public void NoteExpansion(TreeNodeViewModel node, bool expanded)
    {
        if (node.IsFolder && _currentNodes.Contains(node))
        {
            (IsSearching ? _filterExpansion : _expansion)[node.ExpansionKey] = expanded;
            node.IsExpanded = expanded; // keep the VM in sync; the view binding is OneWay
        }
    }

    /// <summary>Expands or collapses a folder and every folder beneath it.</summary>
    public void SetExpansionUnder(TreeNodeViewModel node, bool expanded)
    {
        if (!node.IsFolder)
            return;
        node.IsExpanded = expanded;
        (IsSearching ? _filterExpansion : _expansion)[node.ExpansionKey] = expanded;
        foreach (var child in node.Children)
            SetExpansionUnder(child, expanded);
    }

    /// <summary>Expands or collapses every folder in the tree.</summary>
    public void SetExpansionAll(bool expanded)
    {
        foreach (var node in RootNodes)
            SetExpansionUnder(node, expanded);
    }

    public void Rebuild(List<Session> allSessions, string searchText)
    {
        if (!IsSearching && !string.IsNullOrWhiteSpace(searchText))
            _filterExpansion.Clear();
        _searchText = searchText;
        TotalSessionCount = allSessions.Count;
        var query = _searchText.Trim();
        _treeSessions = allSessions.ToDictionary(session => session.Id);
        _treeSshFolders = store.FoldersOf(SessionKind.Ssh);
        _treeLocalFolders = store.FoldersOf(SessionKind.Local);

        // A matching folder reveals its complete subtree. Otherwise only matching leaves
        // and their ancestors are projected into the filtered view.
        // Each term may match the session or what it sits in, its folder path or the Local
        // root's name, so "local pwsh" finds the pwsh profile as "prod web" finds web in prod.
        var matchingSshFolders = IsSearching
            ? MatchingFolders(_treeSshFolders, query)
            : [];
        var matchingLocalFolders = IsSearching
            ? MatchingFolders(_treeLocalFolders, query, TreeNodeViewModel.LocalRootName)
            : [];
        var localRootMatches = IsSearching && SessionSearch.MatchesAll(query, TreeNodeViewModel.LocalRootName);
        var sessions = !IsSearching
            ? allSessions
            : allSessions.Where(s => SessionSearch.Matches(s, query, s.IsLocal ? TreeNodeViewModel.LocalRootName : null)
                || IsUnderMatchingFolder(s, s.IsLocal ? matchingLocalFolders : matchingSshFolders)).ToList();
        MatchCount = sessions.Count;
        var localSessions = sessions.Where(s => s.IsLocal).ToList();
        var sshSessions = sessions.Where(s => !s.IsLocal).ToList();

        // While searching, project matching folders/leaves plus the ancestors needed to reach them.
        IEnumerable<string> FoldersFor(SessionKind kind, IEnumerable<Session> matched) => IsSearching
            ? matched.SelectMany(s => FolderPaths.SelfAndAncestors(s.FolderPath))
                .Concat((kind == SessionKind.Local ? matchingLocalFolders : matchingSshFolders)
                    .SelectMany(FolderPaths.SelfAndAncestors))
                .Distinct(StringComparer.OrdinalIgnoreCase)
            : kind == SessionKind.Local ? _treeLocalFolders : _treeSshFolders;

        // Reuse the previous generation's nodes wherever they still describe the same
        // folder or session, then patch the bound collections in place. Clearing and
        // repopulating RootNodes would recreate every container and reset the scroll position.
        var previousFolders = new Dictionary<string, TreeNodeViewModel>(_folderNodes, StringComparer.Ordinal);
        var previousSessions = new Dictionary<Guid, TreeNodeViewModel>(_sessionNodes);
        _currentNodes.Clear();
        _folderNodes.Clear();
        _sessionNodes.Clear();
        var desired = new Dictionary<TreeNodeViewModel, List<TreeNodeViewModel>>();
        var highlight = IsSearching ? query : "";

        TreeNodeViewModel FolderNodeFor(string path, bool isLocalScope, bool isLocalRoot = false)
        {
            var key = ExpansionKeyFor(path, isLocalScope ? SessionKind.Local : SessionKind.Ssh);
            var node = previousFolders.GetValueOrDefault(key)
                ?? (isLocalRoot
                    ? TreeNodeViewModel.ForLocalRoot(false)
                    : TreeNodeViewModel.ForFolder(path, false, isLocalScope));
            node.IsExpanded = ExpansionFor(key);
            _folderNodes[key] = node;
            _currentNodes.Add(node);
            return node;
        }

        TreeNodeViewModel SessionNodeFor(Session session)
        {
            // FolderPath and scope are fixed per node, so a session that moved gets a new leaf.
            if (previousSessions.GetValueOrDefault(session.Id) is { } node
                && node.IsLocalScope == session.IsLocal
                && node.FolderPath.Equals(session.FolderPath, StringComparison.Ordinal))
            {
                // The store hands out copies, so compare values, not references.
                if (node.Session is not { } shown || !SessionMerge.SameValue(shown, session))
                    node.UpdateSession(session);
                node.HighlightQuery = highlight;
            }
            else
            {
                node = TreeNodeViewModel.ForSession(session, highlight);
            }
            _sessionNodes[session.Id] = node;
            _currentNodes.Add(node);
            desired[node] = [];
            return node;
        }

        List<TreeNodeViewModel> ChildrenOf(FolderNode folder, bool isLocalScope)
        {
            var children = new List<TreeNodeViewModel>();
            foreach (var sub in folder.Folders)
            {
                var node = FolderNodeFor(sub.FullPath, isLocalScope);
                desired[node] = ChildrenOf(sub, isLocalScope);
                children.Add(node);
            }
            foreach (var session in folder.Sessions)
                children.Add(SessionNodeFor(session));
            return children;
        }

        var roots = new List<TreeNodeViewModel>();

        // The permanent virtual Local root sits first while browsing. While filtering it
        // follows normal match rules: no matching local profile, no Local node.
        if (!IsSearching || localSessions.Count > 0 || matchingLocalFolders.Count > 0 || localRootMatches)
        {
            var localRoot = FolderNodeFor("", isLocalScope: true, isLocalRoot: true);
            var localTree = SessionTreeBuilder.Build(localSessions, FoldersFor(SessionKind.Local, localSessions));
            desired[localRoot] = ChildrenOf(localTree, isLocalScope: true);
            roots.Add(localRoot);
        }

        var root = SessionTreeBuilder.Build(sshSessions, FoldersFor(SessionKind.Ssh, sshSessions));
        roots.AddRange(ChildrenOf(root, isLocalScope: false));

        // Detach everything first (including nodes WinUI moved during a drag) so no node is
        // ever parented twice, then insert and reorder to match the desired tree.
        Detach(RootNodes, roots, desired);
        Place(RootNodes, roots, desired);
    }

    private static List<string> MatchingFolders(IEnumerable<string> folders, string query, string? root = null) =>
        folders.Where(path => SessionSearch.MatchesAll(query, path, root)).ToList();

    private static bool IsUnderMatchingFolder(Session session, IEnumerable<string> folders) =>
        folders.Any(folder => FolderPaths.IsSelfOrDescendant(session.FolderPath, folder));

    private bool ExpansionFor(string key) => IsSearching
        ? _filterExpansion.GetValueOrDefault(key, true)
        : _expansion.GetValueOrDefault(key, true);

    /// <summary>Removes nodes from collections they no longer belong in, recursively.</summary>
    private static void Detach(
        ObservableCollection<TreeNodeViewModel> collection,
        List<TreeNodeViewModel>? wanted,
        Dictionary<TreeNodeViewModel, List<TreeNodeViewModel>> desired)
    {
        for (var index = collection.Count - 1; index >= 0; index--)
        {
            var node = collection[index];
            Detach(node.Children, desired.GetValueOrDefault(node), desired);
            if (wanted is null || !wanted.Contains(node))
                collection.RemoveAt(index);
        }
    }

    /// <summary>Inserts and reorders so the collection matches the wanted order. Assumes
    /// <see cref="Detach"/> already removed everything not wanted here.</summary>
    private static void Place(
        ObservableCollection<TreeNodeViewModel> collection,
        List<TreeNodeViewModel> wanted,
        Dictionary<TreeNodeViewModel, List<TreeNodeViewModel>> desired)
    {
        for (var index = 0; index < wanted.Count; index++)
        {
            var node = wanted[index];
            if (index >= collection.Count || !ReferenceEquals(collection[index], node))
            {
                var existing = collection.IndexOf(node);
                if (existing >= 0)
                    collection.RemoveAt(existing);
                collection.Insert(index, node);
            }
            Place(node.Children, desired[node], desired);
        }
    }
}
