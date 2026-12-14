const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const test = require("node:test");

const surfaceSource = fs.readFileSync(
  path.join(__dirname, "..", "src", "Terminal", "Native", "NativeTerminalSurface.cs"),
  "utf8");

test("the terminal surface forwards agent evidence with bounded payloads", () => {
  // OSC 7377 (resesh structured events), the two generic notification sequences, and
  // OSC 7501 program status.
  assert.match(surfaceSource, /if \(code is 7377 or 9 or 777 or 7501\)/);
  // Payloads from the wire are length-capped before they reach the host.
  assert.match(surfaceSource, /AgentOscReceived\?\.Invoke\(code, payload\.Length > 2048 \? payload\[\.\.2048\] : payload\)/);
  assert.match(surfaceSource, /private static string Cap\(string text\) => text\.Length > 512 \? text\[\.\.512\] : text;/);
  assert.match(surfaceSource, /TitleChanged\?\.Invoke\(Cap\(/);
  assert.match(surfaceSource, /CommandObserved\?\.Invoke\(Cap\(command\)\)/);
});

test("the terminal surface maps no attention state of its own", () => {
  // Every mapping decision belongs to the native tracker, where it is tested.
  assert.doesNotMatch(surfaceSource, /needs-approval|needs-answer/);
});

test("TerminalTabView wires running command changes and prompt context to retire stale agents", () => {
  const terminalTabView = fs.readFileSync(
    path.join(__dirname, "..", "src", "App", "Terminal", "TerminalTabView.cs"),
    "utf8");

  // CommandChanged (runningCommand: text on start, "" on 133;D end) feeds agent tracking
  assert.match(
    terminalTabView,
    /_terminal\.CommandChanged \+= \(command, _\) => ObserveRunningCommand\(command\);/);

  // PromptContextChanged (reaching an idle prompt) feeds agent tracking as command end
  assert.match(
    terminalTabView,
    /_terminal\.PromptContextChanged \+= \(_, _\) => ObserveRunningCommand\(""\);/);
  assert.match(terminalTabView,
    /private void ObserveRunningCommand\(string command\)[\s\S]*?ApplyAgent\(tracker => tracker\.ObserveCommand\(command\)\);[\s\S]*?if \(command\.Length == 0\)\s*_progress\.CommandEnded\(\);/);

  // TitleChanged (minus any tmux status report riding behind it) and CommandObserved remain wired
  assert.match(
    terminalTabView,
    /ApplyAgent\(tracker => tracker\.ObserveTitle\(clean\)\);/);
  assert.match(
    terminalTabView,
    /_terminal\.CommandObserved \+= command => ApplyAgent\(tracker => tracker\.ObserveCommand\(command\)\);/);
});

test("running command changes keep their exact lifecycle provenance", () => {
  assert.match(
    surfaceSource,
    /commands\.RunningCommand \+= \(text, exact\) => CommandChanged\?\.Invoke\(Cap\(text\), exact\);/);
});
