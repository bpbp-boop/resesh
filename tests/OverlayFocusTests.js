const assert = require("node:assert/strict");
const test = require("node:test");

const source = require("./support/mainWindowSource");

const method = (pattern) => source.match(pattern)?.[0] ?? "";

// The palette and history overlays each capture where focus returns when they open, and
// release it through one close path, so closing one for the other, or reopening one while a
// command from it still runs, can't lose or reuse the other's focus target.
test("each overlay closes only through its own close path", () => {
  // Nothing outside the close paths hides an overlay directly.
  const direct = [...source.matchAll(/(CommandPalette|HistoryOverlay)\.Close\(\)/g)];
  assert.equal(direct.length, 2);
  const palette = method(/private OverlayFocusSession\? CloseCommandPalette\(bool restoreFocus\)[\s\S]*?\n    }\r?\n/);
  assert.match(palette, /CommandPalette\.Close\(\);\s*var focus = _paletteFocus;\s*_paletteFocus = null;\s*if \(restoreFocus\)\s*RestoreOverlayFocus\(focus\);/);
  const history = method(/private OverlayFocusSession\? CloseHistory\(bool restoreFocus\)[\s\S]*?\n    }\r?\n/);
  assert.match(history, /HistoryOverlay\.Close\(\);\s*var focus = _historyFocus;\s*_historyFocus = null;\s*if \(restoreFocus\)\s*RestoreOverlayFocus\(focus\);/);

  assert.match(source, /CommandPalette\.CloseRequested \+= \(\) => CloseCommandPalette\(restoreFocus: true\)/);
  assert.match(source, /HistoryOverlay\.CloseRequested \+= \(\) => CloseHistory\(restoreFocus: true\)/);
});

test("an overlay that replaces the other inherits its focus session", () => {
  const showPalette = method(/private void ShowCommandPalette\(\)[\s\S]*?\n    }\r?\n/);
  assert.match(showPalette, /CloseHistory\(restoreFocus: false\) \?\? CaptureOverlayFocus\(\)/);
  const showHistory = method(/private void ShowHistory\([\s\S]*?\n    }\r?\n/);
  assert.match(showHistory, /CloseHistory\(restoreFocus: false\)\s*\?\? CloseCommandPalette\(restoreFocus: false\)\s*\?\? CaptureOverlayFocus\(\)/);
});

test("a palette command keeps its own focus session and never clears a reopened palette's", () => {
  const execute = method(/private async Task ExecuteCommandPaletteEntryAsync[\s\S]*?\n    }\r?\n/);
  assert.match(execute, /var focus = CloseCommandPalette\(restoreFocus: false\);/);
  assert.match(execute, /RunWithInvocationFocus\(focus, command\.ExecuteAsync\)/);
  assert.doesNotMatch(execute, /_paletteFocus|_historyFocus/);
  assert.match(execute, /finally[\s\S]*?!CommandPalette\.IsOpen && !HistoryOverlay\.IsOpen\)\s*FocusActiveTerminal\(\)/);

  // The invocation context is restored, not just cleared, so nested invocations unwind.
  const run = method(/private T RunWithInvocationFocus<T>[\s\S]*?\n    }\r?\n/);
  assert.match(run, /var outer = _invocationFocus;[\s\S]*?finally\s*\{\s*_invocationFocus = outer;/);
  assert.doesNotMatch(source, /_invokedFromTerminal/);
});

// Typing in the palette, history, session filter, or quick connect holds focus there: a tab
// connecting or changing in the background must not pull it into a terminal. User opens,
// clicks, and keys still move focus through the single coordinator.
test("background refocus respects a focus held by search", () => {
  const fs = require("node:fs");
  const path = require("node:path");
  const groupView = fs.readFileSync(path.join(__dirname, "..", "src", "App", "Controls", "TabGroupView.xaml.cs"), "utf8");
  const tabView = fs.readFileSync(path.join(__dirname, "..", "src", "App", "Terminal", "TerminalTabView.cs"), "utf8");

  const focusTerminal = groupView.match(/private void FocusTerminal\(TabViewModel\? tab, bool userInitiated = false\)[\s\S]*?\n    }\r?\n/)?.[0] ?? "";
  assert.match(focusTerminal, /_host\.FocusTabContent\(tab, userInitiated\)/);
  // Selection changes are passive; pointer presses on a tab are user-initiated.
  assert.match(groupView, /NotifyActiveTabChanged\(\);\s*FocusTerminal\(Group\.SelectedTab\);\s*QueueTabDividerRefresh\(\);/);
  assert.match(groupView, /FocusTerminal\(tab, userInitiated: true\);\s*await PrepareTabDragPreviewAsync/);

  const eligible = method(/private bool IsTabEligibleForTerminalFocus\(TabViewModel tab, bool userInitiated\)[\s\S]*?\n    }\r?\n/);
  assert.match(eligible, /CommandPalette\.IsOpen \|\| HistoryOverlay\.IsOpen/);
  assert.match(eligible, /!userInitiated && \(IsTypingInSearch \|\| view\.HasInternalChromeFocus\)/);

  const search = method(/internal bool IsTypingInSearch =>[\s\S]*?;\r?\n/);
  assert.match(search, /CommandPalette\.IsOpen/);
  assert.match(search, /HistoryOverlay\.IsOpen/);
  assert.match(search, /FilterBox\.FocusState != FocusState\.Unfocused/);
  assert.match(search, /QuickConnectHasFocus\(\)/);

  // TerminalTabView reports connect completion and internal chrome focus to the window.
  assert.doesNotMatch(tabView, /FocusTerminalOnConnect/);
  assert.match(source, /view\.Connected \+= \(\) => App\.WindowFor\(tab\)\?\.OnTabConnected\(tab\)/);
  assert.match(source, /view\.InternalChromeFocused \+= \(\) => App\.WindowFor\(tab\)\?\.CancelTerminalFocus\(\)/);

  // FocusGroup's queued re-assert respects explicit focus cancellations made after it was queued.
  const focusGroup = method(/public void FocusGroup\(TabGroupViewModel group, bool userInitiated = false\)[\s\S]*?\n    }\r?\n/);
  assert.match(focusGroup, /var cancelCount = _terminalFocus\.CancellationCount;[\s\S]*?_terminalFocus\.CancellationCount == cancelCount/);

  // Opening a session from History closes History without async focus restore to the prior control.
  const historyOpen = method(/HistoryOverlay\.OpenSession = entry =>[\s\S]*?\n        };/);
  assert.match(historyOpen, /CloseHistory\(restoreFocus: false\);\s*ConnectSession\(session\);/);
});

test("the shortcuts dialog queues behind an open dialog instead of being dropped", () => {
  const show = method(/private async Task ShowThenRefocusAsync[\s\S]*?\n    }\r?\n/);
  assert.ok(show);
  assert.doesNotMatch(show, /GetOpenPopupsForXamlRoot/);
});
