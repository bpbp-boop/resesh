# Decisions

Running log of version-specific findings and deliberate deviations, per the project plan.

## 2026-08-14 — Windows App SDK 2.4.0
The plan says "latest stable"; NuGet's latest stable line is 2.x. Pinned **2.4.0**. It restores and
builds unpackaged WinUI 3 (`WindowsPackageType=None`, `WindowsAppSDKSelfContained=true`) with the
plain `dotnet` CLI on .NET SDK 10.0.101, targeting `net8.0-windows10.0.19041.0`. No 1.x fallback was
needed.

## 2026-08-14 — No `required` members on `Session`
The WinUI XAML type-info generator (`XamlTypeInfo.g.cs`) emits a parameterless activator for any
type used as `x:DataType` in a template. `required` members break that with CS9035. `Session`
therefore uses defaulted init-only properties instead of `required`.

## 2026-08-14 — TreeView drag & drop strategy (M1)
Using the built-in `CanDragItems` + `CanReorderItems` + `AllowDrop` behavior and committing the move
in `DragItemsCompleted` (`NewParentItem` → target folder), then rebuilding the tree from the model.
The model (alphabetical order, folder paths) is the source of truth; any visual reorder the TreeView
performed is discarded by the rebuild. Folders are not draggable in v1 (cancelled in
`DragItemsStarting`).

## 2026-08-14 — TreeView expansion state across rebuilds
Two-layered problem, diagnosed with a trace log (`%LOCALAPPDATA%\Resesh\trace.log`, DEBUG only):

1. `Collapsed` can be raised for nodes being *removed* during a rebuild (sometimes after the
   rebuild returns), which corrupted the persisted expansion map. Fix: expansion changes are only
   recorded for node instances belonging to the current tree generation (`_currentNodes` set).
2. `TreeViewItem.IsExpanded` set via template binding is ignored when the item's children aren't
   realized yet (container recycling) — folders stayed collapsed after a search was cleared even
   though the VM said expanded. Fix: `IsExpanded` binds OneWay, and after every rebuild the window
   pushes VM state onto realized containers, retrying on a 50 ms timer (containers realize lazily
   across layout passes; same-tick retries burn out before realization).

## 2026-08-14 — SSH.NET 2026.0.0 resize (M2)
`ShellStream` still has no public window-change request. `ShellStreamResizer` reaches the private
`_channel` field and invokes `SendWindowChangeRequest(uint, uint, uint, uint)` via reflection;
`ShellStreamResizerTests` pin both member names so a package bump fails tests instead of silently
breaking resize. Verified live against a local server: resizing the window produced server-side
window-change requests at the correct dimensions.

## 2026-08-14 — Connect timeout vs. the in-handshake host key dialog (M2)
The first-connect host key confirmation happens *inside* the SSH handshake, so a short
`ConnectionInfo.Timeout` expires while the user reads the fingerprint (observed live). Design: a
10-second raw TCP pre-flight classifies unreachable hosts quickly, then the real connect runs with
a 2-minute timeout so the human decision has room.

## 2026-08-14 — Terminals are not TabViewItem.Content (M2)
A UIElement assigned to `TabViewItem.Content` via `x:Bind` in `TabItemTemplate` parents into the
~48 px tab-strip item, not the TabView content region (measured: the terminal got arranged at
height 48). Terminals therefore live in a `TerminalHost` grid below the TabView (strip only), with
visibility synced to the selected tab. This also keeps every WebView2 alive and un-reparented —
which M4's tab groups need anyway.

## 2026-08-14 — M4: tab groups, context menu, reparenting (verified live)
- Moving a connected tab between groups (Split Right / Move to Other Group) re-parents the
  TerminalTabView between group hosts. Verified: the SSH connection and scrollback survive, and
  the size change propagates to the server as a window-change. The suspected "reparent kills SSH"
  bug was actually the FxSsh idle timeout (below).
- The tab context menu is built once in code and opened from a RightTapped handler (x:Name fields
  aren't generated for items inside a MenuFlyout resource, and x:Bind inside flyouts in templates
  is unreliable); per-tab enablement is set in a configure step before ShowAt.
- Middle-click close is implemented with paired PointerPressed/Released handlers checking the
  press and release landed on the same TabViewItem; all close paths (X, Ctrl+F4 — forwarded from
  the xterm page since WebView2 swallows accelerators —, menu, middle-click) converge on
  MainWindow.RequestCloseTabAsync, the single always-confirm pathway.
- Split Right is disabled for a lone tab (moving the only tab right would leave an empty left
  group that immediately collapses — a visual no-op).
- Explicit 2-slot group grid (left | GridSplitter | right) instead of a generic N-group host;
  the plan's TabGroupHost abstraction lives in MainWindow's group management methods.

## 2026-08-14 — FxSsh idle timeout masquerading as a client bug
Idle connections to the FxSsh test server die after ~30 s —*without* client keepalive. The app's
30-second `KeepAliveInterval` races that timeout, which made connections appear to drop on tab
moves. Isolated with tools/KeepaliveProbe: no-keepalive dies at ~30 s idle, 5-second keepalive
survives. Fix in the rig: `session.ConfigureKeepalive(10s)` server-side. Client keepalive stays
at the plan's 30 s (correct for real hosts).

## 2026-08-14 — Remote-disconnect detection (post-v1 fix, user-reported)
Two real-host findings: (1) input written to a dead `ShellStream` throws
`SshConnectionException("Client not connected.")` — now swallowed in `Write` (the reader path
reports the disconnect; input to a dead session is meaningless). (2) SSH.NET's blocked
`ShellStream.Read` and its keepalive never notice a dead peer (observed: killed server left the
session "connected" for 35+ s indefinitely). `Closed` is now raised (exactly once) by whichever
detector fires first: `SshClient.ErrorOccurred` (instant on TCP RST), a 5-second `IsConnected`
watchdog timer (fallback), or the read loop. Reconnect also disposes the previous dead session,
which used to leak its blocked reader thread. Tabs got a green/amber/red state dot.

## 2026-08-14 — Local end-to-end test rig (tools/TestSshServer)
FxSsh 1.4.0 echo server on 127.0.0.1:2200 (`test`/`test123`), persistent host key in
`bin/.../hostkey.txt`. Verified against it: password auth, first-connect host key accept + persist
to known_hosts.json, host key MISMATCH hard-fail (no bypass), 10 MB dump through the batched bridge
without UI freeze, live resize, clipboard paste, server-side close → in-place reconnect with
scrollback divider. Caveats found while building it: FxSsh's `DataReceived` runs on the session's
receive pump (big sends must go via a worker task, chunked), and `RsaKey`'s ctor takes the SHA-2
bit length. Still needing a real Linux host to verify: `top`/`vim` rendering, private-key auth,
keyboard-interactive fallback.

## 2026-08-14 - Phase 0: per-session overrides, terminal search, host-key override
- Session gains optional `TerminalOverrides` (theme/font/size/scrollback; null = inherit app
  setting), resolved via `AppSettings.WithOverrides`. Editor UI is an "Appearance overrides"
  expander; an all-null overrides object is stored as null to keep sessions.json clean.
- Initial terminal options now travel via an init handshake: the page posts `init`, the host
  replies `initOptions`, and only then is the xterm Terminal constructed - born with the right
  theme/fonts instead of restyled by a `setOptions` push right after load. `setOptions` remains
  for live settings changes and applies theme before the layout-affecting setters (fenced in
  try/catch, errors reported via `pageError`).
- Terminal search: vendored @xterm/addon-search 0.16.0 UMD (compatible with the bundled xterm's
  decorations API); find bar in terminal.html with case/regex toggles, match counter
  (`onDidChangeResults`, 999+ cap), Enter/Shift+Enter, Esc. Copy-on-select is suppressed while
  the find bar is open because the addon selects each active match.
- Host-key mismatch is no longer a hard fail: `HostKeyDecision` is now consulted for Mismatch
  too (with the previously trusted key in `HostKeyInfo.Previous`); the dialog shows old/new
  fingerprints and requires typing the host name to enable "Replace Key and Connect".
  Default-deny stands when no handler is wired. Verified live: tampered fingerprint ->
  dialog -> typed confirm -> key replaced -> clean reconnect.
- WebView2 gotcha (REAL, cost hours): Chromium heuristic-caches virtual-host-mapped files
  (they carry Last-Modified but no Cache-Control), so a rebuilt terminal.html can be served
  stale while the executable is current. The first fix cleared the complete disk cache before
  every navigation, which added about four seconds to every local and remote terminal launch.
  `TerminalControl` now shares one WebView2 environment and builds one in-memory document
  from the bundled HTML, CSS, and scripts per app process. `NavigateToString` removes the
  virtual-host request waterfall and Chromium disk caching. Measured page readiness fell
  from about 1.34 seconds to 0.31 seconds for a warm new tab.
- Terminal startup overlaps transport work with WebView2 initialization. `TerminalControl`
  serializes page messages produced before the ready handshake and flushes them in order;
  `TerminalTabView` creates rewind/recording capture first, then starts the local process or
  SSH connection beside page initialization. The backend begins at 80x24 and receives one
  deduplicated resize when the measured page size becomes available.
- Debug diagnostics: TerminalControl.TraceHook mirrors SshTerminalSession's (wired to
  trace.log); the page reports JS errors via `pageError` messages and keeps a rolling
  `window.__msgLog` of option pushes.
- Verification note for the future: judging terminal THEME from downscaled screenshots is
  unreliable - an entire phantom "theme not applying" hunt came from misread screenshots while
  DOM state was correct the whole time. Sample pixels (Bitmap.GetPixel) or query the DOM.

## 2026-08-15 - Phase 1: keyword highlighting
- Rule model/persistence: built-in packs live in code (`BuiltinHighlights`, stable ids) so app
  updates can fix patterns; highlights.json stores only deviations - global enable/disable
  deltas plus full custom rules (`HighlightsStore`, same atomic-write/.bak scheme as
  SessionStore). Per-session state is `EnabledRules`/`DisabledRules` id-deltas on
  `TerminalOverrides` (never rule copies), resolved as: session delta > global delta > shipped
  default. Toggled from the tab context menu ("Highlighting" submenu); the session editor
  carries the deltas through untouched.
- Rendering (addon-highlight.js, our code, not vendored): scans only viewport rows on
  onRender - the 16 ms/32 KB stream batch path is untouched - with a per-line text cache so
  the render feedback loop (decoration paint -> render event -> rescan) settles immediately.
  Matches capped at 40/row. Alternate buffer (vim/htop) is never scanned: markers only exist
  in the normal buffer, and highlighting full-screen apps would be wrong anyway. Patterns are
  written in the .NET/JS-common regex subset: validated host-side in .NET, executed in JS.
- Decorations API findings (bundled xterm.js, DOM renderer):
  - `foregroundColor` recolors cells reliably (verified via CDP span inspection).
  - `backgroundColor` STRIPS ALPHA (`rgba>>8` in the cell resolver) - a translucent tint
    becomes an opaque block the same color as the foreground, making text invisible. Caught
    live. Tints/underlines go on the decoration overlay element instead (translucent CSS
    background / bottom border); overlay divs render at z-index 6 ABOVE the text plane, so
    translucency is mandatory.
  - Glyphs cannot be re-weighted through decorations, so a rule's `bold` renders as a 22%
    background tint of the rule color (kept in the schema for intent + forward compat).
  - IPv6 regex: compressed (`::`) alternative must precede the uncompressed one or leftmost-
    first alternation matches only the prefix of compressed addresses ("2001:db8:0:1::1" would
    highlight as "2001:db8:0:1"); uncompressed form requires 3+ groups so hh:mm:ss timestamps
    stay unmatched; `(?<![\w:])` keeps C++ `std::name` tokens out.
- Verified live against the local rig (CDP DOM inspection, per the Phase 0 lesson): all 10
  default packs color correctly on typed+echoed rows, negative-state tint translucent, 10 MB
  dump + scrollback scrolling with zero pageErrors, decorations pruned to 0 on non-matching
  viewport. Not yet exercised live: per-session toggle UI and the custom-rule editor dialog
  (logic unit-tested; 73 Core tests green).

## 2026-08-15 - Phase 3: file transfer & remote browsing (SFTP pane)

- New `Resesh.Core.Sftp`: `SftpSession` wraps SSH.NET's `SftpClient` as a second,
  independent connection per tab. Shared plumbing was extracted from `SshTerminalSession`
  into `SshConnectionFactory` (auth methods incl. the keyboard-interactive quirk, failure
  classification, TCP preflight) rather than duplicated. Auth methods are stateful in
  SSH.NET, so the factory builds a fresh set per client.
- Host-key policy for the SFTP channel: trust ONLY on `KnownHostsStore.Check == Match`.
  Unknown/changed keys fail with a pointer to the terminal path - the user already made
  that decision once; a second surprise dialog on the file channel would be wrong.
- The tab caches the resolved connect secret (`TerminalTabView._secret`) so opening the
  file pane never re-prompts for a password that was typed but not saved.
- Transfers are cancellable stream copies (64 KB chunks) rather than SSH.NET's
  `UploadFile`/`DownloadFile` (no cancellation there); partial targets are deleted on
  cancel. One remote operation at a time per pane - the pane serializes and shows a
  progress strip (per-file bytes + N-of-M).
- Pure helpers (`RemotePath`, `UnixPermissions`, `RemoteFileEntry.Sort`) carry the
  path/permission/collision logic so it unit-tests without a server (TestSshServer speaks
  neither SFTP nor exec channels; live verification needs a real host). Permission modes
  use SSH.NET's octal-as-decimal `short` convention (755 = rwxr-xr-x).
- Pane UI (`FilePaneView`) is fully code-built (HighlightEditorDialog precedent): composed
  ListView rows with `Tag` carrying the entry, compact 26px rows, toolbar
  (up/home/path/refresh/mkdir/upload/Explorer/close), context menu, direct local filesystem
  access, and remote Explorer drag-IN via StorageItems. Drag-OUT is deferred -
  "Download & Open" covers the common case.
- Layout: `TerminalTabView` grew columns [terminal | splitter | pane]; the lock overlay
  spans all three. Pane width persists as `AppSettings.FilePaneWidth`. Ctrl+Shift+E
  toggles - registered BOTH as a window accelerator and forwarded from the xterm page
  (WebView2 swallows accelerators), same dual-path as Ctrl+F4.
- Cwd tracking ("Open File Pane at Current Folder", persistent sessions only): new
  `SshTerminalSession.TryRunCommandForOutput` (TryRunCommand discarded stdout) +
  `TmuxPersistence.CurrentPathCommand` - `display-message -p -t =<name>
  '#{pane_current_path}'`; explicit `-t` because an exec channel has no attached tmux
  client. Plain sessions fall back to home (OSC 7 reporting = future work).
- SSHFS-Win: detection only (`sshfs-win.exe` under Program Files or the registry key),
  UNC `\sshfs.r\user@host[!port]\path` launched via explorer.exe. Toolbar button appears
  only when installed; nothing bundled.
- 111 Core tests green (38 new). Not yet exercised live: everything SFTP needs a real
  host - the whole pane, cwd query, and SSHFS link are untested against actual servers.
- Live-testing fixes (same day): (1) explorer.exe handed an unmounted sshfs UNC cannot
  authenticate — it silently opens Documents (observed; WinFsp provider + all four
  sshfs prefixes were registered and running, so it is purely a credential-path issue).
  Fix: mount first via WNetAddConnection2 (deviceless connection, password from the tab's
  cached secret — never on a command line; 1219 credential-conflict = already connected =
  success), THEN launch Explorer; key-auth sessions use \sshfs.kr\ (default-profile key).
  (2) "Open at current folder" opened home: the cwd query was rebuilt from
  `display-message -p -t =<name>` to `list-panes -a -F` + client-side matching
  (ParseCurrentPath, unit-tested) — no server-side target resolution to go wrong — and the
  fallback now says WHY in the pane status (stderr surfaced via new
  SshTerminalSession.RunCommand, which replaced TryRunCommandForOutput). Root cause on the
  droplet not yet confirmed; the status message will name it on the next retest.
- SSHFS retest root cause (confirmed live on this machine with WNet probes): the error was
  1203 ERROR_NO_NET_OR_BAD_PATH, and probing showed \sshfs.kr\... returns 1203 while every
  \sshfs.r\... form mounts fine (error 5 = local sshd auth-refused, i.e. the full chain
  worked) — this install (SSHFS-Win 3.7.21011 / WinFsp 2.0) registers the .k/.kr launcher
  services but its network provider never claims those prefixes. So key-auth sessions had
  picked \sshfs.kr\ and died before reaching sshfs. Fix: Connect() tries prefixes in order
  (kr -> r for key auth), returns the root that mounted for the Explorer launch, stops
  falling back on non-1203 errors, and maps 5/1326 ("login refused"; sshfs uses its own
  %USERPROFILE%\.ssh default key, NOT the session's PrivateKeyPath) and 1203 ("install
  doesn't accept this prefix") to readable messages.
- Key-auth sessions and SSHFS (the "why can't it use my key" answer, now designed around):
  the UNC/WNet mount API only carries user+password, and sshfs-win hard-wires the auth mode
  per prefix (\sshfs.r\ forces PreferredAuthentications=password; the .k prefixes are the
  ones this install never claims). No UNC route can use the session's PrivateKeyPath.
  Fix: key-auth sessions bypass the network provider entirely — spawn the bundled
  sshfs.exe directly (`user@host:/ X: -f -o IdentityFile=<session key> -o BatchMode=yes
  -o StrictHostKeyChecking=no -o UserKnownHostsFile=/dev/null` + sshfs-win's
  Explorer-friendly defaults) on a free drive letter, wait for the drive to appear
  (20 s), then open Explorer there. The -f process IS the mount: the tab owns an SshfsMount
  and kills it on dispose to unmount. Host-key checking is off for this channel because the
  app's own KnownHostsStore already pinned the host via the terminal; ssh's prompt would be
  unanswerable from a windowless child. Passphrase-protected keys are refused with a clear
  message (no askpass channel). Windows-style C:/ paths confirmed accepted by the cygwin
  sshfs via local probes; the full option set was validated against the real binary
  (each option parses; run reaches the ssh connect stage). Password sessions keep the
  WNetAddConnection2 UNC route. Live droplet verification still pending.
- "read: Connection reset by peer" on the direct sshfs mount, root-caused and FIXED
  (verified live against the droplet — mounted, listed /, clean unmount on kill): sshfs.exe
  resolves `ssh` from PATH, which in the app's environment finds Windows' native OpenSSH
  (9.x) instead of the bundled cygwin ssh (8.4). A win32 ssh can't inherit the cygwin
  socketpair sshfs hands it, the remote sftp-server sees instant EOF and exits 0, and sshfs
  reports the reset. (sshfs-win's own launcher avoids this via its wrapper; we bypass the
  wrapper deliberately to control IdentityFile.) Fix: `-o ssh_command=/usr/bin/ssh`
  (/usr/bin maps to the SSHFS-Win bin dir in cygwin's view). Diagnosis tell: the ssh debug
  lines in the failure had 9.x-style formatting while bin\ssh.exe is 8.4 — version-skewed
  debug output means the wrong binary is talking.
- Same reset AGAIN from the app after the ssh_command fix (worked from PowerShell, failed
  in-app). Isolated with a /target:winexe probe replicating the app's process context: a
  CONSOLE-LESS parent that redirects stdout/stderr passes hStdInput=NULL to the child, and
  cygwin's fd0 init then breaks the sshfs->ssh pipe chain — identical "read: Connection
  reset by peer" symptom as the wrong-ssh bug. Console-attached shells can't reproduce this
  (their stdin handle is valid even when closed - both held-open and closed-pipe stdin
  mounted fine). Fix: RedirectStandardInput=true so the child gets a real pipe handle.
  Verified: winexe probe fails without it, mounts with it. Lesson: two different root
  causes shared one symptom; a GUI-app process context (null std handles) must be part of
  reproducing child-process bugs — console shells lie.

## 2026-08-15 - Phase 6: session icons (base phase; 6.1 agent-aware tabs not started)
- `Session.Icon` is a string key with three-state semantics: null = unset (auto-suggest may
  fill it on first connect), `"none"` = explicitly no icon (blocks suggestion forever), else
  a built-in key ("ubuntu") or a custom-icon filename ("router-lab.png"). The sentinel exists
  so clearing a suggested icon doesn't just re-suggest it on the next connect — suggestion
  must never override any manual choice, including "no icon".
- Assets are badge-style: official brand marks (Simple Icons, CC0) recolored white and composed
  onto colored rounded squares, so every icon reads on both the dark (#181818) and light
  (#F3F3F3) tab strips. Direct2D's SvgImageSource handles Simple Icons' SVGO-compacted arc
  flags fine — verified live in the running app (cisco/debian render correctly in the tree).
- Exceptions to Simple Icons: **arista/vyos/aruba** are not in the set, so their official
  site favicons are composed onto white badges as PNGs (Aruba's favicon is HPE's mark,
  which is correct for the "HPE / Aruba" entry). The generic router/switch/firewall/server
  glyphs are app symbols, not brand marks. Juniper uses the set's official full logotype,
  and Windows uses its official Simple Icons mark.
- Custom icons: files dropped in `%APPDATA%\Resesh\icons\` appear in the picker, key =
  filename. Built-in keys contain no dot, custom keys always do, so they can't collide.
  A session whose custom icon file was deleted round-trips its key through the editor
  ("(missing)" entry) instead of silently losing it.
- Auto-suggest maps SSH.NET's `ConnectionInfo.ServerVersion` banner (e.g. "SSH-2.0-OpenSSH_8.9p1
  Ubuntu-…", "SSH-2.0-Cisco-1.25", MikroTik's "SSH-2.0-ROSSSH") to a key. A bare OpenSSH banner
  suggests nothing. The window re-checks the *stored* session still has Icon == null before
  persisting, so a choice made while connecting wins.
- Title-bar icon (mentioned in the roadmap) deferred: swapping AppWindow.SetIcon per active
  tab needs runtime SVG→ICO rasterization for marginal value; revisit with 6.1.

## 2026-08-16 - Merged title bar (mockup 1a): menus + quick connect in the title bar
- Layout: content extends into a Tall (48 epx) title bar. Row hosts app icon + MenuBar
  (File/View/Session), a centered AutoSuggestBox quick connect (Ctrl+K), and + Session /
  always-on-top pin / settings on the right; system draws only the caption buttons. The old
  toolbar row is gone (Import/New Folder moved into the File menu), so the filter box and
  the tab strips sit directly under the title bar at full width.
- KEY GOTCHA: `AppWindow.TitleBar.ExtendsContentIntoTitleBar = true` alone gives NO drag
  region on a WinUI 3 window - the window renders right but cannot be dragged. The
  Window-level `ExtendsContentIntoTitleBar = true` is what installs the fallback drag region
  across the top strip. Interactive controls are then carved out via
  `InputNonClientPointerSource.SetRegionRects(NonClientRegionKind.Passthrough, ...)`,
  recomputed on Loaded/SizeChanged of the bar and each interactive block (physical px:
  multiply XAML bounds by XamlRoot.RasterizationScale). LeftInset/RightInset (divided by
  scale) pad the row's outer columns so content clears the caption buttons.
- Caption buttons ignore XAML theming: ApplyTitleBarButtonColors() sets transparent
  backgrounds + theme-matched foregrounds and is re-run from ApplySettingsToApp() on theme
  change. Win10 guard: if AppWindowTitleBar.IsCustomizationSupported() is false the row
  stays a plain toolbar under the stock title bar.
- Quick connect semantics: plain text searches saved sessions (SessionSearch.Rank, with all
  matches available in a scrollable suggestion list; Enter = connect best match, same as
  the filter box). "user@host[:port]"
  or an explicit "ssh " prefix adds a "Connect to ..." suggestion that builds an ad-hoc
  Session (not saved; username defaults to the local user) and opens it through the normal
  ConnectSession path, which already tolerates not-in-store sessions. A bare hostname only
  counts as a target with the "ssh " prefix so single words keep meaning "search".
- Verified live (screenshots + synthetic input): drag moves the window, passthrough clicks
  focus the quick connect box, saved + ad-hoc suggestions render, Enter connected
  local-test end-to-end, pin toggles WS_EX_TOPMOST both ways, File menu opens. At the time,
  the original Ctrl+K accelerator only reached XAML focus, not the terminal WebView2; it was
  later replaced by Ctrl+Shift+K with explicit terminal-page forwarding. MenuBar Alt-key
  navigation and light theme rendering were not yet human-verified.
- Post-ship fixes from first real use: (1) drag region died right after Split Right and
  came back "after a while" - the fallback caption region is disturbed transiently when the
  second group's WebView2 enters the tree. Fix: stop relying on the fallback; set an
  explicit Caption region rect for the full title bar strip in UpdateTitleBarRegions
  (passthrough rects win where they overlap) and re-assert on window Activated plus a
  low-priority dispatch after SplitRight/CollapseGroupIfEmpty. Verified: drag works
  immediately after splitting. (2) Split view showed two equally-"active" tabs (each
  group's SelectedTab got the accent). TabViewModel.IsGroupFocused now gates the accent
  and full-bright text to the focused group's selected tab; the other group's selected tab
  keeps the terminal background but no accent + mid-gray text (VS Code treatment). Synced
  from MainViewModel.FocusedGroup setter, Connect, and MoveTabBetweenGroups (explicitly,
  since the setter no-ops when the target group already had focus). Verified pixel-exact:
  exactly one accent run in the strip, flipping groups on click.

## 2026-08-16 - Recursive tab-group splits
- The fixed two-column group grid is replaced by a recursive split tree. A branch contains
  equal-size column or row children, and a leaf owns one TabGroupView. Splitting a leaf in
  the same direction as its parent adds a sibling to that branch, so repeated column or row
  creation gives every sibling one equal star share.
- Dragging a tab over terminal content resolves the nearest edge: left/right create columns,
  and top/bottom create rows. The translucent VS Code-style rectangle covers the half that
  the new group will occupy. Dropping on a tab strip still moves or reorders without a split.
- Empty leaves are removed from the split tree. One-child branches collapse, and adjacent
  branches with the same orientation flatten. Live TerminalTabView instances are detached
  and re-parented during layout rebuilds; their SSH sessions and scrollback remain owned by
  the tab rather than the layout container.
- Verified by the Release build and focused split-tree tests. Live multi-row dragging and
  WebView2 re-parenting have not yet been checked in a running app.

## 2026-08-16 - Local terminal profiles (6.1)
- **Tagged model via a `kind` discriminator, not a new Profile type.** `Session` gains
  `kind` (`ssh`/`local`), an optional `local` target (executable, argument list, starting
  directory, env overrides), and `builtIn`. Pre-6.1 JSON deserializes unchanged (missing
  kind → ssh), which satisfies "records with no target kind are SSH" with zero migration
  code; the existing host/port/username fields serve as the inline SSH target. Local
  folders are a separate namespace (`localFolders` in sessions.json) rooted under the
  virtual Local tree node, so an SSH folder and a local folder may share a name. The
  Local root itself is never serialized; tree expansion keys for the local scope get a
  NUL-prefixed key ("\0local\0<path>") that no user folder path can collide with.
- **Backend contract.** `ITerminalBackend` (output event, Write/Resize/Stop) is the
  post-connect surface shared by `SshTerminalSession` and the new ConPTY-backed
  `LocalTerminalSession`; `SessionCapabilities.For(session)` drives menu naming
  (Disconnect/Stop, Reconnect/Restart) and hides remote-only UI (SFTP pane, host keys,
  tmux) so the UI has one switch point instead of scattered kind checks.
- **ConPTY std-handle gotcha (load-bearing).** With only the pseudoconsole attribute,
  CreateProcess *duplicates the parent's redirected std handles* into a console child
  (bInheritHandles=FALSE notwithstanding), and the child's output bypasses the pty —
  observed under the xunit host: the pty delivered only init/teardown VT sequences while
  `cmd /c echo` printed to the test console. Fix, same as Windows Terminal: set
  STARTF_USESTDHANDLES with null std handles so the client opens its console's handles.
- **Flush-before-close.** conhost renders a fast-exiting client's output asynchronously;
  closing the pseudoconsole immediately on process exit dropped the final line. The exit
  watcher waits for the output stream to go quiet (200 ms quiet, 2 s cap), then closes the
  console (EOFs the reader), drains, and only then raises Exited — so the neutral
  "exited (code N)" notice always lands after the process's last output.
- **No orphans.** The child starts CREATE_SUSPENDED, is assigned to a kill-on-close Job
  Object, then resumes; Stop/Dispose terminates the job, so the entire descendant tree
  dies with the tab. Verified by test (interactive cmd killed, no Exited event on
  user-initiated stop).
- **Discovery.** pwsh (Program Files/PATH), PowerShell 5.1, cmd, WSL distros (Lxss
  registry, no wsl.exe spawn), Git Bash (GitForWindows registry). Ids are MD5-derived
  stable GUIDs of the discovery key ("sessions-local:cmd"), so pins survive restarts;
  sync adds missing built-ins but never overwrites user edits, and built-ins whose shell
  disappeared are hidden (App.AvailableLocalShells), not deleted. Verified live: two app
  restarts against the real sessions.json — 11 SSH records untouched, 3 built-ins added
  once, ids identical across runs.
- **Post-ship fix (same day, user-reported): blank terminal after closing the active tab.**
  Closing the selected tab left the surviving tab's terminal invisible (WebView2 host HWND
  0x0) even though the tab strip showed it selected. Root cause (trace-proven): when the
  selected item is removed, TabView auto-selects a neighbor and raises SelectionChanged
  BEFORE the TwoWay x:Bind writes SelectedTab back to the view model — the handler's
  SyncTerminalVisibility read the stale (null) VM value and collapsed every terminal, and
  nothing re-ran when the write-back landed. Fix: TabGroupView also subscribes to the
  group VM's SelectedTab PropertyChanged and re-syncs visibility/status/focus there.
  Surfaced by 6.1 only by coincidence (ssh + local, close local); the race was
  kind-agnostic. Verified by the hands-off UI rig: `Resesh.App.exe --open <name>`
  (new launch arg) + UIA-only invokes + PrintWindow(PW_RENDERFULLCONTENT) screenshots —
  no synthetic keyboard/mouse, safe to run while the user works. UIA gotcha: the window
  caption's X is also a Button named "Close"; scope dialog-button searches by position.

## 2026-08-16 - Export, import, and backup (Phase 4)
- A plain `.reseshbackup` (né `.sessionsbackup`) is a versioned ZIP with `manifest.json`, the session/folder
  snapshot, settings, known hosts, highlight state, PNG/SVG custom icons, and
  `workspaces.json` when present. Recordings remain outside the archive. A folder-scoped
  export limits only the session tree; global settings and shared assets stay complete.
- Secrets remain excluded by default. Including them puts `secrets.json` inside an
  AES-256-GCM envelope authenticated with a fixed format marker. The 256-bit key comes
  from PBKDF2-SHA256 with a random 128-bit salt and 600,000 iterations; the nonce is
  random per export. No plaintext temporary archive is written to disk.
- Import matches by session id first, then SSH host, port, and username. Each conflict has
  Keep existing, Replace, or Keep both. Replace preserves the destination id; Keep both
  generates a new id, which also maps imported secrets and pinned-session settings.
- Known hosts merge only when an endpoint is absent. An import cannot replace a different
  trusted host key. Highlight deltas and custom rules merge by rule id; imported settings
  replace app settings, with invalid pin/default references removed.
- Archive reads limit entry count, per-entry size, and total expanded size. Custom icon
  paths must be one PNG/SVG filename. Secret-bearing archives are rejected unless the
  complete file uses the authenticated encryption envelope.

## 2026-08-16 - Agent-aware tabs (6.2)
- One tab icon slot shows the session icon normally and replaces it with the active agent
  icon. Detection changes only the displayed icon and never changes `Session.Icon`;
  `Session.Agent` mirrors the icon field's semantics (null = detect, `none` = never show,
  a key = default until something is observed).
- Branded agent assets use the official Simple Icons paths: Claude, Google Gemini, Pi,
  and X for Grok from 16.28.0; OpenAI for Codex from 15.12.0 because the OpenAI mark is
  absent from 16.28.0. OpenCode (added 2026-10-13) also uses its 16.28.0 mark, in a warm
  gray because the brand itself is monochrome. oh-my-pi (`omp`, split from Pi into its own
  identity 2026-10-13) uses the favicon from omp.sh unchanged, gradient and dark tile
  included, at the user's request. The others keep the existing agent accent colors so the monochrome marks
  remain visible on light and dark tab strips. The generic agent glyph remains an app
  symbol because it does not represent a brand.
- 2026-10-13: the renderer extends each edge cell's own background into the margin around
  the grid (Ghostty's `window-padding-color = extend`), so a full-screen app that paints
  its own background (OpenCode, vim) is not framed in the theme color. It applies on the
  alternate screen and whenever both edge columns are painted on every row; the second
  test exists because tmux persistence disables the outer alternate screen. A shell keeps
  the theme color so a colored prompt segment at column 0 does not bleed out, and
  selection/find highlights never extend. When the last column is one color on every row,
  the surface background and ruler lane take it too, since they sit outside the swap chain.
- 2026-10-13: the pointer follows the shape a program requests through OSC 22
  (libghostty-vt parses it; the shim reports it in the frame info, ABI 6). A hovered link
  still wins with the hand. tmux does not forward OSC 22, so tmux-persisted sessions keep
  the I-beam.
- 2026-10-13: persistent sessions add Smulx/Setulc, Smol, smxx, Sync and Hls to
  `terminal-overrides`, and set `focus-events on` and `set-clipboard on`, before every
  attach, so programs inside the invisible tmux get what they get without it.
  `terminal-features` was tried first and rejected: on tmux 3.3a the attaching client's
  feature list was already fixed when the commands ran. The two options use `set -sq` so
  an older tmux skips an unknown one instead of aborting before `attach-session`. OSC 8
  links still need tmux 3.4+.
- All mapping lives in `AgentTracker` (Core, no UI): the page forwards raw evidence only —
  OSC payloads, titles, marked commands, bells — and every precedence rule is unit-tested.
  Order, strongest first: manual tab override, adapter events, live detection, session
  default. Detection may say WHICH agent runs; only an adapter may say it is waiting.
- Attention states are working / needs-approval / needs-answer / complete / failed / idle,
  plus `Signal` for a bare bell or OSC 9 — deliberately a separate low-confidence state
  with a neutral gray badge and hedged wording ("signalled (bell)"), because the roadmap
  forbids claiming input is required from a heuristic. Amber means an agent actually said
  it is blocked. Bells are ignored entirely once an adapter has reported once, when no
  agent is showing, and whenever they would downgrade a blocked state.
- ConEmu's `OSC 9;4` progress form is explicitly NOT a notification: PowerShell 7 emits it
  for ordinary progress bars, which would otherwise light up every long-running tab.
- Structured events use `OSC 7377 ; agent ; id=… ; state=… ; label=…` ("SESS" on a phone
  keypad), namespaced after the code so 7377 can carry other resesh subprotocols. Chosen
  clear of 0/1/2, 7, 8, 9, 52, 133, 633, 777 and 1337. Labels are percent-decoded, then
  stripped of control/format characters and truncated to 80 chars — terminal output is
  untrusted, and a label never leaves the app (taskbar flash and beep carry no content).
- Local tabs detect agents from **job-object membership**
  (`QueryInformationJobObject`/`JobObjectBasicProcessIdList` on the job 6.1 already
  creates), not from the screen. It needs no shell integration, covers PowerShell and cmd
  (whose prompts the mark regex can't discover), is scoped to the tab's own job so
  unrelated `claude.exe` processes elsewhere on the machine are invisible to it, and — the
  real win — an agent's disappearance is as definite as its arrival, which also retires an
  adapter-reported agent that died without emitting its exit event.
- Remote tabs reuse the Phase 9.4 command marks: `addon-ruler.js` gained an `onCommand`
  hook fired as each mark commits, so identity rides the existing OSC 133 / Enter-gated
  discovery instead of re-deriving commands. Reaching a shell prompt is also what retires a
  remote agent — you cannot type a shell command while an agent owns the pty.
- `CMD_PROMPT_RE` gained a `PS …>` alternative (the one common prompt shape with spaces
  before the terminator), so local PowerShell tabs get command marks as well as agent
  detection. cmd.exe's `C:\dir>` already matched the space-free body.
- Adapters are text, not automation: the tab menu shows the exact snippet, the user installs
  it where they choose, and deleting the lines removes it. An adapter's only power is to
  emit one escape sequence; nothing in this phase can send input or approve a tool call.
- Codex uses its official command-hook lifecycle. `SessionStart` reports idle,
  `UserPromptSubmit` and `PostToolUse` report working, `PermissionRequest` reports
  needs-approval, `Stop` reports complete, and `SessionEnd` reports exit. The hook drains
  its JSON input without inspecting tool arguments, emits only OSC 7377 to the controlling
  terminal, and returns no approval decision. Codex still requires explicit trust via `/hooks`.
- `SessionEnd` is not the only exit signal: Codex can keep a conversation open after its
  terminal client exits, and tmux pane titles are sticky. The tmux title bridge therefore
  reports `pane_current_command` when the foreground process is an interactive shell. An
  exact shell title retires structured and detected agent state immediately; ordinary
  non-agent titles remain too weak to do that.
- Live-verified in the real app (CDP rig, PrintWindow screenshots): a fake `claude.exe`
  (a renamed powershell.exe) in a local cmd tab produced the agent icon with a blue working
  badge from job membership, then an amber needs-approval badge from its own OSC 7377
  event, then no icon at all once Ctrl+C killed it; over SSH, typing `claude --resume` at
  the prompt raised the icon and `ls -la` retired it.

## 2026-08-18 - First-class SSH key registry (5.0)
- A private key stays in the user-selected location. resesh registers its external path and
  public metadata in `ssh-keys.json`; it never copies, moves, or deletes the private-key file.
  This avoids a second source of truth for OpenSSH, Git, agents, scripts, and key rotation.
- SSH sessions reference one stable key id. A registered key may serve many sessions, and its
  passphrase has one `Resesh:Key:<id>` Windows Credential Manager entry. Password credentials
  remain session-scoped. A passphrase that is not saved stays only in the live tab.
- Registration records the public algorithm, key size, SHA-256 fingerprint, encryption state,
  and public-key line when available. Every connection opens the current file and checks its
  fingerprint. A replacement key requires typed confirmation before the stored fingerprint is
  updated. Missing keys remain registered and can be repaired with Locate.
- Existing `PrivateKeyPath` sessions group by normalized path and migrate to shared references
  without copying files. A found legacy passphrase is copied to the key-scoped credential; the
  old session credential is retained as a safe fallback during migration.
- Backup schema 2 carries key metadata and key-to-session assignments, never private-key files.
  The explicit encrypted-secret option may also carry key passphrases. Imported paths that do
  not exist remain unavailable until the user locates the key on that computer.
- Keyboard-interactive authentication no longer sends a saved password to every server prompt.
  Each challenge is marshalled to a serialized UI dialog, with visible or secret input based on
  the server's echo flag. This supports password-plus-OTP and Duo-style flows without guessing.

## 2026-09-10 - Optional shell integration
- Enable injection only through a saved per-session preference, disabled by default.
  Local profiles identify supported executables; SSH requires an explicit supported
  shell choice. Never discover an unknown endpoint's platform by executing commands.
- Bundle attributed, pinned hooks and stage them without profile edits. Local startup
  uses arguments/environment; SSH uses a bounded setup exec channel, then PTY+exec.
  SSH.NET's missing public API is isolated in a tested reflection adapter. An unavailable
  adapter or rejected setup skips integration; setup is never replayed as terminal input.
- Inject only new persistent shells, with tmux DCS passthrough. Attach/resume never
  modifies a running pane. PowerShell plus tmux is unsupported; execution policy remains
  the user's choice. OSC 9;9 folder reports must not trigger agent attention.
- This supersedes the manual-snippet-only decision below for explicitly enabled sessions.
  Coverage and remaining compatibility work are in [SHELL_INTEGRATION_PLAN.md](SHELL_INTEGRATION_PLAN.md).

## 2026-08-19 - Stock OSC 3008 context support
- Treat UAPI.15 context data as optional evidence. Parse a maximum 4096-byte payload,
  enforce the 64-byte context ID and 255-byte text limits, decode only the specified
  semicolon and backslash escapes, and ignore invalid or unknown metadata fields.
- A validated `shell` or `command` cwd feeds the same host-aware working-directory
  tracker as OSC 7. This gives the file pane useful stock-host data without letting a
  nested SSH shell select an unrelated host path.
- The stock systemd Bash hook does not send command text. Keep Enter-gated prompt
  discovery active, attach the OSC 3008 command ID to its probe, and use the matching
  end event only to add the exact exit result. If OSC 133 is present, it stays the
  authoritative command-mark protocol.
- Keep at most 64 pending command contexts. OSC 3008 support must not reduce behavior
  on older Debian, CentOS, Rocky, minimal VM, or LXC images where the hook is absent.
- Never probe an SSH endpoint for Bash and never type shell-integration code
  automatically. A live test showed that PTY echo settings can change during startup and
  expose the complete setup line. More importantly, an unknown SSH endpoint can be a
  network device rather than a Unix shell. Passive standards support must not send input.
- A future shell-integration helper can only show or copy an explicit opt-in snippet.
  Keep Enter-gated command discovery because OSC 3008 gives identity and result but not
  command text.

## 2026-08-22 - Keyboard command palette
- Ctrl+Shift+P opens one native command palette for app actions, tab actions, global
  settings, and saved-session settings. Whitespace-separated terms match titles,
  categories, and explicit keywords; Up/Down changes the selected result while focus
  stays in the search field.
- Setting commands open the existing editor at the correct section and focus the target
  control. The palette does not duplicate validation, preview, Save, or Cancel behavior.
- Per-session terminal values are labeled Session Settings. They persist on the saved
  profile and affect its open and future tabs; resesh still has no transient tab-only
  appearance layer.
- WebView2 does not forward window accelerators. The terminal page captures Ctrl+Shift+P
  at the window boundary and uses the existing page-to-host message path, including when
  the terminal find field has focus.
- Escape or a backdrop click closes the palette. A terminal-opened palette restores xterm
  focus so the next keystroke returns to terminal input.

## 2026-09-01 - Native terminal parity phases 0 and 1
- Keep `TerminalControl` and WebView2 as the default live surface. The native surface is
  selected only when `RESESH_TERMINAL_SURFACE=native`; this is not a product cutover.
- Own the Microsoft Terminal changes in the separate
  `https://github.com/bpbp-boop/terminal` fork. Pin the upstream release, fork commit,
  vcpkg dependency baseline, vcpkg tool commit, architecture, artifact hashes, symbols,
  and license in `eng/native-terminal.json`.
- Use a versioned C ABI with opaque handles. Every input structure carries its size and
  ABI version. Native callbacks use copied, bounded payloads, run outside the TerminalCore
  lock, reject callback reentry, and finish before destruction returns.
- Load only the selected app-local DLL directory and System32. Validate the PE machine,
  app-local SHA-256, ABI major version, build ID export, and all required exports before
  terminal creation.
- Native rewind stays unavailable until native snapshots exist. Recording to disk remains
  available, but native live capture does not retain an unbounded raw-event history.
  Capture without keyframes also stops and clears retained events at its byte limit.
- `tests/Fixtures/Terminal/vt-parity.json` is the Phase 0 behavior baseline.
  `eng/native-terminal-performance.json` records the approved regression budgets and the
  measured WebView2 and native-foundation startup and private-memory baselines.

## 2026-09-02 - Native terminal typed events
- ABI 1.2 reports title, working-directory, bell, buffer or viewport, alternate-buffer,
  shell-mark, terminal-mode, and generic OSC events through the existing ordered queue.
- `OutputStateMachineEngine` observes every complete OSC before normal dispatch. Observation
  never consumes the sequence, so OSC 9 and all other upstream actions still run.
- OSC payloads cross the ABI with their exact UTF-16 length. C# keeps the resesh policy:
  bounded payload validation, OSC 7 and OSC 3008 parsing, title and command precedence,
  SFTP path selection, and agent attention mapping.
- Native callbacks only copy data and enqueue application work. They do not call back into
  the terminal handle.
## 2026-09-02 - Native terminal search and links
- ABI 1.3 searches inside TerminalCore and returns exact match counts, the current
  zero-based match, invalidation state, and invalid-regex state. C# does not scan the
  terminal buffer.
- The native find row is ordinary WinUI content above the composition-backed terminal
  panel. Opening it reduces the renderer height. Search navigation keeps focus in the
  field, and closing restores terminal focus.
- The native host updates the upstream URL pattern tree after output and resize. It hit-tests
  OSC 8 links and detected URLs in XAML pointer coordinates, renders upstream hover state,
  and reports the URI and source through the ordered event queue.
- URI launch policy stays in resesh. Only absolute HTTP and HTTPS links can reach the
  Windows default browser; the native DLL never calls `ShellExecute`.

## 2026-09-02 - Native terminal command navigation
- ABI 1.4 keeps command marks, search rows, prompt probes, and bookmarks in
  TerminalCore-owned row metadata. Command and bookmark identities can coexist on one
  row and survive normal buffer movement, reflow, and scrollback trimming.
- Every variable-size ABI result uses caller-owned storage with a required-length query.
  `GetMarkText(markId, includeOutput)` is the single command and transcript text contract.
- Exact OSC 133 shell marks are authoritative. Local prompt discovery starts before Enter,
  waits for echoed input, rejects title-epoch changes, and stops when exact marks appear.
  Prompt parsing is bounded to 4,096 characters and stored commands to 512 characters.
- The native overview uses WinUI `ScrollBar`. A non-hit-test drawing layer buckets
  command, bookmark, and search ticks. Native viewport events complete matching
  scroll requests. Hover previews and click actions use an in-tree WinUI `TeachingTip`;
  the composition-backed terminal no longer creates a popup airspace boundary.
- The docked commands panel uses a virtualized `ListView` data template. Command text and
  status brushes are created only for realized rows. It remains the complete command list;
  the narrow ruler TeachingTip adds contextual jump and copy-output actions.
- ABI 2.0 removes the visible child HWND. Atlas exports its composition surface handle,
  `NativeTerminalSurface` attaches it to a WinUI 3 `SwapChainPanel`, and XAML routes
  keyboard and pointer input through the flat ABI. The top-level window handle remains
  available only for TSF, UIA host integration, and screen-relative accessibility bounds.
- Native artifacts remain based on fork commit
  `95e25194f73f0d721481a5f59ae6f59a27f90b64`; the reproducible composition patch and
  ABI 2.0 artifact hashes live in `eng/native-terminal.json`.

## 2026-09-04 - Exact native terminal snapshots
- ABI 3.0 replaces interim ANSI keyframes with the native `RNT8` snapshot and managed
  `RSNP` playback envelope. Both formats use fixed-width little-endian fields, bounded
  length-delimited records, feature flags, major/minor compatibility rules, and CRC-32.
- The native snapshot owns complete logical state: both cell buffers, row and cursor
  metadata, links, marks, viewport and user scroll offset, active buffer, colors, modes,
  dispatch state, title, working directory, and partial parser input. The managed envelope
  adds the partial UTF-8 decoder bytes plus rebuildable search and highlight state.
- Playback validates and restores a detached read-only native terminal before attaching
  its composition surface. A failed restore destroys the candidate and keeps the previous
  frame; successful seeks replay only later output and resize events.
- New live captures and generated asciicast keyframes use exact snapshots. Native playback
  no longer depends on xterm.js, and the xterm serialize addon and replay APIs are removed.
- The patch and generated x64 and ARM64 binaries are pinned by normalized SHA-256 in
  `eng/native-terminal.json`; the capability matrix records exact restoration as passing.

## 2026-09-04 - Live native scrollback resizing
- ABI 3.1 adds `historySize` to `ReseshTerminalOptions`; older structures remain compatible,
  while malformed sizes and truncated ABI 3.1 structures are rejected.
- Normal-buffer history resizes in place. Shrinking retains the newest rows, cursor, live
  viewport, and any still-reachable visible region; growing preserves existing row positions.
- Buffer-relative links, images, application marks, bookmarks, search matches, and persistent
  highlights are rebased or dropped with trimmed rows. The alternate buffer remains
  viewport-sized.
- Each resize advances the buffer generation and emits one coherent viewport event.
  `NativeTerminalSurface.ApplyOptions` now applies saved scrollback changes without replacing
  the terminal handle.

## 2026-09-17 - Streaming WebView highlighting and ruler cost
- Scan visible keyword highlights on parsed output, not on decoration-triggered renders.
  Scrolling and settings changes still schedule a coalesced frame pass.
- Cache rows by live marker positions so filling scrollback does not recreate decorations
  for every surviving line. Share one marker per row and build Unicode column maps only
  for changed rows with matches.
- Combine consecutive overview ticks with identical rectangles and colors using composed
  alpha, preserving density and paint order while reducing canvas calls on dense logs.
  Timed-out idle callbacks still index a bounded slice, avoiding starvation under load.
- Verified with sustained timestamped log output through the actual terminal page in
  Chromium, including full scrollback and first-render highlighting. This is not a
  measurement of a live SSH server's WebView2 process CPU.

## 2026-09-17 - Accelerated WebView terminal renderer
- Bundle upstream `@xterm/addon-webgl` 0.19.0 alongside the existing `@xterm/xterm`
  6.0.0. Both come from upstream commit `f447274f430fd22513f6adbf9862d19524471c04`;
  its MIT license ships as `LICENSE.xterm.txt`. The renderer includes the canvas-only
  resize repair recorded in `eng/webgl-canvas-resize.patch`.
  Source package: https://registry.npmjs.org/@xterm/addon-webgl/-/addon-webgl-0.19.0.tgz
  Upstream bundle SHA-256: `b85f8d4b3e9756bebb757e3fe47134d70f03ea3d6b187624426d2e2b65dec06c`.
  Patched bundle SHA-256: `ad88e422fe82aaadeeae42c0447ba071f4077ecec90c9f81d3df97b631359a52`.
- Activate after `term.open`, before the initial fit. WebGL caches glyphs in GPU
  textures rather than recreating DOM text rows during scrolling output.
- Initialization failure retains DOM rendering. An unrecovered context loss disposes
  only the renderer addon, refits with timestamp preservation, and reports the new
  terminal size. It does not recreate the terminal, clear history, or reconnect SSH.
- Native Edge at 125% display scaling, Intel Iris Xe: a fixed 600-line highlighted
  stream with full scrollback used 400 ms of renderer-thread task time with WebGL
  versus 3176 ms with DOM. These browser measurements are not whole-process CPU
  percentages and do not include GPU-process cost.
- Visually checked ANSI styles, Unicode, search selection, live theme/font changes,
  and alternate-screen cursor placement. Forced context loss preserved buffer text,
  selection, ingest timestamps, and subsequent input/output.
- The first GPU integration produced a user-reported blank session. A canvas-only
  pixel-size correction did not update the WebGL viewport or glyph resolution uniform.
  The resize path now calls the glyph renderer's resize handler and invalidates its
  matching model before repainting; it does not disable GPU rendering.
- `tests/Fixtures/Terminal/webgl-resize.html` reads real GPU pixels across canvas
  shrink, rounding correction, and restoration. It fails with the upstream bundle
  and passes with the patch. Also verified visible startup, typed commands, and
  1000 highlighted output lines in an isolated application using actual WebView2.

## 2026-09-25 - Crisp GPU text after device-pixel corrections

- User report: GPU-rendered text was sometimes blurry until the window was resized a
  little. At fractional display scaling, xterm rounds the canvas CSS size, so some grid
  sizes produce a device-pixel box one pixel off the grid (125% with a 13px font:
  81x25, 100x33 and 101x37 did; 80x24 and 97x31 did not). The ResizeObserver then
  resizes the drawing buffer, and the glyph renderer stretched the whole grid across
  it, resampling every glyph.
- The glyph renderer now sets its viewport and resolution to the grid's device size,
  anchored top-left. A larger buffer leaves a one-pixel strip; a smaller one clips the
  last pixel row or column. Glyphs keep their native pixels. Recorded in
  `eng/webgl-canvas-resize.patch`.
- `tests/Fixtures/Terminal/webgl-resize.html` now compares GPU pixels before and after
  a +1 and -1 correction. It fails with the previous bundle and passes with this one in
  headless Edge at 100% and 125% scaling.

## 2026-09-25 - OSC 52 clipboard writes

- Remote programs such as Claude Code, tmux and Neovim copy with `OSC 52`. The WebView
  terminal ignored it because the stock xterm.js bundle has no clipboard handler, so
  copying from a remote Claude Code session did nothing.
- `terminal.html` decodes `OSC 52 ; Pc ; <base64>` as UTF-8 and sends it through the
  existing `copy` message. The selection target is ignored; everything goes to the
  Windows clipboard.
- Write-only. `?` read queries are dropped without a reply, so a remote host can never
  read the local clipboard. Empty payloads (clear requests) and bad base64 are ignored.
- Read-only surfaces (recording playback and rewind) drop it, so replaying a recording
  never overwrites the clipboard. The native surface enables its upstream OSC clipboard
  policy under the same rule.

## 2026-09-25 - Unicode 11 widths, OSC 8 links and Shift+Enter
- Bundle upstream `@xterm/addon-unicode11` 0.9.0, from the same upstream commit
  (`f447274f430fd22513f6adbf9862d19524471c04`) and MIT license as xterm 6.0.0.
  Source package: https://registry.npmjs.org/@xterm/addon-unicode11/-/addon-unicode11-0.9.0.tgz
  Bundle SHA-256: `72353b5178e1a7382716df1cfedf8ab070eea655d38995bb9f4f284fe56e2f2b` (unmodified).
  xterm.js defaults to Unicode 6, which measures emoji such as 👍 as one cell. Remote
  `wcwidth` says two, so full-screen programs drifted out of step with the cursor.
- OSC 8 hyperlinks use a `linkHandler` that posts the existing `openLink` message, so
  they get the same HTTP(S)-only default-browser path as detected URLs. The upstream
  default was a `confirm()` dialog followed by `window.open`, which opens a WebView popup.
  Link text need not match its target, so hovering shows the real URI as a tooltip.
- Shift+Enter sends `ESC CR` (Meta+Enter), the newline chord Claude Code reads. It's the
  same binding Claude Code's `/terminal-setup` installs for VS Code's xterm.js terminal.
  It applies only on the normal screen: in the alternate screen (vim, less), `ESC CR`
  would leave vim's insert mode, so full-screen programs keep a plain CR. Bash
  leaves `ESC CR` unbound, so there Shift+Enter no longer submits the line; zsh and fish
  insert a newline. Enter-gated command discovery ignores `ESC CR`, which also fixes
  Alt+Enter being marked as a submitted command.
- Verified in headless Edge against the real page with CDP key and mouse events. The
  pre-change page failed the width, Shift+Enter and OSC 8 checks, and its link click
  blocked on the `confirm()` dialog.

## 2026-09-25 - XTVERSION reply and truecolor advertising
- The page answers XTVERSION (`CSI > q` / `CSI > 0 q`) with `DCS >|Resesh ST`. Over SSH,
  `TERM_PROGRAM` rarely arrives, and Claude Code's startup probe only asks for
  synchronized output (DECRQM 2026) once XTVERSION has replied; its environment fallback
  is an allowlist of terminal names. xterm.js already supports mode 2026, so without the
  reply Claude Code redrew without synchronized updates. The app binary carries no
  release version (only the installer is stamped), so the reply is the name alone.
- Remote shell integration exports `COLORTERM="${COLORTERM:-truecolor}"` in its launch
  environment. SSH forwards `TERM` but rarely `COLORTERM`, so chalk-based tools (Claude
  Code) chose 256 colours. The launch command doesn't depend on the server's `AcceptEnv`;
  a server-provided value wins.
- Every SSH session also sends `COLORTERM=truecolor` as an SSH `env` request, whatever its
  terminal type and with or without shell integration. Plain shells now open through
  the same pinned SSH.NET channel seam as integrated startup (env, pty, then shell
  instead of exec); `CreateShellStream` remains the fallback. Servers apply it only when
  `AcceptEnv` lists `COLORTERM`, and a refusal is ignored. Verified against user-mode
  OpenSSH sshd with and without `AcceptEnv COLORTERM`, for both shell and exec.
- The private tmux server adds `Tc` to its terminal overrides. Without it tmux quantizes
  RGB to the 256-colour palette for `xterm-256color` clients even when `COLORTERM` is set.
  Not yet checked against a live tmux.

## 2026-09-25 - Tab and taskbar progress
- Progress shows as a 3px WinUI `ProgressBar` along the bottom edge of the tab header,
  and on the window's taskbar button through `ITaskbarList3`, as in Windows Terminal.
  The icon slot already carries the connection dot and agent icon, so progress stays
  off it. The bar's track is transparent, so an idle tab keeps its normal underline.
- Sources: `OSC 9 ; 4 ; state ; percent` from the terminal (ConEmu's form, also read by
  Windows Terminal), and file-pane transfers. States 0 clear, 1 set, 2 error,
  3 indeterminate, 4 paused; error and paused without a percent keep the current value.
  Malformed reports are ignored. The agent tracker still ignores `9;4`.
- A multi-file transfer fills once across the batch instead of restarting per file.
- `TerminalProgress.Combine` gives one indicator for a tab (terminal and transfer) and a
  window (its tabs): error, then paused, then the least complete known percent, then
  indeterminate. Each window drives only its own taskbar button.
- A program that exits or disconnects without clearing would leave the bar stuck, so
  terminal progress clears when the command ends, a new prompt appears, or the tab
  leaves the connected state. A disposed tab clears its progress.
- Claude Code does not emit `9;4` to Resesh; it only does so for ConEmu, Ghostty and
  iTerm2. No agent-driven bar: the agent icon already shows that state.
- Verified in the running app by injecting each state through the page's output path:
  tab strip and taskbar button both show normal, error, paused, indeterminate and
  cleared. SFTP-driven progress was not exercised against a live server.

## 2026-09-25 - Shared keyboard shortcut table
- `src/Core/Input/KeyBindings.cs` is the one list of shortcuts. Window accelerators, the
  WebView2 page, the native surface, menus, the command palette and the new Keyboard
  Shortcuts screen (View menu, Ctrl+Shift+/) all read it. Nothing else hardcodes a chord.
- Chords are Windows virtual-key codes. The page matches `KeyboardEvent.keyCode`, which
  WebView2 reports as the same code, so every surface agrees on every layout. Labels for
  punctuation keys come from the current layout (`MapVirtualKey`).
- Scopes: App (anywhere; a focused terminal forwards it as one `shortcut` message),
  Window (outside the terminal only: Ctrl+F), Terminal (the surface runs it), SessionTree.
- Rules, enforced by tests: no Ctrl+letter or Alt+letter in the terminal (shell and tmux
  keys), no Ctrl+Alt (AltGr), no duplicate chord where both are active. Alt+Arrow group
  focus only takes the key while the window is split; otherwise the shell gets it.
- Zoom (Ctrl+= / Ctrl+- / Ctrl+0, Ctrl+wheel) is per tab, on top of the configured size.
- The native surface drops characters from a consumed chord until that key's key-up (or
  any other key-down or focus loss), replacing the old "skip next character" flag that
  could eat a real keystroke after Ctrl+digit. It has no API yet for Select All, Clear
  Scrollback or the scroll keys, so those keys still reach the shell there.
- Dialog shortcuts do nothing while another ContentDialog is open (WinUI allows one).
- Verified live through CDP and UIA: forwarding, tab cycling and numbering, move, split,
  Alt+Arrow (and pass-through unsplit), clone, restart, close with confirmation, zoom,
  find, clear, full screen, sessions pane, and the shortcuts screen with search. Not
  exercised: Window-scope and tree keys with a real keyboard (synthetic OS input is
  blocked in the test rig), copy/paste (to leave the clipboard alone), native surface.

## 2026-09-28 - Session tree rebuilds reconcile in place
`RebuildTree` used to clear `RootNodes` and repopulate it, which recreated every
container and scrolled the tree back to the top after any add, delete, move, rename
or drop. It now reuses the previous generation's nodes (folders by expansion key,
sessions by id when their folder and scope are unchanged) and patches the bound
collections in two passes: detach nodes that no longer belong in a collection
(including ones the TreeView moved during a drag), then insert and reorder to match
the model. The model is still the source of truth for order. Selection survives a
rebuild; only nodes that left the tree are deselected. A leaf whose session changed
folder is recreated because `FolderPath` is fixed per node.

## 2026-09-29 - Store files are never saved over when unreadable
Every JSON store (sessions, SSH keys, highlight rules, settings, workspaces) loads
through `AtomicFile.Load`. A file that exists but will not parse is copied to
`<name>.unreadable-<timestamp>` before anything can be written, and the startup notice
names the copy. When the data came from `.bak`, the next save discards the unreadable
primary instead of rotating it over the only good backup. Before this, sessions,
keys and highlights silently loaded empty, and startup's built-in shell sync saved
twice, which pushed the user's original file out of `.bak`. Known hosts keep their
own stricter path: an unreadable trust file blocks SSH rather than loading empty.

## 2026-09-29 - Native terminal parked off master
The Microsoft Terminal surface (parity phases 0-9, about 5,100 lines of C# plus tests,
build scripts and upstream patches) never shipped: it compiled only with
`EnableNativeTerminalWip`, and every terminal feature had to be written twice, once
in xterm.js page code and once in C#. The two cannot share that logic because the
xterm path runs it inside the page. The work is kept on the `native-terminal` branch
(tag `native-terminal-parked`) and removed from master. `TerminalSurface` stays as
the abstraction between the tab and its renderer.

## 2026-10-07 - Native Fluent buttons and dialogs
Buttons use the stock WinUI fill, elevation border and corner radius; only text color
and the accent follow the session palette. Dialogs and Welcome no longer repaint button
backgrounds and borders, and tab-strip actions use Fluent's subtle fills. Every XAML
dialog sets `Style="{StaticResource DefaultContentDialogStyle}"`: WinUI does not apply
the implicit `ContentDialog` style to an `x:Class` subclass, so without it the dialog
falls back to the legacy template (square corners, regular-weight title, no footer
band). A minimal WinUI 2.3.6 app reproduced this with a one-element XAML dialog.

## 2026-10-07 - libghostty-vt terminal surface
- `RESESH_TERMINAL_SURFACE=ghostty` gives live tabs `GhosttyTerminalSurface`: libghostty-vt
  (ghostty-org/ghostty, commit pinned in `eng/ghostty-vt.json`, built unpatched by
  `eng/build-ghostty-vt.ps1`) parses on the backend reader thread; a Direct2D/DirectWrite
  renderer presents into a `SwapChainPanel` on the next `CompositionTarget.Rendering` after a
  write, then unhooks so idle tabs cost nothing. Playback and the rewind player stay on WebView2.
  Measurements that motivated it: `tools/terminal-bench/RESULTS.md`.
- Every libghostty-vt layout the library marks unstable (sized structs, implicit enum values,
  callback payloads) stays in `src/Terminal/Ghostty/native/reseshvt.c`. C# sees flat cells, one
  event callback and an ABI number checked at load. The shim owns an SRW lock: writes hold it,
  frames hold it only for `begin_update`.
- Rendering: dirty rows draw into a retained opaque canvas (ClearType) that is copied to the
  flip-model back buffer each present. Glyph runs advance whole cells; pictographs prefer Segoe UI
  Emoji, and grapheme clusters (mode 2027 on by default) draw through DirectWrite layout.
- Rewind keyframes are the library's VT formatter output, which the existing player replays.
  They are taken on the parsing thread, and output timestamps stay strictly after the last
  keyframe so replay (events with time > keyframe time) never drops a chunk.
- Find uses the library's search (case-insensitive ASCII, no regex); selection uses its gesture
  API (double click word, triple click line, autoscroll). Overlays (find bar, scroll bar) are
  plain XAML over the swap chain, and input whose source is an overlay never reaches the shell.
- Command marks, history capture and prompt context are `GhosttyCommandTracker`, a port of
  addon-ruler.js that reads the terminal only through `ICommandBuffer` (tracked grid refs and
  per-line text from the shim), so `tests/Terminal.Tests` runs it on a fake buffer. OSC 133
  arrives through libghostty-vt's semantic-prompt callback with the cursor and a marker captured
  in C while the output is parsed, because the C# side handles it a dispatcher turn later.
- Keyword highlights match rows as the renderer reads them (so only what is on screen), and
  the ruler's highlight lane is a separate whole-scrollback index keyed by virtual lines
  anchored to a marker. Host patterns compile non-backtracking when possible, otherwise with a
  50 ms match timeout: they run over untrusted output.
- Rewind and recording playback also use the ghostty surface: the grid is pinned to the recorded
  size and replays run on a worker thread while rendering pauses. Playback builds VT keyframes
  every 10 s or 1 MiB once, like terminal.html, but a forward seek only writes the events since
  the current position, so playing never rebuilds from a keyframe.
- 2026-10-08: ghostty is the default for live tabs and playback. RESESH_TERMINAL_SURFACE=webview
  keeps WebView2 + xterm.js, which is also the automatic fallback when the native libraries are
  missing; Release builds warn and the installer fails without them.
- 2026-10-08 profiling (dotnet-trace thread-time + gc-verbose, in-app flood of 8 MB logs):
  the parser was never the cost. Fixed: the recorder flushed per fragment (AutoFlush, four
  writes per .log line) - now at most every 250 ms with a timer for the tail, and cast lines
  go through a reused Utf8JsonWriter; the ruler painted one XAML Rectangle per tick - now one
  WriteableBitmap, uploaded only when pixels change; annotations ran every frame - now at most
  every 100 ms; highlights re-matched rows that only scrolled - now cached by row text; the D2D
  brush color is set only when it changes. App CPU for the logs flood went 5.9 s -> 3.8 s
  (WebView2 9.2 s -> 8.1 s, it shares the recorder), tiny-writes 9.0 s -> 3.2 s.
- 2026-10-08: IME, the emoji panel, dictation and the touch keyboard work through a hidden
  TextBox parked on the cursor cell that holds keyboard focus (xterm.js's textarea approach):
  XAML connects text services only to text controls, and WinUI exposes no CoreTextEditContext
  for desktop windows. Encoded keys are handled in the surface's PreviewKeyDown first; the box
  flushes on TextChanging (TextChanged is not raised for every change).
- Screen readers (UIA text) are parked in FUTURE.md: the WebView surface never enabled them.

## 2026-10-08 - WebView2 and xterm.js removed

The ghostty surface replaced `TerminalControl` and `src/Terminal/wwwroot` entirely, after a
parity pass against the page: links (OSC 8 and plain URLs), OSC 9 / 777 notifications and 9;4
progress (the shim rebuilds the raw payloads the page forwarded), XTVERSION "Resesh", focus
reporting, wheel behavior (Ctrl zoom, touchpad accumulation, alternate-screen arrows), Alt
rectangle and Shift extend selection, underline styles and colors, bold-bright, the ruler's
theme colors and calm split presentation, the whole-lane ruler card and click, line
timestamps (`GhosttyLineTimes`), and command marks during rewind and playback.

- Gone with it: the tab hold/fade timers that hid WebView2's gray fill (a terminal now shows
  its theme background until its first frame, and collapsing a SwapChainPanel exposes
  nothing), the Painted event, the WebView2 runtime in the setup bundle, the page's JS tests
  and the WebView side of tools/terminal-bench.
- Kept, with corrected reasons: window shortcuts are still forwarded by the terminal (it
  consumes keys before window accelerators see them); the splitter hit target and the tab
  drop overlay still sit above terminal content.
- No fallback: missing native libraries are a build error, and at run time the surface
  factory throws with the reason. Development builds run eng/build-ghostty-vt.ps1 first
  (demo.ps1 does it when needed); CI builds both architectures and caches the output.
- Naming: libghostty-vt only parses and models the screen; rendering (Direct2D/DirectWrite),
  input, the ruler, find UI, marks and history are ours. The code moved to
  `src/Terminal/Native` (`Resesh.Terminal.Native`, `NativeTerminalSurface`, `TerminalRenderer`,
  `TerminalRuler`, `CommandTracker`, ...) and the C shim to `Native/Shim`; only the interop layer
  (`GhosttyNative` and its structs) and the library's build files keep the Ghostty name.
- Deferred: find match-case and regex (libghostty-vt's search is literal and ASCII
  case-insensitive; needs our own scrollback search).

## 2026-10-11 - Store mutations publish only after persistence succeeds
- Sessions, identities, SSH keys, workspaces, settings, and highlight rules prepare detached
  candidate state, save it atomically, then publish it to readers. Failed writes leave the
  live state unchanged, and change notifications follow publication. The recovered-backup
  preservation flag is cleared only after a successful write.
- Multi-collection operations (folder moves/deletions, imports, and highlight draft merges)
  publish their complete candidate together; a later successful save cannot accidentally
  persist changes from a previously failed operation.

## 2026-10-11 - Native terminal device recovery, markers and synchronized output
- GPU loss rebuilds the shared D3D/D2D/DirectWrite resources once per device generation
  on the render UI thread, then rebuilds every live renderer and reattaches its composition
  swap chain. Terminal state and connections survive; each surface requests a full repaint.
- Tracked marker IDs remain array indices plus one across geometric capacity growth,
  capped at 1,048,576 live slots. Managed owners release invalid markers when their lines
  leave scrollback instead of retaining unusable native references.
- Shim ABI 5 adds a render-held flag to frame metadata. libghostty-vt's render-hold callback
  starts a monotonic one-second deadline; reads during mode 2026 retain the previous frame.
  Surfaces continue requesting composition frames until release or timeout, and timeout
  resets the native mode, so a stalled program cannot freeze the display indefinitely.

## 2026-10-11 - Explorer SSHFS mounts use the app's trusted host key
- Accepted host keys now retain the public key blob as well as the fingerprint. Legacy
  files and backups remain readable; terminal and SFTP handshakes backfill a missing blob
  only when it hashes to the already trusted fingerprint. Imports still cannot replace
  any existing endpoint's trust.
- Every Explorer mount uses foreground `sshfs.exe` with `StrictHostKeyChecking=yes`,
  a per-mount known_hosts file in a current-user-only temporary directory, and no global
  known_hosts fallback. Its line uses `session.Host`, OpenSSH's non-default-port bracket
  form, and the blob's leading SSH key type (not an RSA signature algorithm). The mount
  owns and deletes the file; fingerprint-only entries must reconnect the terminal first.
- The password UNC route is removed: SSHFS-Win's [`do_svc` defaults](https://github.com/winfsp/sshfs-win/blob/master/sshfs-win.c)
  explicitly pass `UserKnownHostsFile=/dev/null` and `StrictHostKeyChecking=no`, so that
  provider does not verify against a safe trust store. Password mounts now use the same
  verified direct process with `password_stdin`; the password is never a command-line
  argument. Key mounts retain the session's own IdentityFile and the existing refusal
  of passphrase-protected keys.
- Both redirected output pipes are drained asynchronously for the mount's entire life;
  startup failure messages retain a bounded stderr tail rather than letting an unread
  pipe stall the filesystem process.

## 2026-10-11 - Local process lifetime and Claude hook notifications
- Local shells use a SafeProcessHandle. Launch pins it before scheduling the exit waiter;
  the waiter retains the native handle through both its wait and exit-code read. Current
  directory queries also pin across all remote-memory reads. Stop terminates the tree
  and disposes ownership without joining the waiter, so a remaining reader, not Stop,
  closes the native handle. The initial process thread handle is released even when
  launch fails before resume. Stop and exit-event delivery share a short serialization
  gate so a user stop cannot be followed by an Exited event.
- Claude Code command hooks have no controlling terminal and capture stdout. Following
  [Emit terminal notifications](https://code.claude.com/docs/en/hooks#emit-terminal-notifications),
  they now return constant `terminalSequence` JSON rather than opening `/dev/tty` or
  `CONOUT$`. Claude allows OSC 777, but rejects our OSC 7377: the adapter uses
  `OSC 777 ; notify ; resesh-agent ; id=claude ; state=… BEL`. Only that exact reserved
  title selects structured parsing; other titles remain generic notifications, with
  the same percent-decoding and label sanitization as OSC 7377.
- POSIX uses `printf '%s\n' '<json>'`; Windows uses `echo '<json>'`, whose single-quoted
  argument is literal in both Git Bash and PowerShell. JSON Unicode escapes keep ESC
  and BEL off the command line. Hooks ignore stdin, inspect no tool arguments, and
  return no approval decision. Claude only emits terminalSequence in interactive
  sessions while its interface is visible; other terminals may display the reserved
  title and structured body as a desktop notification. Codex and shell wrappers are
  unchanged.

## 2026-10-11 - Process-wide persistent shell reservations
- One thread-safe registry owns `(saved session id, tmux slot)` across all windows.
  Each terminal view owns its reservation, so tab transfer preserves ownership. Planning
  and claiming share one critical section after remote discovery; construction-time tab
  snapshots and provisional viewmodel slot allocation no longer determine ownership.
- Pickers recheck explicit resume claims and re-plan new-shell choices when they return.
  Reconnect keeps its selected target only if it can claim it. Failed startup releases
  the claim; disposal also prevents a late cancelled worker claiming another slot.
- Ending detached shells temporarily claims each deletion target until its exec completes,
  skipping shells claimed since discovery. The pending new shell reserves a slot outside
  deletion targets, then atomically switches to a free slot after re-listing survivors.
  A stopped tab keeps its selected shell reserved for reconnect until it closes or switches.

## 2026-10-13 - System font fallback for characters outside the terminal font chain
- The renderer's chain was the configured families plus a fixed list, so any script outside
  it (Thai, Lao, Tibetan, Khmer, Cherokee, Mongolian...) drew the primary font's missing-glyph
  box. A lookup that finds no glyph in the chain now asks DirectWrite's system font fallback
  (`IDWriteFontFallback::MapCharacters`, base family = the primary font, locale = the UI
  culture) and appends the family it names to the chain for all four styles, so later lookups
  and glyph runs treat it like any other face. Misses are cached per codepoint like hits.
- Fallback glyphs keep their own metrics and advance whole cells, the same treatment the
  fixed list already gets; proportional scripts can look tight. Private-use codepoints
  (Nerd Font icons without the font installed) have no system mapping and stay a box.
- Nerd Font icons: `Symbols Nerd Font Mono` (nerd-fonts v3.4.0, MIT, 2.5 MB) ships in
  `Fonts/` beside the app, as Ghostty, WezTerm and kitty do, so oh-my-posh and starship
  prompts draw without the user installing or selecting a patched font. It is loaded
  from its file as a font face, with no font collection or install step. It sits after
  the configured families, Cascadia Mono and Consolas and before Segoe UI Symbol, whose
  own private-use glyphs would otherwise claim some icon codepoints. An installed family
  of the same name is used instead of the bundled file, and a configured Nerd Font still
  wins because it comes first. Bold and italic reuse the one face.
- Icon runs draw with `NaturalSymmetric` rendering and grayscale antialiasing. The font is
  unhinted, so DirectWrite's default at 12-13px smoothed horizontally only and the icons
  looked stair-stepped; ClearType also put color fringes on their solid shapes. Text keeps
  the default ClearType mode. Detail finer than a pixel (the gap in the Windows logo at
  13px) stays soft.
- The mapping lives in `SystemFontFallback` with no device dependency, so it is unit-tested
  against the machine's installed fonts.

## 2026-10-14 - Jump hosts, proxies and tunnels
- A jump host is a reference to another saved SSH session (`Session.JumpHostId`), not a
  host string. Each hop logs in through the same login resolver as any session (own
  credentials, identity, folder identity, prompt) and has its own host-key decision, stored
  under its real host and port. Chains resolve at connect time (`JumpRoute`) and refuse a
  missing session, a non-SSH session, a loop, or more than eight hops. Deleting a session
  leaves the sessions behind it pointing at nothing; they fail to connect with a message
  naming the missing jump, and the editor shows "(deleted session)".
- Mechanism: each jump opens an SSH.NET `ForwardedPortLocal` on 127.0.0.1 with port 0
  (the system picks one) to the next host, and the next connection dials that port.
  SSH.NET has no public way to run a handshake over a direct-tcpip channel; the
  alternative was reflection into its session internals. The cost of the public route: the
  loopback port stays open for the life of the connection, so another local process can
  reach the next host's SSH port through the jump. It still has to authenticate there.
- Every connection opens its own chain (terminal, file pane, session manager) and closes
  it with itself. Sharing one chain between a tab's connections would save logins on the
  jump but tie their lifetimes together; the file pane reuses the tab's resolved hop
  credentials instead, so it does not prompt again.
- The forwarded port always accepts, so the usual TCP preflight proves nothing behind a
  jump. `SshJumpChain.Probe` connects through it and waits for the first byte of the
  server's greeting: a closed connection means the jump could not reach the host (with the
  jump's own reason when it gave one), and 20 seconds of silence is a failure. Without it
  an unreachable host took the full two-minute handshake timeout to report.
- Prompts go hop by hop: each host's login is asked for when the connect reaches it
  (`resolveLogin`, marshalled to the UI thread like the host-key decision), then its host
  key, then the next host. A jump that is unreachable or refuses its login stops before
  anything is typed for the hosts behind it. Within one host the login comes before the
  key, as on a direct connect: SSH.NET needs the credential before it dials. Jump prompts
  are titled with their place on the route ("Jump host 1 of 2: bastion") and say which
  session they are on the way to; the host-key dialog carries the same line. One dialog
  for the whole route was rejected: later keys are not known until earlier hops are in,
  and a host-key decision should not share a button with a password form. The file pane
  and session manager still resolve the route up front; they reuse what the tab resolved.
- A failure on the way carries `SshSessionException.JumpSessionId` and a message that names
  the jump. The "update this identity's password" offer only follows a rejection by the
  session's own host.
- Telnet sessions can use a jump host: the chain carries the TCP connection and the telnet
  session owns and closes it. The status line says it is unencrypted past the jump.
- Proxies (SOCKS5, SOCKS4, HTTP CONNECT) use SSH.NET's built-in support, per session, with
  the password in Credential Manager under `Resesh:Proxy:<session id>`. A session uses a
  jump host or a proxy, never both; a jump host may itself be reached through a proxy.
  SOCKS5 is handed the host name, so names only the proxy can resolve work (test-pinned).
  Telnet has no proxy support. Backups do not carry proxy passwords.
- Tunnels (local, remote, dynamic) are saved per session and belong to the terminal tab's
  connection. They start after authentication and before the shell opens, so their notices
  are not mixed into shell output; a tunnel that cannot start (port in use, refused by the
  server) is reported and never fails the connect. A second tab of the same session finds
  the ports taken and says so. The Tunnels dialog adds, stops and restarts them on a live
  connection, optionally saving new ones with the session.
- Explorer access through SSHFS-Win is refused for a session behind a jump host or proxy:
  `sshfs.exe` dials the host itself. The file pane works.
- Importers: OpenSSH `ProxyJump` (the last hop of a chain) and PuTTY's SSH proxy link to a
  session of that name or host when one exists; PuTTY SOCKS and HTTP proxies import without
  their passwords. Backup import remaps jump references with the session ids.

## 2026-10-19 - Moving a tab between split groups from the keyboard

- Alt+Shift+arrow moves the active tab to the neighbouring group, the one Alt+arrow would
  focus. Ctrl+Alt+arrow was the obvious pick but is AltGr on many European layouts; Ctrl+Shift
  up and down are already Previous/Next Command. Like Alt+arrow, the keys go to the shell
  when the window is not split, since shells and editors use them for word motion.
- Going left or right into a stack of groups, the tab goes to the topmost one that shares the
  edge (`preferTopmost`), not the most centered one Alt+arrow focuses, so where it lands
  does not depend on the panes' heights.
- The tab goes to the end of the target group. Pinned tabs stay put, as they do when dragged.
  With no group in that direction the key does nothing; it does not create a split.
- Animation: when the tab's old group keeps other tabs, the layout does not change, so only
  the tab's own view slides from the old pane to the new one at its final size, with the
  target pane and its ancestor grids raised (ZIndex) so it draws over its neighbours. When
  the tab was the group's last, the group collapses and the existing pane motion plays instead;
  sliding the tab as well would fight the growing pane's clip.

## 2026-10-19 - Bind lists, not arrays of nested types, under Native AOT

Opening the commands panel crashed AOT builds with `ArgumentException: Value does not fall
within the expected range` from `ItemsControl.ItemsSource`. The panel bound a
`CommandItem[]`, where `CommandItem` is nested in `CommandsPanel`. CsWinRT's AOT vtable
lookup keys that array as `CommandsPanel.CommandItem[]`, but the runtime type name is
`CommandsPanel+CommandItem[]`, so the lookup misses, the object reaches XAML without
`IBindableIterable`, and the setter fails with E_INVALIDARG. `List<CommandItem>` is keyed with
the `+` form and works, even for a private nested type. Bind a `List<T>` (or a top-level
type) rather than an array of a nested type. JIT (Debug) builds don't show the problem.

## 2026-10-20 - Underline OSC 8 links across soft wraps

OSC 8 hover detection must collect the whole visible link run, not just the pointer's row.
The URI still opens correctly with a row-only hit, which hid the missing underline on the
other rows. Resolve the run in `TerminalCommandBuffer`, crossing a row boundary only when
it is soft-wrapped and the next cell has the same URI. Hard line breaks, different URIs,
unlinked cells and viewport edges stop the run. Plain-text URL detection is unchanged.

## 2026-10-21 - Paste Windows line endings as LF

libghostty-vt's paste encoder (pinned b699ea7) turns each LF into CR when bracketed paste is
off, as xterm does, so Windows clipboard text with CR LF line endings arrived as CR CR: two
Enters per line. With bracketed paste on, the program saw CR LF as written.
`TerminalPaste.Normalize` turns CR LF and lone CR into LF before `rvt_paste`, giving one
Enter per line unbracketed and plain newlines bracketed.

Copy already joins soft-wrapped rows (`unwrap = true`). Inbox ConPTY on Windows 11 26200
leaves cmd and PowerShell long lines soft-wrapped, including after a resize. Line breaks in
copied text come from programs that wrap text themselves and write real line breaks
(full-screen apps such as Claude Code, tmux, vim). The terminal cannot tell those breaks
from intended ones.
## 2026-10-24 - Match WinUI template parts by base type under Native AOT

Release (AOT) builds showed a ~6px strip-coloured gap before the first tab that Debug builds
didn't. `NormalizeTabStripTemplate` trims WinUI's built-in tab-strip insets by finding named
template parts and casting them, but under AOT CsWinRT hands back some parts as their nearest
projected base type: `TabsItemsPresenter` arrives as `FrameworkElement`,
`ScrollContentPresenter` as `ContentPresenter`, `ItemsStackPanel` as `Panel`, and
`TabViewListView` as `ListView`. The `is ItemsPresenter` / `is ScrollContentPresenter` checks
silently failed, so the 4px header, 1px padding and 2px column stayed. Cast template parts
to a base type that has the members you need (and reach children through
`VisualTreeHelper`), and check template tweaks in an AOT build, not only Debug.

## 2026-10-28 - libghostty-vt 1.4.0, with Kitty graphics off

Moved the pin from b699ea7 (1.3.2-dev) to the v1.4.0 tag (83fb956), which needs Zig 0.17.
Between those commits the C API only gained things (render-state images, compression,
snapshot images, `CSI 19 t`); nothing the shim calls was renamed or renumbered, so it built
unchanged and the shim ABI stays at 7. The 1.4 security fixes include crashes, hangs and
file reads in Kitty graphics handling.

libghostty-vt accepts Kitty images by default (10 MB per terminal) but the renderer never
draws them, so a program would see the probe answered and send images that only cost
memory. `rvt_new` sets `GHOSTTY_TERMINAL_OPT_KITTY_IMAGE_STORAGE_LIMIT` to 0, which turns the
protocol off; programs fall back to other image formats or none. Since 1.4 a full reset
keeps the limit. Drawing images would mean re-enabling it and walking
`GHOSTTY_RENDER_STATE_DATA_IMAGE_ITERATOR`.

## 2026-10-28 - Compress idle scrollback on Ghostty's timings

libghostty-vt 1.4 compresses cold scrollback pages, but only when the host asks: it has an
activity token that changes when the scrollback does (output, resize, viewport scroll, erase)
and an incremental `ghostty_terminal_compress` step. Ghostty's renderer
(`src/renderer/Thread.zig`) waits 250 ms after the token last changed, then steps every 1 ms
until done. It never waits for the terminal lock: if the lock is busy or the token moved, it
tries again 250 ms later. Resesh copies those timings.

- The shim's `unlock()` checks the token, so every export is covered without each one
  deciding. When the token has moved and nothing is scheduled, it raises
  `RVT_EVENT_COMPRESS` once (ABI 8). `NativeTerminalSurface` handles that event inline (no
  UI dispatch) by arming a one-shot thread-pool timer.
- `rvt_compress` try-locks and returns WAIT (busy or changed: retry in 250 ms), PENDING
  (step again) or DONE (stop until the next event). The C# tick also gives up on a busy
  `_termGate` rather than holding up the reader thread.
- Windows timers can't wait 1 ms, so a tick runs steps for up to 2 ms, then reschedules.
- The timer is only ever re-armed, never cancelled. Cancelling on DONE could race an event
  raised just after the shim cleared its scheduled flag and drop it.
- Reading history (search, copy) expands pages without changing the token, so they stay
  expanded until the next output or scroll. Ghostty behaves the same way.
- On Windows the library frees pages with `DiscardVirtualMemory`: the working set (Task
  Manager's memory column) drops, the commit charge doesn't. In the native test, 20,000
  styled log lines went from 20.9 MB resident to 0.74 MB in 57 steps.

## 2026-10-27 - A session's theme override colors its tab

Session theme overrides used to stay inside the terminal so a tab strip never mixed themes.
Now the override colors the session's tab header too, so a production host given Crimson,
for example, stands out from the rest. A separate opt-in checkbox was tried first and
dropped: it was easy to miss, and a theme override is already a deliberate choice to make
a session look different. The choice lives on `TabViewModel.TabTheme`, and every tab-header
color binds to it, so `PresentationValues` still never reads session overrides.

When split, the focused pane is outlined like a folder in its focus color, which comes from
the active tab's session theme (`MainViewModel.ActiveSessionTheme`) when it has one. The
sides rise from the bottom to the top of the pane's content, and the line under the tab
strip carries the top edge to the selected tab, which stays open. A session whose theme
differs from the app's is outlined even in a single pane, and on every side: where there
is no gutter (the window edges), the edge takes the pane's own outermost pixel. Coloring whole gutters
did not work: a gutter runs the full height of the split, up through the tab strip, and a
column gutter can border several stacked panes. So gutters stay neutral, and an overlay
(`PaneFocusFrame`) draws the sides over the exact gutter pixels, keeping each seam one
pixel. It is placed from layout offsets rather than rendered bounds so pane motion doesn't
skew it, and it steps aside while a gutter is hovered or dragged.

## 2026-10-28 - Kitty clipboard writes copy plain text only

Since libghostty-vt 1.4, Kitty clipboard protocol (OSC 5522) writes reach the same
clipboard_write callback as OSC 52, so they worked with no shim change, and the program gets
a DONE reply. A 5522 write can carry several MIME types in any order, though, and the shim
copied the first `text/*` one, so a program sending `text/html` before `text/plain` put raw
markup on the clipboard. The callback now copies only `text/plain` (with or without
parameters such as `;charset=utf-8`) and answers ENOSYS when there's none, so the program
knows the copy didn't happen.

Reads stay off, as with OSC 52: no clipboard_read callback is installed, so 5522 reads and
type lists get EPERM, OSC 52 `?` gets no reply, and `CSI ? 5522 $ p` reports paste events
unsupported. Paste events are on the ROADMAP backlog.

## 2026-10-28 - The session agent keeps its own Ghostty pin until its patch is ported

The libghostty-vt 1.4.0 update moved `eng/ghostty-vt.json`, which `build-agent.ps1` also
built the agent from, and `eng/agent/ghostty-vt-formatter.patch` (OSC 133 marks in the VT
snapshot sent on reattach) doesn't apply to 1.4: upstream rewrote the formatter for 1.4's
speedups, and 11 of the patch's 21 hunks fail. 1.4 still doesn't write OSC 133 itself, so
the patch is still needed. `agent.json` can now pin its own `ghostty` and `zig`, and does:
b699ea7 (1.3.2-dev) with Zig 0.16, the inputs agent 0.8.1-resesh.2 was built from, so the
revision stays at 2 and hosts keep the binary they have. When moving `eng/ghostty-vt.json`,
build the agent too.

Removing the override takes more than the patch. Porting the patch was the easy part (1.4
writes OSC 8 links in VT output itself, so only the OSC 133 half is left, and its test
passes on 1.4). The blocker is that 1.4 needs Zig 0.17 and our zmx fork builds only with
0.16. Upstream zmx moved to 0.17 (07c89c0) after freezing its IPC wire format (35b8783,
"existing daemons must be killed before upgrading"): the header gained a protocol version,
and tag 22, our `StatGet`, became `Capture`. An app update reattaches with the new agent
(`AgentPersistence.ResumeCommand` uses the current version's path), so on that upstream a
new agent couldn't reach sessions an older one started, and users would lose them. The 0.17
commit alone doesn't fit our older fork either; it builds on upstream's restructuring. The
way forward is to rebase the fork onto upstream and have the app reattach each session with
the agent version that started it (old versions stay installed), then raise the revision.
That's on the ROADMAP; until then the agent stays on 1.3.2.

## 2026-10-28 - Glyph Protocol off

libghostty-vt 1.4 enables the experimental Glyph Protocol (APC `25a1`) by default: it answers
support queries and stores glyphs programs register for Private Use Area code points. The
renderer never draws them, so a program that asked would print code points that show as
empty boxes instead of using its fallback. `rvt_new` turns it off with
`GHOSTTY_TERMINAL_OPT_GLYPH_PROTOCOL`, as for Kitty graphics, and the queries get no reply.

## 2026-10-28 - Tabbed dialogs size their sections from the measured template

ContentDialog's template puts the title and content inside a ScrollViewer named
`ContentScrollViewer` whose vertical scrolling is *disabled*, so content taller than the
dialog is clipped, not scrolled. The session editor guessed the chrome as a fixed 250 px of
window height; when the guess was low, the last fields were cut off with no way to reach
them. `DialogSizing.FitSections` now measures the form's offset inside `BackgroundElement`
and the `CommandSpace` row, and gives the section host whatever is left (up to its preferred
height), re-fitting when the window or the form above the host changes.

The session editor's Terminal tab held about 770 px of fields in a 480 px host, so it always
showed a scrollbar (a full one, for anyone with "Always show scrollbars" on). Appearance
overrides, icon and color moved to their own Appearance tab, which the local profile editor
now shares.

## 2026-10-28 - Workspaces switch on the rail and stay connected

A window now holds every workspace it opens. The one it shows is laid out as before; the
others are *parked*: their tab groups move to `MainViewModel.BackgroundGroups`, their group
views leave the visual tree with `TabGroupView.IsParked` set (terminals stop drawing, never
take focus), and their tabs are flagged `IsInBackgroundWorkspace`. `AllTabs` and `GroupOf`
include parked tabs, so `App.WindowFor`, the close prompt, pinned-tab saving and settings
still reach them; `ShownTabs` and `Groups` are what is on screen. Anything that reveals a tab
goes through `FocusGroup`, which brings a parked workspace back first.

- Home is the workspace with no id: the tabs that belong to no saved workspace. It is always
  open. The rail shows Home and the workspaces only once one exists; + is always there.
- Leaving a workspace, closing it, and closing the window save its layout (`AutoSave`), so a
  rail button reopens what was there. An all-empty layout or a deleted workspace is not
  saved over. "Update from current layout" stays for Home and for explicit copies.
- New workspace from Home *moves* Home's tabs into it instead of copying the layout, because
  a copy would open every connection a second time when its button is clicked. For the same
  reason a workspace is open in one window at most: its button in another window goes there.
- Showing a workspace no longer asks to replace the current layout; nothing closes. "Open
  additively" remains, as "Add to current layout".
- A terminal still connects on its first `Loaded`. Startup restores Home's layout and then
  shows the last workspace, so Home's tabs connect when Home is first shown.
- Ctrl+Shift+1…9 pick rail positions (1 is Home) and pass to the shell when there are no
  workspaces. Ctrl+Alt stays unused because it is AltGr on many layouts.
- `SplitOrientation` is not on the camel-case enum list, so it persists as a number
  (`0` = columns). Changing that now would need a reader for both forms.

## 2026-10-29 - Workspace buttons use monochrome glyphs, not colours

Workspace rail buttons first drew the name's initials on a colour from the id, or a session
icon and chosen colour. The colours clashed with the monochrome tool icons above them, and
coloured session logos looked out of place on the rail. A workspace now picks one of a fixed
set of Segoe Fluent Icons glyphs (`WorkspaceAppearance.Icons`), drawn bare in the rail's own
brushes like the tool icons above, so it follows every theme including High Contrast. No icon still
draws the initials.

- Every glyph in the set also exists in Segoe MDL2 Assets, the Windows 10 fallback. Check
  any new one in both fonts. Home's glyph is not in the set, so no workspace looks like Home.
- Segoe Fluent Icons has no database glyph, so Database is path data on a 16×16 grid drawn
  with a 1px stroke, which matches the font's weight. `WorkspaceIcon` holds a glyph or a path.
- The picker's filter also matches keywords ("sql", "k8s", "prod"), and Enter saves the first match.
- Icon keys are saved, so never rename one. A key the set does not know (such as a session
  icon saved by the first rail build) draws the initials.
- Middle-click on a rail button closes that workspace, as it closes a tab, through the same
  confirmed path as the menu. The menu lists Close workspace even when it is closed (disabled),
  so the gesture is discoverable. winapp ui cannot send a middle-click; check it by hand.
- `Workspace.ColorTag` is gone. JSON ignores the unknown field, so older files load and lose
  it on the next save.

## 2026-10-29 - Workspace switches slide, never fade

Switching workspaces slides the shown workspace 24 px into place over 170 ms (the pane motion's
duration and ease-out), from the side of the rail its button sits on: lower in the rail rises
from below, higher drops from above. The workspace being left goes at once. `GroupArea` and
`PaneFocusFrame` are translated together, each with an inset clip that opens in step, so
panes never draw over the title bar or status bar while they move.

- No fade or crossfade: a terminal's swap chain composes near-black under partial opacity
  (see the pane motion), and a crossfade would keep the parked workspace drawing.
- The rail marker is drawn at full height and scaled, so its change animates through a
  `ScaleTransition` instead of snapping. Its duration is bound to zero when Windows animation
  effects are off; the slide checks the same setting.
- The workspace reopened at startup does not animate. A switch during a slide restarts it.

## 2026-10-29 - Workspace initials and the rail hover card

A workspace can have its own initials (`Workspace.Initials`), set in the icon dialog beside
the preview. Up to three characters as a reader counts them (`StringInfo` text elements, so an
emoji or accented letter is one), spaces removed and case kept; blank falls back to the
letters from the name. Typing initials selects the Initials choice, since only it draws them.

Rail buttons show a hover card instead of a tooltip: name, switch shortcut, status (showing,
open in the background, open in another window, not open) and the background alert. WinUI's
ToolTip waits before opening and has no setting for the delay, which is slow when scanning a
column of icons, so the card is a `Popup` opened on `PointerEntered` and closed on
`PointerExited`. It also opens for keyboard focus, never for touch, closes when the context
menu opens or a drag starts, and follows the item's property changes while it is up. The
button's automation name still carries the same text for screen readers. The rail's tool buttons (side pane toggle, Sessions, Workspaces, Recent sessions, Recordings, Settings) use the same card with a name, a line on what they are for and any shortcut; NavigationView adds its own tooltip to compact items that have none, so each is given a hidden one.

## 2026-10-29 - Settings opens from the foot of the rail and follows the shown workspace

The Settings gear moved from the title bar to the bottom of the left rail, apart from the
pane tools and the workspaces, as in most rail-based apps. It opens the same Settings tab;
Settings is not a side pane (its section list, forms and terminal preview need the tab
area) and not a full-window page (rail buttons already switch what the tab area shows, so a
Settings mode there would read as another workspace and hide the terminals a theme change
should be checked against). It uses the rail's hover card with its name and shortcut.

Settings belongs to the app, not a workspace. A tab lives in the workspace it was opened in,
so reopening Settings from another workspace used to switch back to that one.
`OpenAppPage(..., followShownWorkspace: true)` now moves a parked Settings tab into the shown
workspace's focused pane instead; the parked pane it leaves is pruned as for any moved tab.

## 2026-10-29 - A workspace changes only when it is saved

This replaces the 2026-10-28 rule that leaving, closing or quitting saves a workspace's
layout. A workspace is a saved layout you change on purpose: "Save workspace" (or "Update from
current layout…") is the only thing that writes it. Leaving a workspace saved nothing it
needed, since it stays open and connected, and quietly made any tab opened in passing part
of the workspace for good.

- What differs is a *draft* (`WorkspaceStore.SetDraft`), kept in `workspaces.json` beside the
  saved layouts. Switching away and closing the window write it, so a crash or quit loses
  nothing; opening a closed workspace starts from its draft. Saving or reverting drops it,
  and a deleted workspace's draft goes with it.
- A change is what a save would keep: tabs, their order and pins, and how panes split
  (`WorkspaceStore.HasChanges`). Pane sizes and the selected tab are left out, so resizing a
  pane or clicking a tab does not mark a workspace changed. A layout with no saved sessions
  open is not a change.
- Closing a changed workspace asks Save and close / Close without saving / Cancel (Save is
  the default, since it keeps work), folded into the existing disconnect warning. Without
  changes the old prompt is unchanged.
- The rail shows unsaved changes as a small dot in the button's corner, in the hover card,
  and in its automation name. "Save workspace" and "Revert to saved…" are enabled only then,
  in the rail menu and the Workspaces menu. Reverting an open workspace reopens it as saved,
  so its sessions reconnect.
- Home has no saved layout and keeps restoring as it was left.

## 2026-10-29 - Initials can label a workspace's icon

Two workspaces on the same technology end up with the same icon (two databases, say). A
workspace can now draw its initials as a small label under its icon (`Workspace.LabelIcon`,
"Show initials under the icon" in the icon dialog), so they still tell apart at a glance. The
icon moves up and the label sits under it at 10 px inside the same 30 px button; without the
option the button is unchanged. A corner letter was ruled out because the alert and unsaved
dots already use the corners, and initials over or behind the icon read poorly against its
strokes. With the label on, typing initials keeps the chosen icon instead of switching to
Initials.

## 2026-10-29 - One brand icon list for sessions and workspaces

Brand marks live in one list, `SessionIcons.Brands` (key, name, file, group, search words),
drawn from the one-colour images in `Assets/SessionTreeIcons`. The session tree builds its
key-to-file map from it, and the workspace picker shows every entry after the general icons,
tinted by a monochrome `BitmapIcon` like the tree. Growing it means adding a file pair and a
line; nothing else needs to change.

- New marks come from Simple Icons 16.35.0 (CC0), each saved as its SVG plus a 64 px PNG
  rendered black on transparent with the mark fitted into the centred 52 px, which is how
  the existing tree icons were made (checked by measuring them). `tests/BrandIconAssetsTests.js`
  checks every entry has both files.
- Not available because Simple Icons dropped them after brand requests: AWS, Azure, Oracle,
  Microsoft SQL Server, Linode (Akamai is there), HAProxy, Zabbix, XCP-ng.
- New brands can be chosen for workspaces only. Picking one for a session also needs a
  coloured badge in `Assets/SessionIcons`, which none of them has yet.
- Session keys saved on workspaces by the first rail build ("debian") now draw their brand
  instead of falling back to initials.
- The picker ranks filter matches: the icon named exactly first, then names starting with
  the text, names containing it, and search words last, so "mysql" and Enter pick MySQL
  rather than the general Database icon whose search words include mysql.
- Brand marks are drawn from their SVGs, recoloured and rasterised at the exact physical
  size (`BrandIconImages`), on the rail and in the picker. Tinting the 64 px tree PNGs with
  a monochrome BitmapIcon blurred them at 16–24 px. The SVGs now ship with the app; the tree
  keeps its PNGs. Marks that are mostly lettering are cropped through their viewBox to their
  compact part (MySQL to the dolphin, VMware to "vm"), and Synology, a wordmark only, is
  left out. Cisco stays a thin row of bars: it is the real mark and is wide.
- The icon dialog is 600 px wide with sections: Initials, the general icons by kind
  (Machines, Infrastructure, Tools, Security, Operations, Other), then the brand groups. It
  groups through a CollectionViewSource, whose view is replaced whenever its source is, so
  the grid takes the new view after each filter.

## 2026-10-29 - Session icons are one-colour and share the workspace icon picker

This replaces the badge-style session icons of 2026-08-15. Built-in session icons are now the
one-colour marks in `Assets/SessionTreeIcons`: the device glyphs (server, router, switch,
firewall, wireless) and every brand in `SessionIcons.Brands`, listed together as
`SessionIcons.TreeIcons`. The tree still draws their PNGs; lists and pickers draw their SVGs
sharp in the theme's colour through `BrandIconImages`. The coloured badges in
`Assets/SessionIcons` are gone. Every existing session icon key is still built in (a test
pins them), so saved sessions keep their icons.

- One picker, `Controls/IconPicker`: a filter over icons in titled sections, Enter for the
  best match. The workspace icon dialog uses it, and so do the session and local profile
  editors, each in its own Icon tab instead of a dropdown on the Appearance tab (the colour
  tag stays there). In a session editor Enter only picks; it does not save the session.
- The session picker offers Auto-detect (null, so the first connect may suggest an icon; for
  a local shell, the default terminal glyph) and No icon, then Devices and the brand groups,
  then the user's own files from the icons folder under Your icons, shown as they are. A
  saved key whose file is missing still round-trips.
- Sessions can't pick the workspace's general glyph icons (desktop, lock, chart and so on):
  the tree draws session icons from image files, and those are font glyphs and paths.
- The shown workspace is the selection of the rail's ListViews (Home's and the workspaces'),
  so ListView draws its own accent pill and selected background: platform motion, theming
  and High Contrast, with nothing hand-animated. It measures the same as the tool rail's
  NavigationView pill (3 x 16 px, same place); ListView's pill fades in on the new item
  instead of sliding, and its corners are 1.5 against 2. A hand-built copy of the tool pill
  was tried first and moved differently from it. Arrow keys move focus, not the selection
  (SingleSelectionFollowsFocus off), and the code sets the selection from the shown
  workspace, so a click on a workspace open in another window leaves it where it was.
- The item style must be BasedOn DefaultListViewItemStyle: a style without it replaces
  WinUI's modern ListViewItem template with an older one that has no selection pill.
- A workspace open in the background keeps a neutral marker of the same pill shape at half
  height; it is not a ListView concept.

## 2026-10-29 - Parse output in slices and let readers in between

`rvt_write` used to parse each SSH read in one hold of the terminal's SRW lock. In a flood of
short lines with a full scrollback libghostty-vt parses ~5 MB/s, so a 32 KB read held the lock
for ~6 ms, and the UI thread's frame read and line-text reads (the overview index takes the lock
once per line) queued behind it: 7 fps and 450 ms stalls at full screen. The shim now parses in
4 KB slices. SRW locks let the releasing thread take the lock straight back, so every other
entry point counts itself in `waiting` while blocked and the writer spins (at most 100 µs) until
that count drops. Not `SwitchToThread`: the first version yielded that way, and once a background
reader waited for the lock often, the writer kept handing its whole time slice (~15 ms) to other
threads and SSH floods were capped at exactly 25 MB/s (384 KB per ~16 ms). Measured with
`RESESH_FRAME_STATS` (tools/terminal-bench/RESULTS.md).

## 2026-10-29 - Draw terminals on their own render threads

Each `NativeTerminalSurface` now draws on its own thread, as Ghostty does, instead of in
`CompositionTarget.Rendering` on the UI thread: a full-screen 4K frame costs ~3 ms, and during a
flood that was most of every frame interval, so input waited behind output. Pieces:

- `_renderGate` (per surface) guards the cell buffers, grid size, highlighter and hover state;
  `TerminalRenderer.DeviceGate` (global) serializes the shared D3D device, its immediate context
  and every renderer's Direct2D objects (the factory stays single-threaded; access is serial).
  Lock order is always render gate, then device gate; device recovery and `AttachSwapChain` hold
  only the device gate.
- Layout still draws synchronously on the UI thread under both locks, so a resized buffer is
  never shown black (the 2026-10-15 window-sized swap chain fix depends on it).
- Pacing is `DwmFlush` after each drawn frame: the first frame after a quiet spell (a key's echo)
  draws immediately, a flood draws once per composition. No frame-latency waitable object: its
  handle would have to outlive swap chain replacement while a render thread waits on it.
- XAML-side effects of a frame (scroll bar, IME box, pointer, blink timer, annotations, margin
  brush) are merged and posted to the UI thread; `Visibility`/`IsLoaded` are mirrored in fields
  because the render thread cannot read dependency properties.
- Link hover builds row text with its own `Highlighter`, since the render thread owns the
  shared one's buffers.

## 2026-10-29 - Index the ruler's highlight lane off the UI thread

`AnnotationWorker` runs line times and the overview index on the thread pool, one pass at a time,
over its own `TerminalCommandBuffer` (its own line cache and markers, so nothing is shared with
the UI thread's buffer). Each of their terminal reads can wait for the parser; on the UI thread a
full-screen flood of short lines made a pass take 17–23 ms even with batched reads. The UI's
annotation pass now only asks for a worker pass and paints the ruler from the worker's last
ticks; the worker posts a ruler repaint when they change. Passes keep the UI's old pace (100 ms
between scrollback slices): more often, they compete with the parser for the lock. Resets
(rules, reflow) are flags the next pass reads, so the UI never waits for the worker, except
`Dispose`, which must not free the terminal under a running pass, and ruler tooltips, which ask
for a line's time with a 5 ms timeout.

## 2026-10-29 - Generic network device icons

The device glyphs grew from five to 23, for hosts that are no particular brand, in two picker
sections: Network devices (router, switch, firewall, wireless, network, Ethernet port, console
cable, load balancer, VPN, internet, mesh / SD-WAN, radio tower, cellular, satellite) and
Devices (server, storage, database, PDU, UPS, embedded, printer, camera, VoIP phone).

- They are Lucide 1.34.0 glyphs (ISC, the version the first five came from), made the same
  way: the 24-unit box rendered black into the centred 52 px of a 64 px PNG, beside its SVG.
- Lucide has no network switch, and the old Switch icon was Lucide's topology diagram. Switch
  is now drawn in Lucide's style (`switch.svg`: a box of ports under a two-way arrow), and the
  topology drawing stays as Network. Saved "switch" keys draw the new switch.
- "aruba" is now named Wireless, since it always drew a generic Wi-Fi glyph; HPE and Aruba
  stay in its search words and banner suggestion still picks it.
- Workspaces now offer the device glyphs too, after the general icons. Server and Database are
  left out there, since the general set already has them under the same keys.

## 2026-10-30 - Serial consoles, SSH algorithm lists, safe paste

**Serial.** `SessionKind.Serial` is a fourth enum value, like telnet before it: an older build
cannot read a `sessions.json` holding a serial session (unknown enum value), and stores never
save over a file they could not read, so nothing is lost on a downgrade, only refused.
`System.IO.Ports` (10.0.12) does the port I/O; a hand-written Win32 backend would need the same
overlapped I/O it already has, because a synchronous COM handle serialises a blocked `ReadFile`
with every `WriteFile`. Its `Handshake` enum has no DSR/DTR, so that flow control is not offered.
Port descriptions come from SetupAPI (`GUID_DEVINTERFACE_COMPORT`, `SPDRP_FRIENDLYNAME`, the
device key's `PortName`): WMI would need COM interop that Native AOT does not support. Sends go
through a queue and thread, as for telnet, so a device holding XOFF or CTS cannot stall the UI,
and a break is queued in order with the bytes before it. DTR and RTS are raised on open: several
USB adapters send nothing until they see them, and PuTTY and SecureCRT raise them too.

**SSH algorithms.** SSH.NET 2026.0.0 already offers `diffie-hellman-group1-sha1`,
`diffie-hellman-group14-sha1`, `diffie-hellman-group-exchange-sha1`, `aes*-cbc`, `3des-cbc`,
`hmac-sha1` and `ssh-rsa` by default (checked by printing `ConnectionInfo`'s lists), so legacy
devices did not need overrides to connect, and everything stays on by default. The choices are
check boxes, not OpenSSH-style text lists (a first version of this branch had those): they show
what exists and cannot name what SSH.NET lacks (`ssh-dss`, `hmac-md5`, `arcfour`). The cost is
order: a connection always offers SSH.NET's order, so there is no `^list` to prefer one.
`SshAlgorithms` stores what is turned off per kind, not what is on, so an algorithm a later
SSH.NET adds is offered without an edit. A null list sets nothing: a session follows the app
setting for that kind, and the app turns nothing off; an empty list turns everything on.
The app setting reaches Core through `SshAlgorithmPolicy.AppDefaults`, set after loading and
after every save, because SSH connections are built in several places (terminal, file pane,
jump hosts) that have no settings store. `SshConnectionFactory.CreateConnectionInfo` removes
what is off, so all of them follow it. OpenSSH config lists still import, converted to the same
on/off choices; a list naming nothing SSH.NET has is ignored rather than turning a kind off.
`SshAlgorithmPolicyTests.Supported_ListsSshNetDefaults_IncludingLegacyAlgorithms` fails if an
SSH.NET update drops one of the legacy algorithms.

**Safe paste.** The question is skipped when the program has bracketed paste (mode 2004) on,
read through a new shim call `rvt_bracketed_paste` (reseshvt ABI 10): pasted line breaks then
reach the program as text, as in Windows Terminal. Cancel is the default button, as for every
confirmation. Paced pastes skip libghostty's paste encoder and send each chunk with line breaks
as CR, which is what the encoder sends unbracketed, and are never used when bracketed paste is
on. Only keys typed on the keyboard stop a slow paste (`TerminalSurface.TypedInputFilter`):
the surface's input event also carries focus reports, mouse reports and the terminal's replies
to the program, none of which should stop it. Progress is shown in place of the tab's
connection summary, which is restored unless a disconnect changed it in the meantime.

## 2026-10-30 - Trust host keys by key, and prefer the trusted type

SSH.NET's `HostKeyEventArgs.HostKeyName` is the negotiated signature algorithm, not the key
type: one RSA key arrives as `rsa-sha2-512`, `rsa-sha2-256` or `ssh-rsa` with the same blob and
fingerprint (checked by building all three through `ConnectionInfo.HostKeyAlgorithms`; the FxSsh
test server signs as `rsa-sha2-256`). `KnownHostsStore` compared the name exactly, so a host
trusted as `ssh-rsa` that later gained SHA-2 signatures (a firmware update) read as a changed key.
Trust now compares key families (`SshHostKeyTypes.Family`: the three RSA names are one key, the
three RSA certificate names another; everything else is its own name).

Like OpenSSH, a connection now offers the host key algorithms for the key already trusted for
that host first (`SshHostKeyTypes.PreferTrusted`, in `CreateConnectionInfo`), so a host with
several keys keeps showing the trusted one even though SSH.NET's order prefers others. When
the trusted type is turned off in the algorithm settings, the host can only show another key,
which proves nothing; that is reported as a setting to change (`HostKeyRejected`) instead of
the changed-key warning, which users would learn to click through. A different key while the
trusted type is offered still gets the full warning. Resesh still keeps one key per host.

The status bar's tooltip lists what a connection negotiated (`SshNegotiated`): key exchange,
cipher, MAC ("built into the cipher" for GCM and ChaCha20-Poly1305) and host key, with legacy
ones marked, and the status line says "legacy algorithms" when any is in use. Choosing the
order of algorithms was considered and left out: unticking covers the reasons to reorder
(see the entry above), and seeing what was chosen is more useful than steering it.

## 2026-10-31 - Twenty more named agents
- Detection now names Aider, Amp, Antigravity, Cline, Crush, Cursor Agent, Devin, Factory
  Droid, GitHub Copilot, Goose, Hermes Agent, Kilo Code, Kimi Code, Kiro, Letta Code, Maki,
  MastraCode, Muse, Qoder and Qwen Code, each with its own icon. Command names follow herdr's
  detection manifests. `copilot` is also AWS's Copilot CLI; recognizing GitHub's is worth a
  stray icon until the next prompt. Antigravity and Kiro count only by their CLI names
  (`agy`, `antigravity-cli`, `kiro-cli`), because `antigravity` and `kiro` open their IDEs.
- Icons come from herdr-app's `defaults/icons` (Apache-2.0; LobeHub marks under MIT and
  the agents' own) where it has one: Amp, Antigravity, Copilot, Crush, Cursor, Hermes, Kimi,
  Kiro, MastraCode, Muse (Meta's mark, as herdr uses) and Qoder. Devin, Goose and Kilo Code
  come from LobeHub; Cline and Qwen from Simple Icons 16.36.0; Letta and Factory from their
  own site favicons; Aider and Maki from their repositories' PNG icons, which is why the
  loader falls back to `<key>.png`.
- The sources were normalized to fixed fills, as the earlier marks were: `currentColor`
  renders black through `SvgImageSource`, Kimi's white K would vanish on light strips, and
  monochrome marks take a gray or brand tint that reads on light and dark. Kiro's mask was
  one rectangle around the drawing and is dropped; herdr's Antigravity blurs its colours
  with SVG filters, so the mono arch takes a blue-green-yellow gradient instead.

## 2026-11-01 - Splitter grab strips escape their 1px track with negative margins

Every splitter (sessions pane, split groups, file pane) draws a one-pixel `Border` in a 1px
grid track, with a transparent toolkit `GridSplitter` on top as the thing you grab. The
splitter was given `Width=7` to make it easy to hit, but a grid clips each child to its cell
and that clip applies to hit-testing, so the resize cursor showed on exactly one physical
pixel (measured by sweeping the mouse across the line; UIA reported the splitter as 1px wide).
The `7` never applied either: the toolkit's `SizerBase` style sets `MinWidth`/`MinHeight` to 8.

`SplitterHitArea.Apply` now sizes all three: 8 DIP (the toolkit default) with negative
margins of 3 before and 4 after, so width plus margins equals the 1px track and nothing is
clipped. Measured afterwards: 9 physical pixels at 110% scale, dragging from beside the line
resizes, and the visible divider stays one pixel. The strip reaches 3-4 DIP into the
neighbouring panes, which only costs their outermost padding. `SplitterPresentationTests`
fails if a splitter sets its own size or skips the helper.

## 2026-11-01 - Splitter highlights wait 300 ms on hover and thicken to 3 DIP

Divider lines light up only after the pointer rests on a splitter for 300 ms (VS Code's sash
default), so passing the mouse across one doesn't flash it; pressing lights it at once. A lit
line thickens from 1 to 3 DIP. That thickening existed before and was dropped on 2026-08-25
when the tracks narrowed to 1px, because the track clipped it; it now uses negative margins,
like the grab strip, and the lines sit at ZIndex 1 so neighbouring panes don't cover them.
`SplitterHighlight` drives all three splitters. Two toolkit behaviours it works around:

- `SizerBase` paints its whole grab strip on hover and press, immediately, whatever
  `Background` says. Overriding `SizerBaseBackgroundPointerOver`/`Pressed` in App.xaml does
  nothing, because the toolkit's template resolves them from its own dictionaries first; they
  are set to transparent on each splitter's `Resources` instead.
- The splitter doesn't capture the pointer while dragging. When a drag runs past a pane's
  size limit, the pointer leaves the strip and the release goes to another element, so
  `PointerReleased` never arrives. `ManipulationCompleted` ends the press as well, and so
  does leaving the strip with no drag under way.

## 2026-11-01 - The ruler is a tinted lane, not a bordered one

The annotations ruler drew a one-pixel edge toward the terminal in the theme's selection
colour, carried over from terminal.html. The focused pane's outline is also the selection
colour (`ThemeVisualPalette.PaneFocusBorder`), so in every theme the ruler's edge matched a
split boundary exactly (`#264F78` in the default dark theme), and read as one: more so than
an ordinary split gutter, which is grey. The lane now has no edge. It is the terminal
background lifted 4% toward the foreground (`TerminalRuler.LaneTint`; `#0C0C0C` becomes
`#141414`), which reads as a strip of the terminal, like a scrollbar track. High Contrast
keeps a full-strength edge in the foreground colour, where a clear boundary matters more.
The ruler reads `AccessibilitySettings.HighContrast` when it paints, as the Terminal project
has no theme palette of its own.

## 2026-11-01 - Programs get only the scroll wheel by default

Claude Code, Codex and other full-screen TUIs turn on mouse tracking, and resesh used to send
them every click and drag unless Shift was held, as xterm does. In practice that broke the
terminal's own selection: dragging drew the program's selection instead, copy-on-select
copied nothing, and right-click paste needed Shift. **Settings › Terminal › Mouse in
programs** (`AppSettings.MouseCapture`, overridable per session) now chooses what a
tracking program gets: scrolling only (the default), clicks and scrolling (the old
behaviour), or never. Shift swaps the two sides in the first two modes, so a click to the
program is still Shift+click away. The wheel stays with the program by default because
these programs draw on the alternate screen, which has no scrollback: taken locally, the
wheel would turn into arrow keys and walk the prompt history instead of scrolling. The
mode is a string, like `SessionsPaneLayout`, because settings.json has no enum converter.

## 2026-11-02 - Agent titles beat the command name in persistent tabs
Persistent tabs (tmux and the session agent alike) show the running command over the
terminal title, because tmux can report an earlier program's title after a new command
starts. That also hid an agent's own title, so a Claude Code tab read "claude" instead of
its conversation topic. A program title now wins again when it arrives after the command
started and is not one already seen before it: tmux pane titles outlive the program that
set them, so an old Claude topic must not label a later `vim`. A bare process name (tmux's
fallback when nothing set a title) never counts. The leading status glyph agents put in
their titles (Claude's "✳" and braille spinner, Codex's spinner) is dropped from the tab,
since it changes several times a second; only a lone non-ASCII symbol followed by a space
is removed, so "π - project" and "~/src" are untouched.

## 2026-11-02 - Synchronized output draws the last completed frame during floods
- notcurses-demo's grid scene froze the screen for its whole 67 seconds: it sends 475 KB
  synchronized (mode 2026) frames back to back, faster than they arrived over SSH, so the
  terminal was mid-frame at nearly every instant. The renderer checks once per composition
  and almost never landed in the microseconds between one frame's end and the next's start,
  and the one-second hold timeout restarts with every frame, so nothing was ever drawn.
- Once a read finds the terminal held, `rvt_write` cuts its parse slices just after each
  `CSI ? 2026 l` (matching across slices and writes) and snapshots the render state there.
  A held read with a snapshot copies its rows and still reports `render_held`, so the
  surface draws them and keeps polling. Reads that find no hold turn snapshots off again,
  so ordinary output pays nothing. Shim ABI 11.
- `rs_lock` guards the render state between the writer's snapshot and `rvt_read_frame`.
  The reader takes it before the terminal lock; the writer, already holding the terminal
  lock, only tries it and skips that snapshot if the renderer is busy, so the two can't
  deadlock. libghostty-vt's render state accumulates dirty rows across updates until
  cleaned, so a snapshot followed by a live update loses no rows.
- Search highlights keep their previous spans on snapshot frames; they refresh on the next
  read outside a hold.

## 2026-11-02 - Symbols for Legacy Computing and octants are drawn built in
- notcurses-info's character chart showed empty boxes for wedges, triangles, eighth blocks,
  diagonals and octants: Cascadia Mono and the fallback fonts don't have them. They are now
  drawn like box drawing, following Ghostty's sprite font: U+1FB3C-1FBAF, U+1FBBD-1FBBF,
  U+1FBCE-1FBEF and the octants U+1CD00-1CDE5. The segmented digits (U+1FBF0-1FBF9) and
  the remaining pictures of the block stay with the font, as in Ghostty.
- Geometry lives in `BuiltinGlyphs` (boxes, polygons, line segments and circles) so it is
  tested without a window; the renderer only draws it. Glyphs that are half medium shade
  and half solid fill the cell at half coverage first, and the inverted diagonals fill the
  cell and stroke their lines in the background color.
- The diagonal fills (U+1FB98, U+1FB99) space their lines exactly rather than rounding the
  spacing as Ghostty does, which left the cell corners bare at some sizes.
- Checkerboards cap their rows at 16 so very tall cells stay within `MaxBoxes`.

## 2026-11-02 - One lifecycle state machine for every connection backend
- SSH, SFTP, telnet, serial and local sessions each kept their own flags (`_disposed`,
  `_stopped`, `_closedRaised`, `_exitRaised`), checked in different orders. Two races fell
  through the gaps. A Disconnect while Connect was still running found nothing published,
  tore down nothing, and Connect then published a live client, shell, reader and watchdog
  nobody owned (its detectors muted by the disposed flag, so the leak was silent). And a
  remote close racing a local stop could raise Closed after the stop, because the
  "already raised" exchange and the "stopped" check were separate steps.
- `Backend.BackendLifecycle` is now the one state: NotStarted, Connecting, Open,
  RemoteClosed, Stopped, changed only by compare-and-swap. A connect goes live only through
  `TryPublishOpen`, which fails if a stop arrived meanwhile, and the connect thread then
  tears down what it built. Each backend publishes resources by `Interlocked.Exchange` as
  soon as they exist, and its teardown takes them back the same way, so a stop and an
  abandoned connect can both tear down in any order without missing or doubling anything.
- `TryRaiseRemoteClose` (Open → RemoteClosed) runs the Closed/Exited callback under the
  lock `BeginStop` takes, as `LocalTerminalSession` already did with its exit gate. Once
  Stop returns, no Closed is running or still to come. Every App handler only enqueues to
  the dispatcher, so the wait is short, and a handler that stops from inside Closed
  re-enters the lock on its own thread.
- A failed connect is final (the state goes to Stopped): every caller already makes a new
  instance per attempt, and a half-built instance being reusable was itself a leak path.
- Local is the exception for stopping mid-start: `Start` is fast and never blocks, so a
  `Stop` that finds it Connecting leaves the cleanup to `Start`, which finds the stop when
  it publishes. Tearing handles out from under `CreateProcess` would be worse.
  `IsRunning` deliberately stays true while the last output drains after the process ends
  (`HasExited` says it ended), so a relaunch can't be offered before the exit notice lands.
- Remote close is only possible from Open. Detectors (readers, watchdog, ErrorOccurred) start
  after the publish; failures while connecting are reported by Connect throwing.
- Telnet now closes the socket when a send fails. With a half-open TCP connection the reader
  could block forever while every keystroke queued, so the tab looked connected. It also sets
  TCP keepalive (30 s idle, 10 s interval, 3 probes), so a vanished peer is noticed in about
  a minute.
- `SshTunnelSet` has an internal Starting phase (the public `TunnelState` still reads Stopped
  until the start settles, so the App's display needs no new case). A Stop, Remove or
  Dispose during a start marks the entry. The starting thread alone holds the new port
  until it settles under the lock, and closes it if the mark is set. A second Start of a
  tunnel that is still starting is refused.
## 2026-11-02 - Frame effects carry a sequence number
- A frame's XAML side (scroll bar, IME position, pointer shape, blink, margin) reaches the UI
  thread two ways: the render thread posts it, merged until the dispatcher runs it, and a
  frame the UI thread draws itself during layout (`DrawFrame`) applies it at once. The posted
  batch could arrive after a newer direct one and put the scroll bar and IME box back where
  an older frame had them.
- Each drawn frame is stamped from a counter incremented under `_renderGate`, so the order is
  drawing order whichever thread drew. The UI thread remembers the newest frame it applied and
  drops older metadata and margin; flags that only ask for work (annotations, hover refresh,
  polling) are always applied. Margin has its own stamp because a merged batch can carry
  metadata from one frame and a margin change from an earlier one.

## 2026-11-02 - The terminal is freed under the render lock too
- Frames read `_term` under `_renderGate` only, and `Dispose` joins the render thread for at
  most two seconds: a frame can wait that long on the shared device gate behind another
  surface's device recovery. `Dispose` now frees the terminal holding `_renderGate` and then
  `_termGate`, so a late frame either finishes first or sees `_term` zero.
- That nesting is safe because nothing waits for `_renderGate` while holding `_termGate` off
  the UI thread: the render thread takes only `_renderGate` and then the device gate, and the
  output reader, compression timer and replay hold `_termGate` without touching the render
  lock. `ApplyColors` does nest the other way, but only on the UI thread, which `Dispose` is on.

## 2026-11-02 - Renderers rebuild their own device resources
- Device-loss recovery used to rebuild every renderer in one pass and had no failure state:
  one exception left all of them blank for good. Each renderer now checks, at every Draw,
  Resize and SetFont, whether it has a context made on the current device and rebuilds if
  not, creating the shared device when it is missing. Recovery is just "tear everything
  down, let each renderer try".
- Failed device creation is retried at most once a second (`RetryDelay`), and the surface
  schedules a frame for the retry, because a blank terminal asks for no frames of its own.
- The constructor still throws when no device can be made: a surface that never had one is
  the host's error to show, not a blank terminal to retry.

## 2026-11-02 - Command tracking state is per connection
- `CommandTracker.ResetConnection` (called from `NotifyDisconnected`) ends everything about
  the command in progress: the OSC 133 phase, the pending mark, the running report, the open
  history entry, a replay whose end marker was lost with the stream, OSC 3008 contexts and
  "shell integration seen". A reconnect can land in a different shell, so integration is
  detected afresh rather than disabling Enter-gated discovery for the tab's lifetime.
- The open history entry is recorded with the output it has, before the disconnect divider.
  The running report ends without a Completed event and the tab's running command gets no
  event, as before: a cut transport says nothing about how the command finished, and the
  host clears its own state on disconnect. Marks stay on the ruler.
## 2026-11-02 - Tab state changes only through named transitions
- `TabViewModel.State` and `ExitCode` are read-only. The terminal view moves a tab with
  `BeginConnecting`, `MarkConnected`, `MarkDisconnected`, `MarkExited(code)` and
  `StartPlayback(path)`. The exit code is stored in the same step as the state, so the tab
  text never shows a stale "exited (code N)" between two property sets.
- App pages have their own state, `TabConnectionState.Page`, instead of borrowing
  `Playback`; `IsPlayback` and `State == Playback` now always agree. Both are inert: every
  transition returns false on them, so nothing can start a connect on a playback or
  settings tab.
- The terminal view has one connection-phase test, `CanStartConnect`: no connect in flight
  and the tab not Connected. It replaces checking each backend's `IsConnected`. The tab
  state moves only from that view, so the two cannot drift.
- Input to the live terminal is decided in one place, `UpdateInputEnabled`: off while a
  connect runs, while locked, while rewinding and after dispose. A stopped tab keeps input
  on so Enter reconnects. Ending a connect now re-enables input even when the user
  disconnected during it; before, the terminal stayed deaf until something else turned it
  back on.
- The "update identity password" offer after a rejected login runs after `ConnectAsync`
  has ended, so Reconnect works while it is on screen; a reconnect cancels it.

## 2026-11-02 - Queued dialogs belong to whoever asked
- `ShowModalAsync` takes an optional `CancellationToken`. The per-window queue made a
  closed tab's credential or host-key prompt appear minutes later (callers only abandoned
  the wait with `WaitAsync`, so the dialog itself stayed queued). Now a dialog cancelled
  while queued is never shown, and one on screen is hidden; both return
  `ContentDialogResult.None`, the same answer as the user pressing Cancel.
- Every `ConnectDialogs` method takes the token, and the terminal view passes its
  connection's token, so closing a tab or starting another connect takes its prompts away.
- A dialog with no `XamlRoot`, or whose window has closed, returns `None` instead of
  throwing; most of these run fire-and-forget on the dispatcher, where a throw went
  unobserved.

## 2026-11-02 - File pane state is explicit; the latest navigation wins
- `FilePaneActivity` (headless, tested in AppLogic.Tests) holds the pane's state: Idle,
  Loading, Operating, Failed (first listing failed) or Disposed, plus whether any listing
  ever loaded. The pane used to infer "never loaded" from an empty list, so an empty
  folder's Retry jumped home and its later failures covered the pane with the full error.
- A navigation asked for while another loads cancels that load and runs next; only the
  latest queued one survives. One asked for during a file operation gets the same
  "Another file operation is still running." status the operations already gave, instead
  of being dropped silently.
- Every navigation has its own `CancellationTokenSource`, cancelled by a newer navigation
  and by `Dispose`. The connect factory takes the token (linked with the tab's connection
  token). `SftpSession.Connect` does not take one yet, so a hung connect is abandoned, not
  stopped: the pane stops waiting and disposes the session if it ever arrives.
- SFTP sessions are always disposed off the UI thread, including a stale one replaced on
  reconnect.

## 2026-11-02 - SSHFS drive letters are reserved app-wide
- Two tabs opening Explorer at once both picked the same free drive letter, and the
  second tab's mount check (`Directory.Exists`) then passed on the first tab's drive.
  `DriveLetterReservations.Shared` hands out letters under a lock and keeps each reserved
  until its mount fails or is disposed, so concurrent mounts get different letters.
- The 20-second wait for the drive takes the tab's cancellation token: closing the tab
  stops it and kills sshfs. `SshfsMount.HasExited` answers true after Dispose instead of
  throwing on the disposed process.
- A second "Open in Explorer" while the tab's mount is coming up waits for that mount and
  then opens its own folder, instead of doing nothing.
## 2026-11-02 - Tab drags are one session with a deferred end
- A tab drag between strips, panes and windows is handed off in process, not through the
  `DataPackage`. Its state (the tab, the source view, the strip showing the insertion marker,
  the strip scrolling under the pointer, and a phase) is one `TabDragSession` held in a
  static on `TabGroupView`; it used to be four statics, each cleared on its own path. A
  source that left the tree mid-drag (parked by a workspace switch, removed with its pane)
  gets no `TabDragCompleted`, so the statics stayed set and every window kept its content
  drop targets up.
- The session ends on a drop, on `TabDragCompleted`, when its tab leaves the source group,
  when the source is parked, or when the source is still out of the tree one dispatcher turn
  after `Unloaded`. The wait matters: `RebuildGroupLayout` removes and re-adds every group
  view in one turn, and WinUI can raise `Unloaded` after the re-add. Handlers read the
  session through `CurrentDrag`, which ignores one whose source has no parent.
- `TabDragCompleted` does not end the session at once. WinUI can raise it on the source
  before the target `TabView` raises `TabStripDrop`, so the session is marked `Completing`
  and ended on the next dispatcher turn, only if it is still the current session. A drop
  queued behind the completion still finds it.
- A press that loses pointer capture drops its prepared drag preview a turn later, unless a
  drag from that strip has started: the system drag loop takes capture after
  `TabDragStarting`, and the drag needs the preview.

## 2026-11-02 - Closes claim their tab and re-check after every await
- `RequestCloseTabAsync` and `RequestCloseManyAsync` claim each tab on `MainViewModel`
  (`TryBeginClose`/`EndClose`) for as long as their dialogs and remote-shell calls run. A
  second request for a claimed tab (Ctrl+W again, a middle-click, a bulk close) is dropped
  rather than queued behind the first: the first dialog already asks the question.
- After every await they check that the window is still open and still owns the tab
  (`MainViewModel.Owns`); a tab closed meanwhile is left alone. (A tab dragged to another
  window meanwhile: see "A confirmed tab close follows the tab" below.)
  `CloseTabCore` does nothing for a tab it no longer holds, so a late caller can't throw
  partway through a bulk close. Callers fire and forget, so failures go to
  `App.ReportRecoverableError`.
- A window shows exactly one workspace and never also parks it (`WorkspaceParking`; debug
  builds assert it). The + button decides whether Home's tabs become the new workspace
  after the name prompt, not before it, since another window can switch this one meanwhile.
## 2026-11-02 - Stores have explicit load states and never save over a file they could not read
- Every JSON store (sessions, settings, workspaces, highlights, identities, SSH keys, known
  hosts) loads and saves through `StoreFile`, which tracks a `StoreLoadState`: `NotLoaded`,
  `Loaded`, `RecoveredFromBackup` or `Unreadable`. Stores expose it as `LoadState`.
- An existing file that cannot be read is copied aside (`*.unreadable-{timestamp}`). Only a
  successful copy makes it safe to carry on and save: a corrupt file is normally copied
  fine, so it still starts empty (or recovers from .bak) as before. A file held unshared by
  an antivirus scanner or OneDrive cannot be copied either; the store used to run empty
  anyway, and its first two saves rotated the user's file into .bak and then over it. Now
  that store is `Unreadable`: whatever it could show (the .bak, or nothing) is shown, every
  save throws `StoreReadOnlyException` (an `IOException`, so existing "could not save"
  reporting covers it) and `LoadWarning` says to close the program and restart. A locked
  primary with a good .bak is also read-only, because the primary is newer than the .bak.
- Reads retry a sharing violation three times (50, 150, 300 ms) before giving up, since
  scanners usually let go quickly.
- A save before `Load` throws `InvalidOperationException` only while the file or its .bak
  exists; with no file there is nothing to overwrite, and view-model tests and first-run
  code rely on using a store fresh.
- Known hosts keep their stricter rules: an invalid file with no good backup still blocks
  SSH (`LoadError`), because starting empty would make a changed host key look like a new
  host. `Check`/`Lookup` before `Load` throw too while a file exists.

## 2026-11-02 - Agent bells are ignored only while an adapter-reported agent is running
- `AgentTracker` used to latch "an adapter has spoken" for the whole connection, so after
  one Claude Code session with hooks, bells and OSC 9 were ignored for every later agent in
  the tab, including ones with no adapter, and the source read "reported by the agent" for
  identities that came from a command or process. The latch is now the adapter-asserted
  identity itself: bells are ignored while it is set, and it ends with the agent (a prompt,
  a shell title, the process leaving, an exit event, an OSC 7501 clear, the session ending).
  A rerun agent must report again before its bells are dropped; one stray bell in between
  is the cost.
- Turning agent suppression ("none") on or off forgets the agent state, because evidence is
  ignored while suppressed and the old badge would otherwise reappear after the agent left.

## 2026-11-02 - A failed disk recording stops itself; the terminal and rewind carry on
- An `IOException` from the recorder (disk full, drive gone) used to propagate out of
  `TerminalCapture.CaptureOutput` into the terminal's output callback, leaving the recorder
  installed so every later chunk threw again; a failed timer flush was swallowed. Now any
  write or flush failure detaches and closes the recorder (closing errors are ignored, the
  failure is already known), sets `RecordingError`, raises `RecordingChanged(false, path)`
  and then `RecordingFailed(path, message)`. In-memory rewind capture keeps going. Events
  fire outside the capture's lock, on the output thread or the flush timer's thread.
- The recorder remembers its first failure and refuses further writes, so a half-written
  cast line is never followed by more.
- The plain-text log renderer holds at most 1024 unfinished rows (the topmost is written
  out early) and 8192 characters per row, and line feeds stop counting at row 65535. A
  hostile stream could otherwise make it hold gigabytes.

## 2026-11-02 - Enter on a disconnected terminal reconnects; nothing is sent until the host confirms
- `NativeTerminalSurface` set its connected flag on Enter, before any reconnect ran, so keys,
  pastes and focus reports in the gap were encoded and handed to the host, whose `_backend`
  was still the dead connection until `ConnectAsync` replaced it one dispatcher hop later.
  The surface now tracks `SurfaceConnection` (Connected / Disconnected / Reconnecting): only
  `NotifyConnected` makes input live; input while Reconnecting is dropped, as it is while
  Disconnected. Dropping matches what the host does anyway once the connect starts (it turns
  input off with `SetInputEnabled(false)`), and nothing typed into a dead link is replayed
  into the new shell, where it could run as a command.
- Enter while Reconnecting raises `ReconnectRequested` again. The host ignores a request it
  cannot start (one already in flight, an inert tab) without reporting back, so a surface
  that refused a second Enter could be stuck waiting forever.

## 2026-11-02 - Telnet Auto encoding: typed input only moves forward
- The Auto codec's output decoder flips between UTF-8 and CP437 on each sequence it sees,
  and `EncodeInput` used to follow it, so what a key sent depended on the last screen: one
  stray Latin-1 byte from a UTF-8 server turned the next typed "é" into CP437, and the
  shared UTF-8 decoder could carry half a character across a flip.
- Input now has its own state that only moves forward: Undecided (bytes pass through, as
  UTF-8) → CP437 on the first invalid sequence → UTF-8 for good on a three- or four-byte
  sequence. Two-byte sequences never decide it, because adjacent DOS block characters
  ("█▓") are valid two-byte UTF-8. The forward move to UTF-8 keeps the "CP437 BBS intro,
  then the server switches to UTF-8" case working; never flipping back is what stops the
  oscillation. A CP437 board whose art happens to form a three-byte sequence latches input
  to UTF-8; forcing CP437 on the session covers that.
- A partial typed character is held as raw bytes rather than inside a `Decoder`, so it
  survives an encoding change between writes.
## 2026-11-02 - The exit prompt counts sessions when it appears and brings its window forward
- Closing a window with open sessions waits for any dialog already queued on that window
  (`ModalDialogPresenter.WaitForQueuedDialogsAsync`) before it counts sessions and builds
  the prompt, so the count isn't from before a host-key or close dialog was answered. If no
  sessions are left by then, the window just closes.
- A session that joins the window while the prompt is open (dragged in, a jump-list launch)
  was not part of the question, so a confirmed prompt asks again. Sessions closing meanwhile
  only make "Exit" safer and are not re-asked.
- Every close request that needs the prompt calls `BringToFront`. A taskbar close can come
  while the window is minimized, and a second X while the prompt waits behind another of
  the window's dialogs used to do nothing visible; the dialog that must be answered first
  is now in view. The other dialog is not dismissed: its answer may matter (a host key).

## 2026-11-02 - A confirmed tab close follows the tab to another window
- A single-tab close whose dialog was answered "Close" closes the tab in whichever open
  window holds it now (`CloseOwnerOf`, via `App.WindowFor`). The answer was about that tab,
  so a drag to another window while the dialog was open (or a workspace taken over by
  another window) no longer quietly cancels it. Unpinning and the "could not end the
  persistent session" message happen in that window too.
- The claim stays on the window that asked. The new window may start its own close of the
  tab meanwhile; whichever acts first wins and the other finds the tab gone.
- Bulk closes ("close others", "to the right", "all") are about this window's tabs and still
  leave a tab that moved away alone: it is no longer among the tabs the question described.

## 2026-11-03 - One source of truth for state that used to drift
An audit found about forty places where the same state lived in two or more places and
could disagree. The rules that replaced them:
- **Data folder.** `Program.DataDirectory` (demo folder, `--data-dir`, or %APPDATA%\Resesh)
  is the only definition. Stores, icons, About, the single-instance key and backup all use
  it; backup used to read and write the real profile from a scratch instance.
- **Sessions.** `SessionStore.Changed` fires after every successful save, inside the store
  lock, and is the only change notification for sessions: windows refresh tabs, the tree
  and Recent from it, so a writer can no longer forget to notify. Actions on a copy (tree
  node, Recent entry, table row) resolve the saved record by id when they run. The tree
  rebuild-vs-patch decision compares against what the tree was built from and asks
  `SessionSearch.Matches` itself. Tabs also re-read their endpoint on identity changes,
  since a folder identity changes the login without changing the record.
- **Editors** save a three-way merge (`SessionMerge.Rebase`) onto the latest stored record,
  so a change made elsewhere while the dialog was open is kept; a session deleted mid-edit
  is not brought back. Both editors build with `with`, and a reflection test fails if a
  `Session` or `TerminalOverrides` property is neither merged nor listed.
- **Folders with settings are explicit.** Attaching a folder identity makes the folder
  explicit; orphaned folder settings are promoted to visible folders on load rather than
  silently logging into a re-created folder. Backups carry explicit folders only.
- **Deletes count what they delete.** Folder and multi-select delete prompts count from the
  store with the delete's own predicate (`SessionStore.SessionsInFolder`), so telnet and
  serial sessions and filtered-out sessions are counted. Deleted sessions are pruned from
  saved workspaces in one write; panes that become empty are kept, matching live captures.
- **Live connection vs saved session.** A session edit changes the saved record at once
  but the connection only on the next connect, so everything about the live connection
  reads `TabViewModel.ConnectedSession` and `RemoteSessionSlot`, set by `MarkConnected` and
  cleared on any other state. End Remote Session kills only the attached slot; turning
  Persistent on for an open tab no longer points it at slot 0. History records the target
  the command actually ran on. The file pane drops its SFTP connection when the terminal
  leaves Connected and an SSHFS mount is remade when its target differs, so neither keeps
  working against an old host (a tab whose first connect failed can no longer log in to
  the file pane on its own).
- **Working folder.** `WorkingDirectoryTracker` takes OSC 7, OSC 9;9 and OSC 3008 through one
  host check; the newest report wins, and a report goes stale when a later prompt
  contradicts it (cmd started from PowerShell, `Set-Location HKLM:`, ssh without
  integration). Every reader uses one order: newest unretired report from this host, then a
  backend query (persistent shell pane folder or /proc), then the prompt's folder, then the
  local process folder only when the shell said nothing.
- **Settings reach live tabs.** SSH algorithm defaults are read live through
  `SshAlgorithmPolicy.AppDefaultsSource`, so a backup restore takes effect without a static
  copy to re-sync. Rewind limits, telnet's fixed 80 columns, the prompt platform hint and the
  rewind player's theme follow setting and session edits. Numeric limits live in
  `SettingRanges` / `RewindLimits`; NumberBox limits are set from them in code.
- **Settings catalog.** `SettingsCatalog.Targets` is the one table of Settings targets
  (section, property, palette title); a new `AppSettings` property needs a row or a
  `NotInSettings` reason, enforced by a test. Section names in messages come from it.
- **Welcome** keeps the saved values plus the user's picks (`WelcomeChoices`); a setting
  saved elsewhere replaces the pick, Finish writes only the picks, and closing restores
  the current saved theme.
- **Panes and focus.** Pane sizes live on `SplitLayoutBranch.Sizes`, recorded when a resize
  ends; a split into the same branch resets it to equal shares, closing keeps proportions.
  `FocusGroup` is an explicit choice that cancels any queued re-assert; selection changes
  in a parked pane never move focus, and keyboard focus requests check the pane is still
  focused when they run.
- **Workspaces.** Save and "Update from current layout" capture the named workspace's own
  live layout (`LiveWorkspaceLayoutOrNull`); Update is offered only while this window holds
  it, and "Add to current layout" only while no window does, by one rule for every menu.
- **Pinned tabs.** `PinnedSessionIds` holds only Home's pins; pins inside a workspace live
  in the workspace. The list is recomputed whenever tabs change and on window close: a
  non-last window closing drops its pins, the last one keeps them.
- **Recording folder** is resolved once (`TerminalRecordingFiles.ResolveDirectory`, with
  environment variables expanded) for writing, listing and opening.
- **Host text** is formatted by `SessionEndpoint` everywhere, with the default ports defined
  once. History shows a session's current name and still matches the recorded one.
- **Colours and themes.** Session colour tags come from `SessionColors` (case-insensitive,
  with a "Custom" entry so an unknown tag survives an edit). Chrome colours derive from
  `TerminalThemes`; status colours are keyed theme brushes with High Contrast variants; the
  App.xaml palette brushes are filled by `ThemeVisualPalette.ApplyToAppResources` (app
  resources can't be read in the `App` constructor, 0x8000FFFF).
- **Shortcuts** shown in tooltips and the palette come from `KeyBindings`; history and
  Welcome keys have their own scopes. Enter in the Settings sessions table now connects,
  as in the tree; F2 edits.
- **Build metadata.** Windows App SDK versions are pinned once in `eng/WindowsAppSdk.props`,
  the build version step is `eng/build-version.ps1`. Duplicates that only exist in the
  workflow or WiX (ghostty cache keys, the signed vs unsigned MSI steps, the app user model
  id, project URLs) are guarded by `tests/BuildMetadataTests.js` rather than restructured,
  because the signing steps can't be verified off CI.

## 2026-11-03 - One parser each for host:port, remote folders and key paths

Parsing and formatting that had been copied and had drifted now has one home each:

- **Host and port.** `HostPort` reads text as OpenSSH does: a colon is a port separator only
  when it is the text's single colon, so a bare IPv6 literal ("::1", "2001:db8::22") is a
  host with no port, and a port on IPv6 needs brackets ("[::1]:2222"). Hosts are stored
  **without** brackets (quick connect, PuTTY import and the session editor strip them);
  known_hosts and `SessionEndpoint` add them back before a port. User text ends at the
  **last** '@' everywhere, so "john@corp@host" logs in as "john@corp".
- **Remote working directories.** Every report of the remote shell's folder (OSC 7, OSC
  3008, the /proc probe, shell integration, tmux, the session agent) goes through
  `RemotePath.FromUntrusted`: absolute, no `char.IsControl` character (C1 included, since
  U+009B is CSI to a terminal), normalised. tmux lines are trimmed only of their line
  ending, as folder names can end in a space.
- **Lexical "..".** `RemotePath.Normalize` collapses "." and ".." without asking the server,
  as `cd -L` does: "/a/link/.." is "/a" even when "link" is a symlink elsewhere. That is
  what the user typed or the shell reported, and it keeps the path box and Up in step; a
  physical resolution would cost a round trip per navigation. Relative path-box text
  resolves from the folder shown; "~user" is refused because only the server knows it.
- **File names typed in the file pane.** Local names follow `WindowsDownloadPath`'s rule
  (no trailing dot or space, no device names), remote names refuse "." and "..".
- **Key file paths.** `KeyFilePath.Normalize` (quotes, environment variables, "~", relative
  to the user's home rather than the process's current directory) is shared by imports,
  `SshKeyStore` and the import identity planner, so one file is one key however it is
  written.
- **Import duplicates** match on kind as well as name, host and port.

## 2026-11-03 - Side connections reuse the live connection's login and route
The file pane, Manage Remote Sessions and the File Explorer (SSHFS) mount each made their own
connection and each picked its login and route a little differently: management resolved the
saved session afresh (so an edit since the connect, or a session with no username, sent it
somewhere else or asked for "Password for @host"), and the file pane could pair a reconnect's
new login with the previous connect's route. Now the SSH connect publishes one `LiveLogin`
(the login as applied, its secret and the resolved route) together with the Connected state,
and every side connection uses it only while the tab is Connected. The file pane refuses while
the tab is connecting (it lists its folder again once the tab is up); the Explorer mount
refuses on a stopped tab, like the file pane. Manage Remote Sessions on a stopped tab still
resolves from the saved session, since nothing live exists, and uses the persistence backend
the attached connect chose (`AttachedPersistence`) rather than re-reading `SessionAgent`.
- **Prompts name their own connection's host.** Each connection keeps its own "dialling"
  record (host and route) for host-key and keyboard-interactive titles; there was one field
  per tab, reset only on the telnet path.
- **One username check, one proxy test.** `MissingUsername` decides for every host every
  connection resolves (own login or identity, jump or target) and throws one exception type;
  `JumpRoute.ActiveProxy`/`ProxyUsername` are the single "goes through a proxy" and "sends a
  proxy login" tests used by the dialer, the proxy password, the route description and the
  SSHFS refusal.
- **Secrets stay with their host.** A replacement identity password typed after the target
  rejected it is used only by the target, not by a jump host that resolves the same identity
  first. A key's passphrase falls back to the session's own password credential only for the
  session's own login (the 2026-08-18 migration case), never for an identity's key.
- **SSHFS follows the algorithm settings and key checks.** The mount passes `KexAlgorithms`,
  `Ciphers`, `MACs` and `HostKeyAlgorithms` built from `SshAlgorithmPolicy.Offered`, so it
  offers what our connections offer (legacy ones included, as SSH.NET does by default). SSH.NET's
  names are OpenSSH's, but an older OpenSSH stops on a name it lacks (`mlkem768x25519-sha256`,
  for instance), so each list is cut to what SSHFS-Win's own `ssh -Q` reports; if that cannot
  be asked, only what is turned off is removed, with OpenSSH's `-list` form, which ignores
  unknown names. Host keys are limited to the trusted key's type: an explicit
  `HostKeyAlgorithms` stops OpenSSH preferring the type it has a key for, and the mount's
  known_hosts holds only that key. The key file is checked against its registered fingerprint
  first, and `AuthMethod.None` logs in with `PreferredAuthentications=none`.
- **Dead jump hosts.** TCP keepalive on a telnet socket through a jump only reaches the
  loopback forward, and SSH.NET does not always notice a jump that vanished, so
  `SshJumpChain` now watches its links (`ErrorOccurred` plus a 5-second `IsConnected` poll, as
  `SshTerminalSession` does for its own client) and raises `Lost`. Telnet tabs end on it, and
  SSH sessions through a jump close on it too.

## 2026-11-03 - Input, text and colour rules shared between the app and the terminal

- **History insert is a paste for review.** `TerminalTabView.InsertText` goes through the
  safe-paste path. Without bracketed paste a line break presses Enter, so a multi-line insert
  always asks first, even with "Confirm multi-line paste" off: insert promises not to run
  anything, and that setting's opt-out would not silence it, so the dialog hides it. A
  trailing line break is dropped. Slow-paste sessions pace it like any paste.
- **Paced paste tells the tracker about Enter.** Chunks still go out raw through `SendInput`
  (2026-10-30); `SendInput(bytes, pressesEnter: true)` for each chunk that ends a line runs
  the same `NotifyEnter` a typed Enter and an unbracketed `PasteText` run, once per line.
- **Clipboard copies** all go through `Resesh.Terminal.TextClipboard.TryCopy`: catches every
  failure (CLIPBRD_E_CANT_OPEN when another program holds the clipboard) and flushes, so the
  copy outlives resesh. It lives in the Terminal project because the app references it.
- **Labels from the wire.** `AgentText.Sanitize` keeps valid surrogate pairs (emoji) and drops
  lone surrogates, C0/C1 controls, format characters (bidi overrides) and private use in every
  plane; a zero width joiner between two characters is kept so emoji sequences survive. OSC
  0/2 titles go through it in `TabViewModel.ApplyTerminalTitle`.
- **OSC 3008** parsers in Core and the terminal refuse C1 as well as C0 and DEL, and read the
  same fields: `type` only on `start`, `exit`/`status` only on `end`, status any digit string
  up to 255. The terminal cannot reference Core, so `tests/Shared/Osc3008Vectors.cs` is
  compiled into both test projects and checked against each parser.
- **`#rrggbb` colours** are read only by `Resesh.Terminal.HexColor` (highlighter, session
  colour tags, rule editor): '#' and six ASCII hex digits, nothing else. A rule with no colour
  paints the default white; a rule with an unreadable colour is skipped by the terminal, and
  the editor now agrees instead of showing white: an empty swatch, "invalid color, not
  applied", and left out of the combined preview. Skipping, not defaulting, because the
  stored value is wrong and painting a colour nobody chose would hide that; editing the
  rule shows the value and Save asks for #RRGGBB. Editor previews compile with the
  highlighter's `RegexOptions.CultureInvariant`.
- **Primary font.** `TerminalDefaults.FamilyNames` is the renderer's reading of a font list
  (no blanks, repeats or generic `monospace`), and the renderer's fallback chain starts with
  the default list. `TerminalDefaults.PrimaryFamily(list, isInstalled)` gives the commands
  panel and ruler card the family the renderer draws: the first installed named family, else
  the first installed default. `FontFamilies.Primary` (the settings page) never treats
  `monospace` as the font; it does not check installation, because the picker shows what
  the user chose.
- **Text on a colour** (High Contrast highlight text, the welcome page) is black or white by
  the higher WCAG contrast ratio (`ColorContrast`), not gamma-encoded Rec.709 against 128.

## 2026-11-03 - Scratch profiles keep their own passwords and logs

`--data-dir` runs used the real Windows Credential Manager, so deleting a session in a scratch
copy (or the startup key migration, which moves session passphrases onto keys and deletes the
session copies) deleted the user's real passwords. Only the default profile uses Credential
Manager now. `--demo` keeps secrets in memory, as before. A `--data-dir` profile keeps them in
`credentials.json` in its folder, each secret encrypted with DPAPI for the current Windows user
(`ProtectedFileCredentialService`, P/Invoke to `CryptProtectData`, so AOT-safe and no extra
package), and saved like every store: atomically, never over a file it could not read. File
rather than memory so a test profile keeps its passwords across restarts. Existing scratch
profiles ask for their passwords once. An entry DPAPI cannot decrypt (the folder came from
another user) reads as no saved password.

The same run also wrote crash.log and trace.log to the real `%LOCALAPPDATA%\Resesh`. Logs go
to the data folder for demo and `--data-dir` runs (`Program.LogDirectory`), and About's logs
folder points there. `ShellIntegrationScripts.Materialize` still writes to
`%LOCALAPPDATA%\Resesh\shell-integration\<version>`: the scripts are fixed per app version,
hold no user data, and every profile can share them. The one-time `%APPDATA%\Sessions` rename
migration runs only for the default profile.

The command line is parsed once into `DataProfile` (options match case-insensitively, the
first `--data-dir` wins and is made absolute, `--demo` wins over `--data-dir`), and the data
folder, relaunch command, jump list, sign-in and credential choice all read it. Before, the
relaunch command passed a relative `--data-dir` through unchanged (a taskbar relaunch opened
another folder), `--DEMO` turned demo mode on but was dropped from the relaunch command, and a
trailing `--data-dir` with no folder opened the real data while turning the jump list off. A
`--data-dir` without a usable folder now stops with a message instead of opening real data.

Credential Manager failures were raw `Win32Exception`s that the Settings and identity handlers
(which catch `IOException`) let through. They are `CredentialStoreException : IOException` now,
and every backend refuses a secret over Credential Manager's 2560-byte blob limit (1280
characters) before anything is saved, with a message that says so.

## 2026-11-03 - One validation per store, shared with backups

Each store has one `Validate` that its loader runs (so bad data throws `InvalidDataException`
and `.bak` recovery kicks in) and that `SessionsBackup.Read` runs on the matching archive
entry. Identities and SSH keys had no loader validation (`{"identities":[null]}` or a null name
loaded and crashed later), and backups checked only sessions: a null `pinnedSessionIds` threw in
the middle of an import after keys, identities, sessions and passwords were written, and a null
known-host entry was saved and crashed the next connect. The archive adds only its own rules
(lists present, ids unique, references between files) and now parses `workspaces.json` at read
time too. Duplicate session ids are still rejected only in backups: a store file that has them
was written by an older build and loading it beats falling back to `.bak`.

Known hosts with endpoints that differ only in case (v1 reloaded the file into a case-sensitive
dictionary, so both spellings could be saved) threw `ArgumentException` from the loader, which
`AtomicFile` does not treat as a bad file, so it escaped the startup load and the app would not
start. They are merged deterministically instead of rejected, because rejecting would block SSH
for those users: the same key keeps the copy with the public key blob, different keys keep the
ordinally first spelling. Both were accepted by the user, and the other key still gets the
mismatch prompt. Startup also loads each store in its own try/catch, so an unexpected loader
bug is logged and shown and the other stores still load (the failed one stays unloaded and
refuses to save).

`SessionsBackup.Import` checks every store it saves (sessions, settings, known hosts,
highlights, keys, identities, workspaces) is writable, and every secret fits Credential Manager,
before it changes anything, instead of failing halfway. Export takes workspaces from the
`WorkspaceStore`'s memory like the other stores, not a raw copy of the file (a damaged file made
every backup unrestorable, a store running from `.bak` exported the damaged primary, and the
unshared read could block a save). An empty workspace store exports no `workspaces.json`, so
restoring that backup leaves the target's workspaces alone; before, an existing empty file was
exported and restoring it deleted them. Custom icons are written through `AtomicFile.WriteBytes`
(no `.bak`), and `AtomicFile` removes its temp file when a write fails.

`SshKeyStore` raises `Changed` after a save succeeds, like the identity and session stores, and
Settings' identities section listens, so keys added in one window, migrated at startup or merged
by an import show in every open Settings page.

## 2026-11-03 - SFTP transfers never leave a partial file

Downloads open the local file with `FileMode.CreateNew`: the pane picks a free name when it
plans the transfer, and something created there in the meantime is no longer overwritten (the
next free "name (2).ext" is used and returned). Because the file is always one the download
created, any failure deletes it, not just a cancel; a network error used to leave a truncated
file that looked complete.

An upload over an existing regular file goes to a hidden `.name.resesh-xxxxxxxx.part` beside it,
takes the old file's permission bits, and is renamed over it only when complete, so a dropped
connection leaves the old file intact instead of truncated. SSH.NET's `RenameFile(..., isPosix:
true)` sends `posix-rename@openssh.com` (atomic replace; OpenSSH, including Windows OpenSSH,
offers it) and throws `NotSupportedException` when the server lacks it; then the old file is
deleted and plain SFTP rename (which refuses to replace) moves the upload in, and if that last
step fails the upload is kept under its temporary name and the error says where. Symlinks (a
rename would replace the link instead of writing through it) and folders that refuse new files
are still overwritten in place. Ownership is not carried over by the rename; that needs root,
which an SFTP user rarely is. Checked against a user-mode Windows OpenSSH sshd: new upload,
overwrite, cancelled overwrite (old file intact, no `.part` left), download name clash and
cancelled download.

## 2026-11-03 - One rule each for UI behaviour that had drifted

A second audit found UI logic repeated in several places that no longer agreed. Each now has
one home:

- **Failed session-tree saves** (sessions.json locked or read-only) are caught by the tree
  commands themselves and shown as the operation notice, as a failed drag-move already was,
  however the command ran: tree key, context menu, forwarded shortcut or palette. A
  multi-selection delete is one store write (`SessionStore.DeleteMany`), so a failure deletes
  nothing rather than the items before it.
- **Folder rename** trims the name and refuses `/` and `\`, asking again: `FolderPaths.Combine`
  would nest the folder instead of renaming it. Moving a folder is not a rename.
- **Theme brushes in code** come from `ThemeResources`, never `Application.Current.Resources`
  for a themed key. The app's RequestedTheme is fixed at startup, so the app lookup answers
  for the startup theme; `ThemeResources` resolves against the element's ActualTheme (High
  Contrast's dictionary when it is on) and re-applies on ActualThemeChanged. Brushes App.xaml
  declares outside its theme dictionaries and `ThemeVisualPalette` recolours in place (the
  `Session*` palette) are one shared instance and may still be read through the app.
- **Motion** asks `AppMotion.Enabled`, the only reader of Windows' animation setting; the
  sessions pane slide now honours it too.
- **Icon raster scale** for a lookup that names none is the most recently active open
  window's, set once by the app; a window no longer overwrites it for all the others.
  Lookups take an explicit scale where the caller knows its XamlRoot.
- **Focus held by search**: a background change (a tab opening, closing or being selected
  by the app) never moves focus out of the palette or session filter. Focus requests the
  user made (clicking a tab, tab-switching keys, Escape, an overlay closing) pass
  `userInitiated` and still focus the terminal. The shortcuts dialog queues behind an open
  dialog like every other instead of being dropped.
- **Tab close decisions** (`MainViewModel.PlanClose`) live in the view model, where tests
  run them; the window shows the planned dialog and removes the tab with `DetachTab`. The
  test-only `CloseTab` is gone.
- **Filters** match terms through `SessionSearch`: every term must match some field, and a
  term may match what the item sits in (its folder, the Local root, the row's login), so
  "local pwsh" and "prod web" both work in the tree, the import list and the sessions table.

## 2026-11-03 - Uploads replace by rename only when nothing but the contents changes

SSH.NET's `SftpClient.Get(path)` first asks the server for the path's realpath (OpenSSH
follows symlinks there) and then lstats the result, so `.bashrc -> dotfiles/bashrc` reads as a
regular file and `IsSymbolicLink` is false. The upload that renamed a temporary file over the
target therefore replaced the link with a plain file. The upload now also resolves only the
folder and compares: when `Get`'s `FullName` differs from folder + name, the name is a link and
the upload writes through it in place, as before the temporary-file change.

A rename also gives the file the new file's owner and group (only root can give a file away)
and breaks hard links. So the temporary file is stat'ed once created and the rename is used only
when its owner and group match the existing file's; otherwise, and when the server refuses the
rename or the delete (a sticky folder such as `/tmp`, where only a file's owner may replace it),
the temporary file is removed and the upload overwrites in place. SFTP v3 does not report a
link count, so a hard-linked file the login owns still loses its other names; that is the
same as `scp`'s and most editors' save-by-rename and is accepted.

## 2026-11-03 - Windows follow the stores; writers don't fan out

Settings, highlight rules and workspaces had no change event, so `App` kept one
`*InAllWindows` method per kind of data and every writer had to call the right ones. New
writers (a backup restore, Welcome, a paste prompt, another window's Settings) kept missing
one. Restoring a backup never refreshed highlight rules, for example. Every store now raises
`Changed` after a write lands, and the readers subscribe: each `MainWindow` follows settings,
highlights and workspaces, `MainViewModel` follows sessions and identities, and `App` follows
only what is app-wide (the jump list, history pruning). A writer just saves.

- **What a settings change redoes** is `SettingsEffects.Between(before, after)`, one row per
  `AppSettings` property. `SettingsEffectsTests` fails when a property has no row, so a new
  setting has to say what it changes.
- **Windows apply a change on the next dispatcher tick** (`MainWindow.AfterWrite`), not inside
  the writer's call: stores announce from inside a write, and a workspace menu rebuilt there
  could land in the middle of a workspace switch or a window close.
- **A Settings page ignores its own save** by identity (`SettingsViewModel._ownSave`): every
  window refreshes its pages on a settings change, but echoing a value back into the control
  that sent it can loop a ComboBox and moves a text box's caret.
- **Workspace writes** that only move the last layout or edit an existing draft stay quiet;
  they happen on every layout change. `WorkspaceCoordinator`'s callback now runs only when a
  write fails, to undo an optimistic drag or rename.

Tab state follows the same rule: `TabViewModel` owns what describes a connection. Leaving the
connected state clears `ConnectionSummary` and `ConnectionDetails` (no transport clears them
by hand). `IsStopped` and `AcceptsCommands` are the only definitions of "ended" and
"connected and unlocked" that menus, commands and the terminal view read.

## 2026-11-03 - Enforce ownership at collection and storage boundaries

Tab and group collections enforce single ownership, repair selection and focus after
removal, and keep pinned tabs together at the front. Pin changes from restore and direct
collection edits follow the same rules as menu actions. Window subscriptions follow group
and tab membership; a transfer must remove its source before adding its target. Workspace
switches can temporarily have no shown groups: `ActiveTab` is null then, and requesting
`FocusedGroup` fails explicitly. Group replacement by index is refused; remove and insert
so ownership changes have one defined path.

Collection subclasses passed to WinUI must be partial so C#/WinRT generates their
collection interfaces. Without it, these new collections built without warnings but failed
during the first TabView layout with `E_INVALIDARG` / `E_XAMLPARSEFAILED`. The declarations
are also needed for Native AOT; see [C#/WinRT AOT guidance](https://github.com/microsoft/CsWinRT/blob/master/docs/aot-trimming.md).

Session records remain settable for generated JSON metadata. The session store therefore
copies records, nested records, lists and dictionaries on reads and writes. Callers must
save edited copies; they cannot change stored state through a returned reference. Compare
session values with `SessionMerge.SameValue` where unchanged snapshots must be detected,
because record equality compares list references. Validation rejects invalid nested local
values before accepting the data. A save refuses duplicate session IDs, but a load keeps the
first session of each ID and drops the rest: older builds could write duplicates, and the
.bak holds the same ones, so refusing them would leave those users with no sessions.

Split nodes cannot be shared between branches or layouts. Public constructors check
ownership before changing parent links; only the layout's split operation can reparent an
owned node. Child and size lists are exposed through read-only wrappers, made once per list
rather than on every read, since every layout walk reads them.

A local shell stays suspended until its process job is created, configured for
kill-on-close and assigned successfully. A failure stops and cleans up the suspended shell
instead of starting a process tree that the app cannot control.

## 2026-11-06 - Agent "working" is the agent's word, and badges are drawn at size

A finished agent's tab often showed the blue working dot forever. Two causes:

- **Any input byte restarted it.** `ObserveUserInput` turned every badge but a blocked one
  into `Working`, including `Idle`, which is where a finished agent goes once its tab is
  viewed. It ran on `InputReceived`, which also carries what the terminal sends by itself:
  the focus report a program asks for with mode 1004 (Claude Code tracks focus), mouse
  reports, and answers to the program's queries. So selecting a finished tab sent `ESC [ I`,
  the badge went back to working, and no hook ever ended it. The terminal now raises
  `UserInputSent` for keys, text, pastes and app-sent input only, and input never starts
  work: it turns a blocked badge to working (the user answered) and clears a result.
- **Detection claimed work.** A command line, a title or a process in the job set
  `Working`, and only the agent leaving ended it. Detection now sets identity only. The one
  activity signal without an adapter is the braille spinner Claude Code and Codex put in
  front of their own title: spinning means working, and the spinner stopping after it ran
  means idle. It applies beside an adapter too, since Claude Code's Stop hook does not run
  when the user interrupts it. A title never replaces a blocked or finished state.

The working dot pulses (opacity 1 → 0.3, 1.6 s, on the compositor via `AgentPulse`), so a
dot that stays reads differently from one that is working; with Windows animation effects off
it stays still. A `ProgressRing` was considered and rejected as too loud at 12 px across
several tabs.

The badges were tried as native `InfoBadge`s and dropped: the InfoBadge draws its symbol by
scaling a 20 px icon glyph down through a Viewbox, which came out jagged and faint at 14 px,
and its presets use the `SystemFillColor*` colours instead of the app's status colours.
`Controls/AgentBadge` keeps the InfoBadge's shape (a disc with a centred symbol) but draws
it from two ellipses (a ring in the colour behind it, then the disc in `AgentBadgeColor`)
and a bold `TextBlock` at its real size with tight line bounds, so DirectWrite renders the
symbol at its final size. Symbols are ! ? ✓ ✕ in `SessionBadgeGlyphBrush`. The tabs and
the workspace rail use the same control.

## 2026-11-06 - Colour tags are a line on top of every tab

The coloured bar at a tab's left edge is gone; the status dot or agent icon now sits centred
in the tab's leading space (12 px either side). A tag shows instead as the top bar: full
strength on the focused tab, as before, and at 60% opacity on every other tab, including the
selected tab of an unfocused split. Tagged lines are at least 2 px, since the default 1 px
accent bar is too thin to tell tag colours apart. High Contrast shows no tag line on
inactive tabs, keeping to system colours. `TabViewModel.ColorTag` is "" rather than null
for no tag: x:Bind skips function updates when a nullable string becomes null, which would
leave a removed tag's line on screen.
## 2026-11-06 - Tabs tear off onto an invisible desktop drop target

Dragging a tab out of every window opens it in a new one. `TabView.CanTearOutTabs` (Windows
App SDK 1.6+) gives a window that follows the pointer, but it replaces the OLE drag that
`TabStripDrop` and the panes' split drop targets rely on, so cross-window moves and splits
would have to be rebuilt on its events. The tear-off rides on the same OLE drag instead.

The first version acted on `TabDroppedOutside`, which WinUI raises when no target accepted
the drop. It worked, but outside the windows the pointer showed "no drop" for the whole
drag, which reads as "you can't do this". The pointer shape belongs to the drop target
under it, and the source cannot override it (`IDropSource::GiveFeedback` is WinUI's). So
for the length of a drag, `TearOffDropTarget` puts up a target of our own:

- A layered, topmost, non-activating popup over the whole virtual screen at alpha 1:
  hit-tested, so OLE finds it, but never visible. It is registered with `RegisterDragDrop`
  and accepts `DROPEFFECT_MOVE`, so the pointer shows the move cursor and WinUI's "Move"
  caption, and its `Drop` reports the point.
- Its window region cuts out the on-screen part of every resesh window, walking windows top
  to bottom so a part covered by another app stays covered, and using DWM's extended frame
  bounds so the invisible resize borders are not cut out. The drag still reaches the
  windows' own targets, and a drop on their chrome or the sessions pane still goes nowhere.
  Escape gets no `Drop` at all.
- `Drop` runs inside the system drag loop, so the tear-off is queued to the dispatcher and
  acts on the session it was shown for even if `TabDragCompleted` ended it first. The window
  is destroyed when the drag session ends, on every path that ends one.
- If the drag ends without the app hearing of it, the window would sit invisibly over the
  desktop eating clicks. While a drag runs the drag loop holds the mouse, so the window
  hides itself on any mouse message that reaches it.
- The grab offset is measured at `TabDragStarting`, before the strip's previews reset. The
  window frame is measured with `ClientToScreen`, not assumed, since content extends into
  the title bar.
- The new window gets its bounds through the `MainWindow` constructor, so it never shows at
  the saved placement first. It opens restored, at the source's restored size.
- A window's only tab moves its window rather than leaving an empty one behind.

Outside the windows there is still no tab image: the strips set the system drag image
empty and draw their own previews inside windows.

## 2026-11-06 - An agent's screen is not read for shell commands

oh-my-pi writes OSC 133 itself, for prompt navigation in terminals that offer it: `A` before
every user message it draws and `B C D;0` as one string after it (its `user-message.ts`),
and it repeats them each time it redraws the message. `CommandTracker` took them for the
shell's, so each message became a command mark, a history record and a running-command
report, and the `A` ended the real `omp` command and retired the agent badge. Agents'
editors and transcripts also have prompt-shaped lines ("> fix it", "$ make") that
Enter-gated discovery read as commands in shells without integration.

While evidence says an agent runs (`AgentTracker.AgentRunning`: a command, title, process or
adapter report, not the session default or a pinned icon), the tab tells the surface, and:

- Every OSC 133 `A`, `B` and `C` is ignored, and so is a `D` at the cursor position of the
  ignored `C` before it. Any other `D` is the shell's: the agent exited, the command that ran
  it gets its exit code, and the prompt it brings retires the agent on hosts that never
  retitle. Ignored marks do not count as shell integration, so discovery stays on where the
  shell has none.
- Enter-gated discovery only accepts a user@host or PowerShell prompt, which is what shows
  the agent has exited when nothing else says so.
- The ruler collapses, as it does on the alternate screen. Its column keeps its width, so
  the grid does not reflow when an agent starts or stops.

## 2026-11-06 - Theme settings and the iTerm2-Color-Schemes collection

- Settings now store an `Appearance` (Light, Dark, or follow Windows) and separate
  `LightTheme` and `DarkTheme` ids instead of one theme id, so following Windows can use any
  theme rather than only resesh Light and resesh Dark. Older files keep their look: `theme`
  is read as `LegacyTheme` and folded in on load and on backup import. `system` becomes the
  System appearance with the default light and dark themes; a light theme becomes Light
  appearance plus `LightTheme`; any other id (unknown ones resolve to the default) becomes
  Dark appearance plus `DarkTheme`. A session override of `system`, which the old override
  list offered, resolves to the app's current theme.
- The iTerm2-Color-Schemes collection is pinned in `eng/color-schemes.json`.
  `eng/update-color-schemes.ps1` regenerates the checked-in TSV from the pinned release's
  Ghostty files. Builds do not fetch the collection over the network: Core embeds the TSV
  as a resource and parses it once. Upstream names are the ids; built-in themes win name
  or id collisions so existing selections retain their meaning.
- Selection foreground is part of the palette, not just selection background: in 213 of
  the 890 collection schemes, the selection background is as bright as the normal text.
  Keeping only that background would make selected text unreadable.
- Collection themes derive app chrome through `ThemeChromes.Derive`; built-in themes
  retain their hand-tuned chrome. Core now owns palettes, and Terminal takes
  `TerminalTheme` objects instead of resolving theme ids itself.
- About credits iTerm2-Color-Schemes and Mark Badolato, and the app ships the collection's
  MIT license beside its own license.
- Settings shows Appearance as **System** or **Theme**, not Light/Dark/System: with a
  theme per mode, "Light" and "Dark" read as two more themes and users could not tell how
  they related to the galleries. Theme is saved as the light or dark appearance its theme's
  background implies plus that mode's theme (`AppSettings.WithFixedTheme`), so the saved
  shape and the migration above stay as they are, and the other mode's theme survives a
  trip back to System.
- Themes are browsed by category (Traditional, Cool, Warm, Pastel, Vivid, Retro, High
  contrast; `ThemeCategories`). The collection has no tags, so categories are computed:
  background hue and greyness, the lightness and saturation of ANSI 1-6, text contrast, and
  name keywords for what a palette can't show (a terminal's own defaults, recreations of
  old machines). A theme can be in several categories or none; "All" lists every one.
- Preview cards show a prompt and `cat` output with the user's own highlighting rules
  applied (`HighlightPreview`, mirroring Resesh.Terminal's Highlighter). The first previews
  colored the log line with the theme's ANSI colors, but plain output in a terminal is
  colored by highlighting rules with fixed colors, so the card did not match the terminal.
- "Color the app with the theme" (`AppSettings.ThemeColors`: Off, Accent, Everything).
  Accent, the default, gives resesh's own accent brush a color from collection themes
  (`ThemeAccent.Pick`): the cursor color when it is colorful (max-min channel spread 60+) and
  stands out from the background at 3:1, else the most colorful ANSI 1-6 that does, else the
  default blue. The cursor comes first because themes often make it their signature color.
  Built-ins keep their hand-tuned accent or deliberate absence.
- Everything also recolors every standard WinUI control (`FluentThemeColors`). What worked,
  tested by painting overrides red: a ResourceDictionary of same-named mutable brushes merged
  *after* XamlControlsResources. Brushes added to the app's own theme dictionaries had no
  effect, even declared in App.xaml, because a dictionary's merged dictionaries are searched
  before its theme dictionaries. Overriding only Fluent's base names (TextFillColorPrimaryBrush,
  AccentFill...) missed controls whose own names (ButtonForeground, ToggleSwitchFillOn,
  NavigationViewItemForeground...) Fluent resolves inside its own dictionary, so instead all
  ~1,900 Fluent brushes of each light/dark set are copied and each copy is recolored from its
  Fluent original by one rule (`ThemeRetint`): greys keep their position on the line from
  Fluent's surface to its text, moved onto the line from the theme's surface to its text
  (alpha kept, so translucent fills stay translucent over the theme); accent blues take the
  theme accent's hue at their own lightness; status colors stay. Acrylic becomes solid in its
  fallback color. The app's own Fluent-grey choices (tab header text, caption buttons, icon
  marks) go through the same rule. Adding or removing the dictionary reaches drawn controls
  only after a RequestedTheme change, so windows pass through the other theme once when the
  setting changes. High Contrast never gets the copies. Status colors (blue for news, green,
  amber, red) keep their meaning in every mode.
- Some Fluent styles fix a brush where the style is defined, so app-level copies never reach
  them: MenuFlyoutItem, ToggleMenuFlyoutItem and MenuFlyoutSubItem text stayed white (found by
  reading the realized popups' brushes, since screen captures miss windowed menus). Implicit
  styles in App.xaml, based on the defaults, set those properties with `{ThemeResource}` so
  the lookup happens in the app's scope; with theme colors off they resolve to Fluent's own
  values. ToolTip gets the same treatment. The rail's workspaces icon was an SVG with a
  fixed grey stroke; it is now a font glyph that takes the rail's text color.

## 2026-11-06 - App pages sit on the selected tab's color

- Settings, Welcome and Import used to draw on `SessionShellBrush` (the tab strip color), so
  their selected tab, which takes the terminal background (`ActiveTab`) to merge with a
  terminal, stood on a different surface from the page under it in every theme. Settings
  also showed NavigationView's default content layer (`NavigationViewContentBackground`, a
  translucent LayerFillColorDefault, plus a card border), a further lighter panel.
- These pages now draw on `SessionPageBrush`, set to `ActiveTab` by
  `ThemeVisualPalette.ApplyToAppResources`, and Settings clears the NavigationView content
  layer and its border. The tab colors stay as they were, so app tabs still match terminal
  tabs in the strip. Cards and fields keep the `Input` surface for contrast within the page.
  Welcome measures its text contrast against `ActiveTab` to match.

## 2026-11-06 - Theme rows pass the mouse wheel to the page

- A WinUI `ScrollViewer` that can only scroll sideways turns a vertical wheel turn into a
  sideways scroll (`ScrollViewer::OnPointerWheelChanged` asks only whether the content is
  scrollable on either axis), so over a theme row the Settings page stopped scrolling and
  the row slid instead. There is no property to stop this on a ListView's ScrollViewer.
- `ThemeGallery` listens for `PointerWheelChanged` on the element just inside the ListView's
  ScrollViewer, which sees the event first. For a plain vertical wheel it sets the row's
  `HorizontalScrollMode` to `Disabled`, re-enabling it on the dispatcher. The row then
  reports nothing scrollable, leaves the event unhandled, and the page's ScrollViewer scrolls
  with the system's wheel settings and animation; a hand-rolled `ChangeView` on the page
  would not match either. Shift, a tilt wheel, and the wheel over the row's scroll bar still
  scroll the row.
- WinUI has no stock "scroll buttons" for a horizontal list, so each row has plain buttons
  at its ends that page by the swatches fully in view. They are not tab stops: arrow keys
  already move through the list.

## 2026-11-07 - Dispatcher callbacks report their exceptions before WinUI fails fast

- An exception thrown by a `DispatcherQueue.TryEnqueue` callback or a `DispatcherQueueTimer`
  tick never reaches `Application.UnhandledException` or `AppDomain.UnhandledException`
  (microsoft-ui-xaml#8940, open on Windows App SDK 2.4). CsWinRT turns it into an HRESULT,
  and CoreMessagingXP fails fast with a stowed exception (`0xc000027b`). The event log names
  `CoreMessagingXP.dll` and combase, the WER minidump holds neither the managed heap nor the
  stowed record, and `crash.log` stays empty. A crash on a theme change (E_ACCESSDENIED) left
  nothing to go on, and the WER archive held ~65 earlier crashes of the same shape.
- Every callback goes through `DispatcherQueueReporting` (in Resesh.Terminal, so both
  projects share it): `TryPost` and `OnTick`. An exception filter hands the exception to
  `App.LogCrash` with the throwing frames still on it and never catches, so the process
  still fails fast as before; this only adds the report. Keeping the app alive instead
  would leave it in whatever half-applied state the callback threw from.
- `eng/BannedSymbols.txt` (BannedApiAnalyzers, RS0030 as an error, imported through
  `eng/WindowsAppSdk.props`) bans the raw `TryEnqueue` overloads and `Tick`. XAML's
  `DispatcherTimer` is not affected: its ticks reach `Application.UnhandledException`.

## 2026-11-07 - No theme migration; one copy of color math and theme chrome

- The `theme` setting of earlier versions is no longer read. A settings file or backup that
  has only `theme` loads with the default appearance and themes. A session override of
  `system` is no longer special: like any unknown id, it resolves to the default theme.
  This supersedes the migration in "Theme settings and the iTerm2-Color-Schemes collection"
  (2026-11-06).
- `ColorMath` (Core) is the only place that computes luminance, contrast, mixing, HSL and
  the "move toward black or white until it reads" step. It replaces App's `ColorContrast`
  and private copies in `ThemeAccent`, `ThemeCategories`, `ThemeRetint`,
  `FluentThemeColors`, `OnboardingView` and `ThemeVisualPalette`. Luminance now uses the
  sRGB cutoff 0.04045 everywhere. `ThemeVisualPalette`'s 2:1 blends round instead of
  truncating. `Readable` steps in twentieths, as Welcome did, rather than tenths. These
  move colors by at most a step.
- `RgbColor` (Resesh.Terminal) is the one 0xRRGGBB ⇄ `Windows.UI.Color` conversion for the
  terminal and the app. It is not part of `HexColor` because Terminal.Tests compiles
  `HexColor.cs` without the Windows SDK.
- Hand-tuned chrome is defined next to each built-in palette in `ThemeCatalog`.
  `ThemeChoice.Chrome` is that chrome, or `ThemeChrome.Derive` for collection themes.
  `IsBuiltIn` means the theme has tuned chrome. App's `ThemeChromes` table, which repeated
  the built-in ids and needed a test to stay in step with the catalog, is gone.

## 2026-11-07 - Fluent copies come from the start mode's set only

- With theme colors on Everything, switching between a dark and a light theme (Amber CRT
  Retro to resesh Light) left standard-control text white and scroll bars dark; the other
  way, text went near-black on the dark theme. Read through code, Fluent's light and dark
  theme dictionaries both hold the colors of the app's RequestedTheme (fixed at startup):
  after a dark start, 1,676 of 1,828 "Light" brushes matched their "Default" twins, including
  TextFillColorPrimaryBrush (white). The copies kept those as their light originals, so the
  wrong mode's colors were retinted. Elements did resolve to the copies (checked by reference).
- `FluentThemeColors` now reads only the set for the start mode and keeps one top-level copy
  per name; theme-dictionary copies are gone. `ThemeRetint.Map` already maps greys from
  either set onto any theme (text to text, surface to surface, past-surface away from text);
  accent blues from the other mode's set now take the mirrored lightness, so dark mode's
  light fills under black text become dark fills under white text. Status colors still keep
  their start mode's values. Checked by screenshot in both directions and with Everything
  turned on after a switch, which reads the same start-mode set. Supersedes the "copied for
  each light/dark set" detail in "Theme settings and the iTerm2-Color-Schemes collection".

## 2026-11-07 - libghostty-vt 1.0.0

Moved the pin from Ghostty v1.4.0 (83fb956) to the `vt-1.0.0` tag (0fa3d57), libghostty-vt's
first release under its own version line, still on Zig 0.17. From 1.0 the C ABI only grows
within 1.x, so future bumps should not need shim rewrites. The About page now says
"libghostty-vt 1.0.0"; that is a newer library than the 1.4.0 it said before, not an older one.

Getting to 1.0 broke the C API on purpose, and the shim was ported (its own ABI stays 7, C#
is unchanged):
- Renames: `GHOSTTY_MODE_SYNCHRONIZED_OUTPUT`, `GHOSTTY_CURSOR_STYLE_*`,
  `GHOSTTY_RENDER_STATE_OPT_DIRTY`, `GHOSTTY_TERMINAL_SCROLL_VIEWPORT_*`,
  `ghostty_{key,mouse}_encoder_set[_from_terminal]`; search steps are
  `ghostty_search_select_next/prev()`; key text is a `GhosttyString`; encoders fill `uint8_t*`.
- `GhosttyGridRef`, `GhosttySelection` and `GhosttyStyle` have no `size` field (zero-initialize
  them); the style's booleans and underline are packed into `flags`.
- The selection format functions are gone. Copy (`rvt_selection_text`) reads the active
  selection and formats it with a one-off formatter; `rvt_format_vt` sets its extras by key
  (the same set as before, palette still off). Line text (`line_text_locked`, called once per
  line by the overview index) keeps one formatter per terminal and only changes its selection,
  so it doesn't create a formatter per line.
- Setting `GHOSTTY_TERMINAL_OPT_SCROLLBACK_MAX_BYTES` to NULL now restores the 10,000-byte
  default (one page) instead of removing the limit, which would have cut wide terminals to a
  few hundred rows of scrollback. The shim passes `SIZE_MAX`. The compiler can't catch this
  kind of change: option values are `void*`, so every key's value type and NULL meaning was
  checked against the 1.0 headers.
- The Glyph Protocol is off by default upstream now, so `rvt_new` no longer turns it off.

Checked: the shim builds with `-Wall -Werror` for x64 and arm64, Terminal.Tests pass against
the new DLLs, and a native smoke run kept 5,001 lines of 200-column scrollback and
exercised line text, copy, VT snapshot, search steps, key and focus encoding. The session
agent keeps its own pin (b699ea7, Zig 0.16); 1.0 changes nothing about that blocker.

## 2026-11-07 - Website screenshots come from a scripted rig

The earlier captures could not be reproduced: the fake router output, history data and video
commands were never kept. `tools/screenshot-rig` now holds everything needed to retake them:
- `demo_server.py` is a SOCKS5 proxy on 127.0.0.1:1080 that gives every `*.isp.example` host
  its own in-process SSH server (asyncssh) with a persona chosen by role: Junos, IOS XR, Nokia
  MD-CLI, Arista EOS or a Linux shell that reports OSC 133 marks, exit codes, title and OSC 7.
  Through a proxy, resesh shows the fictional host names everywhere (tabs, status bar,
  history targets); nothing leaves the machine. Linux hosts serve a fake tree over SFTP.
  Canned output dated 27 September 2026 is rewritten to the day the server runs.
  `--down-from N` picks the `show bgp summary` run from which peer 203.0.113.21 is Active,
  so compare and history get an earlier healthy run.
  Each fake host also accepts direct-tcpip channels to another `*.isp.example` host, so a
  saved jump host works through it (the tunnels screenshot reaches syd-metrics-01 that way).
- `seed.py` writes a `--data-dir` with DemoMode's tree, identities, a throwaway key under
  `C:\Users\Public\Documents\demo-keys` (so no account name shows in Identities & Keys),
  trusted host keys and Phthalo Green.
- `rig.py` launches the app, opens layouts through `lastLayout`, types with
  `winapp ui send-keys` and captures with `PrintWindow(PW_RENDERFULLCONTENT)`, which draws
  the window even when other windows cover it, so captures never include the desktop.

Findings that shaped it:
- Posted keys (`winapp ui send-keys`, the default transport) reach the terminal and XAML text
  boxes but never fire keyboard accelerators and carry no Shift or Ctrl state. Views are opened
  from menus and the command palette, and multi-select uses UIA `AddToSelection`.
- ConPTY rewrites colon-separated SGR and drops underline colours, so the terminal showcase
  (`glyphs.py`) is printed over SSH, not from a local profile.
- Synchronet BBSes print the client's own address on the welcome screen; telnet.png has that
  one line painted out.
- Videos are encoded with the ffmpeg in `imageio-ffmpeg` (libx264, CRF 30, `+faststart`).

## 2026-11-08 - Render path: snapshot graphemes, partial presents, ligatures, background bitmap

Changes made after comparing the renderer with Wintty's (Ghostty's DX12 renderer on WinUI):
- **Graphemes come from the render-state snapshot.** `rvt_read_frame` copies each dirty row's
  multi-codepoint clusters (`GRAPHEMES_BUF`) alongside its cells and `rvt_frame_graphemes`
  serves them under `rs_lock` only. Reading them from the live terminal took its lock per
  cluster cell mid-draw and could return text newer than the cells (shim ABI 12).
- **Two COM calls go through the vtable**: `ID2D1RenderTarget::DrawGlyphRun` (slot 29) and
  `ID2D1Bitmap::CopyFromMemory` (slot 10). Vortice 3.8.3's public overloads take managed
  arrays sized to the call, which allocated on every glyph run of every frame; slots are
  counted from the Windows SDK's d2d1.h.
- **Presents copy only changed bands.** The two-buffer flip chain hands back the buffer shown
  two presents ago, so `PresentRegions` copies the bands drawn this frame and the previous
  one, and everything for two presents after a full frame, a Clear or new buffers. Bands get
  a row of slack each side because glyphs overhang their cells on the canvas.
- **Ligatures are shaped per run of ASCII punctuation** (two or more characters), not per
  word. Programming fonts put their ligatures there, and runs like `->` and `!=` repeat on
  every line, so the shaped-run cache almost always hits. Shaping whole words missed the cache
  on every timestamp and path in a log flood: ~2.4 ms more per full-screen frame, measured.
  Cascadia Mono has `calt`, so "fonts without ligature features skip shaping" does not cover
  the default font; the cache is what keeps it cheap. Lost: ligatures involving letters or
  digits (Fira Code's `www`, `0x`). Each cluster's advances are forced to sum to its cells,
  so the grid holds. Runs break at a change of color, style or background, and at the cursor
  cell whenever the cursor is visible, blink phase or not, so a ligature never changes shape
  as the cursor blinks. The script is taken once from AnalyzeScript("a").
- **Cell backgrounds are one cols × rows bitmap** drawn per row with nearest-neighbor
  scaling, the way Ghostty and Wintty do it with a per-cell color buffer. The bitmap is
  written for all dirty rows before anything is drawn, so no draw recorded this frame reads a
  row being replaced. Rows still draw background then glyphs one row at a time, which keeps
  today's overhang behavior.
- **Not taken from Wintty:** their SwapChainPanel chain has no frame-latency waitable either,
  and their FreeType grayscale text with no gamma handling is a step down from DirectWrite
  ClearType.

## 2026-11-08 - Rewind is Brotli-compressed in 64 KB blocks

Rewind used to keep every output chunk as its own `string` (UTF-16, so twice the UTF-8 size
counted against the cap) and every keyframe raw. Now output events are grouped into blocks of
about 64 KB of UTF-8. A block is sealed when it fills or a keyframe arrives, so no block spans
a keyframe and trimming still drops whole blocks. Each sealed block and each keyframe is
compressed on the thread pool, never on the terminal's output thread, which captures keyframes
while holding the terminal lock. The cap counts a chunk at its raw size until it is compressed.

- Brotli quality 2, window 22. On 12.8 MB of colored `git log -p` output: 64 KB blocks went 3.8x at
  q1 (446 MB/s), 4.0x at q2 (196 MB/s), 4.3x at q4 (104 MB/s) and 4.6x at q5 (59 MB/s). 256 KB
  blocks gained about 10% but made each seek decompress more. zlib at its fastest level only
  reached 3.1x. .NET 10 has no zstd.
- `Snapshot` picks blocks under the lock and decompresses them outside it. A chunk's payload is
  swapped with one reference write, so it is either raw or compressed, never half of each.
- Brotli's decoder had an overflow (CVE-2026-111497; Brotli 1.0.3 to 1.2.0, fixed in .NET
  10.0.14). Rewind only decodes what it compressed itself in memory, never data from the
  remote host, but Native AOT links the SDK's own copy into the exe. `Resesh.App.csproj`
  therefore refuses to publish with an SDK whose bundled runtime is older than 10.0.14.

## 2026-11-08 - Settings carries no taglines or helper text

Settings pages show titles, group headers, setting names and state, nothing else: no section
taglines, no card descriptions explaining a setting, no muted secondary labels. A setting that
needed explaining was fixed in its layout instead: Appearance's choices are named **Match
Windows** and **One theme**, the sessions pane's automatic layout is **Float when narrow**,
agent alerts sit inside the **Show agent icons** expander (it opens with the switch) rather
than under a note saying they need it, and **Start resesh when I sign in** is hidden under
`--data-dir` and demo mode rather than disabled with a reason. Card descriptions that are data
(an identity's username and usage, a key's fingerprint, history size, a link's address) stay.
So does "custom" on a highlighting rule: a custom rule can match a built-in's name and colour,
and only it can be deleted. Explanations live in the README.

## 2026-11-08 - Login tidy-up reuses the import planner

- Settings › Identities & Keys › Tidy up logins runs `ImportIdentityPlanner` over saved SSH
  sessions that keep their own login (`LoginTidyUp`), so suggestions, names, pre-ticking and the
  dominant-folder rule match the import review.
- Saved passwords are compared through HMAC-SHA256 with a key generated once per process: the
  tokens stay stable while the dialog replans on every tick, but never reach disk or match
  across runs. A group's shared password is copied to the new identity, and the sessions' own
  copies are deleted only after the session write succeeds. A failed delete doesn't undo the
  saved logins: the dialog keeps the leftover ids and offers Retry, because a replan would no
  longer see the converted sessions.
- A session whose password is stored but unreadable (`ICredentialService.Has` without `Read`:
  a `--data-dir` copy encrypted for another Windows user) is left out entirely, so the tidy-up
  never deletes a password still recoverable under that account.
- A folder is attached only when no session in its subtree already inherits its login
  (`canAttach` on the planner); otherwise the tidy-up would change sessions it does not list.
  Those sessions get the identity explicitly instead.
- Converted sessions have `Username` cleared: a leftover username would override the
  identity's.

## 2026-11-09 - Compact Settings rows and theme sections

- Settings rows are 48px high with 8px vertical padding, set by overriding the toolkit's
  `SettingsCardMinHeight` and `SettingsCardPadding` in `SettingsPage.xaml`'s resources. With
  CommunityToolkit SettingsControls 8.2.251219 the same keys in App.xaml are ignored, and an
  implicit `SettingsCard` style based on `DefaultSettingsCardStyle` crashes the page in
  `MeasureOverride` (COMException 0x80004005). `SettingsExpander`'s header keeps its own
  height whichever way `SettingsExpanderHeaderPadding` or `ExpanderMinHeight` is set.
- Settings > Theme shows each category as a wrapping grid (`ThemeGrid`) instead of a sideways
  carousel: two rows on All, every theme on the category's own tab. The grid sizes to its
  content so the page scrolls over it, which means it builds every card it shows, about
  14 ms each in a Debug build (3.4 s for 243 at once). So past the first row it adds a row
  at a time, each queued after the previous row's layout pass: queued straight away, several
  rows ran before one layout and built together, stalling the window for 700+ ms. The
  current theme takes the last place when it is past the cut, so it is always visible.
  Welcome keeps the carousel (`ThemeGallery`), which fits its narrow column.
- The Theme section is up to 1640px wide (five columns) while its settings and search stay
  at the other sections' width.
- The theme filter puts light/dark in a dropdown beside the search box and the categories
  (All, each category, then Other for the uncategorized) on a row of tabs: they combine
  ("dark and cool"), which one row of tabs could not express, and a second row of tabs beside
  the search box looked out of place. On All, each section has a count, A–Z and a die that
  reorder it, and "See all", which opens that category's tab; there the link reads
  "Show less" and goes back to All. The page owns the tab, so the links ask it through
  `ThemeCategoryRows.CategoryRequested`. Shuffling keeps the current theme in its place and
  never changes the choice; either order lasts until the theme list is rebuilt.

## 2026-11-09 - Theme grids virtualize against the page

- `ThemeGrid`'s ListView has a template with only an `ItemsPresenter`. With the default
  template's ScrollViewer, even with scrolling off, the list was as tall as its items and
  built every card it held, so the grid used to add a row per layout pass. With no
  ScrollViewer of its own, `ItemsWrapGrid` virtualizes against the page's ScrollViewer: a
  category tab of 209 themes builds the cards in view plus `CacheLength="1"` (half a screen
  each way), and leaving it tears down those instead of all of them. Tearing down a card
  costs about 1 ms, so the old way froze the window for 220 ms on the way back to All.
- An `ItemsWrapGrid` given items before it has been laid out in its place takes the whole
  window as its view and builds every card that fits: opening Theme built both rows of all
  eight sections in one frame. So a grid out of view holds its height (`MinHeight`, rows
  times a card's height, first measured off-screen and then taken from a laid-out card) and
  gets its themes in the layout pass that puts it in the view (`PopulateIfVisible`).
- The eight ANSI dots on a card are one `Path` of ellipse geometries filled by a
  `LinearGradientBrush` with a hard stop at each dot's edges. Eight `Ellipse` elements (or
  eight round `Border`s, measured the same) were a fifth of a card's build and teardown cost.
  Swapping the sample lines' runs for `TextHighlighter`s, or the four lines for one
  `TextBlock`, or Cascadia Mono for Consolas, changed nothing measurable.
- Measured in a Debug build at 1906x1073 (three columns), as the longest frame: opening Theme
  119 ms to 92 ms (most of what remains is the section's controls, 52 ms with no cards);
  All after a category tab 275 ms to 49 ms; typing a search 62 ms to 32 ms; clearing it
  69 ms to 28 ms; opening a category tab 72 ms to 40 ms.
## 2026-11-09 - WinUI freezes the text highlighter brushes

- With theme colors set to Everything, changing the theme could crash with
  `UnauthorizedAccessException` (E_ACCESSDENIED) from `SolidColorBrush.Color` in
  `FluentThemeColors.Apply`. Seen after locking and unlocking Windows with a session open.
- Drawing a `TextBlock` with `TextHighlighters` (theme swatches, History) looks up
  `TextControlHighlighterForeground` and `-Background` and "simulates freezing" the brushes it
  finds (`TextHighlightRenderer.cpp`); `SetValue` on a frozen object returns E_ACCESSDENIED.
  Our copies of those two keys are what the lookup finds, so recoloring them in place fails.
- `Apply` puts a fresh brush in the dictionary when a copy refuses its color. WinUI looks the
  two keys up again on every draw, so the fresh brush is used from the next frame.

## 2026-11-10 - Automated checks run in the background

- Agents testing in the app took over the user's screen: `Window.Activate()` took focus on
  launch, and simulated clicks and keys moved the real pointer. `--background` (read with
  the data set in `DataProfile`) shows each window with `AppWindow.Show(activateWindow:
  false)` and sends it to the bottom of the z-order (`SetWindowPos(HWND_BOTTOM,
  SWP_NOACTIVATE)`). `BringToFront` (redirected launches, workspace switches) does the same
  instead of activating, and a saved maximized placement is not restored, since
  `OverlappedPresenter.Maximize` shows and activates the window.
- XAML content loads, terminals draw and UIA sees the full tree in a window that was never
  activated. Checked with a scratch `--data-dir`: invoking Open PowerShell, typing with
  posted keys and capturing with `winapp ui screenshot` all worked, and the foreground window
  stayed the user's throughout.
- A window that was never activated never becomes `_lastActiveWindow`, which redirected
  launches reuse, so `CreateWindowCore` sets it for background windows.
- The option is left out of the taskbar relaunch command: a relaunch is the user asking to
  see the window. Notification clicks still bring their window forward for the same reason.
- AGENTS.md lists which `winapp ui` commands need no focus.
## 2026-11-10 - Theme grids edit their items in place

- A `ListView` with no ScrollViewer in its template scrolls the nearest one, the Settings page's,
  to the top whenever its items reset: a new `ItemsSource`, or `Clear()` on its collection. Each
  theme grid got its themes as a new `ItemsSource` when it scrolled into view, so scrolling down
  the Theme section jumped back to the Traditional header, and sorting or shuffling a lower
  section did the same. `ThemeGrid` now sets its `ItemsSource` once, to an
  `ObservableCollection`, and syncs it with adds, replaces and removes. Going from a category
  tab's 241 themes back to 8 takes about 1 ms.

## 2026-11-10 - Native AOT can't unbox WinRT value types it hasn't rooted; the build checks

v0.31.0 crashed (`InvalidCastException` in `GridSplitter.IsStarColumn`) when a column splitter
was dragged. The toolkit reads each track with `(GridLength)definition.GetValue(...)`. WinUI hands
boxed values back as `IReference<T>`, and C#/WinRT finds `T` by name; under Native AOT that only
works when something roots `T` for reflection, otherwise the value arrives as a bare
`WinRT.IInspectable`. Upstream: microsoft/CsWinRT#1917, CommunityToolkit/Windows#612.

- Probed in an AOT publish by reading native-boxed values: `GridLength`, `CornerRadius`,
  `TextTrimming` and `OpticalMarginAlignment` came back as `IInspectable`; `Thickness` and
  `FontWeight` worked only because the XAML compiler's type info names them with `typeof`.
  Enums fail the same way as structs. A cast throws; `is T` quietly answers false (so
  `CommandsPanel`'s `OverlayCornerRadius` lookup always used its fallback, which happens to
  match the theme's 8).
- `[assembly: GeneratedWinRTExposedExternalType(typeof(T))]` fixes both: the `typeof` in the
  attribute is what roots `T`; it generates no code. Checked in the same probe: every type
  above unboxed once listed.
- `eng/WinRTUnboxCheck` runs after the app compiles (Debug too). It scans the IL of the app
  and every referenced assembly for `unbox`, `unbox.any` and `isinst` of projected value types
  (including `Nullable<T>`) and fails with RESESH0001 for any type not listed in
  `src/App/WinRTUnboxedTypes.cs`. Code in the XAML compiler's `*_XamlTypeInfo` classes is
  skipped, since it roots what it unboxes. It takes about a second and is skipped when no
  input changed. Removing `GridLength` from the list reproduces an error naming
  `GridSplitter.IsStarColumn`.
- Not covered: unboxing through a generic `T` (the IL names `T`, not the type), and values
  read through reflection or `dynamic`, which the app doesn't use.

## 2026-11-11 - Windows App SDK 2.6.5

- Runtime, WinUI and InteractiveExperiences are all pinned to 2.6.5. The component packages
  now share the SDK's version (they were 2.4.0, 2.3.6 and 2.1.6); these are the versions the
  `Microsoft.WindowsAppSDK` 2.6.5 metapackage depends on.
- Taken for fixes, not APIs. The ones that touch this app: rendering corruption with several
  graphics adapters or monitors, and windows turning transparent on Windows 10 (2.6.5); an
  access violation at shutdown while a `TextBox` is alive (2.6.4); a fail-fast when a
  `KeyboardAccelerator` on an OEM key such as comma shows its shortcut label, which Settings'
  Ctrl+, does, and two `NavigationView` crashes (2.5.1).
- 2.6.4 keeps the original exception in the crash dump when a `DispatcherQueue` callback or
  `DispatcherQueueTimer.Tick` handler throws. Its notes say nothing about raising an
  unhandled-exception event, so `DispatcherQueueReporting` and the ban on the raw calls stay:
  they are still what gets the exception into crash.log.
- 2.6.5 drops system backdrops under the System Composition Engine. The app uses none.
- Checked on x64: Debug build, the test suites, and a Native AOT publish with .NET SDK
  10.0.404, launched with `--background --data-dir`: a local PowerShell tab rendered and took
  input, and Settings opened. Splitter drags, Settings and a move between monitors were checked by hand in
  that build. Not checked: ARM64.
- The self-contained payload still has no `Microsoft.WindowsAppRuntime.Insights.Resource.dll`,
  but 2.6.4 stopped notifications needing it (WindowsAppSDK#6071, #6387), so the target that
  extracted it from the Runtime package's MSIX is gone. Checked in a Debug build with the DLL
  moved out of the output folder: trace.log shows `AppNotificationManager.Register`
  succeeding with `setting=Enabled`, the same as with it. An AOT publish without the DLL
  starts and opens a terminal tab. A toast being shown was not confirmed: the test windows
  were in the foreground, where the app stays quiet on purpose.

## 2026-11-12 - Use libghostty-vt Windows release archives

libghostty-vt 1.0.1 ships Windows x64 and Arm64 SDK archives. The terminal build now
downloads the matching archive from release.files.ghostty.org, verifies its SHA256
against eng/ghostty-vt.json, and compiles only reseshvt.c with the existing Zig 0.17
MSVC target. The archives use the GNU ABI but provide MSVC-compatible import libraries;
we retain dynamic linking and the existing DLL layout. The static library requires
GNU runtime symbols and cannot be linked with MSVC's link.exe.

This removes the desktop Ghostty checkout and upstream Zig build. Zig is still needed
for our shim and for the separate Linux session-agent source build, which retains its
own Ghostty and Zig 0.16 pins in eng/agent/agent.json. Arm64 validation runs in CI.

## 2026-11-17 - Commit confirmed countdown reads the raw output stream

`CommitConfirmedWatcher` (Core) reads each connection's output on the reader thread rather than
the rendered screen the terminal's `CommandTracker` uses for CLI mode. It needs no terminal, so it
is tested as plain text, and it sees every byte even when the screen scrolls or a pager redraws.
It strips escape sequences, applies backspaces and treats a bare carriage return as a redraw.

The command comes from the device's echo after a configuration prompt (`user@host#`,
`A:user@host#`, `RP/0/RP0/CPU0:host(config)#`), which is the same on all three platforms and
works however the command was typed or pasted. A commit only counts once the device
prompts again with no error in between, so a commit the device refused neither arms nor
confirms a timer. Junos also prints how long is left and that it rolled back; those messages
correct the timer. IOS XR counts in seconds (default 600) unless `minutes` is given; Junos and
MD-CLI count in minutes (default 10). On MD-CLI only `commit confirmed accept` confirms: a
plain `commit` there leaves the timer running, because showing it confirmed when it is not is
the failure that matters. IOS XR and MD-CLI say nothing when they roll back, so after the
deadline the tab shows 0:00 for five minutes instead of claiming a rollback.

The vendor message texts come from vendor documentation, not captured sessions; the tests are
written against those texts and should be refreshed from real captures.

The command's options are parsed in any order (`commit best-effort confirmed 60`), and the
values of `comment`, `label`, `description`, `persist-id` and `at` are skipped, so a persist-id
of 123 is not a 123-minute timer. Timeouts outside 1 to 65535, the range all three platforms
accept, are ignored rather than converted. One watcher serves a tab across reconnects because
the timer runs on the device, but each connection starts it with a clean parser and no pending
command, under a lock that also turns away the old reader (a reconnect does not wait for it).
An exception from the watcher is reported once and switches it off for the tab: the reader
thread must never die for a countdown. The UI applies the watcher's latest timer, read under
the same lock when its post runs, never a reader's snapshot, so an old reader's late post
cannot undo a newer countdown.

A Junos reminder of "0 minutes" is the last minute and arms the timer at no time left: a
countdown that ends early is safe, one that ends late is not. On MD-CLI an unquoted `#` starts
a comment the device ignores, and `timeout` may name the timeout (`commit confirmed timeout 5`).

## 2026-11-17 - x:Bind function bindings skip a null argument

A function binding such as `{x:Bind local:PresentationValues.CommitBadgeVisibility(CommitCountdown)}`
is generated as `if (obj != null) Update_...()`: when the bound property becomes null the
function is not called and the target keeps its last value, and when it starts null the target
keeps its XAML default. The commit countdown badge stayed on the tab, frozen, after the commit
was confirmed. A property bound through function bindings is therefore never null: the tab's
`CommitCountdown` is `CommitCountdown.Hidden` when there is nothing to show.

## 2026-11-18 - Every pane reserves room for the focus frame

Insetting only the focused pane's terminal to clear its frame made both terminals move a pixel
or two, and sometimes reflow, every time focus or the active tab changed: the pane losing focus
grew back and the one gaining it shrank. Every pane now keeps the widest frame's room on each
side (`PaneFrameGeometry.ReservedInset`): one pixel beside a gutter, which carries the frame's
outer pixel, and two on an outer edge. It depends only on where the pane sits, so focus and tab
changes only recolour the frame. The cost is up to two pixels per side on panes never framed.

## 2026-11-23 - Shared render thread, trimmed hidden targets, two-pass dirty bands, batched decorations

- **One shared render thread** services all active `NativeTerminalSurface` instances and calls
  `DwmFlush` once per pass across all dirty visible panes, rather than each tab owning a thread
  and contending on `TerminalRenderer.DeviceGate`. The thread exits when the last surface is
  disposed.
- **Hidden surfaces trim their offscreen render targets** (`_canvas`, `_canvasBitmap`,
  `_backgrounds`, and cached text layouts) while keeping their swap chain attached, and
  background tabs defer `PrimeSwapChain` until shown. The 2048² color emoji atlas is shared on
  `s_d2dDevice` across all renderers and shelf-packed by cell pixel size.
- **Two-pass band rendering**: dirty rows draw their left/right margins and background bitmap in
  contiguous bands first (one `DrawBitmap` per band) before drawing glyphs and decorations, so a
  row's background never paints over its neighbor's descenders.
- **Decorations batch into horizontal spans** of matching underline style, color, and faintness
  (and likewise for strikethrough/overline), and multi-codepoint grapheme strings are cached per
  cell on the surface until their row is read again.

## 2026-11-26 - Reset terminal modes on disconnect and before reconnect

When an SSH connection dropped while a TUI was running (such as across laptop sleep), the remote
program died without sending teardown sequences. Reconnecting to a fresh shell — or reattaching to
a persistent session whose TUI had exited, since `resesh-agent`'s `TerminalFormatter` only emits
non-default modes and non-zero Kitty keyboard flags — left `libghostty-vt` with SGR mouse tracking
and the Kitty keyboard protocol stuck on (wheel events printed `64;x;yM`, Ctrl+C printed `9;5u`).

- `TerminalModeReset.Apply` resets stuck modes non-destructively (keeping scrollback and primary
  screen content): `CAN` (`0x18`) cancels any partial escape/control string, `CSI < 99 u` clears
  the Kitty keyboard stack (on the alternate screen first if active, then on primary), `DECSTR`
  (`CSI ! p`) restores standard soft-reset state, and explicit mode/OSC sequences clear everything
  `DECSTR` omits (mouse tracking and formats, focus reporting, bracketed paste, synchronized output,
  OSC 8 hyperlink, OSC 22 pointer shape, and dynamic color overrides) while preserving
  `rvt_new`'s grapheme-clustering default (`?2027h`).
- Alternate screen exit (`?1049l`/`?1047l`/`?47l`) is sent **only** when `rvt_buffer_info`
  reports `Alternate != 0`: libghostty-vt's `switchScreenMode(.@"1049", false)` unconditionally
  calls `restoreCursor()`, which on the primary screen would jump to a stale saved cursor or
  `(0, 0)`.
- Applied in `NotifyDisconnected` (before printing the disconnect banner so it is never hidden in
  the alternate screen or a synchronized-output hold) and in `TerminalTabView.ConnectAsync` before
  starting the next backend — never in `NotifyConnected`, because the new backend's reader thread
  is already running and may have delivered persistent-session mode replay by then. The reset
  sequence goes through `WriteObservedLocked` (gated by `_modesDirty` so fresh tabs and redundant
  resets emit nothing) so rewind and `.cast` recordings see the same screen transition as the live
  terminal. Mouse reporting is also gated on `_connection.IsLive`.
- Exposed as **Reset Terminal** in the Session menu and Command Palette so users can also recover
  when an inner SSH hop drops or a remote TUI crashes while the outer connection stays up.

## 2026-12-01 - Eliminate idle CPU and Modern Standby wakeups

A 7-day live Release instance accumulated ~7,300 CPU-seconds (~61% on WinUI's in-process
`DWM Compositor Thread` in `dwmcorei.dll`, ~18.5% on the UI thread, ~7% on `Terminal render`).
Live EventPipe stack sampling and isolated Release benchmarks identified five idle wake sources:

- **Compositor animations (`AgentPulse`, indeterminate `ProgressBar`)**: `AgentPulse`'s
  `IterationBehavior.Forever` opacity animation woke `dwmcorei.dll` every VSync (~5.1% of a core
  and ~2.5% GPU 3D engine while active, ~5.1% CPU while behind other windows, and ~1.8% even when
  minimized). `TabViewModel` now exposes `IsChromeVisible` (false when parked, minimized,
  display-off, locked, or suspended) and `IsChromeAnimated` (also false when the host window is
  deactivated). `AgentPulse` now drives `Visual.Opacity` via one shared 4 Hz (250 ms) stepped
  `DispatcherQueueTimer` per UI thread (`AgentPulseClock`, 6-step cosine breath between 1.0 and
  0.30 over 1.5 s) rather than a continuous 60/120 Hz `ScalarKeyFrameAnimation`, cutting active
  compositor/GPU commits by 15×–30× and stopping completely when no pulsing tab is active,
  loaded, or animated. `AgentPulse` also hooks `Loaded`/`Unloaded` so recycled containers never
  leak timers, and `RemoteSessionsDialog` keeps `Progress.IsIndeterminate` off while collapsed.
- **Display-off, session lock, and Modern Standby**: `AppWindow.IsVisible` and
  `OverlappedPresenterState` stay visible/restored when the screen turns off, the session locks,
  or Windows 11 enters Modern Standby. `SystemPowerMonitor` registers
  `PowerRegisterSuspendResumeNotification`, `PowerSettingRegisterNotification`
  (`GUID_CONSOLE_DISPLAY_STATE`, `GUID_SESSION_DISPLAY_STATUS`), and
  `WTSRegisterSessionNotification` via `SetWindowSubclass` (Native AOT safe) and feeds
  `IsSystemInactive` into `MainWindow.IsWindowHidden`.
- **Local agent detection (`LocalTerminalSession`)**: `Process.GetProcessById(id).ProcessName`
  calls `NtQuerySystemInformation(SystemProcessInformation)` across every process and thread on
  the machine (~9 ms per call on a 374-process host), polled every 2 seconds per local tab.
  Replaced with `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `QueryFullProcessImageNameW`
  (~0.08 ms/call, ~113× faster) driven by one shared Windows Job Object I/O Completion Port
  (`JobObjectAssociateCompletionPortInformation`) as the fast path (150 ms one-shot debounce on
  process arrival/exit) paired with one coalesced 30-second reconciliation timer across eligible
  local tabs since job completion notifications are best-effort on Windows (stops completely on
  suspend or when no visible/agent-active local tabs remain; 2-second polling retained only if
  IOCP attachment fails).
- **Terminal cursor blink, window deactivation, and paused rendering**: WinUI `GotFocus`/`LostFocus`
  stay focused across window deactivation, so `_blinkTimer` kept redrawing every 530 ms behind
  other apps, and `ApplyEffects` could restart it while paused. `NativeTerminalSurface` now tracks
  `SetWindowActive`, checks `GetCaretBlinkTime() != uint.MaxValue`, gates `_blinkTimer` on
  `!_renderingPaused && _visible && _loaded && EffectiveFocused`, defers ruler repaints and
  `OverviewIndex` highlight passes while hidden, positions `_textInput` via `TranslateTransform`
  instead of mutating `Margin` (avoiding `ArrangeOverride` layout passes), and acquires swap-chain
  buffer 0 via `IDXGISwapChain::GetBuffer` vtable slot 9 (avoiding per-frame Vortice reflection).
- **Coalesced SSH watchdogs and suspend-aware timers**: All `SshTerminalSession` and `SshJumpChain`
  dead-peer fallback checks now share one 5-second `SshWatchdog` timer (disposed when no SSH
  connections are open). `TerminalTabView` pauses `_commitTick` while hidden and pauses
  `_serialPortWatch` on suspend (backing off from 1.5 s to 5 s after 1 minute unplugged).

## 2026-12-07 - One coordinator owns terminal keyboard focus

Opening a new session (especially a fast local shell such as `cmd`) could still leave the pane
unfocused because focus was split across fire-and-forget calls in `MainWindow`, `TabGroupView`,
and `TerminalTabView`:

- `NativeTerminalSurface.FocusTerminal()` called `_textInput.Focus(FocusState.Programmatic)` and
  discarded the `bool` result. When `AddTerminal` queued a normal-priority focus pass before
  `_textInput` entered the loaded visual tree, `Focus()` silently returned `false` and nothing
  retried when `_textInput` finished loading.
- `ConnectSession` treated user-initiated opens as passive, so opening a session while
  `FilterBox` held focus (or when collapsing the previous terminal bounced WinUI fallback focus
  into `FilterBox`) was blocked by `IsTypingInSearch`.
- Launching WinUI controls stole focus back after the open handler returned: `TreeViewItem`
  raises `DoubleTapped` on the second `PointerPressed` (before `PointerReleased`), `MenuFlyout`
  and `AutoSuggestBox` restore focus when their popups close, `HistoryView.OpenSelectedSession`
  triggered an async `TryFocusAsync` back to the prior element before connecting, and collapsing
  a sidebar pane holding focus let WinUI pick a fallback chrome control.
- `TerminalTabView.FocusTerminalOnConnect` bypassed the window entirely, ran twice per connect,
  and did not check whether the tab was still the active tab of the focused pane or whether
  `HistoryOverlay`, `QuickConnectBox`, find, or the file pane held focus.

Window- and tab-level focus transitions now go through one generation-tracked state machine per
window (`TerminalFocusCoordinator`, headless-tested in `AppLogic.Tests`, wired in
`MainWindow.Focus.cs`); in-tab transitions on an already-loaded active tab (such as
`NativeTerminalSurface.CloseFind`, `TerminalTabView.HideFilePane` / `ReturnToLive`, and
`TabGroupView.SyncTerminalVisibility`'s immediate sibling handoff) still focus `_textInput`
directly:

- `TerminalSurface.FocusTerminal()` returns `bool`, reports `IsTerminalFocused` and
  `HasSurfaceFocus`, and raises `FocusReady` when `_textInput` loads or becomes visible.
- Interactive opens pass `userInitiated: true` (overriding search/filter focus) and stay armed
  across `FocusReady`, open interactive popups (`Popup.Closed` on hit-test-visible popups,
  excluding `ToolTip` and `WorkspaceHoverCard`), a low-priority settle pass, and pointer release
  for `SessionTree` double-clicks.
- Background/passive events (`TerminalTabView.Connected`, startup restore, background selection)
  never override an armed user-initiated request for the same tab and never steal focus from
  another tab/pane, `CommandPalette`, `HistoryOverlay`, `FilterBox`, `QuickConnectBox`, find, or
  the file pane.
- Explicit user focus moves to search, quick connect, or overlays cancel the pending generation;
  `TabGroupView.SyncTerminalVisibility` shows and hands off focus to the newly selected terminal
  before collapsing the previous one so WinUI does not perform a fallback focus search.

## 2026-12-09 - Runtime safety, central packages, and expanded static guardrails
- **Unique temp files for atomic writes:** `AtomicFile.Write` and `SessionsBackup.Export` now
  stage to `<path>.<guid>.tmp` instead of a fixed `<path>.tmp` so concurrent writers never collide
  on the same temp file. Store save-failure tests now lock the target file exclusively instead of
  creating a `.tmp` directory.
- **Async dispatcher fault parity:** `DispatcherQueueReporting.ObserveAsync` previously logged and
  swallowed faults thrown after an `await`, leaving half-mutated UI state behind while sync
  callbacks failed fast. Async faults are now reported and re-posted to the UI `DispatcherQueue`
  via `ExceptionDispatchInfo.Throw` so they fail fast identically. Core fault-handling logic lives
  in `DispatcherCallbackRunner` and is unit-tested headless in `Terminal.Tests`.
- **Structured, rotating `crash.log` and archived PDBs:** `CrashLog` writes a one-line
  `AppBuildInfo.SummaryLine()` header and severity tag (`FATAL`, `UNOBSERVED`, `RECOVERABLE`),
  rotating to `crash.log.1` at 1 MiB. Release CI builds PDBs (`Resesh.App.pdb` and `reseshvt.pdb`),
  moves them out of the shipped app directory before packaging/signing, and uploads them as a
  separate `resesh-symbols-<arch>` artifact.
- **Central Package Management and build-time guardrails:** `Directory.Packages.props` replaces
  `eng/WindowsAppSdk.props` as the single source of truth for all NuGet versions; `BannedApiAnalyzers`
  now applies to all of `src/` (`src/Directory.Build.props`) and also bans `DispatcherTimer` and
  direct `ContentDialog.ShowAsync`. `.editorconfig` + `EnforceCodeStyleInBuild` promote `IDE0051`,
  `IDE0052`, `IDE0059`, and `CA1812` to errors in `src/`.
- **Closed test/guardrail gaps:** `AppLogic.Tests` now globs `src/App/ViewModels/**/*.cs` (after
  moving pure `WorkspaceLayoutIconNode` out of `Controls/WorkspaceLayoutIcon.cs`), `CoreJsonTests` /
  `StoreLoadStateTests` / `StoreEventLockTests` reflectively enforce full store/context coverage,
  process-global `Core.Tests` classes share `[Collection("ProcessState")]`, `PresentationBoundaryTests`
  bans `{Binding}` repo-wide and enforces `DisplayMemberPath` + `[GeneratedBindableCustomProperty]`
  pairing, `BuildMetadataTests` pins `RVT_ABI_VERSION` across `ghostty-vt.json`/`reseshvt.c`/`GhosttyNative.cs`,
  `eng/check.ps1` provides a single verification command (with `-AotPublish`), and `tools/screenshot-rig/rig.py`
  now stays strictly non-activating (`SW_SHOWNOACTIVATE` + `SWP_NOACTIVATE` + UIA `ExpandCollapsePattern`).

## 2026-12-09 - Property-based, WARP Direct2D, UBSan shim, and Linux agent tests
- **Property-based & differential testing (`CsCheck`):** Added `CsCheck` to `Core.Tests`,
  `AppLogic.Tests`, and `Terminal.Tests` (`PropertyTests.cs`, `GroupOwnershipPropertyTests.cs`,
  `TerminalPropertyTests.cs`) covering chunk-split invariance (`TelnetProtocol`,
  `AnsiPlainTextRenderer`, native `rvt_write`), differential fuzzing (`Osc3008ContextParser` vs
  `CommandTracker.ParseOsc3008`, SQLite FTS5 `CommandHistoryStore` vs `CommandHistorySearch`),
  `RemotePath`/`WindowsDownloadPath` security invariants, `SessionMerge.Rebase` 3-way algebraic
  laws, `Highlighter` wide-char & cache invariants, and stateful model tests of `SplitLayout`,
  `TabZoom`, `AgentTracker`, and `MainViewModel` group/tab/focus ownership.
- **Headless WARP Direct2D rendering tests (`TerminalRendererWarpTests`):** Moved
  `FrameStats.StartUiProbe` into `FrameStats.UiProbe.cs` so `TerminalRenderer*.cs` compiles
  WinUI-free in `Terminal.Tests`, added `TerminalRenderer.UseWarpDevice` (`DriverType.Warp`) and
  `ReadCanvasBgra()`, and verified pixel-for-pixel equivalence between incremental dirty-row
  draws and full redraws, `Trim()` recovery, alternate-screen margin extension, DPI scaling, and
  selection/search highlights without requiring a GPU.
- **Native shim coverage, UBSan, and Linux session agent CI:** Added `NativeShimTests.cs`
  covering `rvt_search_*`, `rvt_gesture` double/triple-click/drag, `rvt_format_vt`,
  `rvt_set_colors`, `rvt_scroll`, `rvt_encode_key`/`rvt_encode_mouse`/`rvt_focus`, and
  multi-threaded stress. `eng/build-ghostty-vt.ps1 -Sanitize` builds `reseshvt.dll` with
  `-Wall -Wextra -Werror -fsanitize=undefined -fsanitize-trap=undefined` (no external sanitizer
  runtime DLL needed on Windows MSVC) and runs in CI (`test` job) and via
  `eng/check.ps1 -SanitizeShim`. CI also cross-builds `resesh-agent-tests` and runs it on
  `ubuntu-latest` (`agent-tests` job) before `build`.

## 2026-12-09 - Formal specs, native shim hardening, opt-in tracing, and store/model cleanup
- **TLA+ specifications (`eng/specs/`):** Added focused TLA+ models and TLC configs for the
  three highest-risk concurrency/durability protocols: `BackendLifecycleAndSlots.tla`,
  `AtomicFileCrash.tla`, and `ReseshVtSyncOutput.tla`.
- **Native shim hardening (`src/Terminal/Native/Shim/reseshvt.c`):** Added C11 `_Static_assert`
  layout checks (`RvtSemanticEvent=32`, `RvtCell=20`, `RvtFrameInfo=56`, `RvtBufferInfo=28`)
  paired with C# `sizeof` checks in `NativeShimTests`, uniform null-pointer guards on all
  `RVT_API` exports, zero-length `rvt_write` and zero-dimension/overflow `rvt_resize` guards.
- **Production-safe opt-in tracing and `TimeProvider` seams:** Added `AppTrace` (64-entry
  in-memory ring buffer + rotating 2 MiB `trace.log` gated by `--trace` / `RESESH_TRACE=1` or
  Debug), gated raw SSH output tracing to `#if DEBUG` so Release traces never write terminal
  secrets, enriched `AboutView`'s "Copy details" with process memory and trace status, and wired
  `TimeProvider` into `SshWatchdog` and `TerminalDiskRecorder`.
- **Defensive store cloning and domain-model cleanup:** `SshKeyStore`, `IdentityStore`, and
  `WorkspaceStore` now clone records/layouts on read so caller mutations cannot corrupt store
  state outside locks. `TabViewModel` app pages now report `IsLocal == false` and
  `Capabilities == SessionCapabilities.None` instead of masquerading as local shells.
  `SshConnectionFactory`, `SshHop`, `SshTerminalSession`, and `SftpSession` now accept an
  explicit `privateKeyPath` parameter so `TerminalTabView` no longer mutates legacy
  `Session.PrivateKeyPath` as a runtime DTO. Removed vestigial `SupportsRewindCapture` and
  duplicate `TerminalSurfaceFactory.CreateLive`/`CreatePlayback` methods and cleaned stale
  WebView2/xterm/pre-rename comments.
- **Ban direct `FocusManager.GetFocusedElement` (`eng/BannedSymbols.txt` + `XamlFocus`):**
  C#/WinRT projects `UIElement.XamlRoot` as non-nullable even though WinUI returns `null` before
  a window's content loads (e.g., tearing off a tab into a freshly created window) and after
  unload, where `FocusManager.GetFocusedElement(null)` throws `ArgumentException`. Both overloads
  of `FocusManager.GetFocusedElement` are now banned (`RS0030`) in favor of
  `XamlFocus.GetFocusedElement(XamlRoot?)`, and `ModalDialogPresenter.WaitForQueuedDialogsAsync`
  guards against a null `XamlRoot`.

## 2026-12-09 - Canonical agent keys in OSC 7501 `app=` and Windows ConPTY OSC input stripping
- `AgentTracker.ObserveProgramStatus` previously resolved OSC 7501 `app=` only through
  `AgentDetection.FromProcessName` (`CommandNames`), which intentionally excludes canonical
  keys whose bare names launch IDEs (`antigravity`, `kiro`, `cursor`, `qoder`). When a CLI
  such as `agy` reported `app=antigravity`, `key` came back `null` while the tab was already
  showing `"antigravity"` from process or command detection, causing `ObserveProgramStatus`
  to drop every working/blocked/done update. `AgentDetection.FromAppName` now falls back to
  `AgentIdentities.Find` (`IsAgent == true`) while keeping `FromCommand`/`FromProcessName`
  strict so IDE launchers stay ignored.
- Inbox Windows ConPTY (`CreatePseudoConsole` / `conhost.exe`) passes outbound OSC 7501
  sequences through to `resesh`, but strips OSC sequences written to its VT input pipe
  (unlike CSI replies such as DA1). CLIs that probe `OSC 7501 ; ?` before enabling status
  reporting therefore never receive `libghostty-vt`'s probe reply in local Windows shells.
  `LocalTerminalSession.MergeEnvironment` now defaults documented probe-bypass environment
  variables (`AGY_CLI_OSC7501=on`, `PI_PROGRAM_STATUS=1`, `QODER_PROGRAM_STATUS=1`) when
  unset so those CLIs work out of the box in local Windows shells while respecting any
  inherited or profile-level override.

## 2026-12-10 - Sideload Windows Terminal ConPTY (`OpenConsole.exe`) for local shells
- Probing inbox `kernel32!CreatePseudoConsole` (`conhost.exe` 10.0.26100) vs sideloaded
  `Microsoft.Windows.Console.ConPTY` (`1.25.261109001`: `conpty.dll` + `OpenConsole.exe`)
  showed two distinct failures in inbox `conhost.exe` for `OSC 7501 ; ?` + `DA1` probing:
  inbox `conhost.exe` answers `DA1` (`\e[c`) itself before the host terminal sees it *and*
  strips inbound OSC replies (`OSC 7501`, `OSC 11`, `OSC 52`) on the VT input pipe.
- Sideloaded `OpenConsole.exe` runs in full passthrough mode by default: outbound `OSC 7501`
  probes, `DA1` queries, and `OSC 8` hyperlinks pass through verbatim, and inbound `OSC 7501`
  (ST and BEL), `OSC 11`, `OSC 52`, `DCS`, `APC`, and `DA1` replies arrive verbatim in order.
  `LocalTerminalSession` now calls `ConptyCreatePseudoConsole` with
  `PSEUDOCONSOLE_GLYPH_WIDTH_GRAPHEMES` (`0x08`, matching `libghostty-vt`'s `?2027h` default)
  whenever both `conpty.dll` and a matching `OpenConsole.exe` are present, falling back to
  inbox `kernel32.dll` (and its `ConPtyProgramStatusDefaults` env workarounds) only when absent.
- Two packaging/startup gotchas guarded in code and tests:
  1. `Microsoft.Windows.Console.ConPTY` ships `OpenConsole.exe` via `build/` (not
     `buildTransitive/`), and `conpty.dll` silently falls back to inbox `conhost.exe` if
     `OpenConsole.exe` is missing beside it. `Resesh.App.csproj` therefore references the
     package directly (verified by `BuildMetadataTests.js` and `build-release.yml`),
     `Resesh.Core.Tests.csproj` copies `OpenConsole.exe` beside `runtimes/win-*/native/conpty.dll`
     for AnyCPU test runs, and `LocalTerminalSession.ProbeSideloadedConPty` checks for
     `OpenConsole.exe` beside the loaded `conpty.dll` before opting in.
  2. `OpenConsole.exe` emits its own startup `DA1` (`\e[c`) query right after PTY creation,
     before `LaunchLocalAsync`'s `await connection.StartAsync(...)` resumes on the UI thread to
     assign `_backend`. `TerminalTabView` now sets `_outputBackend` in `FollowOutput` and routes
     `InputReceived` to `(_backend ?? _outputBackend)?.Write(data)` so `libghostty-vt`'s reply
     reaches `OpenConsole.exe` immediately instead of being dropped (which would otherwise cause
     `OpenConsole.exe` to consume the first child `DA1` reply).

## 2026-12-11 - libghostty-vt 1.1.0, modifyOtherKeys state 2, and mouse last-cell dedup
- Moved the terminal pin in `eng/ghostty-vt.json` from `1.0.2` to `1.1.0` (`vt-1.1.0`, commit
  `58deb5fb`) with updated x64 and ARM64 Windows SDK SHA-256 hashes, and bumped `reseshvt` ABI
  from 12 to 13.
- `rvt_new` now enables `GHOSTTY_MOUSE_ENCODER_OPT_TRACK_LAST_CELL` on the mouse encoder.
  Since 1.0.2, `ghostty_mouse_encoder_set_from_terminal` and unchanged `OPT_SIZE` updates
  preserve the remembered cell (and SGR-Pixels ignores it), so same-cell motion events are
  deduplicated instead of flooding tracking programs over SSH.
- `NativeTerminalSurface.OnPointerMoved` now passes `GhosttyNative.MouseMotionButton(_buttonsDown)`
  instead of `0` while dragging. Previously `libghostty-vt`'s button-event mode (`DECSET 1002`)
  dropped drag motion with no button id, and any-event mode (`DECSET 1003`) reported drags as
  buttonless hover (`35`) instead of dragging the held button (`32`–`34`).
- Added `rvt_modify_other_keys_state_2` backed by 1.1.0's
  `GHOSTTY_TERMINAL_DATA_MODIFY_OTHER_KEYS_STATE_2`. `NativeTerminalSurface.OnKeyDown` now
  skips its legacy `Shift+Enter -> ESC CR` rewrite when either Kitty keyboard flags or
  `modifyOtherKeys` state 2 is active, letting `rvt_encode_key` emit `CSI 27;2;13~` instead.
- `win32-input-mode` (mode 9001 / `GhosttyKeyEventWin32`) is deliberately deferred to a
  separate change so the library bump stays low-risk and ConPTY key-up/IME/dead-key routing
  can be verified on its own.

## 2026-12-11 - win32-input-mode (mode 9001) keyboard path
- Sideloaded `OpenConsole.exe` (and remote Windows OpenSSH ConPTY sessions) emit `CSI ? 9001 h`
  on startup and expect Windows `KEY_EVENT_RECORD` sequences (`CSI Vk ; Sc ; Uc ; Kd ; Cs ; Rc _`)
  so PowerShell/PSReadLine and native Windows console apps receive lossless chords
  (`Shift+Enter`, `Ctrl+Enter`, `Ctrl+Backspace`, `Ctrl+Space`, `Shift+Arrow`, `AltGr`, and
  key-up events).
- **Precedence (`reseshvt` ABI 14):** `rvt_win32_input` and `rvt_encode_key_win32` enable
  `GHOSTTY_KEY_ENCODER_OPT_WIN32_INPUT` only when mode 9001 is set and neither Kitty keyboard
  flags (`rvt_kitty_flags != 0`) nor `modifyOtherKeys` state 2 (`rvt_modify_other_keys_state_2 != 0`)
  are active. Because ConPTY keeps mode 9001 on for the life of the console, programs running
  inside it that opt into Kitty or `modifyOtherKeys` state 2 still receive those sequences
  verbatim. Linux/macOS/network SSH, Telnet, and Serial sessions never enable mode 9001 and stay
  on the existing input path.
- **WinUI keyboard routing (`Win32KeyInput` + `NativeTerminalSurface`):**
  - App shortcuts (`TryHandleShortcut`) still win before encoding.
  - `PreviewKeyUp` (replacing bubbling `KeyUp`, which `TextBox` can swallow) sends releases only
    for keys recorded as pressed in `Win32KeyInput`, repeating the press's character/scan code
    to match conhost. Focus loss, input lock, and unload drain held keys with synthetic
    lock-only releases so `Alt+Tab` or opening Find never leaves a modifier stuck in ConPTY.
  - Plain `Alt` chords use `TextFor(vk, scan, shift)` for `unicode_char` because `ToUnicodeEx`
    with `VK_MENU` down returns empty while Windows `WM_SYSCHAR` carries the shifted character;
    C0 control bytes and DEL stay in `unicode_char` but are kept out of `utf8` per `key/event.h`.
  - Dead keys (`ToUnicodeEx` returning `< 0`), IME compositions (`_composing` / `VK_PROCESSKEY`),
    emoji panel, dictation, and UIA `SetValue` continue through `_textInput` and arrive as plain
    UTF-8, which ConPTY accepts alongside mode-9001 records.
  - `FlushTextInput()` now runs before `_suppressedKey.KeyDown` and `_suppressedKey.KeyUp` so
    rapid typing / 2-key rollover and quick taps never let a pending `WM_CHAR` escape
    suppression and double-type.
- `TerminalModeReset` now also sends `CSI ? 9001 l` so disconnects and manual resets never leave
  stale win32-input-mode enabled. Verified end-to-end against sideloaded `OpenConsole.exe` via
  `ReadConsoleInputW` in `LocalTerminalSessionTests`.

## 2026-12-12 - Automatic Windows Efficiency Mode (EcoQoS) while all windows are hidden

`ProcessEfficiencyMode` opts the process into Windows EcoQoS (`SetProcessInformation` with
`ProcessPowerThrottling` and `PROCESS_POWER_THROTTLING_EXECUTION_SPEED`) whenever at least one
window is open, every open window reports `IsWindowHidden` (minimized, hidden, display-off,
session-locked, or suspended), and no `FilePaneView` SFTP operation is active.

- **EcoQoS only, no `IDLE_PRIORITY_CLASS`**: Task Manager's manual Efficiency Mode toggle drops
  process priority to `IDLE_PRIORITY_CLASS` alongside EcoQoS, which risks starving SSH keepalives
  or ConPTY pipe draining when another process saturates the CPU. EcoQoS alone steers active
  background terminal parsing, SSH traffic, and keepalives onto efficiency cores at lower clocks
  while preserving normal scheduling priority.
- **Default QoS on restore (`ControlMask = 0, StateMask = 0`)**: Clearing both masks hands control
  back to Windows default QoS rather than forcing HighQoS (`ControlMask = 1, StateMask = 0`), and
  leaving `PROCESS_POWER_THROTTLING_IGNORE_TIMER_RESOLUTION` unset avoids `ERROR_INVALID_PARAMETER`
  on Windows 10 while Windows 11 handles background timer-resolution throttling automatically.
- **Shutdown and SFTP transfers stay unthrottled**: Closing the last window (`openWindowCount == 0`)
  clears EcoQoS so store saves and cleanup finish promptly, and `FilePaneView.RunOperationAsync`
  holds an inhibitor scope so minimized SFTP uploads/downloads run at full speed.
- **No render-thread wakeups for paused/hidden tabs**: `NativeTerminalSurface.WriteToTerminal`
  and `RequestFrame` skip waking the shared render thread while `_renderingPaused || !_visible`,
  coalescing command-tracking annotation passes through `_pausedAnnotationQueued` (cleared when
  `RunAnnotationsCore` runs) so noisy background tabs wake the UI dispatcher at most once per
  100 ms annotation interval instead of on every output chunk.

## 2026-12-13 - Efficiency Mode `IDLE_PRIORITY_CLASS` and title-bar restore dead zone

Two live-testing findings from Efficiency Mode testing on Windows 11:

- **Task Manager requires both EcoQoS and `IDLE_PRIORITY_CLASS` for the green leaf**: With
  EcoQoS alone (`ProcessPowerThrottling` + `NORMAL_PRIORITY_CLASS`), the kernel applies EcoQoS
  (`GetProcessInformation` reports `ControlMask = 1, StateMask = 1`) but Task Manager does not
  show the green Efficiency Mode leaf. `ProcessEfficiencyMode` now also saves the current
  priority class via `GetPriorityClass`, drops to `IDLE_PRIORITY_CLASS` when entering Efficiency
  Mode, and restores the saved priority class when leaving (skipping pre-existing idle priority
  and manual user priority overrides while hidden, and tracking EcoQoS/priority transitions
  independently so partial failures retry cleanly). `LocalTerminalSession` passes
  `NORMAL_PRIORITY_CLASS` to `CreateProcessW` and `App.HandleRedirectedActivation` holds an
  efficiency-mode inhibitor so local shells never inherit `IDLE_PRIORITY_CLASS` even if a window
  is minimized before the worker thread spawns the shell.
- **Title-bar `Passthrough` dead zone over Close/Maximize after minimize + restore**: While
  minimized, `AppWindow.TitleBar.RightInset` drops to `0`. `Activated` (`Deactivated`) invoked
  `UpdateTitleBarRegions()`, collapsing `TitleBarRightPadding.Width` to `0` and shifting
  `TitleBarButtons` (`PinButton`) into the system caption-button span. On restore,
  `UpdateTitleBarRegions()` restored `TitleBarRightPadding.Width` (queueing layout) and read
  `TitleBarButtons.TransformToVisual(null)` synchronously before layout ran — punching a stale
  `NonClientRegionKind.Passthrough` hole over Close and the right edge of Maximize
  (`ReunionWindowingCaptionControls` returns `HTTRANSPARENT`), while `TitleBarButtons.SizeChanged`
  never fired because its own dimensions did not change. `UpdateTitleBarRegions()` now skips
  minimized/hidden/closed windows, calls `AppTitleBar.UpdateLayout()` under a re-entrancy guard
  whenever either inset changes before measuring bounds, excludes `LeftInset`/`RightInset` from
  the `Caption` strip, and clips every `Passthrough` rect away from the caption-button insets
  (`WindowLayout.TitleBarCaption` / `WindowLayout.ClipTitleBarPassthrough`). `UpdateWindowHidden`
  also re-runs `UpdateTitleBarRegions()` when a window transitions back to visible.

## 2026-12-14 - Separate session lifetime from terminal presentation

A visible tab header can outlive both the rendered surface and the connection. The commit
watcher keeps the deadline across reconnects to the same endpoint. Header visibility
drives its ticks. A device reminder cancels inferred confirmation at the next prompt.

Workspace restore plans which tabs to reuse before moving anything. An additive open
leaves the original connections alone. The view model owns tab membership and selection,
while the window moves the corresponding controls.

Quick Connect creates temporary IDs, so new history entries for unsaved tabs use the
actual target. Keep old IDs because an orphan could also be a deleted saved session.
The runs query anchors the index walk on the selected row. Capture the history generation
before dispatching to the UI so a pending append cannot undo a clear.

For backup conflicts reserve exact IDs before allocating endpoint matches once each.
Folder archives carry the entire jump chain, including each jump's effective login,
and only the selected SSH endpoints' known hosts. Full archives retain unused key references.

Upload approval applies only to the paths in the confirmed list. A failed exclusive open
must never run partial-file cleanup. A refresh carries the preceding operation error as
its notice so a successful listing cannot immediately erase it.

## 2026-12-14 - Compress cold scrollback during sustained output and after reads

The 250 ms idle rule could leave a whole log stream resident until output stopped.
After one deferral for output, a second tick that sees more output lets Ghostty
compress cold pages. The timer still uses try-locks, releases between steps and
yields after a 2 ms slice. Viewport motion alone keeps the idle delay.

Search, selection, VT snapshots and historical line reads can restore pages without
changing the activity token. Schedule one coalesced pass after those reads. Ordinary
live-row reads leave the timer alone. The line cache now fills in bounded batches,
so neither reader keeps a 256 KiB scratch array for the lifetime of the tab.

Measure the WinUI working set while data is still arriving. On Windows the pinned
library discards physical pages but keeps the commit charge, and an idle-only sample
misses the improvement. The line limit and terminal content stay unchanged.

## 2026-12-14 - Keep tab, connection and replay lifetimes separate

A tab can outlive several connection attempts. TabConnection owns the active
attempt and the early reply path needed before ConPTY startup finishes. A late
callback must identify its attempt before changing the tab. Moving the live tab
between windows preserves that owner. WindowTabTransfers moves the terminal view
with the model, while WindowWorkspaces retains the actual groups when parking.

A replay reset has a shorter lifetime again. Replace the command tracker, delayed
echo check and annotation worker together. Drain the worker and detach its markers
before freeing the native terminal. Compression resolves its handle under the
writer gate because a queued timer callback can outlive timer disposal.

Keep device resources, glyph shaping and drawing together under the renderer's
device lock. The shared cell appearance rules can be exercised without a device.

## 2026-12-14 - Notify the tab only when rewind becomes available or unavailable

The player reads a snapshot when it opens or seeks. The tab strip only needs to
know whether one is available. Compare availability before appending and after
trimming under the capture lock. Raise the event after releasing the lock, and
read the current availability when the UI handles it. This avoids a second lock
acquisition on every output chunk and handles a first keyframe larger than the
retention budget.

Command and prompt events already reach the view on the UI thread. Clear shell
progress inline so a second dispatcher post cannot erase a later command's first
report. File transfers keep their progress until the file pane finishes them.

## 2026-12-14 - Match rollback timers to the dialled route

Two jump hosts can reach different devices at the same private address. Use the
ordered hops captured for the connection, including their IDs and effective endpoints,
and the active proxy on the first leg. A rename or an explicit default port leaves
the route unchanged. Keep each deadline in the tab until its display period ends
so a failed dial elsewhere cannot erase it. Reset the parser on every attempt.

A folder backup must still work when the route cannot connect. Walk available
SSH references once, preserving missing links and cycles for repair after restore.
Keep strict route validation on the connection path.

## 2026-12-28 - SecureCRT 9.7 reference notes for Kerberos and SSH certificates

From the SecureCRT 9.7.4 help and `ssh2core` binary, recorded while planning GSSAPI and
OpenSSH certificate work:

- **GSSAPI methods:** `gssapi-with-mic` is the default; a deprecated non-MIC `gssapi`
  fallback exists behind an explicit option that warns about MITM exposure. GSSAPI key
  exchange (`gss-group1-sha1-*`, `gss-gex-sha1-*`) and `gssapi-keyex` cover older
  Kerberos-only servers. Providers are Windows SSPI (“MS Kerberos”, e.g. `gssapi64.dll`)
  or a generic GSSAPI library; delegation is none/limited/full. The SPN template supports
  `$(HOST)`, `$(PORT)` and `$(FQDN)`; their sample INI has `S:"GSSAPI SPN"=host@$(HOST)`,
  while `ssh2core` also contains `host/` templates. Confirm the separator with real AD
  before shipping.
- **X.509 certificate checks:** host-cert auto-accept requires the certificate CN/subject
  to match the target hostname, the current date to be inside its validity window, the
  chain to reach a trusted root in the Windows certificate store, and an optional CRL check
  to pass. User certs can come from the personal CAPI store or PKCS#11; “use certificate as
  raw SSH2 key” defaults on; username can come from CN/UPN. Trusted OpenSSH certificate and
  private key have separate paths for Teleport-style layouts. Expired-cert warnings can be
  suppressed.
- **Not imported:** SecureCRT's `Password V2` remains deliberately fingerprinted, not
  decrypted. `Password V2` is AES-CBC with PBKDF2 key derivation and config-passphrase
  protection; resesh keeps the no-password-import rule.

## 2026-12-28 - Console workflow, ProxyCommand and tunnel guards

- **SecureCRT serial import:** the session INI stores serial settings as `S:"Protocol Name"=Serial`,
  `S:"Com Port"`, `S:"Name Of Pipe"`, `D:"Baud Rate"` (hex), `D:"Data Bits"`, `D:"Parity"`,
  `D:"Stop Bits"` (0 = 1, 1 = 1.5, 2 = 2), `D:"CTS Flow"`, `D:"RTS Flow Control"`,
  `D:"DSR Flow"`, `D:"DTR Flow Control"`, and `D:"XON Flow"`. SecureCRT defaults serial baud
  to 38400; resesh imports that when the key is absent. Named pipes cannot be opened by
  `System.IO.Ports`, so those sessions remain in Skipped. Notes come from `S:"Description"`
  or, as real session files store nonempty descriptions, `Z:"Description"=<count>` followed
  by that many indented lines. Combined flow controls are narrowed in a fixed precedence
  (RTS/CTS, then DTR/DSR, then XON/XOFF) and the Notes entry names every dropped setting.
- **Local ProxyCommand:** a `ProxyCommand` is run with `%h`, `%p`, `%r` and `%%` expanded,
  its stdin/stdout are pumped raw to a loopback `TcpListener`, and SSH.NET dials that
  listener. One process carries one SSH/SFTP connection; the stdin pump flushes every write
  because `Process.StandardInput.BaseStream` buffers otherwise and stalls the version
  exchange. A jump host suppresses the target's ProxyCommand (as it does the proxy);
  each jump host may still use its own command on the first leg.
- **Tunnel source filters** are SecureCRT-style first-match allow/deny rules
  (`allow,127.0.0.0/8,0 deny,0.0.0.0/0,0`, also readable as `allow 10.0.0.0/8; deny ::/0`).
  When rules exist, a local or SOCKS tunnel runs SSH.NET's forward on loopback and puts a
  front TCP listener on the configured address; refused sources close before any SSH
  channel opens. SSH.NET cannot filter a server-initiated reverse forward, so remote tunnels
  reject a source filter rather than implying enforcement.
- **Console behaviour:** anti-idle uses a one-shot dispatcher timer with no 1 s polling,
  pauses for a paced paste or alternate screen, and sends SSH_MSG_IGNORE / Telnet NOP in
  NoOp mode. Logon Actions match raw output case-insensitively across chunks, buffer output
  printed before the shell reports open, and append CR after each Send unless it already
  ends in CR/LF. Legacy local echo/8-bit strip/CR-to-CRLF/answerback run in the reader-path
  filter. DTR/DSR is software-managed because `System.IO.Ports` has no driver handshake:
  drain each 16-byte slice before checking DSR again, since a write can return while the
  driver still has bytes queued. A logon reply or answerback is bound to the connection
  that produced the output, never to a replacement transport. Key passphrases are not
  offered to `\w` substitution; only a login password is.
- **TFTP:** RFC 1350 with RFC 2348/2349 block size, timeout and tsize; uploads write a
  temporary file beside the target and move it only after the final block. OACK/ACK(0) is
  retransmitted until DATA(1) arrives, and each receive uses a per-attempt cancellation token
  so timed-out receives settle before retry. A completed upload keeps its transfer slot
  briefly to re-acknowledge a retransmitted final block without writing the file again.
  Limit admission before scheduling work so unresponsive devices cannot hold unbounded
  sockets, buffers and temporary files. Paths reject reparse-point components below the
  root and logged filenames escape control characters. Console X/Y/ZMODEM transfer remains
  open; the roadmap records it separately.
- **Half-close tunnels:** SSH.NET's `ForwardedPortLocal` disposes its direct-tcpip channel
  when the local socket reaches EOF, dropping a destination reply delayed until that EOF.
  Local tunnels therefore use `HalfCloseForwardedPort`, which opens the same internal
  channel via the existing reflection seam, sends `SendEof()` on local EOF, and waits for
  the remote channel to close before disposing. The trimmed/AOT build keeps the channel
  members via `DynamicDependency`, like the integrated shell adapter.

## 2026-12-28 - Invoke the SSH.NET channel factory through ISession

SSH.NET 2026.0.0 implements `ISession.CreateChannelDirectTcpip` explicitly. Native AOT
reports IL2037 for a dependency naming that implementation with dots on `Session`.
Look up the method on the interface by a constant assembly-qualified type name so the
linker sees the reflection target and interface dispatch selects the implementation.
