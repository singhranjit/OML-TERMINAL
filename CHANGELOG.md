# Changelog

All notable changes to OML Terminal. Downloads: [omllabs.com/downloads](https://omllabs.com/downloads.html).

## OML-Terminal-WEB 0.3.0 - 2026-12-06

- New: import sessions from SecureCRT, MobaXterm, PuTTY, SuperPuTTY, mRemoteNG, OpenSSH config, .rdp, CSV and zip
  files, with a preview and folders kept.
- New: it answers on your network by default, over HTTPS for other computers; `--local-only` turns that off.
- New: File Servers page with SFTP/SCP, FTP and TFTP, a shared folder, device commands and an activity log.
- New: TLS and HTTP checks, RADIUS test, NTP check, Wake-on-LAN and an SNMP trap receiver.
- Fixed: TFTP receives never timed out; the shared-folder path check ignored case on Linux; SecureCRT serial speeds were
  read as decimal instead of hex.
- [Guide](https://omllabs.com/docs.html#terminal-web) and [download](https://omllabs.com/downloads.html#terminal-web).

## Unreleased (desktop app)

- Changed: theme colors follow the new logo on Windows and Linux. The sky-blue accent is now the logo's Core Blue; the light
  theme uses the logo's darker orange and blue on near-white, with graphite terminals.
- New (core): the same session import, SFTP/SCP server, FTP and TFTP hardening and network tools as OML-Terminal-WEB 0.3.0.
- New: File menu entries "From Other Programs (files)" and "(folder)" on Linux and macOS. The Windows screen has the same
  entries but has not been built or tried yet.

## OML-Terminal-WEB 0.2.2 - 2026-12-05

- Changed: the new OML Labs logo (browser tab, sign-in page and header). The program itself is unchanged from 0.2.1.
- [Download](https://omllabs.com/downloads.html#terminal-web).

## 1.1.5 - 2026-12-05

- Changed: the new OML Labs logo for the app icon, the in-app logo and the Linux icons.
- Linux packages move from 1.1.0 to 1.1.5, the same number as the Windows installer.
- Fixed (core): a local shell on Windows showed nothing when the host program's own output was redirected.

## OML-Terminal-WEB 0.2.1 - 2026-12-05

- Changed: OML-Terminal-WEB now has its own licence, free to use including at work. The package holds the licence and
  the notices for the open-source components inside. The program itself is unchanged from 0.2.0.

## OML-Terminal-WEB 0.2.0 - 2026-12-05

- New: session folders with drag and drop; firewall rule review for FortiGate and for cloud Terraform output; results
  as PDF, Excel and CSV.
- New: two-factor sign-in, audit log with session replay, time-limited guest access links, read-only live sharing, sync
  of pins, notes, snippets and workspaces, reachability alerts, configuration score, topology to sessions.
- Fixed: open terminals end when their account is deleted or changed; a folder can no longer be moved into itself; the
  data folder is readable by its owner only on Linux.
- [Guide](https://omllabs.com/docs.html#terminal-web) and [download](https://omllabs.com/downloads.html#terminal-web).

## OML-Terminal-WEB 0.1.0 - 2026-12-04

- New: **OML-Terminal-WEB**, a self-hosted browser version of OML Terminal (Windows or Linux). Multi-user sign-in,
  SSH / Telnet / serial / VNC / RDP (via guacd), SFTP with a text editor, split view, multi-exec, macros, OML Labs links,
  and the network toolkit. Download from [omllabs.com/downloads](https://omllabs.com/downloads.html).
- Fixed (core): a local shell on Windows showed nothing when the host program's own output was redirected.

## 1.1.4 - 2026-11-29

### Added
- **Quick connect bar** in the toolbar, always visible: type `user@host`, `ssh admin@10.0.0.1:22` or `telnet sw1 23` and press Enter (Ctrl+Alt+Q focuses it).
- **Duplicate Tab** (Session menu, Ctrl+Shift+K): opens another tab for the same saved session.
- **Full Screen** (View menu, F11).
- **Recover previous sessions** button on the Home page: reopens the sessions that were open when you last closed the app (shown when automatic restore is off).
- **Detected serial ports:** COM ports Windows has (for example a USB console cable) are listed at the end of the sidebar, ready to open.
- **Compact Session List** (View menu): one line per session, like MobaXterm; hover for the host.

## 1.1.3 - 2026-11-28

### Added
- **Light theme and "Match Windows"** (Settings > Appearance, applied instantly). The terminal and code/output panes stay dark in both themes.
- **Clear empty states:** Port Query, Scheduled Backups, Change Guard, Global Search, Config Backup, Scripts and Host Monitor now say what to do next instead of showing a blank table.
- **Compact toolbar** (View > Compact Toolbar): icons only, for small laptop screens.

### Changed
- **Dark theme is now true black** with neutral gray panels instead of blue-tinted navy; the orange and sky accents are unchanged.

### Fixed
- **Sidebar sessions and folders sometimes appeared blank** (rows with a chevron but no name), most often with a large session list such as an import from MobaXterm. Each sidebar row is now built fresh for the row container that shows it, instead of one element being handed between recycled containers.

## 1.1.2 - 2026-11-28

### Fixed
- **Layout and rendering on small windows (Windows):** tool tabs now keep their designed layout and scroll when the window is smaller than that, instead of fields overlapping, columns collapsing and buttons running off the edge.
- The X-server button no longer overlaps the window buttons on narrow windows.
- The sidebar defaults to about 30% of the window (210-290 px) and its labels no longer clip at the minimum width.
- **OML Labs connections:** running nodes whose console type is `html5` (the platform's default for routers and switches, such as Cisco IOSv) were shown as "N/A" and could not be connected. They now open as a telnet console on the lab's `telnet_port`, the externally reachable port; the app previously dialled the internal `console_port`, which is refused from outside.
- **OML Labs links:** a lab link opened from the browser or the command line pre-filled the dialog but left the buttons disabled until you retyped the link. It now validates as soon as the dialog opens.

### Changed
- **Simpler toolbar:** the ~17 individual tool icons are now three grouped dropdowns (Network, Security, Toolkit). The toolbar no longer runs off the right edge of the window, which had left some tools unreachable from it; every tool is still in the Tools menu, the sidebar and Ctrl+K.
- **Simpler Home page:** Quick connect, Recent sessions and the OML lab card come first; the toolkit is a compact grid at the bottom (hover a tile for its description).

## 1.1.1 - 2026-11-22

### Changed
- **Responsive layout (Windows):** OML Terminal now works on laptops and small or scaled displays, not just 1920x1080.
  - The window opens sized to your screen (at most ~92% of the work area), centred, with a sensible minimum size.
  - The session sidebar has a draggable divider, like MobaXterm and SecureCRT. Drag to resize; double-click the divider
    or press Ctrl+B (View > Show / Hide Sidebar) to hide or show it. Width and state are remembered.
  - Tool tabs (Host Monitor, Packet Analyzer, Password Manager, Topology, Visual Trace and others) shrink their side
    panels on narrow windows instead of running off-screen; the Home page and New Session dialog scale to fit.

## 1.1.0 - 2026-10-13

### Added
- **Voice Assistant** (Windows and Linux) - replaces Voice Command. Talk naturally, in any language and accent, and the task
  gets done on the device in front of you.
  - **Understands what you mean**, not just literal commands: "why is port 2 down?", "bring up port 3 and put it in
    VLAN 20", "open the core switch", "trace to 8.8.8.8", "undo that". It reads the screen to know the device type,
    prompt and configuration mode, and remembers the conversation for follow-ups.
  - **Hears any language:** Whisper speech recognition (99 languages, auto-detected - or pick yours for strong accents).
    Misheard words are corrected from what's on screen.
  - **Does the work in your tab:** commands are typed into the terminal you're watching, `--More--` pages are paged
    through, questions are answered from the real output, and a command the device rejects is corrected once.
  - **Anticipates:** enters and leaves configuration mode itself, and when an answer shows a problem it offers the fix
    ("Shall I bring it up?") - say yes and it's done.
  - **Safe by design:** read-only commands run at once; changes wait for a spoken yes (in any language) or a click;
    reload, erase and similar always need a click. Every request and command is written to an audit log
    (`voice-logs`).
  - **Offline:** speech and the built-in language model (Qwen3 4B, downloaded once, ~2.5 GB) run on your computer.
    Or point it at your own OpenAI-compatible server (LM Studio, Ollama, vLLM, or a cloud API).
  - Replies can be spoken aloud; hands-free mode keeps listening. Session menu > Voice Assistant (Ctrl+Shift+V on
    Windows, Ctrl+Shift+A on Linux); Ctrl+Shift+Space to talk.

### Changed
- Installers carry only their own platform's native libraries (smaller downloads).

## 1.0.0 - 2026-10-12

### Added
- **Update check (opt-in):** a "new version available" banner, from one small request to omllabs.com at most once a day.
  It sends nothing about you or your devices. You can also run Help → Check for Updates, and skip a version you don't want.
- **Welcome tour** on first launch, with the update opt-in and one-click import from PuTTY or MobaXterm when there are no sessions yet.
  Reopen it any time from Help → Welcome Tour.
- **Help menu:** User Guide, What's New (this file) and Check for Updates.
- **New Linux app:** a native desktop app built on the same core as the Windows app, replacing the old Linux build.
  macOS is next.
  - **Terminal:** saved sessions with folders and search; SSH, Telnet, serial and local shell tabs (bash, zsh, fish, pwsh in
    a real pseudo-terminal); find in scrollback; zoom; session logging; split view with synchronized typing; macros; a
    multi-execution bar; troubleshooting workflows; keyword highlighting.
  - **SSH extras:** an SFTP browser (browse, upload, download, edit, rename, delete) and SSH tunnels (local, remote, SOCKS).
  - **Every tool from the Windows app**, including Visual Trace and WireWalk, Ping Monitor, MRTG graphs, Topology Mapper,
    Wi-Fi Analyzer (using `iw`/NetworkManager), Packet Capture and Analyzer (libpcap/tshark), config backups, Change Guard,
    the firewall builders and migration, Password Manager, the network services and the AI Copilot.
  - **Import and export:** sessions from PuTTY, MobaXterm, SecureCRT, CSV/JSON; export sessions, a shareable config and workflows.
  - **Packages:** a `.deb` (installs to `/opt/oml-terminal` and grants the raw-socket and capture capabilities, so traceroute,
    ping monitoring and live capture work without root) and an AppImage (falls back to the system `ping` for traceroute).

### Security
- **Session passwords are never stored in plain text.** Without a master password, session passwords, enable passwords,
  key passphrases and jump-host passwords were written to `sessions.json` as plain text. They're now encrypted for your
  user account on this computer (Windows DPAPI; on Linux/macOS a key file readable only by you). Existing files are
  encrypted on the next save. Note: an older version can't read the encrypted passwords if you downgrade.
  An export you choose to include passwords in is still written in plain text, so it can be imported on another computer.

### Fixed
- **FTP server:** a passive port range entered high-to-low (e.g. 50100-50000) offered no ports at all; it now works either way.

### Changed
- **About** shows the version, every tool, the project links and where your data is stored.

## 0.3.8 - 2026-10-09

### Added
- **WireWalk:** the hop-by-hop device path in Visual Trace now has its own name and tab.

### Fixed
- **Damaged data files are kept.** If sessions, settings, the password vault, known hosts, the ping list or MRTG data can't be read,
  the file is saved as `<name>.unreadable-<time>` before the app starts fresh. Previously the next save overwrote it.
  Session profiles dropped as invalid on load are kept the same way.
- **Tool tabs keep their state** when you switch away and back. Previously the start device, capture adapter, a replayed Wi-Fi scan
  and a half-edited password entry were reset.
- **An unexpected error in a tool no longer closes the app**, which used to take every open session with it.
  The error is logged to `crash.log` and shown in a banner.
- **Ping Monitor scales:** ICMP probes are asynchronous. With 300 unreachable hosts the app now uses 3 pool threads instead of about 300.
- **Packet Analyzer:**
  - packets use 57% less memory (the detail tree is built when you open a packet)
  - very large capture files are read up to 512 MB instead of being loaded whole
  - connections rejected with ICMP "unreachable" are reported as rejected by that device, not as "no answer"
- **Display filters:** a bare text field (`tls.sni`, `http.host`, `dns.qry.name`) now means "present".
- **MRTG:** two polls of one slow device no longer overlap, and a removed device stays removed.
- **Visual Trace** picks up new config backups while its tab is open.
- **Process handles** are now released after launching Wireshark or Explorer.

## 0.3.7 - 2026-10-08

### Added
- **Visual Trace:** a continuous traceroute (MTR-style) drawn as a path.
  - Per-hop loss, latency and jitter, with hop latency from Windows' own ICMP timing.
  - A plain-English verdict that tells real loss from ICMP rate limiting, and spots latency jumps, loops and route changes.
  - Call quality as a MOS score.
  - Hop owners from your backups and sessions, plus AS numbers and names for public hops.
- **Device path (WireWalk):**
  - hop by hop over SSH through routing tables and CDP/LLDP, following every equal-cost path
  - interface load, errors and drops at every hop
  - ARP and MAC tables down to the host's switch port
- **Multicast trace:** an RPF walk (RPF, (S,G)/(*,G) state, counters, PIM, IGMP) and the router's own `mtrace`.
- **Ping Monitor:** many hosts at once with latency, loss, jitter and MOS tiles, an outage log and CSV export.
- **Traffic Graphs (MRTG):**
  - SNMP v1/v2c/v3, with MD5/SHA-1/SHA-2 authentication and DES/AES-128/192/256 privacy
  - live, daily, weekly, monthly and yearly graphs
  - 95th percentile, alerts and background polling
- **Packet Analyzer:** capture with Npcap (or a raw socket), open pcap and pcapng files, Wireshark-style display filters,
  and a Problems panel (duplicate IPs, refused or unanswered connections, retransmissions, DNS/DHCP failures, ICMP errors, STP changes).
- **Wi-Fi Analyzer:** nearby networks, channel planning for 2.4, 5 and 6 GHz, a roaming log, and floor-plan site surveys with heatmaps.
- A documented README with screenshots, and a sample capture in `docs/samples`.

### Fixed
- The Wi-Fi Analyzer crashed when opened.
- Device commands now return as soon as the prompt reappears, which makes Topology, Backup and Change Guard much faster.

## 0.3.6 - 2026-10-08

### Added
- **SSH host key checking:** trust on first use, with a clear warning if a device's key changes, and a "Forget saved host key" command.

### Fixed
- Global Search can read files that are still open for writing, and ranks results by relevance.
- Topology Mapper marks devices as stopped when a crawl is cancelled, and no longer redraws while you drag a node.
- Config Backup rejects "invalid command" output instead of saving it over your history.
- ASA parser: network groups after the source, and object-group services in the protocol position.
- Route table parser handles `O*E2` routes.
- Host Monitor columns widened.

## 0.3.5 - 2026-10

### Added
- **Topology Mapper:** discover the network from one device over CDP/LLDP and draw a live, clickable map.
- **Change Guard:** pre/post change snapshots compared in plain English.
- **Global Search:** find an IP, subnet, MAC or text across every backup, log, capture and session (Ctrl+Shift+G).
- **Structured Output:** turn `show` command output into a sortable, filterable table.

## 0.3.4 - 2026-09-29

### Fixed
- Config Migration output was hidden behind long review lists.

## 0.3.3 and earlier - September 2026

The first public releases:
- **Connections:** SSH (built-in, OpenSSH or PuTTY), Telnet, Serial, RDP, VNC, SFTP and local shells.
- **Working in the terminal:** split view, MultiExec, tunnels, X11 forwarding, macros and voice commands.
- **Sessions:** a password manager, and importers from PuTTY, MobaXterm and SecureCRT.
- **Toolkit:** Port Query, Local Ports, Ping/Trace/Sweep, DNS, Subnet Calculator, Packet Capture on devices, Host Monitor,
  Firewall Object and Policy Builders, Config Migration, Config Backup and Scheduled Backups, CLI Guide, Network Services
  and the AI Copilot.
