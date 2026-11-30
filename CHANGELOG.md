# Changelog

All notable changes to **MicaShell** (formerly *Terminal SSH*) are documented in this file.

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
