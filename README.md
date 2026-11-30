# MicaShell

A native Windows 11 encrypted SSH workspace built with **WinUI 3 and MicaAlt**: saved hosts with live connection controls on the left, tabbed terminals in the center, an automatically populated SFTP dock below, and a card-based live server inspector on the right.

**English is the default language.** English and Simplified Chinese are supported in **Settings** (applied on next launch without interrupting active sessions). For version-by-version release notes, see [CHANGELOG.md](CHANGELOG.md).

## Build and Run

Requirements: Windows 11 x64, Visual Studio 2026 (or Build Tools) with Windows app development tools, .NET SDK 10.0.403+, and Microsoft Edge WebView2 Runtime (preinstalled on Windows 11). Open `TerminalSsh.slnx` in Visual Studio and select **TerminalSsh.App** (`x64`).

All `x64` outputs are placed directly under the root `x64\` directory:

```powershell
# Local Debug build -> x64\Debug\MicaShell.exe
.\build.ps1 -Configuration Debug -Launch

# Self-contained Release publish -> x64\Release\MicaShell.exe
.\build.ps1 -Publish
# Run x64\Release\MicaShell.exe
```

Keep the published `x64\Release\` directory intact when copying or moving it. WebView2 Runtime is a system prerequisite and is not bundled. Terminal JavaScript and CSS assets are bundled locally with zero CDN requests at runtime.

## Key Features

- **Multi-host Management & Fast Switching**: Save hosts, groups, custom ports, and authentication preferences locally. Launch additional servers anytime via each sidebar row's inline **Connect / New terminal / Disconnect / Reconnect / Close** buttons, the sidebar contextual quick-connect card, the tab bar **`+` host picker**, or the **Overview** quick-launch dashboard.
- **Encrypted Config & Credential Vault (`AES-256-GCM`)**: All sensitive files in `config\` (`connections.json` with hosts, usernames, and SSH key paths; `known-hosts.json`; and optional `credentials.vault` for saved passwords, key passphrases, or imported SSH private keys) are encrypted on disk with authenticated AES-256-GCM. By default the 256-bit vault key is protected by Windows DPAPI (`CurrentUser`); enable a **Master Password** in **Settings → Storage & data** (PBKDF2-HMAC-SHA256, 600,000 iterations + DEK rotation) to prevent even other local apps running under your Windows account from decrypting your config.
- **Native WinUI 3 + MicaAlt Workspace**: Layered translucent `MicaKind.BaseAlt` window chrome, per-host accent badges, multi-tone semantic status pills and session status bar, distinct Sky (`Files`) vs Violet (`Server`) toggles, color-coded live telemetry bars, collapsible sidebar, Overview/Terminals switcher, and refined dark/light/system themes.
- **Tabbed xterm.js Terminal**: UTF-8, ANSI, alternate screen, mouse reporting, accurate `FitAddon` viewport sizing without bottom clipping, automatic keyboard focus handoff across tabs, and terminal-native clipboard keys (`Ctrl+C` copies selection or sends interrupt; `Ctrl+V` pastes; `Ctrl+Shift+C/V` always copy/paste). No app-level keyboard shortcuts hijack shell keys.
- **One-Click Session Lifecycle**: Live status pill plus top-level **Reconnect**, **Disconnect**, and **Close** controls directly on every session toolbar, sidebar row, and tab context menu.
- **SSH Security & Reliability**: Password or OpenSSH/PEM private key authentication (including encrypted keys), SHA-256 host-key fingerprint verification shared across shell/SFTP/monitor channels, rejection of changed host keys, configurable keepalive (default 20s), bounded automatic reconnect, and optional `tmux new-session -A` persistence.
- **Integrated SFTP File Dock**: Automatically opens the remote home directory after SSH connects. Supports browsing, single-file upload/download, mkdir, rename, delete (empty directories only), overwrite confirmation, cancellable transfers, and draggable panel resizing.
- **Live Linux Server Inspector**: Automatically polls every 3 seconds while visible (independent of SFTP) and displays hostname, OS/kernel, CPU usage + history sparkline, memory, swap (distinguishing unconfigured zero swap), root disk, network receive/send rates, uptime, and load average in WinUI 3 metric cards. Pauses cleanly when hidden or viewing Settings/Overview without losing its snapshot or history.
- **Windows 11 Settings & System Tray**: Categorized Settings (**General**, **Appearance**, **Terminal**, **Connection defaults**, **Storage & data**, **About**), unified **Minimize or close to tray** toggle, optional diagnostic logging, and automatic window size persistence.

## Connection Reliability & Scope

- SSH keepalives help prevent idle timeouts on middleboxes, but cannot prevent VPNs, proxies, firewalls, or network switches from resetting connections. Manual reconnect is always one click away.
- Reconnecting establishes a new SSH session and resets terminal parser modes so stale full-screen/mouse states never leak. Remote process survival across disconnects requires a server-side multiplexer such as `tmux`.
- Current scope does not include jump hosts, proxy chains, SSH agent forwarding, port forwarding, recursive directory transfer, drag-and-drop transfer, or a built-in remote text editor.

## Local Data Isolation & Automatic Migration

Configuration, WebView2 cache, and optional diagnostic logs are stored separately per profile. Existing **`%LOCALAPPDATA%\TerminalSsh`** profiles (including AES-256-GCM encrypted connections, saved credentials, and Master Password vaults) migrate automatically on first launch of **MicaShell** without modifying the original backup folder.

| Mode | Active workspace root |
| --- | --- |
| Release, default | `%LOCALAPPDATA%\MicaShell\profiles\default` |
| Debug, default | `%LOCALAPPDATA%\MicaShell\Development\profiles\default` |
| Portable Release | `<exe directory>\Data\profiles\default` |
| Custom Release | `<data-dir>\profiles\<profile>` |

```powershell
# Launch an independent workspace profile and instance
.\x64\Release\MicaShell.exe --profile work

# Use an explicit absolute data directory
.\x64\Release\MicaShell.exe --data-dir D:\MicaShellData --profile personal
```

Place an empty `portable.flag` beside `MicaShell.exe` for portable storage (`--data-dir` takes precedence). Debug builds always isolate data under `Development` so testing never touches Release profiles.

## Validation

```powershell
dotnet test tests\TerminalSsh.Tests\TerminalSsh.Tests.csproj
node --test src\TerminalSsh.App\Terminal\tests\terminal.test.cjs
.\tools\ssh-smoke\run.ps1
.\tools\settings-smoke\run.ps1
.\tools\run-ui-smoke.ps1 -Language en-US
.\tools\run-ui-smoke.ps1 -Language zh-CN
.\tools\verify-publish.ps1
```

Automated SSH fixtures bind exclusively to `127.0.0.1` using disposable synthetic keys and credentials. See [VALIDATION.md](VALIDATION.md) for detailed validation results and known limits.

## Project Structure

- `src/TerminalSsh.App`: WinUI 3 desktop app (`MicaShell.exe`), M1 stacked-mica icon pipeline, MicaAlt theme resources, and bundled local xterm assets.
- `src/TerminalSsh.Core`: SSH session lifecycle, AES-256-GCM config/credential vault, SFTP workspace, Linux monitoring, preferences, and storage.
- `tests/TerminalSsh.Tests`: Core unit and regression tests.
- `tools/`: Automated SSH/SFTP protocol fixture, single-instance checks, native WinUI smoke runner, and publish verification.
- `x64/`: Unified `Debug` and `Release` x64 build outputs (git-ignored).

Third-party notices are located in `src/TerminalSsh.App/Terminal/THIRD-PARTY-NOTICES.md`.

---

**中文简介**：**MicaShell** 是基于 **WinUI 3 + MicaAlt** 构建的原生 Windows 11 加密 SSH 工作空间，默认英文（可在设置中切换简体中文，下次启动生效）。内置 AES-256-GCM 本地配置与凭据加密保险库（支持 Windows DPAPI 与可选主密码）、多主机快捷连接与标签切换、防底部溢出 xterm 终端、一键重连/断开/关闭、SFTP 文件面板和实时 Linux 服务器卡片监控。旧版 `%LOCALAPPDATA%\TerminalSsh` 数据会在首次启动时自动无感迁移。版本变更记录请查阅 [CHANGELOG.md](CHANGELOG.md)。
