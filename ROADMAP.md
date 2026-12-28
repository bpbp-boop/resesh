# resesh Roadmap

What's planned next, roughly in order of value and dependency. Design details and
version-specific findings for work already shipped live in [DECISIONS.md](DECISIONS.md)
and the git history.

---

## Shipped

- **Session reliability** - visible rollback badges keep ticking, even on unselected tabs.
  Additive workspace restores keep existing tabs in place. History comparison follows
  older selections and new Quick Connect runs. Folder exports carry required jump routes.
  Uploads refuse duplicate destinations and protect files created after planning.

- **Commit confirmed countdown** — Junos, IOS XR and Nokia MD-CLI `commit confirmed` counts
  down on the tab to the rollback, read from the device's echo and messages
  (`CommitConfirmedWatcher`). Alongside: the focused pane framed in its session's colour tag,
  Edit Sessions… and Color tag on tree folders and selections, and a setting for when the
  rail shows workspace icons.
- **Theme settings** — a Theme section in Settings: System (a theme for each Windows mode)
  or Theme (one always), around 900 bundled iTerm2-Color-Schemes themes browsable by
  category, and previews drawn with the user's highlighting rules.
- **Tab tear-off** — a tab dropped outside every window opens in a new window under the
  pointer, keeping its live connection; a window's only tab moves its window instead.
- **Serial consoles** — `SessionKind.Serial` with a `SerialTarget` (port, speed, data bits,
  parity, stop bits, flow control), a port picker with SetupAPI device names, Send Break,
  `serial COM5 115200` quick connect, PuTTY serial import, and a tab that reconnects when an
  unplugged adapter comes back. Details under **Telnet & serial consoles** below.
- **Safe paste** — a paste that would press Enter asks first (not when the program has
  bracketed paste on); per-session line and character delays send a paste slowly to devices
  that drop characters, with progress in the status bar and any key to stop.
- **SSH algorithm choices** — check boxes for key exchange, cipher, MAC and host key
  algorithms in Settings, marked legacy where they are, with per-session overrides kind by
  kind on the session's new Advanced tab; `~/.ssh/config` algorithm options import as the
  same choices; a negotiation failure says where to turn one on.

- **Command completion bell** — explicitly arm one running command from its tab subtitle
  or the command palette. Shell integration supplies the execution identity and exit result.
  Foreground completion stays quiet with a result tooltip; background completion sends a
  Windows notification that returns to the command output. Disconnect cancels the request,
  unknown exit status stays distinct from success, and later commands are never armed automatically.

- **Optional shell integration (experimental)** — off by default, enabled per local
  profile or SSH session with an explicit remote shell choice. Bundled hooks supply
  command marks, results, and folders without profile edits or network-device probes.
  New tmux shells can opt in; resumed shells are never reinjected. Coverage and limitations
  are in [SHELL_INTEGRATION_PLAN.md](SHELL_INTEGRATION_PLAN.md).
- **Foundations** — per-session settings overrides, terminal search (Ctrl+Shift+F),
  host-key mismatch override dialog.
- **Keyword highlighting** — regex rule packs (interfaces, IPs, MACs, up/down states,
  routing protocols, …) with per-session toggles and a custom-rule editor.
- **File transfer & browsing** — in-app local and SFTP file panes, "follow the terminal"
  current-directory tracking (cmd/PowerShell prompts, tmux, OSC 7, `/proc` probe, and
  prompt fallback), direct Explorer access for local folders, and SSHFS-Win access for
  remote folders when installed.
- **Session importers** — SecureCRT, PuTTY registry, and OpenSSH `~/.ssh/config`, offered
  during onboarding and from the main window.
- **Export / import & backup** — `*.reseshbackup` archives with merge-on-import,
  optional passphrase-encrypted secrets, and a versioned schema.
- **SSH key registry** — private keys as shared named resources with fingerprint
  pinning, path repair, and Credential Manager passphrase storage; explicit
  keyboard-interactive prompts.
- **Session identity & local terminals** — per-session icon packs (Linux distros,
  network OS vendors, custom drop-in icons), first-class local shell profiles on
  ConPTY (PowerShell, cmd, WSL, Git Bash), and agent-aware tabs (Claude Code, Codex,
  Gemini CLI, … with attention badges).
- **Annotated scrollbar** — a custom overview ruler mapping the whole scrollback:
  search matches, highlight-rule hits, bookmarks, command marks (OSC 133, OSC 3008,
  Enter-gated prompt discovery) with exit-status colors, per-line timestamps, and a
  commands panel with jump / copy-output actions.
- **Recording & rewind** — bounded, Brotli-compressed in-memory rewind with state keyframes, paired
  asciicast v2 and timestamped plain logs rendered from terminal output, plus `.cast` playback with
  pause, speed, and seek controls.
- **Workspaces & layout restore** — named ordered tab-group layouts with pinned and active
  tab state, replace or additive opening that adopts live connections, clean-exit startup
  restore, and conflict-aware workspace remapping through backup import.
- **Workspace rail** — each saved workspace is a rail button (initials or an icon from a set
  that matches the rail). Switching keeps the workspace you leave connected in the background; Home holds the
  tabs outside any workspace. Background alerts (new output, a dropped session, an agent
  waiting), Ctrl+Shift+1–9, autosave on switch and close, and reopening the last shown
  workspace at startup. Not yet: dragging a tab onto a workspace button to move it there.
- **Jump hosts, proxies and tunnels** — reach a session through another saved SSH session
  (chains allowed, each hop with its own login and host key; telnet too), a
  SOCKS5, SOCKS4 or HTTP proxy, or a local `ProxyCommand` program (`%h`/`%p`/`%r`; OpenSSH
  `ProxyCommand` imports). Local, remote and dynamic (SOCKS) port forwards saved per
  session and started with the connection, with a Tunnels dialog to add, stop and restart
  them on a live tab; local and SOCKS forwards can filter source addresses, and local
  forwards can start a local application after listening. OpenSSH `ProxyJump` and PuTTY
  proxy settings import;
  bulk edit sets a jump host for many sessions.
- **Console workflow** — SecureCRT serial sessions import with their line settings (including
  DTR/DSR). Per-session anti-idle (string or SSH/Telnet protocol NO-OP), ordered Logon
  Actions with `\s`/`\w` substitution, prompt-paced pastes, and legacy local echo, 8-bit strip,
  CR-to-CRLF and answerback translations. A built-in TFTP server (File › TFTP Server…)
  serves one folder with block-size/timeout/tsize negotiation, uploads, overwrite control and
  a transfer log.

---

## GSSAPI / Kerberos auth (spike first)

Goal: `AuthMethod.Gssapi` — log in with the Windows AD ticket, no password or key stored.

**The problem:** SSH.NET has no `gssapi-with-mic` (RFC 4462) support, and
`AuthenticationMethod.Authenticate(Session)` is `internal`, so we can't subclass from
outside the assembly.

**SecureCRT 9.7 reference behaviour:** supports `gssapi-with-mic`; a deprecated
non-MIC `gssapi` mode is opt-in and warns it is vulnerable to man-in-the-middle
attacks. It also offers `gssapi-keyex` and GSSAPI key exchange
(`gss-group1-sha1-*`, `gss-gex-sha1-*`) for older servers. Providers are Windows SSPI
(“MS Kerberos”) or a generic GSSAPI library, auto-detected; delegation is none, limited
or full. The SPN is a template with `$(HOST)`, `$(PORT)` and `$(FQDN)` (their sample
`S:"GSSAPI SPN"=host@$(HOST)`); verify the separator against SSPI before copying it.

**Spike (timeboxed, do early — the only item with real feasibility risk):** prove a
`GssapiWithMicAuthenticationMethod` built on .NET 8's `NegotiateAuthentication` (SSPI —
Kerberos context tokens from the logged-in session, `ComputeIntegrityCheck` for the MIC,
SPN `host/<fqdn>`), delivered as one of:
1. **Vendored/forked SSH.NET** with the new method (we already accept SSH.NET fragility —
   see `ShellStreamResizer` reflection + pinning tests). Most likely path.
2. Upstream PR to SSH.NET (long-standing open issue; slow, but do it alongside 1).
3. Fallback if 1 fails: spawn Win32-OpenSSH `ssh.exe` as a backend for GSSAPI sessions
   only (it supports SSPI Kerberos) and pipe its PTY into xterm.js. Ugly; last resort.

**Product work after the spike:** new auth option in session editor (with "delegate
credentials" checkbox for `gssapi-keyex`-style hops later), clear failure messaging
(no ticket / clock skew / SPN mismatch), fall back to password prompt on failure.
Needs testing against a real AD-joined host — the local `TestSshServer` can't exercise this.

---

## Connectivity: SSH agent

Tunnels, jump hosts and proxies are shipped (see above and DECISIONS.md). Still open
there: a jump host inherited from a folder, the way identities are (today it is set per
session or with bulk edit); proxy passwords in encrypted backups; proxies for telnet.

### SSH agent support
New auth option `Agent`: talk to the Windows OpenSSH agent named pipe
(`\\.\pipe\openssh-ssh-agent`, SSH agent protocol) and Pageant's shared-memory protocol.
List agent keys in the session editor, try-all or pin a specific key. Removes the need to
store key passphrases in Credential Manager.

---

## Identities (Phases A and B built)

Goal: describe who you log in as once, for a whole part of the session tree, instead of
repeating a username and password in every session. The main pain is repetition: a new
session dropped into a folder should need no credentials of its own.

**Today:** each session carries its own username, auth method, and Credential Manager
entry (keys are already shared through the key registry). With hundreds of imported
sessions that means typing the same username repeatedly, retyping a rotated domain or
TACACS password session by session, and no view of which sessions use which account.

**Identity** = a name, a username, and one way to prove it: a stored password (one
Credential Manager entry, `Resesh:identity:<id>`, read like key passphrases), a registered
key, ask every time, and later the SSH agent (see Connectivity; also the path to
password-manager agents in FUTURE.md) and GSSAPI. Stored in `identities.json`.

**Model:** `Session.Login` = `Own | Inherit | Identity(id)`. A missing value means `Own`,
so every existing session keeps its own username, auth method, and secret with zero
migration; new sessions default to `Inherit`. A session may also override only the
username while keeping the inherited proof (cloud images: `ubuntu` vs `ec2-user` on one
key; per-device local accounts). Folder settings live in `sessions.json` as
`folderSettings: [{ path, identityId }]`, keyed by normalized path and reparented by the
same `SessionStore` rename and move code that reparents sessions (test-pinned). Deleting
a folder drops its settings.

**Resolution:** an ordered list of sources, evaluated at the one connect-time choke point
(`ResolveSshCredentialAsync`; the SFTP pane reuses its result):
1. The session's own credentials or explicit identity.
2. The nearest folder (self, then ancestors) with an identity.
3. A prompt for username and password with *"Use for every session in Branch/"*, which
   creates the identity and attaches it to that folder.

Folders only, no tags. NetBox lens attributes (role = firewall → TACACS identity) plug in
later as another source in the list.

**Behaviour:**
- Moving a session into a folder changes its login immediately; the drop shows a
  one-line note when it does.
- A failed stored-password login offers "Update the password for *identity* (used by N
  sessions)"; one update fixes every session using it.
- Ask-every-time identities keep a typed password in memory, per identity, until the app
  closes; never on disk.
- The session editor has a Login section showing the effective identity and where it
  comes from ("Inherited from Branch/ — tacacs-ops (password)"), with "This session
  only" revealing today's fields. Folders get "Set identity…". Settings gains an
  Identities tab listing each identity with its usage and a "Show sessions" link.
- Telnet is out of scope: its login happens in the terminal. Auto-login there is a
  separate feature.

**Migration:** nothing changes until the user opts in. A tidy-up assistant proposes
groupings (same username and same saved password, compared locally only) and folder
assignments. Importers suggest identities from repeated usernames.

**Related:** jump hosts stay a separate piece of work (an identity is who you are; a jump
host is how you reach the machine), but each hop resolves its login through the same
resolver. Backups export identities without secrets unless the encrypted option is used.

**Phases:**
- A (built): store, resolver and connect path, first-connect "use for every session in
  this folder" prompt, username override, editor Login section, folder "Set Identity…",
  Settings › Identities & Keys (replaces the SSH Keys dialog; includes the default
  identity for the tree root), failed-password update, in-memory cache for
  ask-every-time, drop note when a move changes a login, backup.
- B (built): tidy-up assistant for existing sessions (Settings › Identities & Keys › Tidy up
  logins). It runs the importer's planner over SSH sessions that keep their own login, compares
  saved passwords in memory through a per-process HMAC, attaches folders only where no session
  already inherits, and moves a shared saved password onto the identity. (Importer suggestions
  shipped with A: the import review is a tab that groups repeated logins into identities,
  attached where they dominate; key logins and directory accounts are pre-ticked, plain
  repeated usernames are offered unticked because their passwords usually differ per host.)
- Later: Agent (after SSH agent support), GSSAPI, lens attributes.

**Accepted cost:** one stored secret now visibly unlocks many sessions (it usually did
already).

---

## Inventory sources: NetBox (design)

Goal: a team shares one up-to-date session tree because it comes from the NetBox they
already maintain, not from everyone's hand-kept sessions.json. Read-only and one-way:
NetBox says where and how to connect, never as whom.

**Why it isn't a tag-mapping nightmare:** NetBox's core device fields are fixed (site,
location, rack, region, role, device type and manufacturer, platform, tenant, status,
primary/OOB IP), so grouping and filtering work on almost any install with no setup.
Installs vary mainly in which address to connect to, the protocol and port, the jump
host, and which devices count. Those are mapping rules, not data modelling.

**Fit with the current tree:**
- The virtual Local root already shows the pattern: a separate folder namespace
  (`FolderScope`, the `ExpansionKey` prefix), plus a root that can't be renamed, moved or
  deleted. A NetBox source becomes another such root ("NetBox: corp"). Generalize the
  Local-only flags into a scope or source id instead of adding a second set of special cases.
- Devices become real `Session` records with a **deterministic id** (UUIDv5 of source id
  + object type + NetBox id). Everything already keys on `Session.Id` through
  `Store.Find`: tabs, workspaces, recents, the jump list, history names and Credential
  Manager entries. That keeps all of it working across resyncs and renames.
- They live in a per-source cache file (`inventory-<source>.json`), not sessions.json, and
  are replaced as a whole on sync. `Store.Find` and `VisibleSessions` consult both through
  a small catalog in front of `SessionStore` (about ten call sites).
- Each record carries an `Inventory` block (source, object id, site, region, location,
  role, platform, manufacturer, device type, tenant, tags, status), and `SessionSearch`
  matches on those fields too.

**Tree lenses (tabs above the tree):** a lens is an ordered list of attributes. The
inventory root's `FolderPath` is computed from them (`site/role`, `manufacturer/device type`,
…), and the existing path-based `SessionTreeBuilder` builds the tree unchanged. Presets:
Location (Region › Site › Location), Role, Platform, Device type, Tenant, Tag. Users can
define their own. Expansion keys include the lens. Your own sessions stay folder-based.

**Selecting devices:** paste a NetBox filter URL (`/dcim/devices/?status=active&role=core`).
The UI and REST API share query parameters, so we need no filter builder. Virtual machines
come from `/virtualization/virtual-machines/` the same way. Multiple filters per source are
allowed.

**Connection mapping, in precedence order:**
1. NetBox **config context** under a `resesh` key, which NetBox itself merges by region,
   site, role, platform and tag. Example: `{"resesh": {"protocol": "telnet", "port": 23,
   "jump": "bastion-syd", "host": "oob"}}`. Admins set it once and every teammate gets it.
2. Local source rules: host = `primary_ip` | `oob_ip` | a custom field | a template
   (`{name}.mgmt.corp`), plus a platform-to-protocol map.
3. Defaults: primary IP, device name, SSH on 22, active devices with a primary IP only.

**Per-user layer:** NetBox entries are read-only. A local overlay file keyed by the
deterministic id holds username, auth, icon, colour, notes and terminal overrides. Icons
are auto-suggested from manufacturer or platform through `SessionIconCatalog` (Cisco,
Juniper, Arista, …). The menu offers Connect, Open in NetBox and "Copy to my sessions";
Edit, Rename and Delete are off. `SessionDropPlanner` rejects inventory nodes as move
sources or targets.

**Sync:**
- Per-user read-only API token, stored in Credential Manager.
- Sync runs on start and on a timer, fetching only devices changed since the last sync
  (`last_updated__gte`), with a periodic full fetch to catch deletions.
  `brief`/`fields` or GraphQL keep the payload small.
- The cache serves offline use. A status line shows the last sync time and any error.
- Devices gone from NetBox drop out of the tree. Open tabs and saved workspace entries for
  them keep working until closed, as a deleted session does today.

**Console ports (later):** NetBox models the cable from a device's console port to a
console server port. Offer "Console" on a device, opening telnet or SSH to the console
server's mapped port (`200x`-style). This builds directly on shipped telnet support.

**Depends on / pairs with:**
- **Jump hosts:** config-context `jump` maps to a session's jump host (shipped); an unknown
  name is ignored with a visible note.
- **Identities:** this answers the "folder or tag" question. Identities should attach to
  lens attributes too (role = firewall → TACACS identity), since inventory devices
  have no hand-made folders.
- **Backup:** export includes source settings and overlays, but never the token or the
  device cache.

**Build order:** (1) one source, one filter, primary IP + SSH, read-only root with a
Site lens; (2) lens tabs plus custom lenses; (3) overlays and icon suggestion; (4) config
context mapping; (5) console ports. Keep the source behind an `IInventorySource`
interface. Nautobot's API is close to NetBox's, and Ansible inventory or CSV could follow.

**Open questions:**
- Lens tabs over the whole tree, or only on inventory roots?
- Should a lens be able to mix in your own sessions (by matching host or name to a device)?
- Minimum NetBox version (4.x `fields=`, v2 tokens) vs. supporting 3.x installs still common
  in the field.
- Should "Copy to my sessions" stay linked, following host changes, or be a plain fork?

---

## Tree health: alerts from existing monitoring (design)

Goal: see where the fleet hurts from the session tree, then go there in one click. resesh
shows alerts that the team's monitoring already raises; it never polls devices, sets
thresholds or decides what is healthy. Read-only like NetBox: nothing is acknowledged,
silenced or written back. Mockup: the "Session tree" board on the design canvas
(claude.ai/artifact/5uD4AS2gQy4YaDbnNuZvoN).

**Sources** behind an `IAlertSource` interface, next to `IInventorySource`:
- Zabbix (`problem.get`, with the host from `trigger.get`) and Prometheus Alertmanager
  (`/api/v2/alerts`) first: the first real install uses Zabbix for network devices and
  Prometheus for servers and VMs, both at once. LibreNMS (`/api/v0/alerts?state=1`) after.
- Per-user read-only token in Credential Manager, polled every 30–60 s, plus a manual
  refresh. The status line under the tree shows each source's alert count, last poll and
  any error, as the NetBox source does.
- Alerts that are acknowledged or silenced at the source show muted and don't count.

**Matching an alert to a session**, first hit wins:
1. A NetBox device id carried by the alert (an Alertmanager label or LibreNMS field, named
   in source settings).
2. Hostname, case-insensitive and with a configurable domain suffix stripped, against the
   inventory device name, then the session name.
3. IP address against the device's primary/OOB IP or the session's host.
Your own sessions match too, so this is useful before NetBox lands. Alerts matching nothing
are counted in the status line ("3 unmatched") with a list, so a broken mapping is visible
rather than silent.

**Many sources at once.** Mixed estates are the normal case (Zabbix watching the network,
Prometheus the servers, maybe LibreNMS left over somewhere), so several sources run side by
side from day one and none is "the" source:
- Each source polls on its own and keeps its own alert set. The tree shows the union,
  merged per device after matching, so one device can carry alerts from several sources
  (a hypervisor down in Prometheus and its switch port down in Zabbix).
- A device's colour is its worst alert from any source; counts stay per device, so the same
  outage seen by two systems is one red device, not two. Alerts are not deduplicated
  across sources: the tooltip lists each with its source, and "Open alert in …" becomes a
  submenu when there is more than one.
- A source that fails keeps showing its last alerts, marked stale with their age, and its
  status line goes red. It never clears its alerts or affects the others, so one
  unreachable Zabbix doesn't make the network look healthy.
- Optional scope per source: a NetBox filter or tree folder it applies to (Zabbix → role
  in switch, router, firewall; Prometheus → servers and VMs). Alerts outside a scope still
  match but count as unmatched, which catches a source's names colliding with another's
  devices.
- Matching settings (id label, domain suffix to strip) are per source, since Zabbix host
  names and Prometheus `instance` labels rarely follow the same convention.
- The Problems only chip can narrow to one source from its menu, for "what does Zabbix
  think is broken".

**Display:**
- Severity maps to two levels, critical (red) and warning (amber); info is dropped. Each
  source type has a fixed mapping: Zabbix Disaster and High → critical, Average and Warning
  → warning, Information and Not classified dropped; Alertmanager's `severity` label
  (`critical`, `warning`; other values → warning, `info`/`none` dropped).
- A device with alerts gets a coloured dot and a second line with the worst alert's
  summary, run through `AgentText.Sanitize` (alert text is remote input). Healthy devices
  stay plain.
- Every folder, lens group and root shows red/amber counts of the devices under it, so a
  collapsed region still says something is wrong. Counts are per device, not per alert.
- NetBox status other than active (planned, offline, decommissioning) shows the device
  muted with its status, whatever its alerts.
- **Problems only** chip above the tree: hides devices without alerts and folders left
  empty, keeping the current lens.
- Open tabs to an alerting device get the same badge on the tab; the Sessions rail button
  gets a dot while any critical alert exists.
- Context menu adds "Open alert in <source>". Tooltip lists every alert on the device
  with age.
- No Windows notifications for fleet alerts by default: the monitoring system already
  pages people, and a second channel is noise. A per-source opt-in for criticals can come
  later through the alerts list plumbing.

**Lenses** come from the NetBox design (Location, Role, Platform, Tag, custom); health
adds nothing to them except the rolled-up counts, which `SessionTreeBuilder` computes
after building the tree for the active lens.

**Build order:** (1) Zabbix and Alertmanager sources running together, hostname/IP
matching against your own sessions, merge per device, device dot + reason line + folder
counts; (2) Problems only, tab and rail badges, per-source status lines with stale and
unmatched states; (3) NetBox id matching and per-source scopes once the inventory root
exists; (4) LibreNMS; (5) the Facts sidebar's alert list for the connected host.

**Open questions:**
- Can scopes be inferred (a source that only ever matches network roles) instead of set
  by hand?
- Poll from every desktop or allow a shared relay? Polling is fine at team scale; revisit
  only if a source's API rate limits bite.
- Should the alerts list (under Program status, below) show fleet criticals too, or stay
  about tabs?

---

## Telnet & serial consoles

Console-cable and terminal-server access — the last standing objection from the SecureCRT
crowd. Cheap now because the local-terminal work already did the hard part:
`ITerminalBackend` + capability flags mean telnet and serial are just two more backend
implementations feeding the same xterm byte path, with remote-only UI (SFTP, tmux, host
keys, agent) hidden by capability flags exactly as local shells do. Everything page-side —
highlighting, the overview ruler, Enter-gated command discovery, recording — works unchanged.

New target kinds alongside `SshTarget`/`LocalTarget` (same tagged-profile model, same
atomic store, no migration impact): `TelnetTarget` and `SerialTarget`.

### Telnet — shipped
Built as `SessionKind.Telnet` on the existing Host/Port fields (no separate `TelnetTarget`),
sharing the SSH folder tree; `Core/Telnet` holds the I/O-free `TelnetProtocol` and the socket
backend. Verified against telehack.com and JPL Horizons (NAWS, TTYPE, remote echo, live resize).
Send Break (Session menu, tab menu, palette, Ctrl+Break; `IBreakSender` + `SendBreak` capability,
ready for serial) and PuTTY/SecureCRT telnet import (port chosen by the session's protocol key) shipped.

- **Target:** host, port (default 23). Quick connect accepts `telnet host[:port]` — terminal
  servers map console lines to high ports (`200x`-style), so port entry must be frictionless.
- **Backend:** raw TCP plus minimal IAC option negotiation — BINARY, SGA, ECHO (remote echo
  on, we never echo locally), TERMINAL-TYPE (`xterm-256color`), and NAWS wired to terminal
  resize. Politely refuse (WONT/DONT) everything else. A few hundred lines; no library needed.
- **Capabilities:** no host keys, no SFTP/SSHFS, no tmux, no auth storage. Disconnect/
  Reconnect verbs as SSH.
- **UI note in the editor:** plaintext protocol — position it for console servers and lab/
  management networks, not general remote access.

### Serial — shipped
Built as `SessionKind.Serial` with a `SerialTarget` on the session (Host and Port stay empty),
in the SSH folder tree; `Core/Serial` holds the `System.IO.Ports` backend and the SetupAPI
port list. Differences from the plan below: the editor's port list refreshes with a button,
not on device arrival; a missing port is not marked in the tree, but its tab polls every 1.5 s
and reconnects when the port returns (opened or unplugged). `System.IO.Ports` has no DTR/DSR
handshake on Windows, so that flow control is managed in software: the sender pauses while DSR
is low. Verified on an onboard COM1 with nothing attached (open, write, break, close, reopen,
in-use error, missing-port wait); **still to do on real hardware:** a switch console through a
USB adapter, unplug and replug, and Break into ROMMON. SecureCRT serial sessions now import
their `Protocol Name`, `Com Port`, `Baud Rate`, `Data Bits`, `Parity`, `Stop Bits`, `CTS Flow`,
`RTS Flow Control`, `DSR Flow`/`DTR Flow Control` and `XON Flow` keys.

- **Target:** COM port, baud (default 9600), data bits, parity, stop bits, flow control
  (none / XON-XOFF / RTS-CTS / DTR-DSR).
- **Transport:** `System.IO.Ports.SerialPort` feeding the existing byte path. No resize
  semantics, no remote cwd — capability flags hide all of it.
- **Port picker:** enumerate with friendly names ("USB Serial Device (COM5)" via SetupAPI/
  WMI, not bare `COM5`), and refresh live on device arrival/removal (USB console cables
  come and go constantly).
- **Absent-port semantics:** a saved session whose COM port is missing shows as unavailable,
  not an error; cable yank mid-session moves the tab to a disconnected state with the reason,
  keeps scrollback, and Reconnect retries — auto-offer when the port reappears.
- **Send Break** (tab menu / Ctrl+Break): required for password recovery and boot interrupts
  on common network gear.

**Acceptance:** telnet to a real network device or terminal server with NAWS-driven resize;
serial to a switch console via USB adapter including unplug/replug survival and Break;
highlighting + command discovery ticks working on both; both target kinds round-trip the
export archive.

---

## Program status (OSC 7501) and the alerts list

Programs report their own state through the terminal output: `idle`, `working`,
`blocked` (`kind=permission|question|auth`), `done` or `error`, with an optional app name,
message, progress and child records
([spec](https://gist.github.com/mitchellh/7acae3abd8355c1c00287d67e96c913a), parsed by
libghostty-vt since ghostty-org/ghostty#14560). Claude Code 2.1.295, Pi 1.1.0, Crush and
Factory Droid already send it, but **only after the terminal answers the `OSC 7501 ; ?`
probe** (sent together with DA1; a DA1 reply that arrives first means "unsupported" for the
whole session). libghostty answers the probe only while the program-status callback is set.

**Where we are (2026-10-13, shim ABI 7):** a first cut is in. The shim sets
`GHOSTTY_TERMINAL_OPT_PROGRAM_STATUS`, so the probe is answered, and forwards each report
on the existing OSC event. `AgentTracker.ObserveProgramStatus` shows the root record: a
known agent (`app` matched against the agent command names; a report naming no app updates
the agent already showing) gets its identity and state, and any other program gets the
badge alone, with no icon, for `blocked`, `done` and `error`. A program's `done`/`error`
survives the prompt until the tab is viewed or typed into; an agent's still goes when the
agent does. Still open from the steps below: the per-id record store and the
alerts list. A root report's percentage drives the tab progress bar (filled while working,
paused while blocked), and the adapter settings name the agents that need no hooks.

**Why it fits us better than most:** the report travels in the terminal output, so it
works over SSH with nothing installed on the server, and it isn't agent-only: `brew`,
`terraform`, deploy scripts and progress libraries (tqdm, indicatif) are picking it up.
The states map almost one to one onto `AgentAttention`:

| 7501 | `AgentAttention` |
|---|---|
| `working` | `Working` (+ progress into the tab's existing progress combiner) |
| `blocked kind=permission` | `NeedsApproval` |
| `blocked kind=question` / `auth` / none | `NeedsAnswer` (`auth` labelled "needs sign-in") |
| `done` | `Complete` |
| `error` | `Failed` |
| `idle` | `Idle` |
| `clear` | record removed; tracker falls back to the other evidence sources |

### Steps
1. **Shim (next reseshvt ABI bump):** register the program-status callback and emit a new
   `RVT_EVENT_PROGRAM_STATUS` carrying state, kind, progress, id, app, title and message
   (copied; libghostty's strings live only for the callback). Confirm the probe reply
   leaves through `write_pty` ahead of the DA1 reply on both the SSH and ConPTY paths.
2. **Core `ProgramStatusStore` (per tab, pure, unit-tested):** one record per id, each
   report replaces its record, `clear` removes a subtree (no id clears all), `app` is
   inherited from the nearest ancestor, 256 records with least-recently-updated eviction.
   Lifetime: OSC 133 A and process/channel exit drop `working`/`blocked`; RIS drops
   everything; `done`/`error` survive until the tab is viewed (`ClearsOnView`).
3. **Tracker:** the root record feeds `AgentTracker` as `AgentSource.Structured` and
   outranks 7377, titles and process detection while it is `working` or `blocked`.
   Children are stored but not shown in the first cut (everyone else did the same).
   Non-agent apps get the attention badge without claiming an agent identity; `app`
   values for known agents (`claude-code`, `codex`, `pi`, …) map to `AgentIdentities` keys.
4. **Display:** tooltip `app · message`, run through `AgentText.Sanitize` (the spec
   requires plain text with invisible formatting removed).
5. **Adapters:** the adapter dialog says Claude Code ≥ 2.1.295 needs no hooks; keep the
   7377 snippets for agents that don't send 7501 yet. 7377 stays as our own protocol.

### tmux-persistent sessions (tested 2026-10-13, tmux 3.4)
Confirmed on a persistent session: tmux answers DA1 itself and never forwards the
`OSC 7501 ; ?` probe, so a program gets no reply, and a plain report is dropped. The hook
adapters are no fallback there either: plain OSC 7377 and OSC 777 are dropped the same way.
With `allow-passthrough on`, a report or probe wrapped in `DCS tmux;` does arrive, and the
probe reply comes back to the pane, but no program wraps on its own. So persistent
sessions cannot see native 7501 until tmux passes it through itself (declined upstream for
now, tmux issue 5713).

The adapters get around it without passthrough (`TmuxStatus`): inside tmux a hook stores a
7501 report body in the pane option `@resesh_status`, our `set-titles-string` appends the
option to the title unless a shell is in the foreground, and the tab view takes it off the
title and feeds it to the same `ProgramStatus` path. tmux pushes the title within ~10 ms of
the option changing. Needs tmux 3.0 for pane options. Verified on rct with the generated
Codex and Claude Code hooks and the shell wrapper. Known gap: a program that dies without
unsetting the option leaves it for the next non-shell program in that pane. Any script can
use the option, so agents with extension systems (Pi, oh-my-pi) could get adapters too.

This bridge stays for hosts on tmux. The longer fix is to take tmux out of the stream:
see [Remote session agent](#remote-session-agent-spiked-2026-10-13).

### Alerts list (promoted from Deferred)
Once 7501 gives real states, one place to see every tab that wants you: a flyout from the
title bar plus a command-palette entry and shortcut, listing tabs that are `blocked`,
`error` or unseen `done` (in that order) with app, message and age; click jumps to the tab.
Taskbar overlay count of blocked tabs. Background `blocked`/`error`/`done` can raise a
Windows notification through the plumbing command completion already uses
(`CommandCompletionNotifications`), behind a setting and rate-limited.

**Acceptance:** with no hooks configured, Claude Code 2.1.295+ in a local tab and in a
plain SSH tab goes working → needs approval → finished; a `printf` script covers
`brew`-style reports, invalid base64 (ignored), RIS (clears), and a new prompt (drops
`working`); the alerts list jumps to a blocked background tab.

---

## Remote session agent (spiked 2026-10-13)

**Problem.** tmux keeps a session alive, but it is a second terminal emulator in the
stream. It redraws program output, drops the sequences it does not know, and answers
terminal queries itself. Every new sequence we care about needs another bridge like
`TmuxStatus`. We use very little of tmux: one session, one window, one pane, no status
line, no prefix key.

**Direction.** Put our own small binary on the host in tmux's place. One daemon per
session holds the pty and forwards bytes untouched in both directions. A headless
libghostty-vt beside the stream is used only to build a snapshot when a client attaches.
shpool, zmx and VS Code's remote terminals all arrived at this design.

**Spike.** Stock [zmx](https://github.com/neurosnap/zmx) 0.8.1 (MIT, Zig, libghostty-vt)
against our tmux setup on Ubuntu 24.04. Scripts, raw output and the full tables are in
[tools/session-probe](tools/session-probe/RESULTS.md).

| | tmux | zmx |
|---|---|---|
| 21 output sequences unchanged | 0 | 20 |
| 11 terminal queries answered by the terminal | 0 | 11 |
| Kitty keys, focus, mouse, paste input | Ctrl+A and Shift+Enter degraded, focus lost | identical |
| `seq 1 100000`, lines reaching the terminal live | 6,745 | all |
| Reattach restores scrollback and output made while detached | yes | yes |
| Reattach restores alternate screen and kitty keyboard mode | no | yes |
| Reattach restores OSC 8 links | yes | no |
| Reattach restores OSC 7501 status and OSC 133 marks | no | no |

In the app, a plain OSC 7501 from inside a zmx session lit the tab icon and badge with no
title bridge. After a reattach the badge was gone, as the last row predicts.

### Decision
Fork zmx and trim it, rather than write from nothing. It passed every passthrough test
unmodified, and it already handles the pty and daemon cases that cost the most to find:
answering DA1/DA2 while detached (fish waits about 10 seconds otherwise), one client owning
the pty size, and the snapshot traps (tabstops, synchronized output, the title). It bundles
the same libghostty-vt version we pin, and we already build with Zig.

tmux stays as a fallback and is frozen: no new bridges. The ladder per host is agent, then
tmux, then a plain session.

### Steps
1. **Fork and build.** Fork at v0.8.1, keep the licence notice. Build static musl binaries
   for x86_64 and aarch64 Linux, stripped, from `eng/` next to `build-ghostty-vt.ps1`. Cut
   the CLI down to what the app calls. Measure the size; the stock release is 15.7 MB with
   debug info.
2. **Snapshot.** Turn on hyperlinks in the formatter options, as `rvt_format_vt` does. Find
   out whether prompt marks can be kept, and stop rewriting `OSC 133;A` if they can.
3. **State the snapshot cannot hold.** The daemon remembers the last OSC 7501 report and
   sends it after the snapshot. Decide the same way for progress (OSC 9;4).
4. **Protocol.** Add a version exchange as the first message. Keep the tags frozen and
   unknown tags ignored. Sessions outlive app upgrades, so an old daemon must keep working
   with a new client; this is why it is one daemon per session and not one per host.
5. **Side channel.** List sessions, and per session the working directory, foreground
   command and client count, as structured replies. This replaces the `list-panes` parsing
   in `TmuxPersistence`.
6. **Getting it onto the host.** Upload over the SSH connection we already have, to a
   versioned path under `~/.local/share/resesh/`, and check the hash. Pick the binary from
   `uname`. Ask once per host: always, never, or ask each time. No download from the host
   side.
7. **App.** A second persistence backend beside `TmuxPersistence`, with the choice stored
   per host. `TmuxStatus` stays in use for tmux sessions only.
8. **Done when** `tools/session-probe` passes on the fork (21 of 21 sequences, 11 of 11
   queries, identical input) and a reattach brings back links, prompt marks and status,
   and the tab badge survives a dropped connection in the app.

### Progress (2026-10-14)
Built on Windows with `eng/build-agent.ps1`. The agent's source is the `resesh` branch of
our zmx fork, [bpbp-boop/zmx](https://github.com/bpbp-boop/zmx), two commits on v0.8.1;
`eng/agent/agent.json` pins the commit. It builds against the Ghostty commit the app pins,
with `eng/agent/ghostty-vt-formatter.patch` applied. (Until later on the 14th the zmx
changes were a patch file too, against the Ghostty commit zmx pins; the notes below say
"patch" for both.) The x86_64 binary was then run through `tools/session-probe` on rct-keep
(Ubuntu 24.04.5): passthrough is the same as stock zmx, and a reattach now brings back
links, prompt marks and status ([table](tools/session-probe/RESULTS.md#the-patched-build-2026-10-14)).
In the app, with the session attached by hand in a plain SSH tab: a `blocked` report showed
the badge, the connection was killed on the host, and after reconnecting and attaching again
the screen and the badge came back. The aarch64 binary has not run anywhere.

That test first failed for a reason in the app, now fixed in `AgentTracker`: without shell
integration a command is noticed about 300 ms after Enter, and that late notice dropped
the status the command had just reported.

- **Step 1, build: done. CLI not cut down yet.** Static musl, stripped, `ReleaseSmall`:
  1.80 MB for x86_64 and 1.50 MB for aarch64, against 15.7 MB for the stock release. Two
  runs gave the same hashes. Speed against the stock `ReleaseSafe` build is not measured.
  With our Ghostty pin they are 1.83 MB and 1.52 MB.
- **Step 2, links: patched, and not where the plan expected.** There is no option to turn
  on. The libghostty-vt formatter writes links only for HTML output; in VT output
  `extra.screen.hyperlink` restores just the link the cursor is in, and zmx already asks for
  that. `ghostty-vt-formatter.patch` makes the formatter write OSC 8 around linked cells (25
  lines and one new test; the formatter's existing tests pass). The app has the same gap
  wherever it uses `rvt_format_vt`, and the patch would fix it there too. Worth offering
  upstream: the code carried a comment saying VT links were for later.
- **Step 2, prompt marks: patched.** The same patch file makes the formatter write
  `133;A`, `B` and `C` where prompt, input and output begin, from what rows and cells
  already record, and one more mark for what the cursor is in. A second terminal reading it
  back agrees cell for cell (new test; the whole libghostty-vt suite passes). The exit
  code in `133;D` is not stored, so it does not come back. zmx still adds `redraw=0` to
  `133;A`, live and in the snapshot: that is the one sequence of 21 the probe still shows
  changed, and it is deliberate (the shell cannot redraw a prompt through the daemon).
- **Replayed marks are old, and the app is told so.** A reattach replays the marks of every
  command in the scrollback, and the command tracker would have recorded each one in the
  history again and reported it as running. The daemon now puts
  `OSC 7377 ; replay ; state=begin` and `state=end` around the snapshot, with status after
  the end. Between them `CommandTracker` keeps the marks for the ruler and does nothing
  else, then reports the command that is still running, once. In the app, a marked command
  ran, the connection was dropped and the session attached again: the history still held it
  once. That run was not repeated without the bracket to show the duplicate. A command
  still running across the reattach is not recorded when it ends. A begin with no end
  leaves the tracker quiet until the tab reconnects.
- **Step 3, status: written.** `src/status.zig` in the patch keeps the latest report of
  each record (64 at most) and sends them after the snapshot. It drops records as the app
  does: `clear`, a full reset, a new prompt for `working` and `blocked`, and user input
  for `done` and `error`. The daemon cannot know that a tab was only looked at, so a
  `done` that was seen but not typed at shows its badge again after a reconnect. Progress
  (OSC 9;4) is not handled.
- **New gap, patched:** a program sends `OSC 7501 ; ?` once at startup, and takes silence
  as "unsupported" for its whole run. With no client attached nothing answered. The daemon
  now answers it then, ahead of its DA1 reply.
- **Step 4, protocol: done as far as it is needed now.** There is no handshake message.
  The daemon answers a new request, `StatGet`, with `key=value` lines, the first being
  `protocol=1`. New facts are new keys, so the pair never needs another tag, and a daemon
  from before it ignores the request. The client asks last, so an old daemon costs one
  50 ms wait and nothing else. Checked for real: a session started by the first patched
  build was still running on the host, and the new client listed it beside a new one.
  The agent now has its own version, `0.8.1-resesh.<revision>`, with the revision in
  `eng/agent/agent.json`.
- **Step 5, side channel: done.** `list --json` prints one object per session: name, pid,
  client count, creation time, and from `StatData` the protocol, agent version, the
  foreground command and its directory (both read from `/proc`, so Linux only).
  `AgentPersistence.ParseSessions` reads it into the same `TmuxSessionInfo` that
  `PlanConnect` already takes. Nothing in the app calls it yet.
- **Step 6, getting it onto the host: the mechanism is done, the question to the user is
  not.** `AgentInstall` probes the host (`uname`, and the hash of an agent already there),
  decides, and uploads over the open SSH connection to
  `~/.local/share/resesh/<version>/resesh-agent`. The upload goes to a private temporary
  file, is checked by hash (by size where the host has no hashing tool), is run once, and
  only then moved into place. `build-agent.ps1` writes a manifest of what it built, and the
  app project copies binaries and manifest to `Agent\` in its output. The per-host choice
  (`AgentInstall` on a saved session: ask, always, never) is stored, but nothing shows the
  question or calls any of this yet; that comes with the app backend. (Step 7 replaced
  the three-way choice with one setting.)
  Run against Ubuntu 24.04 through the app's own SSH code: a copy with one byte changed was
  refused, the aarch64 binary arrived intact and was refused because it would not run,
  neither left a file behind, and the right binary went up in 0.24 s and was then found
  ready. Not tried: a home directory mounted `noexec`, a host with no hashing tool, a
  login shell that is not a Bourne shell, and the installer package.
- **Step 7, the app backend: working, with gaps listed below.** The choice is a dropdown in
  the new and edit session dialog, under Persistent session: "Kept alive by", tmux or
  Resesh agent. Choosing the agent is the consent to upload, so nothing asks at connect
  time (this replaced the ask/always/never setting from step 6). `PersistenceBackend` puts
  tmux and the agent behind the same questions, and a tab picks one at each connect: the
  agent when the session asks for it and it is there or can be put there, tmux otherwise,
  with a line in the terminal saying why. Starting, resuming, ending, listing and the
  current-directory query all go through the backend the tab picked, and so does the
  remote sessions dialog, which looks for the agent but never uploads from there.
  In the app against Ubuntu 24.04, on a host with no agent: the first connect uploaded it
  and started a session; a `blocked` report showed the badge; the connection was killed on
  the host; Enter reconnected, the same session was attached, and screen and badge came
  back. The detach key (Ctrl+\) is turned off for the app's sessions.
  Tried since, in the app against the same host, with another copy of the app attached to
  the same saved session at the time: the session picker listed three agent shells with
  their directories and marked the one attached elsewhere; a fourth was started from it
  with bash shell integration, and commands were recorded with exact marks and exit codes;
  after a dropped connection the tab went back to its own shell without asking, the
  history gained no duplicates, and the next command was tracked; the remote sessions
  dialog listed all four; End Remote Session ended only that tab's shell.
  Also added: bulk edit has "Kept alive by"; a window notice says why tmux is used when the
  agent was chosen (the line in the terminal was wiped by the shell start that follows it);
  and a window notice counts tmux shells left running by a session that has moved to the
  agent, which the agent's lists do not show.
  Still not tried: resuming a detached agent shell from the picker or the dialog, ending
  several from the dialog, two tabs of one app on one session, the bulk edit dialog on
  screen, and fish or csh as the login shell.
- **Sockets must not stay in the default place.** The agent puts them under
  `/run/user/<uid>`, which systemd removes when the user's last login ends; the sessions
  would keep running with nothing able to reach them. The app will set `ZMX_DIR` to
  `~/.local/share/resesh/sock`. Not yet tested across a full logout.
- **zmx's own unit tests now run.** `build-agent.ps1 -Tests` builds them for Linux, since
  they cannot run where we build. All 104 pass on Ubuntu 24.04 with both patches applied.
- **One Ghostty pin.** The agent now builds against the commit in `eng/ghostty-vt.json`,
  not the one zmx pins. Nothing in the agent had to change, the formatter patch applies as
  it is, the 104 unit tests pass and the probe results are the same. The agent's checkout
  is separate from the app's, which stays unpatched. That commit parses OSC 7501 and
  reports prompt marks to a callback, which could replace the byte scanner in
  `status.zig`; not done.
- **Releases carry the agent.** The installer packages everything in the app's build
  output, so `Agent\` goes in when it is there. The release workflow did not build it,
  so a released app would have shipped without it and fallen back to tmux everywhere.
  The workflow now builds and caches it, checks the app output for it, and the installer
  project refuses a payload without it. `build-agent.ps1` downloads Zig itself, since the
  workflow skips the Ghostty build on a cache hit. The signing step lists its files by
  name, so the Linux binaries are left alone. The workflow change has not run on GitHub.
- **To change the agent:** commit to the fork's `resesh` branch, move the commit in
  `agent.json`, and raise its revision. The fork's `main` is 10 commits ahead of v0.8.1; the branch
  has not been rebased onto it.

### Open questions
- Memory per session with a 50,000-line scrollback, since each session is its own process
  with its own emulator.
- Two clients of different sizes on one session. zmx gives the size to one "leader".
- Hosts where the home directory is mounted `noexec`, and hosts that are not Linux. macOS
  is a build target for zmx; the BSDs are not.
- Whether a session started by an old agent version can be handed to a new one, or only
  kept alive until it ends.

### Bug in the tmux path, separate from the above
On tmux 3.4, `capture-pane -t =name` fails with `can't find pane`; `=name:` works.
`TmuxPersistence` uses the failing form in both `BootstrapCommand` and `ResumeCommand`, so
the reattach replay prints an error and only the visible screen comes back. Found with the
command on the host; not yet confirmed through the app. Changed to `=name:` on 2026-10-14,
with a unit test for the command text. The probe's copy of the command then restored all
300 lines on tmux 3.4; the fix has not been run through the app. The bug itself has: the
app's trace log of 2026-10-14 shows `can't find pane: =sa100d35791f8-3` on a reattach.

---

## Deferred small items

- Title-bar session icon (needs SVG→ICO rasterization).
- Agent tabs: adapters beyond Codex / Claude Code / the generic shell wrapper, richer
  ACP-style status. (Toasts now exist via command completion; the alerts list and taskbar
  count moved to Program status above.)
- Ruler: next/prev **error** jump (failed-exit marks only).
- Live verification loose end: a real 2FA/Duo keyboard-interactive exchange is untested.
  Password and private-key auth are in daily use against real hosts.
- Accessibility names: workspace list items and command palette entries announce their
  type name (`Resesh.App.ViewModels.WorkspaceItemViewModel`, `…CommandPaletteEntry`), and
  the rewind slider has no name at all. Found while driving the app through UI Automation
  for the website screenshots (`tools/screenshot-rig`).
- `SECURITY.md`: a private way to report vulnerabilities. The app holds credentials, and a
  team's security review asks for one.

---

## Backlog — unordered candidates

**Non-goal — scripting/automation API:** resesh is the interactive layer; fleet
automation belongs in Ansible/Netmiko-class tooling run from a trusted host, where it's
versioned and reviewed. No embedded scripting language, ever. Command snippets stay in
scope — interactive-shaped, not automation-shaped. **Broadcast input is cut too**: it's
the classic multi-device-typo footgun on heterogeneous fleets, and anything worth sending
to N devices at once is worth a playbook. Power users on tmux-persistent sessions already
have `synchronize-panes` if they truly want it.

- **Environment guardrails** — tag a session or folder (inherited, like identities) as
  production, staging or lab. Production tabs get a coloured frame and tab accent that the
  session theme cannot hide, and the tab shows the tag. On production tabs, a paste and a
  command typed at the prompt that matches a risky-command list (`reload`, `write erase`,
  `erase startup-config`, `format`, `shutdown` on an uplink, `rm -rf /`, `reboot`,
  `clear ip bgp *`, `request system reboot`, ...) ask first and name the device. The list
  is per vendor family, editable in Settings, and matched on what is actually sent (so
  `wr er` and `reload in 5` count). Pastes always ask on production, whatever the
  multi-line setting. Quick connect and workspace restore show the tag before connecting.
  Tags come from NetBox status/tags once that source lands. This is a guard, not a policy
  engine: one confirmation, never a block, and nothing is logged off the machine.
- **Compare across hosts** — command history already compares runs of one command on one
  host. Extend it to the same command on two or more hosts (`show run | sec bgp` on
  core-sw1 vs core-sw2, `sysctl -a` on web01 vs web02) and to "before and after" a chosen
  time on one host, for change windows. Pick runs from history or from the commands panel
  of open tabs; normalise what always differs (hostnames, timestamps, uptime counters,
  byte and packet counters, `!Time:` and `Last configuration change` lines) with built-in
  and per-command ignore rules. Output: the existing unified/side-by-side view, plus a
  plain-text and Markdown export sized for a change ticket. A "same command on all open
  tabs in this group" capture is deliberately out: it is broadcast input under another
  name (see the non-goal above). Runs come only from what was already typed.
- **Command snippets** — saved commands with placeholders, per-folder scoping, send on
  click; optional "startup command" per session.
- **More importers** — mRemoteNG. The shipped OpenSSH config parser can also supply
  GSSAPI/jump-host defaults.
- **Auto-reconnect UX** — backoff + toast on drop, auto-reattach when the session is
  tmux-persistent.
- **Shared read-only session source** — a step before NetBox for teams without it: point
  resesh at a sessions file on a shared folder or in a git checkout, shown as its own
  read-only root (the shape NetBox's source root already plans: deterministic ids, a
  per-user overlay for credentials and colours, "Copy to my sessions"). Reload on change.
  Gives a team one session list without each person maintaining hundreds of devices or
  passing backups around. Build it behind the same `IInventorySource` so NetBox slots in.
- **OpenSSH certificates** — log in with a user certificate (`id_ed25519-cert.pub` next to
  the key, also through the SSH agent once it lands) and trust hosts signed by a certificate
  authority (`@cert-authority` lines from `known_hosts`, or a CA key added in Settings)
  instead of trusting each host key one by one. Teams that run an SSH CA expect both.
  SecureCRT's X.509 host-cert auto-accept is a useful checklist: certificate CN/SAN matches
  the target hostname, current date is within validity, the chain reaches a trusted root in
  the Windows certificate store, and an optional CRL check passes. User certificates come
  from the personal CAPI store or a PKCS#11 provider; “use certificate as raw SSH2 key” is
  on by default, username can come from CN/UPN, and trusted OpenSSH certificates, private
  keys, and Teleport-style cert/key files are separate choices. Expired-certificate warnings
  are dismissible. Check what SSH.NET 2026.0.0 supports for user certificates; host CA
  trust is ours to implement in the host-key check.
- **Console file transfer (modem protocols)** — XMODEM, YMODEM and ZMODEM send and receive on
  serial and telnet tabs (and over SSH for ZMODEM `rz`/`sz`), for ROMMON recovery and image
  pushes over a console cable, with progress on the tab bar (OSC 9;4 path). The built-in
  TFTP server for config backups and firmware loads has shipped; these modem protocols are
  still open.
- **Team rollout: updates and managed settings** — an update check against GitHub releases
  (off by setting, never automatic install) with a note in the title bar, and settings an
  admin can set for every user through the registry (ADMX template for Group Policy and
  Intune): recording folder and file-name pattern, history on or off and retention, the
  risky-command list, update check, and which settings users may change. The MSI already
  installs per machine; this makes it manageable at that scale.
- **Recording for audit** — a file-name pattern (`{session}_{host}_{user}_{yyyy-MM-dd_HHmm}`)
  and a recording folder that can be a shared path, plus "always record" for a folder (like
  identities) so production sessions are recorded without each person turning it on.
  Together with managed settings, a team can enforce where logs go.
- **Per-session color schemes** — extend the settings-override layer + the palettes in
  `terminal.html`; `Session.ColorTag` already exists as the tab accent.
- **Foreground-process title side channel** — tmux-grade `pane_current_command` on plain
  sessions with zero shell cooperation: each tab owns its SSH connection, so an exec
  channel can locate the shell channel's process ($PPID → our sshd child → its child
  holding a tty), then watch `/proc/<shell>/stat` tpgid → `/proc/<tpgid>/comm`. Sees
  nested children (make → cc) and survives fancy prompts; Linux/procfs only, adds polling,
  and assumes one shell per connection. Back pocket unless discovery + stock context data
  prove insufficient.
- **Session agent on current zmx and Ghostty 1.4** — the agent stays on Ghostty 1.3.2 and
  Zig 0.16 (`eng/agent/agent.json` pins them) because our zmx fork predates upstream's Zig
  0.17 port, which came after a breaking IPC change. Rebase the fork onto upstream zmx,
  make reattach use the agent version that started each session (see DECISIONS
  2026-10-28), port `ghostty-vt-formatter.patch` (already done on the local
  `agent-ghostty-1.4` branch), drop the override and raise the revision. Gains: upstream
  zmx fixes, and 1.4's speed and crash fixes in the reattach snapshot.
- **Kitty clipboard paste events (mode 5522)** — on a user paste, a remote program gets
  the clipboard's MIME types and reads the one it wants, so a screenshot could be pasted
  into a TUI over SSH. libghostty-vt 1.4 implements the protocol; we'd install its
  clipboard_read callback, answer only reads carrying the paste's one-time password (every
  other read stays EPERM), save a copy of the Windows clipboard formats at paste time (the
  callback runs on the reader thread with the lock held), and map CF_DIB/HTML Format to
  `image/png`/`text/html`. Wait for users: as of 2026-10 only kitty 0.44.1+ and
  Ghostty 1.4 terminals speak it; Claude Code declined it (anthropics/claude-code#42712),
  and Neovim and tmux don't. Kitty clipboard *writes* already work (text only).

---

## Suggested order

| # | Item | Size | Risk |
|---|------|------|------|
| 1 | **GSSAPI spike** (parallel with anything) | S | **High — do early** |
| 2 | Connectivity (SSH agent; tunnels, jump hosts and proxies shipped) | M | Medium |
| 3 | Program status (OSC 7501) → alerts list | S–M | Low |
| 4 | ~~Telnet & serial consoles (telnet → serial)~~ shipped; real-hardware check of serial left | S–M | Low |
| 5 | GSSAPI productization (path chosen by spike) | M | Depends on spike |
| 6 | NetBox inventory source (read-only root → lenses → config context → console ports) | M–L | Medium |
| 7 | Remote session agent (zmx fork → snapshot and status → upload → app backend) | L | Medium |
| 8 | Tree health (Zabbix + Alertmanager together → counts and filter → NetBox matching) | M | Low |
| 9 | Backlog picks | — | — |

Within connectivity, tunnels, jump hosts and proxies are done; agent auth is what remains.
Telnet/serial rides directly behind connectivity:
it reuses the backend contract as-is, telnet before serial (no new dependency vs. port
enumeration + device-arrival plumbing), and together they close the console-cable objection
cheaply. GSSAPI ships last only because its spike must settle the approach first.
NetBox's first steps (read-only root, lenses, overlays) don't depend on anything above.
Config-context jump hosts can use the shipped jump hosts, and attribute-based identities wait for
Identities. Tree health's first step matches your own sessions and doesn't wait for NetBox;
its lenses and id matching do.
