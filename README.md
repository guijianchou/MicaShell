# MicaShell

**English** | [简体中文](README.zh-CN.md)

[![CI](https://github.com/guijianchou/MicaShell/actions/workflows/ci.yml/badge.svg)](https://github.com/guijianchou/MicaShell/actions/workflows/ci.yml)

A native Windows 11 **SSH workspace** built with **WinUI 3 and MicaAlt**, with encrypted host management, an integrated SFTP dock and a live server inspector.

Project repository: [guijianchou/MicaShell](https://github.com/guijianchou/MicaShell).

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

Publishing stages a complete build before replacing the output and preserves portable `Data\` and `portable.flag`. The previous output is retained under `x64\.previous-<Configuration>-<id>` for rollback and any other files you placed there; review it before manual cleanup.

## Key Features

- **Multi-host Management & Fast Switching**: Save hosts, groups, custom ports, and authentication preferences locally. Selecting a connected host in the sidebar jumps directly to its active terminal tab; selecting an unconnected host switches the workspace to **Overview** showing that host's details and 1-click Connect while keeping active sessions running in the background. You can also launch additional servers via sidebar inline buttons or the tab bar **`+` host picker**.
- **Encrypted Config & Credential Vault (`AES-256-GCM`)**: All sensitive files in `config\` (`connections.json` with hosts, usernames, and SSH key paths; `known-hosts.json`; and optional `credentials.vault` for saved passwords, key passphrases, or imported SSH private keys) are encrypted on disk with authenticated AES-256-GCM. By default the 256-bit vault key is protected by Windows DPAPI (`CurrentUser`); enable a **Master Password** in **Settings → Storage & data** (PBKDF2-HMAC-SHA256, 600,000 iterations + DEK rotation) to prevent even other local apps running under your Windows account from decrypting your config.
- **Native WinUI 3 + MicaAlt Workspace**: Layered translucent `MicaKind.BaseAlt` window chrome, per-host accent badges, multi-tone semantic status pills and session status bar, distinct Sky (`Files`) vs Violet (`Server`) toggles, color-coded live telemetry bars, collapsible sidebar, Overview/Terminals switcher, and refined dark/light/system themes.
- **Tabbed xterm.js Terminal**: UTF-8, ANSI, alternate screen, mouse reporting, accurate `FitAddon` viewport sizing without bottom clipping, automatic keyboard focus handoff across tabs, native WinUI 3 right-click context menu (**Copy**, **Paste**, **Select all**, **Clear terminal**), and terminal clipboard keys (`Ctrl+C` copies selection or sends interrupt; `Ctrl+V` pastes; `Ctrl+Shift+C/V` and `Ctrl+Insert`/`Shift+Insert` copy/paste). SSH contents retain the fixed **Consolas** monospace stack and configurable terminal size. **Settings → Appearance → Interface font** selects **System Default** or **Noto Sans SC** for native GUI text, with immediate application and local fallback. The light terminal uses transparent WebView/xterm and WinUI composition bridge that reveal the window’s Mica material; its toolbar, SFTP and server panels use subtle neutral translucent layers. Frontend resource origins change with their content to avoid reusing stale cached styles. No app-level keyboard shortcuts hijack shell keys.
- **One-Click Session Lifecycle**: Live status pill plus top-level **Reconnect**, **Disconnect**, and **Close** controls directly on every session toolbar, sidebar row, and tab context menu. After a password/private-key error, **Reconnect** lets you correct the username, authentication method, key source or passphrase in the same tab; cancel preserves that tab. Optional saved-credential updates require a successful connection.
- **Recoverable Host Updates**: Saving or deleting a host and its saved credentials uses one encrypted, recoverable transaction. Stale edits are rejected; an interrupted published update finishes on recovery before further changes. Selecting or typing a new private-key file switches away from the previous imported key, while re-importing switches back to encrypted key content. Overview and sidebar distinguish connecting, reconnecting, connected, failed and disconnected sessions consistently.
- **SSH Security & Reliability**: Password or OpenSSH/PEM private key authentication (including encrypted keys), SHA-256 host-key fingerprint verification shared across shell/SFTP/monitor channels, rejection of changed host keys, configurable keepalive (default 20s), bounded automatic reconnect, and optional `tmux new-session -A` persistence.
- **Integrated SFTP File Dock**: Automatically opens the remote home directory after SSH connects. Supports browsing, single-file upload/download, mkdir, rename, delete (empty directories only), overwrite confirmation, cancellable transfers, and draggable panel resizing. Directory links can be opened, resolved file links can be downloaded, and broken or inaccessible links stay identifiable. Rename/delete act on the link itself; uploads refuse link destinations. Canceled upload staging paths remain available for exact-path cleanup when the same terminal reconnects to the same verified host and account.
- **Live Linux Server Inspector**: Automatically polls every 3 seconds while visible (independent of SFTP) and displays hostname, OS/kernel, CPU usage + history sparkline, memory, swap (distinguishing unconfigured zero swap), root disk, network receive/send rates, uptime, and load average in WinUI 3 metric cards. Pauses cleanly when hidden or viewing Settings/Overview without losing its snapshot or history.
- **Windows 11 Settings & System Tray**: Categorized Settings (**General**, **Appearance**, **Terminal**, **Connection defaults**, **Storage & data**, **About**), **Close to system tray** toggle (close `×` hides to tray while minimize `-` stays on the taskbar), optional diagnostic logging, and automatic window size persistence.

## Connection Reliability & Scope

- SSH keepalives help prevent idle timeouts on middleboxes, but cannot prevent VPNs, proxies, firewalls, or network switches from resetting connections. Manual reconnect is always one click away.
- Reconnecting establishes a new SSH session and resets terminal parser modes so stale full-screen/mouse states never leak. Remote process survival across disconnects requires a server-side multiplexer such as `tmux`.
- SSH output waits for xterm's parsing acknowledgement in chunks of at most 64 KiB. Renderer rejection or a missing acknowledgement for 30 seconds produces an explicit failure. PTY size changes made during handshake are applied when that connection becomes ready.
- Current scope does not include jump hosts, proxy chains, SSH agent forwarding, port forwarding, recursive directory transfer, drag-and-drop transfer, or a built-in remote text editor.

## Local Data Isolation & Automatic Migration

Configuration, WebView2 cache, and optional diagnostic logs are stored separately per profile. Existing **`%LOCALAPPDATA%\TerminalSsh`** profiles (including AES-256-GCM encrypted connections, saved credentials, and Master Password vaults) migrate automatically on first launch of **MicaShell** without modifying the original backup folder.

Migration refuses a source with an unfinished vault rotation (`.vault-rotation`) or host/credential transaction (`.profile-transaction`), preserving both the source and destination. Open the old workspace and complete recovery, then retry migration. Recovery completes the newly published update; it does not roll it back. For an interrupted Master Password change, use the newly selected password after recovery.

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
.\tools\publish-smoke.ps1
.\tools\ssh-smoke\run.ps1
.\tools\settings-smoke\run.ps1
.\tools\run-ui-smoke.ps1 -Language en-US
.\tools\run-ui-smoke.ps1 -Language zh-CN
.\tools\verify-publish.ps1
```

Automated SSH fixtures bind exclusively to `127.0.0.1` using disposable synthetic keys and credentials. See [VALIDATION.md](VALIDATION.md) for detailed validation results and known limits.

The SFTP fixture models symbolic links at the protocol level on Windows; it does not require native Windows links or prove every Linux server's filesystem behavior. Link checks before an upload cannot eliminate a remote path change between checking and publishing. Native private-key source regressions inject the chooser result while exercising the actual dialog buttons and subsequent SSH authentication; the Windows file picker itself is outside that test.

See [REVIEW.md](REVIEW.md) for the project review, the 2026-12-01 seven-issue follow-up, validation limits, and prioritized work.

## CI and Releases

[CI](https://github.com/guijianchou/MicaShell/actions/workflows/ci.yml) runs on branch pushes, pull requests, and manual requests using a GitHub-hosted Windows runner. It installs the SDK selected by `global.json`, Node.js 24, and Python 3.12; runs Core, terminal JavaScript, settings-process, real loopback SSH/SFTP, and publish-rollback checks; builds Debug; and publishes and verifies a self-contained Windows x64 package. Test results and the ZIP package are downloadable from the run's artifacts. Diagnostic uploads include selected logs and results, excluding generated fixture credentials.

Hosted CI checks do not replace the local Windows 11 native GUI smoke tests for Mica, keyboard focus, tray interaction, and both interface languages.

The [Release workflow](https://github.com/guijianchou/MicaShell/actions/workflows/release.yml) runs the same checks for a version tag before creating a **draft GitHub Release**. The tag must be `v` followed by the version in `TerminalSsh.App.csproj`, with a matching `CHANGELOG.md` section. For the current version:

```powershell
git tag v0.6.0
git push origin v0.6.0
```

It attaches `MicaShell-0.6.0-win-x64.zip` and `SHA256SUMS.txt`, with release notes taken from the changelog. The ZIP includes both READMEs, runtime dependencies, XAML and terminal assets; packaging rejects user data, configuration, caches, logs, and test inputs, and excludes debugging symbols. WebView2 Runtime remains a prerequisite. Maintainers can review and publish the draft on GitHub, or run the workflow manually for an existing tag with **Keep the release as a draft** disabled. Reruns can update an existing draft; published releases are not overwritten.

## Project Structure

- `src/TerminalSsh.App`: WinUI 3 desktop app (`MicaShell.exe`), M1 stacked-mica icon pipeline, MicaAlt theme resources, and bundled local xterm assets.
- `src/TerminalSsh.Core`: SSH session lifecycle, AES-256-GCM config/credential vault, SFTP workspace, Linux monitoring, preferences, and storage.
- `tests/TerminalSsh.Tests`: Core unit and regression tests.
- `tools/`: Automated SSH/SFTP protocol fixture, single-instance checks, native WinUI smoke runner, and publish verification.
- `x64/`: Unified `Debug` and `Release` x64 build outputs (git-ignored).

Third-party notices are located in `src/TerminalSsh.App/Terminal/THIRD-PARTY-NOTICES.md`.
