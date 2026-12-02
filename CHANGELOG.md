# Changelog

All notable changes to **MicaShell** (formerly *Terminal SSH*) are documented in this file.

## 0.8.0 — 2026-12-02

- **Redesigned MicaAlt + WinUI 3 main workspace & refined glass palette**:
  - Upgraded the window backdrop to `MicaKind.BaseAlt` paired with a floating rounded frosted workspace canvas (`#72F8FAFC` translucent alabaster in Light, `#58151B26` smoked obsidian-slate in Dark) so desktop MicaAlt luminance shines through both the workspace canvas and elevated frosted cards while maintaining crisp separation and full `HighContrast` system resource support.
  - Restored title-bar `SSH` and live AES-256-GCM `Encrypted / Master key` status badges, added a compact Fluent segmented `Overview / Terminals` switcher with a live session count badge, and refined sidebar host rows with per-host color-coded Fluent avatars, live session indicators, and direct 1-click actions.
  - Replaced the flat Overview banner and monochrome table with a luminous **Selected Host Spotlight** card (frosted glass gradient sheen, inset Fluent accent pill, copyable monospace address, responsive Connect/Edit/Delete actions, and a recessed semantic metadata footer strip), a responsive **Saved Hosts** Fluent card grid (`UniformGridLayout`) with active-selection border sync and click-to-select, and an interactive 3-card **Sessions / Credential vault / Workspace profile** bento strip.
  - Curated a cohesive Mica gem host-accent palette (Sky, Indigo, Jade, Violet, Teal, Amber), styled header **New connection** as a translucent brand-tinted button so Spotlight **Connect** stays the single clear primary CTA, and fixed dark-mode idle status pill text contrast.

## 0.7.0 — 2026-12-02

- Overview puts the selected host's connection actions and copyable `user@host:port` address above the saved-host list. Connection settings appear together in the host details. A compact summary below the list shows sessions, vault protection and the workspace profile. Selecting a sidebar host with an open terminal takes you back to its tab.
- Connection actions move below the host details in narrow windows. Clearing a search with no matches restores the previously selected host.
- The sidebar, Overview and Settings share the standard Windows 11 Mica backdrop. Neutral surfaces follow the system theme. Primary actions and selection indicators use the Windows accent color. Settings fields have subtle translucent fills and native keyboard focus indicators.
- Starting a connection now reads the host and its credentials together. An out-of-date host selection is rejected, and clearing or changing saved credentials during a handshake prevents an older connection from writing them back. Importing an encrypted OpenSSH key without saving its passphrase now prompts for that passphrase on the first connection.
- Shell connections to hosts with a trusted fingerprint skip the extra key-discovery handshake. Changes to the host key still block the connection. Recoverable WebView2 helper failures leave the SSH session running.
- SFTP restores the displayed directory after unsuccessful navigation. Uploads check the destination directly and keep track of staging files left by interrupted transfers for cleanup on reconnection to the same verified host and account.
- The workspace upgrades validated legacy plaintext host and credential files on load. Migration reports a missing vault key before activating the destination, and offers a retry once the matching key is restored.

## 0.6.0 — 2026-12-01

- Committed host profiles and saved credentials through one recoverable encrypted transaction for create/edit, delete and successful authentication correction. Rejected stale profile edits, reloaded authoritative state after failures, and disabled mutations with Retry when recovery remains blocked. Published transactions recover forward before further operations.
- Refused legacy migration while `.vault-rotation` or `.profile-transaction` is pending, preserving the source and destination until the old workspace completes recovery.
- Added SSH-to-xterm flow control: writes use chunks of at most 64 KiB and wait for parsing callbacks to acknowledge consumption. Renderer errors and 30-second acknowledgement timeouts fail explicitly instead of silently discarding output.
- Fixed private-key source switching: typing or browsing a file path replaces the previous imported-key source, re-importing clears the path, and cancel leaves saved credentials unchanged. Existing saved passphrases retain their blank-to-keep behavior.
- Applied the latest PTY dimensions after handshake, including resize events while connecting or reconnecting.
- Kept canceled-upload cleanup records across SFTP service replacement within the owning terminal, scoped by host, port, username and verified host-key fingerprint. Cleanup removes only recorded staging paths.
- Added symbolic-link types and resolved target states to SFTP: directory navigation and regular-file download follow resolved targets; rename/delete preserve the link operation, and upload refuses link destinations. Added protocol-level link fixtures and service-replacement cleanup regressions.
- Unified Overview and sidebar session-state reduction so Connecting, Reconnecting and Failed are no longer displayed as Disconnected; connected sessions take precedence when several tabs belong to the same host.

- Removed the redundant terminal toolbar overflow button beside Server, its duplicate menu handlers/state, and unused copy/selection bridge commands. Direct session buttons, tab menus, native right-click actions and keyboard shortcuts remain available.
- Restyled Overview statistics, host cards, authentication/keepalive/tmux labels and actions with translucent semantic sky/indigo/violet/neutral fills, subtle borders and coordinated hover/pressed states instead of white button blocks.

- Unified light workspace materials across the toolbar, SFTP, inspector, cards and tab headers using subtle neutral translucent layers instead of stacked opaque whites.
- Versioned the terminal WebView origin by shipped asset content, preventing older terminal scripts/styles from being reused from the fixed-origin cache. Diagnostic logging identifies the executable and loaded frontend revision.
- Reset background and inverse-video attributes before application status lines so a remote TUI cannot leave colored blocks behind after a failure or disconnect.

- Removed local CMD, PowerShell and WSL support, including the sidebar, tab picker and “Open a local terminal” Overview entry.
- Moved font-family selection to **Appearance → Interface font** for native GUI text, menus and dialogs. System Default remains the GUI default, with Noto Sans SC as an alternative. SSH text retains its fixed monospace stack and independent size setting; obsolete terminal font-family preferences are ignored.
- Integrated the light SSH terminal with Mica using transparent WebView/xterm and its WinUI composition bridge to reveal the window Mica material. Terminal themes now follow inherited native theme changes reliably.
- Retained authentication recovery, configuration protection and terminal lifecycle fixes from the review below.

## Earlier 0.5.0 development review — 2026-11-30

- Fixed native font dropdown commits being interrupted by synchronous settings disabling; apply hidden-terminal font changes after the terminal becomes visible and remeasure before fitting. Added optional font preference/render diagnostics and actual platform-font inspection in native tests.
- Refined the light terminal to neutral low-saturation gray (`#E7E8EA`) with matching selection and native fallback colors.
- Reconnect after authentication or private-key errors now offers an editable credential dialog and retries in the same terminal tab; cancel keeps the failed tab, ordinary network reconnects reuse the existing credentials, and optional credential updates are saved only after a successful connection.
- Added terminal font choices for System Default and Noto Sans SC while preserving the existing Consolas default and font size.
- Replaced the near-white light terminal canvas with a muted sage-gray palette, synchronized native/WebView backgrounds, and theme-aware status text.
- Made vault key rotation recoverable after interrupted file replacement, serialized sensitive reads/writes with rotation, and invalidated stale keys across vault instances.
- Fixed repeated master-password prompts, prevented settings edits from being lost during saves, and surfaced damaged credential-store errors without replacing the original file.
- Added workspace loading error/retry behavior, canceled pending connection creation during shutdown, and discarded delayed clipboard input after reconnect or leaving its terminal.
- Applied system HighContrast resources to programmatic workspace palettes and used desktop-compatible color-change notifications with activation fallback.
- Serialized terminal parser reset with pending output, including unfinished control sequences from a disconnected session; corrected two cross-context JavaScript test assertions.
- Preserved SFTP overwrite permissions and bounded temporary filenames so valid long names remain transferable.
- Staged publishes before replacing existing outputs, preserved portable profiles, and added isolated failure/rollback regressions. Previous outputs and other user files are retained for manual review.
- Added [REVIEW.md](REVIEW.md) with the review scope, evidence, limits, and follow-up priorities.

## 0.5.0 — 2026-11-29

### Added
- **Brand Identity — MicaShell + M1 Stacked Mica Layers Logo**:
  - Rebranded the application to **MicaShell** (`x64\Debug\MicaShell.exe` and `x64\Release\MicaShell.exe`), updating title bar, Overview hero, Settings/About branding, system tray tooltip, single-instance lock/pipe identifiers, and documentation.
  - Designed and shipped the new transparent-background vector **M1 Stacked Mica Layers** icon (`Assets/logo.svg`, `Assets/logo.png`, multi-resolution `Assets/icon.ico` 16–256 px) depicting three staggered translucent frosted mica glass sheets (indigo-violet, sky-cyan, smoked obsidian-navy) with a pure-white `>` chevron and glowing emerald `_` cursor.
  - Updated `Assets/Generate-Icons.ps1` to rasterize `logo.svg` cleanly via headless Edge with alpha-channel verification and bicubic multi-size ICO packing.
  - Moved default user data root to `%LOCALAPPDATA%\MicaShell` with automatic, atomic, read-only-source migration from prior `%LOCALAPPDATA%\TerminalSsh` profiles (preserving DPAPI and Master-Password-encrypted vaults, saved credentials, connections, known hosts, and preferences intact).
- **Encrypted Configuration & Secret Vault (`AES-256-GCM`)**:
  - Automatically encrypts `connections.json` (hostnames, ports, usernames, SSH key paths, tmux metadata), `known-hosts.json`, and opt-in saved secrets (`credentials.vault`) on disk with authenticated **AES-256-GCM** and context-bound AAD. Existing plaintext config files upgrade transparently on first load.
  - Default zero-friction protection wraps the random 256-bit vault key with Windows **DPAPI (`CurrentUser`)** + random entropy.
  - Optional **Master Password** protection in **Settings → Storage & data** derives a Key Encryption Key via **PBKDF2-HMAC-SHA256 (600,000 iterations)** and rotates to a fresh 256-bit DEK, preventing even other programs running under the same Windows user account from decrypting config files without unlocking.
  - Opt-in encrypted storage for SSH **passwords**, **private key passphrases**, and **imported SSH private key contents** directly in New/Edit Connection and the Connect prompt, with 1-click connect when saved and one-click secret purge in Settings.
- **Multi-host quick entry points**:
  - Tab bar `+` button now opens a native WinUI 3 host picker listing all saved servers (with live connected status), **New connection…**, and **Workspace overview**, instead of silently reopening the previously selected host.
  - Every sidebar host row displays live connection badges and direct 1-click inline actions (**Connect** for idle hosts; **Open another terminal** and **Disconnect** for active hosts; **Reconnect** and **Close tab** for stopped tabs).
  - Selecting an unconnected host while terminal tabs are open reveals a contextual quick-connect card at the bottom of the sidebar.
  - Added **Overview / Terminals** switcher in the sidebar and a **Quick launch** host card grid on the Overview dashboard so you can view or launch any saved host without closing active sessions.
  - Added a title-bar sidebar toggle button to collapse or expand the host sidebar for wider terminal layouts.
  - Added **Connect** to the sidebar host context menu and **Reconnect / Disconnect / Close tab** to the session tab context menu.
- **Surfaced session lifecycle controls**:
  - Promoted **Reconnect**, **Disconnect**, and **Close** directly onto the session toolbar alongside a live status pill, eliminating the need to open the `...` overflow menu. When disconnected or faulted, **Reconnect** automatically elevates to an accent primary button.
- **Unified `x64` build directory layout**:
  - Standardized all x64 build and publish outputs under the repository root `x64\` directory (`x64\Debug\MicaShell.exe` and `x64\Release\MicaShell.exe`).

### Changed
- **MicaAlt + WinUI 3 UI/UX refinement**:
  - Upgraded the window backdrop from `MicaKind.Base` to `MicaKind.BaseAlt` for stronger multi-pane depth behind the title bar, sidebar, and tab strip.
  - Refined dark, light, and high-contrast theme resources (`Themes/WorkspaceResources.xaml`) with higher-translucency MicaAlt glass layers, per-host color-coded Fluent avatars, multi-tone semantic status/auth/vault/tmux badges, distinct Sky (`Files`) vs Violet (`Server`) active toolbar toggles, color-coded Server Monitor telemetry bars (with dynamic load-threshold colors), and a rich pill-based session status bar.
  - Upgraded multi-VPS top tabs with live status dots, active/inactive typography hierarchy, a mint active underline indicator, subtle tab-switch fade/slide transitions, and a themed backdrop behind WebView2 to eliminate switching flicker.
  - Redesigned the **Settings** view to match the workspace's MicaAlt 2-column layout: moved Back to a native transparent title-bar button (`←`) with a `· Settings` breadcrumb, symmetrically centered content with viewport-constrained card widths (`HorizontalScrollMode = Disabled`), and wrapped long storage paths in monospace boxes to prevent uneven whitespace and right-edge clipping.
  - Removed the redundant outer window footer bar and collapsed the hidden `InfoBar` top spacing, giving more vertical space to the terminal.
  - Styled the **Server** monitor into translucent rounded WinUI 3 metric cards with a subtle area fill under the CPU history sparkline, and added a centered pill grabber on the SFTP resize divider.

### Fixed
- **Terminal right-click context menu & clipboard shortcuts**:
  - Replaced suppressed right-click behavior (`rightClickSelectsWord: true` + blank `preventDefault`) with a focused native WinUI 3 terminal context menu at the cursor offering **Copy**, **Paste**, **Select all**, and **Clear terminal**, preserving existing text selections on right-click and restoring keyboard focus cleanly after closing.
  - Added `Ctrl+Insert` (copy selection) and `Shift+Insert` (paste) alongside `Ctrl+C`/`Ctrl+V` and `Ctrl+Shift+C/V`.
- **Overview UI/UX upgrade & sidebar selection sync**:
  - Redesigned the Overview dashboard with a host-accented **Selected Host Spotlight** card (live connection status pill, monospace endpoint with 1-click copy, semantic auth/vault/keepalive/tmux chips, and contextual Connect/Open terminal/Edit/Delete controls), an interactive 3-column live **Hosts & sessions / Encrypted vault / Workspace profile** status strip, empty-state onboarding, and cleaner Quick launch cards.
  - Clicking an unconnected host in the sidebar while another VPS is connected switches the main pane to **Overview** displaying that host's spotlight card (with the background-session return banner at top), instead of remaining on another server's terminal. Clicking a connected host jumps directly back to its live terminal tab, and switching top tabs keeps sidebar selection in sync.
- **Window minimize vs. close-to-tray behavior**:
  - Fixed clicking the title-bar minimize button (`-`) hiding the window into the system tray when tray mode is enabled; minimize (`-`) now always minimizes normally to the Windows taskbar (pausing background server-monitor polling while keeping SSH alive), while the close button (`×`) hides to the system tray when **Close to system tray** is enabled.
- **Keyboard focus lost after switching between multiple VPS tabs**:
  - Updated `TerminalPane.FocusTerminal()` to transfer native WinUI 3 keyboard focus to `WebView2` (`_web.Focus(FocusState.Programmatic)`) in addition to focusing xterm's `.xterm-helper-textarea`, with post-layout and `TabView` pointer-release focus handoff (guarded so modal dialogs keep focus). Users can now type immediately after switching tabs without clicking inside the terminal first.
- **Terminal bottom/right viewport clipping**:
  - Moved outer terminal padding from `#terminal` to `body` (`#terminal` now has `padding: 0`) so `xterm-addon-fit` calculates exact rows and columns without over-allocating 1–2 clipped rows at the bottom edge.
  - Added a fractional-DPI subpixel overflow guard in `terminal.js`, `window` resize re-fitting, and re-fitting after terminal reset.
  - Overrode `.xterm-viewport` background color to match `--terminal-background`, preventing a stray dark strip below `.xterm-screen` in light and dark modes.
  - Improved `tools/verify-publish.ps1` window detection to locate `WinUIDesktopWin32WindowClass` reliably even when Windows IME overlay windows are present.

---

## 0.4.0 — 2026-11-29

### Added
- Unified **Minimize or close to tray** preference (migrating legacy minimize/close flags) with exit confirmation reserved for actually quitting the application.
- Optional **Diagnostic logging** toggle in **Storage & data** (disabled by default; turning it off stops writes while preserving prior logs).
- Short localized **Edit** and **Delete** context-menu actions on both sidebar host rows and session tabs, accurately targeting the clicked item without changing selection.
- Native WinUI 3 **Server** inspector with automatic 3-second visible-only polling, CPU history graph, explicit **Not configured** state for zero swap, and state/history preservation when opening Settings.
- Consistent 20px vector icon set (`SettingsIcon`) across Settings navigation and cards.

### Changed
- Removed all app-level keyboard accelerators so terminal keys (`Ctrl+C` copy-or-interrupt, `Ctrl+V` paste, `Ctrl+Shift+C/V`, `Tab`, arrows) pass cleanly to the shell.
- Window size is remembered automatically without a separate settings toggle.
- Replaced persistent save success banners in Settings with a subtle transient status label.

---

## 0.3.0 — Initial Repository Commit

- Native Windows 11 WinUI 3 + Mica SSH workspace targeting .NET 10 and Windows App SDK 2.2.0.
- Multi-tabbed xterm.js terminal hosted in locked-down WebView2 with UTF-8, ANSI, alternate screen, mouse reporting, and bracketed paste.
- Password and OpenSSH/PEM private-key authentication (including encrypted keys), SHA-256 host-key trust verification, configurable keepalive, bounded exponential reconnect, and optional remote `tmux` attachment.
- Integrated SFTP remote file dock (browse, upload, download, mkdir, rename, delete, overwrite confirmation, cancellable transfers) and read-only Linux server monitor.
- Separate local storage roots for config, WebView2 cache, and logs, with `--profile`, `--data-dir`, portable mode (`portable.flag`), single-instance activation, and English / Simplified Chinese localization.
