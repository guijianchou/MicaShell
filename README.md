# Terminal SSH

A Windows 11 SSH workspace built with **WinUI 3 and Mica**: saved hosts on the left, tabbed terminals in the center, an automatically populated SFTP dock below, and a live server inspector on the right. The sidebar and Settings use Windows 11 settings-style navigation and controls. The original app icon takes visual inspiration from the Windows Terminal logo.

**English is the default language.** English and Simplified Chinese are the only supported UI languages. Choose the language in Settings; it takes effect on the next launch without interrupting an open connection.

## Run and build

Requirements: Windows 11 x64, Visual Studio 2026 with Windows app development tools, .NET SDK 10.0.403 or a later 10.0 patch, and Microsoft Edge WebView2 Runtime (normally included with Windows 11). Open `TerminalSsh.slnx` in VS, select **TerminalSsh.App** and **x64**.

```powershell
# Local development build
.\build.ps1 -Configuration Debug -Launch

# Self-contained .NET and Windows App SDK distribution
.\build.ps1 -Publish
# Run artifacts\TerminalSsh-win-x64\TerminalSsh.exe
```

Keep the entire published directory together. WebView2 Runtime is a machine prerequisite and is not bundled. Building initially restores pinned NuGet dependencies; the terminal's JavaScript and CSS are already bundled and make no CDN requests at runtime.

## Included in 0.3.0

- Saved hosts, groups, search, create / edit / delete, custom ports. Right-click a host in the sidebar to edit or delete that specific connection; Settings stays at the bottom of the sidebar.
- Tabbed xterm terminals with UTF-8, ANSI, alternate screen, mouse reporting, terminal resizing and native clipboard shortcuts.
- Password or OpenSSH / PEM private key authentication, including encrypted keys. Passwords and key passphrases remain in the tab's memory; they are never saved to the profile file.
- SHA-256 server fingerprint verification, trust once or save trust, and rejection of changed host keys. Verification is shared with file and monitoring connections.
- Configurable SSH keepalive (20 seconds by default), bounded exponential reconnect, explicit state reporting and manual reconnect / disconnect. Authentication and host-key failures are not retried.
- Optional `tmux new-session -A` for reconnecting to a persistent remote terminal. Enable this per host; tmux must be installed on the Unix/Linux server.
- SFTP directory browsing, single-file upload / download, mkdir, rename and delete. Replacing a local or remote file requires confirmation; files created during a transfer are protected when overwrite was not authorized. Directory deletion is limited to empty directories.
- Server information appears automatically after SSH connects: hostname, Linux distribution, kernel/architecture, CPU model/core count, uptime and load average. CPU, memory, root disk and network receive/send rates update every three seconds while the tab is visible, with a recent CPU history graph. CPU and network rates need two samples; unsupported metrics display an unavailable state.
- Remote files open at the server's home directory automatically. Drag the divider to resize the dock, or use Files / Server in the session toolbar to hide either pane. File controls have contextual enabled states and row-specific Download / Rename / Delete menus; session actions are grouped in the top toolbar.
- Mica backdrop, native WinUI dialogs and controls, light / dark / system theme, and English / Simplified Chinese UI. The terminal defaults to `Consolas, 'Courier New', monospace` at **14px**; font size can be adjusted in Settings.
- A Windows 11-style Settings page (bottom-left gear or **Ctrl+,**) with icon/category navigation and grouped settings cards: General, Appearance, Terminal, Connection defaults, Storage & data, and About. Press Escape or Back to return to the workspace without closing sessions.
- Separate minimize-to-tray and close-to-tray preferences, exit confirmation for active connections, and remembered window size. The tray menu provides Restore, Settings and Exit; a second launch for the same profile restores the original window.
- Configurable scrollback, cursor blink, copy on selection, and defaults for new connections. Theme and terminal changes apply immediately; English/Chinese changes apply next launch.

The native tab and terminal content stretch to fill the workspace. The regression harness checks the actual native WebView viewport, automatic server/file loading, exact context-menu targets, and return from resizing, Settings and the tray. Debug-only captures of the isolated fixture window support visual review in both languages and themes.

## Connection reliability

Keepalive can prevent idle sessions from being expired by some middleboxes. It **cannot guarantee that a VPN, proxy, firewall, network change or remote SSH service will stop resetting connections**. SSH.NET keepalive sends an SSH ignore packet; it does not provide a bounded request/reply liveness timeout. A silent network black hole may remain shown as connected until the underlying TCP connection fails. Manual reconnect is available.

Reconnect creates a new SSH connection and a new shell. Normal interactive process state only survives when managed on the server, such as with tmux. The terminal parser is reset for each new connection, so stale alternate-screen or mouse modes do not leak into the new shell. Typing while disconnected is not queued or replayed.

SFTP and system monitoring use additional authenticated connections and require corresponding server capabilities. Monitoring is independent of both SFTP and the interactive shell, so disabling SFTP does not block server information. It uses read-only Linux commands and is unavailable on hosts without the required Linux interfaces. Hiding the server pane or switching away pauses monitoring; returning starts fresh samples. Authentication/key/configuration errors stop monitoring until SSH reconnects; transient network failures use at most three retries with 3/6/12-second delays. A tab shares its explicit Trust once decision across its channels only for the exact same host/key. This release does not include jump hosts, proxy configuration, SSH agent integration, port forwarding, recursive folder transfer, drag-and-drop transfer, or a remote text editor.

Transfers use temporary files and only replace the destination on success. Cancellation preserves the original destination. A canceled upload can leave a uniquely named `.partial` on an unreachable server; cleanup is attempted on the next workspace connection. If the app exits before reconnecting, remove that temporary file manually after confirming it is no longer in use. Replacing an existing remote file requires the server's POSIX rename extension.

## Local data

Each workspace has separate configuration, browser cache and logs:

| Mode | Active workspace root |
| --- | --- |
| Release, default | `%LOCALAPPDATA%\TerminalSsh\profiles\default` |
| Debug, default | `%LOCALAPPDATA%\TerminalSsh\Development\profiles\default` |
| Portable Release | `<exe directory>\Data\profiles\default` |
| Custom Release | `<data-dir>\profiles\<profile>` |

Inside that root, `config` contains `connections.json`, `known-hosts.json` and unified `preferences.json`; `cache\WebView2` holds browser data; `logs` contains bounded diagnostic logs. Passwords and key passphrases remain in memory and are never stored in these files. This is data separation, not encryption or an OS security boundary.

```powershell
# Independent profile, with a separate instance and all its own data
.\TerminalSsh.exe --profile work

# Explicit data location (must be an absolute path)
.\TerminalSsh.exe --data-dir D:\TerminalData --profile personal
```

For portable storage, create an empty `portable.flag` beside the executable before launching. An explicit `--data-dir` takes precedence. Debug adds a `Development` directory in every mode, preventing development runs from modifying Release data. Test harnesses use unique directories under ignored test/artifact locations. Settings → Storage & data shows the effective paths and offers open/copy actions.

On first launch of the Release default user profile, valid 0.1 files directly in `%LOCALAPPDATA%\TerminalSsh` are copied into the new `config` directory and language/appearance are combined into `preferences.json`. The original files remain untouched. A nonempty destination prevents migration, and invalid source JSON aborts the entire migration rather than partially copying it. Migration does not run for custom, portable, Debug or test profiles.

Reset application preferences affects only preferences and keeps host profiles, trusted keys and open sessions. Invalid existing preference files are preserved and block saving until repaired; the error and effective configuration path are visible. Neither cache nor logs are included in the profile configuration files. Terminal output is not logged automatically.

A changed server key is never silently accepted. If a server was intentionally rebuilt, verify its new key through an independent trusted channel before updating the corresponding known-host entry.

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

The SSH integration fixture binds only to `127.0.0.1`, generates disposable host and user keys, and uses synthetic credentials. See `tools/ssh-smoke/README.md` for prerequisites and the tested behaviors, and `VALIDATION.md` for the final results and limits. It does not establish long-duration WAN stability or real remote tmux continuity. A Debug-only native WebView harness is in `DebugUiSmoke.cs`; it is absent from Release builds.

## Components

- `src/TerminalSsh.App`: native application, UI, local terminal assets.
- `src/TerminalSsh.Core`: SSH lifecycle, SFTP, monitoring and persistence.
- `tests/TerminalSsh.Tests`: focused core regressions.
- `tools/ssh-smoke`: real protocol integration fixture.

Third-party terminal licenses are included in `src/TerminalSsh.App/Terminal/THIRD-PARTY-NOTICES.md`. SSH.NET and other dependencies retain their own licenses.

中文：这是基于 WinUI 3 + Mica 的 SSH 管理器，默认英文，可在设置中选择简体中文并于下次启动生效。基础工作流参考 FinalShell，支持主机管理、多标签终端、SFTP 文件操作和 Linux 状态监控；保活与重连不能保证解决所有网络 reset，远端会话保留需要 tmux。
