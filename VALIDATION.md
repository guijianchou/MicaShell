# Validation — 2026-11-29

Release: **Terminal SSH 0.3.0**, Windows 11 x64, .NET 10 / Windows App SDK 2.2.0.

## Workspace and Settings redesign

The connected workspace now shows remote files and a separate server inspector by default. Native checks wait for automatic data; they do not invoke manual refresh. The inspector displays system identity, CPU model/core count, uptime/load, CPU history, memory/root disk usage and network rates. Monitoring works without SFTP and refreshes while visible; authentication/key errors latch until reconnect, and transient errors have bounded retries. Source review checked cancellation/generation guards and serialized disposal before a replacement monitor connection starts.

The sidebar uses rounded rows with a native selection indicator. Settings uses fixed Windows 11-style category navigation and responsive cards. Session commands live in a compact toolbar; file commands use their own toolbar and row context menu. Both host and file menus are verified against row B while row A remains selected. The file divider supports resizing; pane toggles and smaller-window layout are covered by native viewport checks.

The fixture verifies one Trust once prompt across shell, files and monitoring. It verifies automatic monitoring resumes after a forced transport reset and after tray restoration. All six Settings sections, persistence and theme changes are exercised.

Screenshots captured with PrintWindow from the isolated Debug fixture window were inspected for English/Chinese, dark/light workspace and Settings, and a 1000 x 700 workspace. These are actual app screenshots with synthetic local server data. No desktop input injection or user VPS access was used. Screenshot evidence and server-overview.json live beside each final ui-result.json.

## Prior blank terminal regression (0.2.1)

The reported blank terminal was reproduced locally. The WinUI `TabView` defaulted to `VerticalAlignment=Top`, leaving the terminal's native WebView with zero height even though SSH output and the internal xterm DOM were active. Before the fix, the native pane measured 962 x 48 and its WebView measured 962 x 0. Evidence: `artifacts/ui-smoke-en-US-160cb052dd91465f8f4668757f5af906/native-layout-before.json`.

The tab now explicitly stretches to the workspace and the terminal control stretches its content. After the fix the pane measured 962 x 674, with a 962 x 626 native WebView and the remaining 48 pixels occupied by the collapsed files/monitor header. Both language runs verify the actual native viewport after connecting, expanding/collapsing the file panel, returning from Settings, resizing the window, and restoring from the tray. Their `native-layout.json` files record the initial measurements.

The earlier 0.2.0 GUI harness only checked the terminal DOM dimensions, which did not prove that the native viewport was visible. Those checks missed this defect; the native viewport checks in 0.2.1 supersede that earlier layout claim.

The host sidebar now exposes Edit connection and Delete connection in each row's native context menu. Both language runs select host A, show host B's actual container context menu, and verify the localized enabled commands target B while A remains selected. This uses in-memory synthetic profiles and does not edit or delete user profiles. Source review also confirmed that edit/delete now serialize confirmation and persistence under the same gate and re-resolve the profile after acquiring it, preventing a stale editor from resurrecting a deleted connection.

## Final outcomes

| Check | Result | Evidence |
| --- | --- | --- |
| Core unit regressions, preferences and storage isolation | 76 passed, 0 failed | `dotnet test tests/TerminalSsh.Tests/TerminalSsh.Tests.csproj` |
| Actual SSH and SFTP protocols | 31 passed | `tools/ssh-smoke/.runs/0ee729d9c9b6461e80097aa83b1de8af/result.json` |
| xterm bridge / parser / preferences / font defaults | 8 passed | `node --test src/TerminalSsh.App/Terminal/tests/terminal.test.cjs` |
| Single-instance / profile-isolation process tests | Prior 0.2.0 run: 9 passed; storage unchanged in 0.3.0 | `tools/settings-smoke/.runs/ad72156e6f8b46df8343a1f38d0fad02/result.json` |
| Native WinUI viewport, context menu, settings and tray, English | 16 passed + graceful shutdown | `artifacts/ui-smoke-en-US-c404e2ef5f534c379d94665b22a0d627/ui-result.json` |
| Native WinUI viewport, context menu, settings and tray, Simplified Chinese | 16 passed + graceful shutdown | `artifacts/ui-smoke-zh-CN-445b3f19ab10416e8f99a6b05aefda08/ui-result.json` |
| Final self-contained Release publish | Passed | `build.ps1 -Publish` |
| Published EXE startup and responsive native window | Passed, English title, version 0.3.0 | `artifacts/publish-result.json`; `tools/verify-publish.ps1` |

The publish check verifies that the application's PRI and XBF resources, terminal assets, native WinUI DLL and self-contained .NET runtime are present. It launches the actual published EXE, checks a responsive window, then terminates only that test process. An earlier failed publish omitted the app's XAML resources; the project now includes them explicitly, and the final published directory passed this check.

Native checks validate the compiled English and Chinese labels, rendering of actual SSH UTF-8 output in xterm, WebView input round trips, PTY dimensions, real SFTP listing, monitoring responses, recovery after a forced TCP close, and manual disconnect winning over a pending reconnect. Language selection takes effect on next launch. The default terminal font is exactly `Consolas, 'Courier New', monospace` at 14px.

The 0.2 native checks also render every settings section, change the real theme and copy-on-select controls through their event paths, verify persisted preferences and separate WebView cache, register the real Windows notification icon, minimize with a live SSH session, launch a second process and observe restoration of the original window, then send a native close request and verify close-to-tray preserves SSH. The runner finishes with a graceful close and checks exit code 0. The initial harness incorrectly called `Window.Close()` directly, which destroys a WinUI window without raising cancelable `AppWindow.Closing`; the harness now sends the native close request, and tray Exit uses the common confirmation/cleanup path.

Storage tests cover Release/Debug/test isolation, named profiles, custom and portable roots, unsafe arguments, preference validation and atomic writes, preservation of corrupt existing files, and validation/staging of the legacy migration without changing source files. Cross-process tests cover concurrent starts, directory aliases, separate profiles, activation timeout/cancellation, recovery after process termination, and lock release without Mutex thread affinity.

The protocol suite checks password and plain/encrypted Ed25519 key login, delayed host-key confirmation, persisted trust, changed-key rejection, normal shell exit, cancellation, bounded retry, SFTP CRUD and Unicode/binary content, explicit overwrite permission, creation of a competing destination during upload, and canceling slow transfers without replacing original files.

## Limits

- All automated SSH servers bind to `127.0.0.1` and use disposable synthetic credentials/keys. No user's real remote server was accessed.
- Linux monitoring responses in the protocol fixture are deterministic test data delivered over a real SSH exec channel. The read-only production command was also executed successfully against local WSL Linux, confirming system/CPU/memory/disk/network output. No real user VPS metrics or WAN behavior were measured.
- Long-duration WAN stability, silent packet black-hole detection, real remote tmux continuity and every full-screen remote program have not been established by these checks.
- Native file-picking dialogs and real user clipboard interaction still need manual acceptance testing. No credentials were entered through desktop automation.
- Tray registration, minimize/restore, native close-to-tray and single-instance activation are exercised automatically. Manual tray-menu clicking and manual pointer dragging of the file divider were not performed. The new Settings page and workspace were visually reviewed using app-owned screenshots; their native controls/layout were also checked by the internal harness.
- Desktop computer-use automation stopped when the user pressed Escape in an earlier iteration. Current GUI verification uses only the Debug internal harness and own-window PrintWindow captures, with no desktop input injection. A capture does not establish animated Mica behavior under every Windows transparency setting.
- The app requires an installed WebView2 Runtime. It bundles .NET and Windows App SDK, but clean-machine validation on a second computer was not performed.
- Canceling an upload can leave a uniquely named `.partial` while the server is unavailable or still holds its file handle. The next file-workspace connection attempts exact-path cleanup; the original destination is protected.

## Test side effect

The first incomplete fixture run triggered an existing global `DOTNET_DbgMiniDumpName` configuration and wrote `C:\Users\Zen\AppData\Local\CrashDumps\kit_crash.dmp` (11,960,395 bytes). That external file was not deleted or modified afterward. The final protocol, native GUI and publish smoke runners explicitly disable inherited .NET crash-dump creation for their child processes. No global environment setting was changed.

All disposable integration servers and smoke-test app processes were stopped after verification. Test keys and results remain only under ignored local test/artifact directories and are not included in the published app.
