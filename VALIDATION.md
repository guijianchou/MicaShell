# Validation

## Review fixes — 2026-12-01

Implemented the seven P2 findings and the Overview state P3 from `artifacts/review-finalshell-2026-12-01.md`. Saved hosts and credentials now use a recoverable encrypted transaction with stale-baseline rejection; migration refuses pending vault/profile transactions without changing the source. Failed saves and vault changes reload canonical state or disable workspace mutations until recovery succeeds. Private-key source selection is also resolved from the latest visible path at Save, independently of queued TextChanged events.

SSH output now awaits xterm's parsing callback before the next delivery, with one chunk of at most 64 KiB in flight and an explicit renderer failure after a 30-second missing ACK. Output starts draining before tmux bootstrap; cancellation releases receive backpressure. The final PTY size is applied before Connected, while normal immediate shell exit drains final output without faulting or retrying. Upload cleanup records survive service replacement within their terminal and are isolated by host/port/user/verified fingerprint. SFTP distinguishes symlink target types, supports directory/file links, refuses uploads over links, and renames/deletes the link itself. Overview and sidebar use the same session-state reduction.

| Current-source check | Result | Evidence |
| --- | --- | --- |
| Core, including file-sharing faults, recovery, migration, flow control, PTY and early EOF | 151 passed, 0 failed, 0 skipped | `artifacts/review-fixes/core.trx`; `core-tests.log` |
| Terminal JavaScript / bundled xterm | 25 passed | `artifacts/review-fixes/terminal-tests.log` |
| Actual loopback SSH / SFTP / monitoring | 39 passed | `tools/ssh-smoke/.runs/b9c79e5964f947b989e7a1c01a66674f/result.json`; `artifacts/review-fixes/ssh-smoke.log` |
| Debug x64 | 0 warnings, 0 errors | `artifacts/review-fixes/debug-build.log` |
| English native GUI / SSH / graceful shutdown | 40 passed + graceful shutdown | `artifacts/ui-smoke-en-US-c9d846bf82e246179f880e99209bd594/ui-result.json` |
| Chinese native GUI, saved Noto interface font / SSH / graceful shutdown | 40 passed + graceful shutdown | `artifacts/ui-smoke-zh-CN-292160a368d142b0926e394c49126b3e/ui-result.json` |
| Isolated publish-script failure, rollback and portable-data preservation | 6 passed | `artifacts/publish-script-8776864ecde143418dbd984c2f8add58/result.json`; `artifacts/review-fixes/publish-script.log` |
| Self-contained Release and actual published EXE startup | Passed; responsive native workspace window, version 0.6.0 | `artifacts/review-fixes/release-build.log`; `publish-startup.log` |

The native harness runs actual key-source dialogs, checks cancel/typed/browsed/re-imported sources and retained passphrases, reloads the saved result, and authenticates with the selected encrypted key. It injects the chooser's returned path; it does not automate the Windows file picker. The focused key-source rerun also passed (`artifacts/ui-smoke-en-US-1a4cc7216c3648ef832d2abbb4a1ff71/ui-result.json`). Full runs check Overview state priority, existing authentication recovery, font/theme/clipboard/tab/tray behavior, and an 8 MiB actual SSH output burst with background parsing, bounded chunks and a rendered final marker. `terminal-output-flow.json`, `profile-key-source-ui.jsonl`, screenshots and actual palette/revision values are retained per native run.

The JavaScript test parses over 50 MiB through the bundled xterm with callback ACKs and a surviving final Chinese marker. The protocol suite additionally transfers every byte of a 4 MiB login banner with tmux enabled and 10 ms delayed ACKs, then verifies subsequent shell input. A stalled-ACK case cancels after the server submits over 2 MiB and verifies client/remote closure; its observed cancellation time was 19 ms in this run, not a general latency guarantee (`large-banner-result.json`).

The 64 KiB bound is per renderer delivery, not total process memory. ShellStream's receive high-water control applies after event registration; a banner arriving while CreateShellStream is still returning is not covered by an absolute 1 MiB lifecycle bound. These runs do not establish long-duration WAN throughput, full-screen TUI behavior under load, latency across many background tabs, or suspended-WebView behavior. Native background coverage changes active/fitting state while parsing remains enabled.

Symlink checks use a Windows-hosted SFTP fixture that supplies virtual link metadata and target behavior over real SSH/SFTP; no Windows symlink privilege is required. Real Linux filesystem/ACL and other server implementations remain separate validation. Upload's final link check still has a check-to-rename race against another remote process. Cleanup records are in memory for the current terminal, not durable across closing its tab or application restart; no broad `.partial` scan/delete is performed. Storage recovery tests use synthetic directories and real sharing violations, not power-loss or hardware-failure simulation. All .NET test processes explicitly disable inherited DOTNET/COMPlus dump settings; user profiles and real SSH servers were not used.

Intermediate failures are retained and excluded from the final passes: the first native key-source cancel test matched an InfoBar's nested CloseButton instead of the dialog command; the next run failed a typed-source assertion before Save began resolving the latest path deterministically. Protocol development exposed fixture resize handling and event-log sharing problems, plus a real immediate-exit/PTY-resize race that was fixed in production and covered by new lifecycle tests. Logs remain under `artifacts/review-fixes`, with original native results in `artifacts/ui-smoke-en-US-7853a515b42a44299f5ba585d63561f3` and `artifacts/ui-smoke-en-US-f2f76d653a31407690eeaa6dbec618dc`.

Version remains 0.6.0. Synchronization and the optional FinalShell feature roadmap are outside these fixes; local-shell launchers and the redundant terminal overflow menu remain removed. Validation completed before the subsequent Git commit and publication. Detailed test artifacts remain in ignored local directories.

Final executable: `x64/Release/MicaShell.exe`, product version `0.6.0+248fde7dc2f5463f70b20231af4b2f37b621c4e6`, including the uncommitted fixes. The preceding Release is retained at `x64/.previous-Release-0142c8020bbb49ed87a772c52936b04e`. Source/Debug/Release frontend hash comparison, artifact metadata and fixture-process cleanup are recorded in `artifacts/review-fixes/result.json`. Native screenshots were also inspected for the neutral Mica terminal and translucent Overview cards.

## Toolbar cleanup and Overview palette — 2026-12-01

Removed the duplicate overflow button beside Server and its dedicated menu fields, handlers and state updates. Removed the now-unused host `copy-selection`/`clear-selection` bridge branches. Native right-click clipboard/select/clear actions, terminal keyboard shortcuts and direct session controls retain their existing paths.

Overview statistics and labels use distinct low-saturation translucent sky, indigo, violet and neutral fills, fine borders and coordinated pointer states. Native checks inspect actual tile/chip brushes and capture `overview-light.png`; toolbar verification rejects any replacement overflow menu. Logs and final build metadata are under `artifacts/toolbar-overview`.

Final JavaScript **23 passed**; Debug x64 **0 warnings / 0 errors**; English and Chinese native UI each **37 passed + graceful shutdown**. Evidence: `artifacts/ui-smoke-en-US-8a8e24dbe52d47e38824991e7eb91062/ui-result.json` and `artifacts/ui-smoke-zh-CN-60012337c943472cbdff1ac6dfef7fe7/ui-result.json`. Both include the new Overview screenshot and `overview-palette.json`, plus connected/failure/recovery terminal screenshots confirming the toolbar no longer has the overflow button. Existing direct session actions, clipboard/context menu and SSH recovery paths run in the same checks. Core/SSH protocol implementation was not modified in this cleanup; no fresh Core/protocol suite is claimed. Final review also paired Overview high-contrast hover/pressed background and foreground with SystemWindow/SystemWindowText, using a SystemHighlight border. That resource-only adjustment was checked statically and included in the final successful self-contained Release and actual EXE startup; Windows high-contrast settings were not toggled. Final hashes and fixture-process cleanup are recorded in `artifacts/toolbar-overview/result.json`.



## Light Mica refinement — 2026-12-01

The light workspace surface, toolbar, SFTP dock, inspector, cards, footer and selected tab now use low-opacity neutral white layers (alpha 12–60), replacing the previous high-opacity white/blue-white stack. The terminal remains transparent through both HTML and the WinUI WebView composition bridge. Status lines reset terminal background/inverse attributes before using neutral gray text; real user selection remains intact.

The attached screenshot's terminal and inactive selection colors match the previous frontend palette. That establishes the old visual style but does not identify the user's executable or distinguish an older output directory from cached assets. Terminal origins are now derived from all six shipped frontend files (SHA-256) so subsequent asset changes create a separate WebView cache origin. Native diagnostics record version, executable path, content hash and frontend ready revision; they remain behind the existing diagnostic switch. No user cache or production preferences were deleted.

The native harness checks all eight light panel resources, the actual revision/hash-based source and transparent backgrounds. It captures `workspace-light.png`, `workspace-auth-failed-light.png` and `workspace-auth-recovered-light.png` using actual loopback SSH authentication and recovery. Final results and artifact metadata are recorded in `artifacts/mica-refinement/result.json`.

Final checks: terminal JavaScript **23 passed**; Debug **0 warnings / 0 errors**; English and Chinese native UI each **37 passed + graceful shutdown**. English evidence: `artifacts/ui-smoke-en-US-b0170264125c42078e58893c9767874f/ui-result.json`; Chinese: `artifacts/ui-smoke-zh-CN-f72104f6783849b1bd22e493b7cb42ee/ui-result.json`. Each includes the three light connected/failure/recovery screenshots, `light-workspace-materials.json`, and actual frontend hash/revision in `terminal-light-appearance.json`. An earlier new material assertion read the framework's resource before the application's override; the test now follows resource override precedence. That failed run is retained.

Core and SSH protocol code were unchanged in this palette/cache refinement; earlier Core/protocol results below remain historical. This run exercised actual SSH, SFTP, monitoring and authentication recovery through the native harness instead of claiming a fresh full Core/protocol run. Version remains 0.6.0, with no commit or push. The final self-contained Release and actual published EXE startup passed (`artifacts/mica-refinement/release-build.log`, `publish-startup.log`). All six source/Debug/Release frontend assets match; no fixture app process remains. Exact hashes are recorded in `artifacts/mica-refinement/result.json`.


## 0.6.0 — 2026-12-01

This release removes the local-shell prototype and all launchers. Interface typography is controlled by `GuiFontFamily` in Appearance, with System Default and Noto Sans SC choices; obsolete terminal-family preferences are ignored and removed on a later save. SSH text uses the fixed Consolas monospace stack with independent terminal size. Light terminal rendering is transparent through both WebView/xterm and its WinUI composition bridge, exposing the window’s Mica material. A neutral translucent native fallback is retained for loading.

| Final check | Result | Evidence |
| --- | --- | --- |
| Core, including GUI preference validation and legacy compatibility | 119 passed, 0 failed, 0 skipped | `artifacts/0.6.0/core.trx` |
| Terminal JavaScript / bundled xterm | 22 passed | `artifacts/0.6.0/terminal-tests.log` |
| Actual loopback SSH / SFTP / monitoring | 34 passed | `tools/ssh-smoke/.runs/354afd125941459d832612ef8621a661/result.json` |
| Debug x64 build | 0 warnings, 0 errors | `artifacts/0.6.0/debug-build.log` |
| English native GUI / SSH / shutdown | 37 passed + graceful shutdown | `artifacts/ui-smoke-en-US-bd55575656fb4b6c8ff97185304d6c23/ui-result.json` |
| Chinese native GUI, starting with saved Noto choice / SSH / shutdown | 37 passed + graceful shutdown | `artifacts/ui-smoke-zh-CN-a44855d53616407999446f4ae38c22f0/ui-result.json` |
| Self-contained Release and actual EXE startup | Passed, responsive `MicaShell · SSH Workspace` window, version 0.6.0 | `artifacts/0.6.0/release-build.log`; `artifacts/0.6.0/publish-startup.log` |

The native runs exercise actual interface-font popup selection, persistence, existing workspace and new dialog text, icon-font preservation, terminal monospace/size independence, both light/dark themes and absence of local-shell launchers. The Chinese run starts from a persisted Noto preference to verify startup application. Platform-font inspection confirms SSH ASCII remains Consolas under both GUI choices; Chinese glyph fallback may still use Noto independently of GUI settings. Each run includes `workspace-light.png`, `gui-font-system.png`, `gui-font-noto-sans-sc.png` and dialog screenshots.

A native theme propagation regression was reproduced and fixed by following the pane's inherited ActualTheme after propagation. Further pixel inspection showed the WinUI WebView2 SystemVisualBridge still painted #F3F3F3 despite transparent HTML. Its local SolidBackgroundFillColorBase resource is now transparent, with system high-contrast color behavior retained. Final blank-terminal pixels match the window Mica pixels (232/232/232 in the captured neutral environment), while the earlier bridge painted 243/243/243. Evidence: `artifacts/0.6.0/palette-pixels.json`. A temporary magenta XAML backing probe showed that this external composition bridge reveals the window material, not sibling XAML brush tint; the probe was removed before the final Debug/Release builds.

Earlier attempts are retained as failures: one host-context-menu opening timed out and one native focus check failed while builds/UI activity overlapped. The independent final reruns passed; these results do not prove that every desktop activation timing is race-free. Real high-contrast mode was not toggled; its resource branches were checked without modifying Windows accessibility settings.

Final executable: `x64/Release/MicaShell.exe`, version `0.6.0+248fde7dc2f5463f70b20231af4b2f37b621c4e6`, containing uncommitted changes. Artifact hashes and process cleanup are in `artifacts/0.6.0/result.json`. The preceding output was retained at `x64/.previous-Release-ee3d23ef384f43abb49027af142f34c6`. Tests use isolated profiles and loopback servers; no user SSH server, saved host or production preferences were modified. No Git commit/push was made.

Earlier sections retain historical evidence only and do not describe current local-shell or font behavior.

## Historical local shell prototype — removed in 0.6.0

The workspace now supports installed CMD, PowerShell and WSL sessions alongside SSH through a shared `ITerminalSession` contract. The Windows ConPTY transport handles input, resizing, final output, explicit restart and scoped Windows process cleanup. Launchers are available in the sidebar, Overview and tab `+` menu; individual installed WSL distributions appear in the menu. Local sessions never enter the encrypted SSH host store and expose no remote credentials, SFTP or monitoring controls. Version remains 0.5.0; no Git commit or push was made.

| Check | Result | Evidence |
| --- | --- | --- |
| Core regressions including actual ConPTY lifecycle | 125 passed, 0 failed, 0 skipped | `artifacts/local-shell/core-final.trx` |
| Terminal JavaScript / bundled xterm | 22 passed | `artifacts/local-shell/terminal-tests-final.log` |
| Actual local CMD / PowerShell 7 / Windows PowerShell / WSL | 23 passed | `tools/local-shell-smoke/.runs/21c7ea0a98a64fbfa21e9eceb6d79be6/result.json` |
| Actual loopback SSH / SFTP / monitoring | 34 passed | `tools/ssh-smoke/.runs/0455bdd9985d4c8d8fda9162e703433e/result.json` |
| Debug x64 build | 0 warnings, 0 errors | `artifacts/local-shell/debug-build-final.log` |
| English native UI and graceful shutdown | 36 passed + graceful shutdown | `artifacts/ui-smoke-en-US-e60d775547bf4368b5058acf23552e41/ui-result.json` |
| Simplified Chinese native UI and graceful shutdown | 36 passed + graceful shutdown | `artifacts/ui-smoke-zh-CN-c42af82566104cd5ab9e9252bf5c24e3/ui-result.json` |
| Self-contained Release and actual published EXE startup | Passed, responsive native window | `artifacts/local-shell/release-build-final.log`; `artifacts/local-shell/publish-startup-final.log` |

Both native runs cover actual CMD, PowerShell and installed WSL launchers, rendered command output, switching among local and SSH tabs, stopping/restarting one session without changing the others, normal-exit history retention, closing active/stopped tabs and byte-for-byte preservation of the encrypted SSH host file. Each includes `workspace-local-shells.png`. The published executable is `x64/Release/MicaShell.exe`, reporting `0.5.0+248fde7dc2f5463f70b20231af4b2f37b621c4e6` with these uncommitted changes. Its predecessor is retained under `x64/.previous-Release-7bcc6fc9985340fda08487cef7e90cea`. Final artifact metadata is recorded in `artifacts/local-shell/result.json`.

The local runner constructs output markers through shell expressions so input echo cannot satisfy a check. It verifies real input, 97 x 29 resizing, Chinese output in both PowerShell versions and WSL, WSL foreground Ctrl+C, exit code 7 and final output draining, restart/stop, canceled startup and missing executable failure. Core regressions also verify Windows child cleanup without stopping an unrelated process, CMD Ctrl+C and output exceeding pipe capacity before exit. UI validation uses actual native sidebar launchers and shell-produced markers.

Windows PowerShell needs UTF-8 initialization to preserve Chinese output. Its fallback integration test temporarily removes the Codex test host's private PowerShell 7 `PSModulePath`, then restores it, to exercise normal Windows PowerShell module discovery. Production retains inherited environment, user profiles, execution policies and trust behavior. CMD retains its console code page. Closing a WSL session does not guarantee cleanup of detached Linux tasks; no global `wsl --shutdown` is used. These checks do not prove compatibility with every third-party shell profile or long-running full-screen TUI.

## Historical font investigation and neutral light palette — 0.5.0

The previous font tests read a hidden xterm measurement element, which did not prove that visible glyphs or character dimensions had changed. The production profile had no application log despite diagnostic logging being enabled, because the old logger recorded exceptions only. Its saved font at inspection time was Consolas; no application was running. Source, Debug and Release terminal assets matched, so there was no evidence of an asset version mismatch.

The expanded native test reproduced `0x80040200` during a real font dropdown commit: the synchronous save disabled the settings surface while the native selection was still completing. Saving now occurs after the dropdown closes and its selection call returns. Hidden terminals cache font changes and apply them only after their host becomes visible; a real bundled xterm metrics regression verifies that old width 8 becomes the new width 11 on reveal. Pending choices from replaced settings controls also cannot overwrite a newer choice.

JavaScript regressions now total **22 passed**, including hidden/reveal sizing, zero-size host recovery, and visible font acknowledgement. Native evidence includes the actual popup events, visible row styles, `CSS.getPlatformFontsForNode` platform fonts and screenshots for all choices. In English, actual glyphs use Consolas plus Chinese fallback, Segoe UI plus Microsoft YaHei UI, or Noto Sans SC, respectively. Checks no longer rely solely on the hidden measurement node.

The light terminal uses neutral `#E7E8EA` with matching native/WebView backgrounds and neutral selection colors, following the user's selected palette. Optional application logs now record `Terminal font preference saved` and `Terminal font rendered` without recording terminal contents, hosts or credentials. The user's configuration and diagnostic preference were not modified.

Final verification: Debug build **0 warnings / 0 errors**, terminal JavaScript **22 passed**, English and Chinese native UI each **35 passed + graceful shutdown**, and self-contained Release publish plus actual published EXE startup **passed**. Final native evidence is `artifacts/ui-smoke-en-US-14e5ec7eec214daab713129125b880cd/ui-result.json` and `artifacts/ui-smoke-zh-CN-2e5bc797c322445aacc6a2a0d4a9cde6/ui-result.json`. Each directory includes `font-popup-events.jsonl`, `font-popup-*.json` platform-font results, and screenshots. Build/JS/startup logs are under `artifacts/font-investigation/`. The immediately previous Release was retained in `x64/.previous-Release-ee60f82ed7384446aed0e2a2d8944c85`.

## Historical feedback fixes — 0.5.0

The current 0.5.0 workspace additionally fixes authentication recovery on Reconnect, adds System Default / Noto Sans SC terminal fonts without changing defaults, and applies a muted sage-gray light terminal palette.

| Check | Result | Evidence |
| --- | --- | --- |
| Core complete regressions | 117 passed, 0 failed | `artifacts/feedback-fixes/core.trx` |
| Terminal JavaScript | 19 passed, 0 failed | `artifacts/feedback-fixes/terminal-tests.log` |
| Actual SSH / SFTP / monitor protocols | 34 passed | `artifacts/feedback-fixes/ssh-smoke.log`; `tools/ssh-smoke/.runs/c5fb370444e24f81a80c9a6b64fbd1b8/result.json` |
| Debug x64 build | 0 warnings, 0 errors | `artifacts/feedback-fixes/debug-build.log` |
| English native UI and graceful shutdown | 34 passed + graceful shutdown | `artifacts/ui-smoke-en-US-0c67f460c3dd48409bdf5a63a8ef4b22/ui-result.json` |
| Simplified Chinese native UI and graceful shutdown | 34 passed + graceful shutdown | `artifacts/ui-smoke-zh-CN-0b3d801f9cde4d28b80ddba477091b2a/ui-result.json` |
| Self-contained Release build and published EXE startup | Passed, responsive native window | `artifacts/feedback-fixes/release-build.log`; `artifacts/feedback-fixes/publish-startup.log` |

The native authentication regression uses actual loopback SSH with incorrect passwords, missing/invalid keys, and an incorrect encrypted-key passphrase. It manipulates the actual recovery dialog controls, verifies same-tab connection recovery, verifies that cancel and repeated entry preserve the failed tab, and reads the vault back to confirm rejected credentials never replace saved credentials. SFTP/monitor channels are rebuilt with the corrected credentials. A normal later reconnect requires no recovery prompt. Pending-save cancellation, invalid tab state, and changed authentication settings are also covered.

The current test executable is `x64/Release/MicaShell.exe`, reporting `0.5.0+248fde7dc2f5463f70b20231af4b2f37b621c4e6` with the uncommitted feedback fixes included. The immediately previous Release is retained in `x64/.previous-Release-e8d5aa3ca4bc407c9c925fe099926ff8`.

All three font choices are persisted through actual Settings controls and checked against the live xterm font measurement element; font size remains unchanged. The light background is checked in the live WebView DOM and actual screenshots were inspected. Noto Sans SC is installed on this test computer; machines without it use local system fallbacks. No font download, real server connection, user clipboard operation, or production profile mutation was performed. See [REVIEW.md](REVIEW.md) for the behavior and retained limitations.

## Earlier review workspace — 2026-11-30

**MicaShell 0.5.0**, Windows 11 x64, .NET 10.0.403 / Windows App SDK 2.2.0. This validation includes the pre-existing uncommitted UI changes and the fixes documented in [REVIEW.md](REVIEW.md); no version increment or Git commit was made.

| Check | Result | Evidence |
| --- | --- | --- |
| Core complete regressions, including interrupted vault rotation and concurrency | 111 passed, 0 failed | `artifacts/review-2026-11-30/final-core.trx` |
| Terminal JavaScript and actual bundled xterm parser | 18 passed, 0 failed | `node --test src/TerminalSsh.App/Terminal/tests/terminal.test.cjs` |
| Actual SSH, SFTP, Linux monitor protocols | 34 passed | `tools/ssh-smoke/.runs/c1c353899de644e1ae6ea0db24587021/result.json` |
| Single-instance and profile process isolation | 9 passed | `tools/settings-smoke/.runs/c61284a97ac14119b5ec8228e40b49a7/result.json` |
| English native WinUI workflow and graceful shutdown | 31 passed + graceful shutdown | `artifacts/ui-smoke-en-US-878b535ab13a4a50855853547ad11e45/ui-result.json` |
| Simplified Chinese native WinUI workflow and graceful shutdown | 31 passed + graceful shutdown | `artifacts/ui-smoke-zh-CN-c882955c333b495f90288c071682de9b/ui-result.json` |
| Debug x64 build | 0 warnings, 0 errors | `x64/Debug/MicaShell.exe` |
| Isolated publish failure, conflict, rollback and repeatability | 6 passed | `artifacts/publish-script-37835a627946428e9005f999bee756d2/result.json` |
| Actual self-contained Release publish | Passed; previous output retained | `build.ps1 -Publish` |
| Published assets and actual executable startup | Passed, responsive native window | `artifacts/publish-result.json` |

Both local executables report `0.5.0+248fde7dc2f5463f70b20231af4b2f37b621c4e6`; the source includes uncommitted changes. No user server or production profile was used. SSH fixtures bind to loopback; application startup and UI checks use isolated profile directories. English UI used `-DiagnosticLogging`; Chinese UI used the default logging setting. `tools/run-ui-smoke.ps1 -DiagnosticLogging` enables logs only in its disposable fixture profile.

New checks cover wrong master passwords followed by success/cancel, delayed settings saves, corrupt credential errors, blocked startup with a recovery retry, cancellation during credential loading, host filtering without changing the active terminal, and delayed paste across a real automatic reconnect. HighContrast checks verify system-resource selection without changing Windows settings. Screenshot visibility checks caught an unsupported event subscription during integration; this was fixed using desktop color-change notifications, and both final suites passed without weakening the checks.

Vault failure tests use actual Windows file sharing failures and fresh vault instances, rather than a power-loss experiment. SFTP mode tests use real protocol exchanges against a Windows fixture that models POSIX modes, rather than a real Linux ACL test; UID/GID, ACLs and xattrs are not preserved by the mode fix. WAN soak, silent black-hole detection, sustained high-output buffering, actual global HighContrast switching, minimum-width/long-name layouts, native file pickers and real clipboard interaction remain outside the established results. The roadmap and exact review scope are in [REVIEW.md](REVIEW.md).

## Historical validation — 2026-11-29

The following sections describe **Terminal SSH 0.4.0**. Their results and paths are retained as historical evidence and do not replace the current workspace results above.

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

The first incomplete fixture run triggered an existing global `DOTNET_DbgMiniDumpName` configuration and wrote a dump under `%LOCALAPPDATA%\CrashDumps` (11,960,395 bytes). That external file was not deleted or modified afterward. The final protocol, native GUI and publish smoke runners explicitly disable inherited .NET crash-dump creation for their child processes. No global environment setting was changed.

Completed smoke runners stop their disposable integration servers and test app processes. Test keys and results remain only under ignored local test/artifact directories and are excluded from publish inputs.
