# Validation — 2026-11-29

Current source: **Terminal SSH 0.4.0**, Windows 11 x64, .NET 10 / Windows App SDK 2.2.0. The 0.4.0 Debug checks, Release publish, and published EXE startup checks below passed. Historical release results are labeled separately.

## Settings and behavior changes in 0.4.0

General settings now has one "Minimize or close to tray" switch. Legacy minimize/close values migrate to its effective value, and an explicit new Off setting takes precedence. With that switch and exit confirmation both enabled, the native harness minimizes and sends the title-bar close request, verifies the window hides without requesting exit confirmation, sends actual SSH input while hidden, and verifies its echo after restoration. Exit confirmation remains for actually quitting. Window size is remembered automatically; its former toggle is removed.

Diagnostic logging is optional and defaults to disabled. The native check verifies disabled logging does not write, enabling it records a synthetic exception in the isolated test profile, and disabling it again preserves the existing bytes without appending. This test restores the previous preference afterward; it does not touch user logs.

Opening Settings pauses monitor requests without destroying the monitor service, clearing its last values, or resetting CPU history. The regression captures the service generation/start count, request count, values and history, leaves Settings open beyond one polling interval, checks that the snapshot is unchanged, then verifies a new sample arrives through the same service after returning. A genuine SSH disconnect still creates a new monitoring generation. Swap metrics distinguish zero configured capacity ("Not configured") from missing/invalid data; the parser has dedicated cases for both.

Settings uses consistent native vectors on a 20px grid with 1.5px strokes for Back, categories and cards. Window behavior controls are grouped; the explanatory Windows materials card, shortcut card and window-size switch are removed. Successful saves show a small temporary status rather than a persistent success InfoBar. The remaining six categories, real control event paths and both languages are covered by native checks.

No app-level keyboard accelerators remain. Terminal keyboard behavior is separate: Ctrl+C copies a selection, or sends the remote interrupt when nothing is selected; Ctrl+V pastes. Ctrl+Shift+C/V also copy/paste. The 13 JavaScript tests cover modifier/key-release changes, avoiding duplicate copy/paste actions, focus loss, terminal control bytes, and noninterception of Alt/Meta combinations and other terminal keys. Actual user clipboard interaction remains a manual acceptance item.

Both sidebar rows and session tabs expose the short localized labels Edit / Delete. Native tests open each menu while an unrelated sidebar host is selected and verify that the commands target the intended host. They do not invoke edit/delete or modify user profiles.

## Workspace and Settings redesign

The connected workspace shows remote files and a separate server inspector by default. Native checks wait for automatic data; they do not invoke manual refresh. The inspector displays system identity, CPU model/core count, uptime/load, CPU history, memory/swap/root disk usage and network rates. Monitoring works without SFTP and refreshes while visible; authentication/key errors latch until reconnect, and transient errors have bounded retries. Source review checked cancellation/generation guards and serialized disposal before a replacement monitor connection starts.

The sidebar uses rounded rows with a native selection indicator. Settings uses fixed Windows 11-style category navigation and responsive cards. Session commands live in a compact toolbar; file commands use their own toolbar and row context menu. Both host and file menus are verified against row B while row A remains selected. The file divider supports resizing; pane toggles and smaller-window layout are covered by native viewport checks.

The fixture verifies one Trust once prompt across shell, files and monitoring. It verifies automatic monitoring resumes after a forced transport reset and after tray restoration. All six Settings sections, persistence and theme changes are exercised.

Screenshots captured with PrintWindow from the isolated Debug fixture window were inspected for English/Chinese, dark/light workspace and Settings, and a 1000 x 700 workspace. The 0.4.0 runs also capture General, Appearance, Terminal and Storage individually after theme transitions settle. These are actual app screenshots with synthetic local server data. No desktop input injection or user VPS access was used. Screenshot evidence and server-overview.json live beside each ui-result.json; selected final screenshots are copied to `artifacts/previews/0.4.0`.

## Prior blank terminal regression (0.2.1)

The reported blank terminal was reproduced locally. The WinUI `TabView` defaulted to `VerticalAlignment=Top`, leaving the terminal's native WebView with zero height even though SSH output and the internal xterm DOM were active. Before the fix, the native pane measured 962 x 48 and its WebView measured 962 x 0. Evidence: `artifacts/ui-smoke-en-US-160cb052dd91465f8f4668757f5af906/native-layout-before.json`.

The tab now explicitly stretches to the workspace and the terminal control stretches its content. After the fix the pane measured 962 x 674, with a 962 x 626 native WebView and the remaining 48 pixels occupied by the collapsed files/monitor header. Both language runs verify the actual native viewport after connecting, expanding/collapsing the file panel, returning from Settings, resizing the window, and restoring from the tray. Their `native-layout.json` files record the initial measurements.

The earlier 0.2.0 GUI harness only checked the terminal DOM dimensions, which did not prove that the native viewport was visible. Those checks missed this defect; the native viewport checks in 0.2.1 supersede that earlier layout claim.

The 0.2.1 host sidebar exposed Edit connection and Delete connection in each row's native context menu; 0.4.0 shortens those labels to Edit / Delete and adds the same actions to session tabs. Both language runs select host A, show host B's actual container context menu, and verify the localized enabled commands target B while A remains selected. This uses in-memory synthetic profiles and does not edit or delete user profiles. Source review also confirmed that edit/delete serialize confirmation and persistence under the same gate and re-resolve the profile after acquiring it, preventing a stale editor from resurrecting a deleted connection.

## Current outcomes and historical evidence

| Check | Result | Evidence |
| --- | --- | --- |
| Core unit regressions, preferences, tray migration, swap and storage isolation | 0.4.0: 95 passed, 0 failed | `dotnet test tests/TerminalSsh.Tests/TerminalSsh.Tests.csproj` |
| Actual SSH / SFTP protocols and monitoring | 0.4.0: 32 passed | `tools/ssh-smoke/.runs/6a5d6264dd6f4bf8bbed8a3f6956cb0a/result.json` |
| xterm bridge / parser / preferences / clipboard-key semantics | 0.4.0: 13 passed | `node --test src/TerminalSsh.App/Terminal/tests/terminal.test.cjs` |
| Debug x64 application build | 0.4.0: 0 warnings, 0 errors | `dotnet build src/TerminalSsh.App/TerminalSsh.App.csproj -p:Platform=x64 -c Debug` |
| Single-instance / profile-isolation process tests | Historical 0.2.0 run: 9 passed; not rerun for 0.4.0 | `tools/settings-smoke/.runs/ad72156e6f8b46df8343a1f38d0fad02/result.json` |
| Native WinUI viewport, menus, settings, logging, monitoring preservation and tray, English | 0.4.0: 20 passed + graceful shutdown | `artifacts/ui-smoke-en-US-e481f6c202af4dbc9f1444882736edb4/ui-result.json` |
| Native WinUI viewport, menus, settings, logging, monitoring preservation and tray, Simplified Chinese | 0.4.0: 20 passed + graceful shutdown | `artifacts/ui-smoke-zh-CN-3ff99bfdd16f401c9943553cf4f15cac/ui-result.json` |
| Self-contained Release publish | 0.4.0: passed | `build.ps1 -Publish` |
| Published EXE startup, responsive window and Mica resource presence | 0.4.0: passed, version `0.4.0+a773e6225578f2a8ac6ffe56ff7a0be90fd566e9` | `artifacts/publish-result.json`; `tools/verify-publish.ps1` |

The publish check verifies that the application's PRI and XBF resources (including `Themes/WorkspaceResources.xbf`), terminal assets, native WinUI DLL and self-contained .NET runtime are present. It launches the actual published EXE, checks a responsive window, then terminates only that test process. An earlier failed publish omitted the app's XAML resources; the project includes them explicitly, and the 0.4.0 directory passed this check.

Native checks validate the compiled English and Chinese labels, rendering of actual SSH UTF-8 output in xterm, WebView input round trips, PTY dimensions, real SFTP listing, monitoring responses, recovery after a forced TCP close, and manual disconnect winning over a pending reconnect. Language selection takes effect on next launch. The default terminal font is exactly `Consolas, 'Courier New', monospace` at 14px.

The 0.4.0 native checks retain the earlier coverage of every settings section, real theme/copy-on-select controls, persisted preferences, separate WebView cache, notification-icon registration and second-process restoration. They additionally exercise the combined tray preference with exit confirmation enabled, logging gating and monitor preservation described above. Both runners finish with a graceful close and report `gracefulShutdownPassed: true`. The initial historical harness incorrectly called `Window.Close()` directly, which destroys a WinUI window without raising cancelable `AppWindow.Closing`; the harness now sends the native close request, and tray Exit uses the common confirmation/cleanup path.

Storage tests cover Release/Debug/test isolation, named profiles, custom and portable roots, unsafe arguments, preference validation and atomic writes, preservation of corrupt existing files, and validation/staging of the legacy migration without changing source files. Cross-process tests cover concurrent starts, directory aliases, separate profiles, activation timeout/cancellation, recovery after process termination, and lock release without Mutex thread affinity.

The protocol suite checks password and plain/encrypted Ed25519 key login, delayed host-key confirmation, persisted trust, changed-key rejection, normal shell exit, cancellation, bounded retry, SFTP CRUD and Unicode/binary content, explicit overwrite permission, creation of a competing destination during upload, and canceling slow transfers without replacing original files.

## Limits

- All automated SSH servers bind to `127.0.0.1` and use disposable synthetic credentials/keys. No user's real remote server was accessed.
- Linux monitoring responses in the protocol fixture are deterministic test data delivered over a real SSH exec channel. The read-only production command was also executed successfully against local WSL Linux, confirming system/CPU/memory/disk/network output. No real user VPS metrics or WAN behavior were measured.
- Long-duration WAN stability, silent packet black-hole detection, real remote tmux continuity and every full-screen remote program have not been established by these checks.
- Native file-picking dialogs and real user clipboard interaction still need manual acceptance testing. No credentials were entered through desktop automation.
- Tray registration, minimize/restore, native close-to-tray and single-instance activation are exercised automatically. Manual tray-menu clicking and manual pointer dragging of the file divider were not performed. Native menu tests verify targets and available actions without invoking edit/delete. The Settings page and workspace were visually reviewed using app-owned screenshots; their native controls/layout were also checked by the internal harness.
- Desktop computer-use automation stopped when the user pressed Escape in an earlier iteration. Current GUI verification uses only the Debug internal harness and own-window PrintWindow captures, with no desktop input injection. A capture does not establish animated Mica behavior under every Windows transparency setting.
- The app requires an installed WebView2 Runtime. It bundles .NET and Windows App SDK, but clean-machine validation on a second computer was not performed.
- Canceling an upload can leave a uniquely named `.partial` while the server is unavailable or still holds its file handle. The next file-workspace connection attempts exact-path cleanup; the original destination is protected.

## Test side effect

The first incomplete fixture run triggered an existing global `DOTNET_DbgMiniDumpName` configuration and wrote `C:\Users\Zen\AppData\Local\CrashDumps\kit_crash.dmp` (11,960,395 bytes). That external file was not deleted or modified afterward. The final protocol, native GUI and publish smoke runners explicitly disable inherited .NET crash-dump creation for their child processes. No global environment setting was changed.

Completed smoke runners stop their disposable integration servers and test app processes. Test keys and results remain only under ignored local test/artifact directories and are excluded from publish inputs.
