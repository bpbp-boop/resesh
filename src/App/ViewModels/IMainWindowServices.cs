using Resesh.Core.Models;
using Resesh.Core.Storage;

namespace Resesh.App.ViewModels;

/// <summary>What a window does for its view model's commands: dialogs, pickers, views, and
/// window chrome. Commands decide whether and what to do; these carry it out.</summary>
public interface IMainWindowServices
{
    // ---- Prompts ----

    Task<bool> ConfirmAsync(string title, string message, string primaryText = "Delete", bool acceptY = false);

    /// <summary>Returns the entered text, or null when cancelled.</summary>
    Task<string?> PromptAsync(string title, string placeholder, string initial);

    // ---- Sessions ----

    void ConnectSession(Session session);
    void ConnectSession(Session session, TabGroupViewModel group);
    void ConnectInNewWindow(IReadOnlyList<Session> sessions);

    /// <summary>Opens each session in a new pane of its own, beside the focused pane.</summary>
    void ConnectInNewSplits(IReadOnlyList<Session> sessions);

    /// <summary>Opens the sessions as tabs of one new pane, beside the focused pane.</summary>
    void ConnectInNewSplit(IReadOnlyList<Session> sessions);
    void OpenDefaultLocalProfile();

    /// <summary>Opens the session editor and saves the result.</summary>
    Task EditSessionAsync(Session? existing, string defaultFolder, SessionKind newKind = SessionKind.Ssh);

    /// <summary>Opens the local profile editor and saves the result.</summary>
    Task EditLocalProfileAsync(Session? existing, string defaultFolder);

    Task EditSessionSettingsAsync(TabViewModel tab, SessionSettingsTarget target);
    Task ImportSessionsAsync();

    /// <summary>Opens the identity dialog for a remote folder ("" = the tree root) and saves it.</summary>
    Task SetFolderIdentityAsync(string folderPath);

    /// <summary>Opens the bulk session editor; null when cancelled.</summary>
    Task<SessionBulkEdit?> BulkEditSessionsAsync(IReadOnlyList<Session> sessions);
    Task ExportBackupAsync();
    Task ImportBackupAsync();

    // ---- Tabs ----

    /// <summary>True when the tab hosts a live terminal (not playback or Welcome).</summary>
    bool HasTerminal(TabViewModel tab);

    Task RequestCloseTabAsync(TabViewModel tab);
    void ReconnectTab(TabViewModel tab);
    void DisconnectTab(TabViewModel tab);
    void SendBreak(TabViewModel tab);
    void ResetTerminal(TabViewModel tab);
    Task ManageRemoteSessionsAsync(TabViewModel tab);
    Task ManageTunnelsAsync(TabViewModel tab);
    Task EndRemoteSessionAsync(TabViewModel tab);
    void CloneSession(TabViewModel tab);
    void TogglePin(TabViewModel tab);
    void SplitRight(TabViewModel tab);
    void SplitDown(TabViewModel tab);

    /// <summary>Zooms the tab to fill the window, or ends the zoom and restores the panes.</summary>
    void ToggleZoom(TabViewModel tab);
    void MoveTab(TabViewModel tab, int delta);
    void ToggleFilePane(TabViewModel tab);
    bool IsFilePaneOpen(TabViewModel tab);
    void ToggleCommandsPanel(TabViewModel tab);
    bool IsCommandsPanelOpen(TabViewModel tab);

    // ---- Recordings ----

    /// <summary>Returns the chosen recording's path, or null when cancelled.</summary>
    Task<string?> PickRecordingFileAsync();

    Task OpenRecordingPathAsync(string path);
    Task OpenRecordingsLocationAsync();

    // ---- Workspaces ----

    IReadOnlyList<Workspace> Workspaces { get; }
    Task SaveCurrentWorkspaceAsAsync();
    Task OpenWorkspaceAsync(Workspace workspace, bool additive);
    void OpenWorkspaceInNewWindow(Workspace workspace);
    Task UpdateWorkspaceAsync(Workspace workspace);
    Task RenameWorkspaceAsync(Workspace workspace);
    Task DeleteWorkspaceAsync(Workspace workspace);

    /// <summary>Chooses the icon of the workspace's rail button.</summary>
    Task CustomizeWorkspaceAsync(Workspace workspace);

    /// <summary>Closes the workspace's tabs in this window, after saving its layout.</summary>
    Task CloseWorkspaceAsync(Workspace workspace);

    /// <summary>True when this window holds the workspace's tabs, shown or in the background.</summary>
    bool IsWorkspaceOpen(Guid workspaceId);

    /// <summary>True when the workspace's tabs can be added to the shown layout: no window,
    /// this one included, has it open, so adding opens no connection twice.</summary>
    bool CanAddWorkspaceToLayout(Guid workspaceId);

    /// <summary>The workspace this window shows, or null for Home.</summary>
    Guid? ShownWorkspaceId { get; }

    /// <summary>Shows the tabs that belong to no saved workspace.</summary>
    void ShowHomeWorkspace();

    // ---- Window ----

    void OpenNewWindow();
    void CloseWindow();
    Task ShowSettingsAsync(GlobalSettingsTarget target);
    Task ShowSshKeysAsync();
    Task ShowKeyboardShortcutsAsync();
    Task ShowTftpServerAsync();
    void ShowCommandPalette();
    void ShowHistory(Guid? sessionId);
    void OpenWelcome();
    void FocusQuickConnect();
    void FocusSessionFilter();

    bool IsFullScreen { get; }
    void ToggleFullScreen();
    bool IsSessionsPaneOpen { get; }
    void SetSessionsPaneOpen(bool open);
    void ShowRailTab(string tab);
    bool IsStatusBarVisible { get; }
    void SetStatusBarVisible(bool visible);

    /// <summary>Pushes view-model folder expansion onto realized tree containers.</summary>
    void SyncTreeExpansion();
}
