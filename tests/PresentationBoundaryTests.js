const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const test = require("node:test");

const root = path.join(__dirname, "..");
const read = (...parts) => fs.readFileSync(path.join(root, ...parts), "utf8");

function walk(dir, ext) {
  return fs.readdirSync(dir, { withFileTypes: true }).flatMap(entry => {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory())
      return entry.name === "bin" || entry.name === "obj" ? [] : walk(full, ext);
    return entry.name.endsWith(ext) ? [full] : [];
  });
}

const tabViewModel = read("src", "App", "ViewModels", "TabViewModel.cs");
const treeViewModel = read("src", "App", "ViewModels", "TreeNodeViewModel.cs");
const presentation = read("src", "App", "PresentationValues.cs");
const tabXaml = read("src", "App", "Controls", "TabGroupView.xaml");
const mainXaml = read("src", "App", "MainWindow.xaml");
const mainCode = require("./support/mainWindowSource");
const visualPalette = read("src", "App", "ThemeVisualPalette.cs");

test("every view model stays free of WinUI presentation types and resource lookups", () => {
  const vmDir = path.join(root, "src", "App", "ViewModels");
  const files = walk(vmDir, ".cs");
  assert.ok(files.length >= 20, "expected ViewModels directory to contain view models");
  const offenders = [];
  for (const file of files) {
    const source = fs.readFileSync(file, "utf8");
    const rel = path.relative(vmDir, file);
    if (/Microsoft\.UI|Windows\.UI|\bVisibility\b|\bImageSource\b|\bBrush\b/.test(source))
      offenders.push(`${rel}: references a WinUI presentation type`);
    if (/Application\.Current\.Resources|App\.Icons|ThemeVisualPalette/.test(source))
      offenders.push(`${rel}: resolves view resources`);
  }
  assert.deepEqual(offenders, []);

  assert.match(tabViewModel, /public string AppTheme => _appTheme/);
  assert.match(tabViewModel, /public string AgentIconKey/);
  assert.match(tabViewModel, /public string ColorTag => Session\.ColorTag \?\? ""/);
  assert.match(treeViewModel, /public string\? IconKey => Session\?\.Icon/);
  assert.match(treeViewModel, /public string\? ColorTag => Session\?\.ColorTag/);
});

test("agent icon binding uses a non-null sentinel so x:Bind clears stale images", () => {
  const property = tabViewModel.match(/public string AgentIconKey[\s\S]*?;/)?.[0] ?? "";
  assert.match(property, /AgentIdentities\.None/);
  assert.doesNotMatch(property, /\?\s*AgentIconKey|null/);
});

test("the view layer owns colors, brushes, images, font weights, and visibility", () => {
  assert.match(presentation, /public static class PresentationValues/);
  assert.match(presentation, /TabHeaderBackgroundColor/);
  assert.match(presentation, /TabHeaderForegroundColor/);
  assert.match(presentation, /StateColor/);
  assert.match(presentation, /AgentIcon/);
  assert.match(presentation, /TreeSelectionBackground/);
  assert.match(tabXaml, /local:PresentationValues\.TabHeaderBackgroundColor/);
  assert.match(mainXaml, /local:PresentationValues\.TreeSelectionBackground/);
});

test("workspace, recent-session, and recording templates use typed x:Bind", () => {
  const workspace = mainXaml.match(/x:Name="WorkspaceList"[\s\S]*?<\/ListView>/)?.[0] ?? "";
  const recent = mainXaml.match(/x:Name="RecentSessionList"[\s\S]*?<\/ListView>/)?.[0] ?? "";
  const recordings = mainXaml.match(/x:Name="RecordingList"[\s\S]*?<\/ListView>/)?.[0] ?? "";

  assert.match(workspace, /DataTemplate x:DataType="vm:WorkspaceItemViewModel"/);
  assert.match(recent, /DataTemplate x:DataType="vm:TreeNodeViewModel"/);
  assert.match(recordings, /DataTemplate x:DataType="vm:RecordingItemViewModel"/);
  for (const template of [workspace, recent, recordings])
    assert.doesNotMatch(template, /\{Binding/);
});

test("observable collection bindings state OneWay mode explicitly", () => {
  assert.match(tabXaml, /TabItemsSource="\{x:Bind Group\.Tabs, Mode=OneWay\}"/);
  assert.match(mainXaml, /ItemsSource="\{x:Bind ViewModel\.RootNodes, Mode=OneWay\}"/);
  assert.match(mainXaml, /ItemsSource="\{x:Bind Workspaces, Mode=OneWay\}"/);
  assert.match(mainXaml, /ItemsSource="\{x:Bind ViewModel\.RecentSessions, Mode=OneWay\}"/);
  assert.match(mainXaml, /ItemsSource="\{x:Bind ViewModel\.Recordings, Mode=OneWay\}"/);
});

test("tree selection brushes live at app scope and update with the theme palette", () => {
  const appXaml = read("src", "App", "App.xaml");
  assert.match(appXaml, /x:Key="SessionTreeSelectionBrush"/);
  assert.match(appXaml, /x:Key="SessionTreeSelectionForegroundBrush"/);
  assert.match(visualPalette, /Set\("SessionTreeSelectionBrush", TreeSelection\)/);
  assert.match(visualPalette, /Set\("SessionTreeSelectionForegroundBrush", TreeSelectionForeground\)/);
  assert.doesNotMatch(mainCode, /TreeNodeViewModel\.ApplySelectionTheme/);
});

test("XAML files across the app use x:Bind instead of runtime {Binding}", () => {
  const appDir = path.join(root, "src", "App");
  const offenders = [];
  for (const file of walk(appDir, ".xaml")) {
    const lines = fs.readFileSync(file, "utf8").split(/\r?\n/);
    lines.forEach((line, index) => {
      if (/\{Binding\b/.test(line))
        offenders.push(`${path.relative(appDir, file)}:${index + 1}: ${line.trim()}`);
    });
  }
  assert.deepEqual(offenders, []);
});

test("DisplayMemberPath bindings pair with x:SuppressXamlTrimWarnings and GeneratedBindableCustomProperty", () => {
  const appDir = path.join(root, "src", "App");
  const settingsVm = read("src", "App", "ViewModels", "SettingsViewModel.cs");
  const offenders = [];
  for (const file of walk(appDir, ".xaml")) {
    const text = fs.readFileSync(file, "utf8");
    const rel = path.relative(appDir, file);
    let usesDisplayMemberPath = false;
    for (const tag of text.matchAll(/<[^>]+>/g)) {
      const element = tag[0];
      const hasDisplay = /\bDisplayMemberPath="/.test(element);
      const hasSuppress = /\bx:SuppressXamlTrimWarnings="True"/.test(element);
      if (hasDisplay) {
        usesDisplayMemberPath = true;
        if (!hasSuppress)
          offenders.push(`${rel}: DisplayMemberPath without x:SuppressXamlTrimWarnings="True"`);
      } else if (hasSuppress) {
        offenders.push(`${rel}: x:SuppressXamlTrimWarnings="True" on element without DisplayMemberPath`);
      }
    }
    if (!usesDisplayMemberPath)
      continue;
    const base = path.basename(file, ".xaml");
    const dir = path.dirname(file);
    const companionSources = fs.readdirSync(dir)
      .filter(name => name.startsWith(base + ".") && name.endsWith(".cs"))
      .map(name => fs.readFileSync(path.join(dir, name), "utf8"))
      .join("\n");
    const hasBindableAttr = /\[WinRT\.GeneratedBindableCustomProperty\]/.test(companionSources)
      || (base === "SettingsPage" && /\[WinRT\.GeneratedBindableCustomProperty\]/.test(settingsVm));
    if (!hasBindableAttr)
      offenders.push(`${rel}: uses DisplayMemberPath without a [WinRT.GeneratedBindableCustomProperty] item type`);
  }
  assert.deepEqual(offenders, []);
});

test("UnconditionalSuppressMessage attributes carry a non-empty Justification", () => {
  const srcDir = path.join(root, "src");
  const offenders = [];
  for (const file of walk(srcDir, ".cs")) {
    const text = fs.readFileSync(file, "utf8");
    const rel = path.relative(srcDir, file);
    for (const match of text.matchAll(/\[UnconditionalSuppressMessage\(([^)]*)\)\]/g)) {
      if (!/Justification\s*=\s*"[^"]+"/.test(match[1]))
        offenders.push(`${rel}: ${match[0]}`);
    }
  }
  assert.deepEqual(offenders, []);
});
