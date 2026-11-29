# Settings infrastructure process smoke

Run `.\tools\settings-smoke\run.ps1` from the repository root on Windows with the .NET 10 SDK.

The harness compiles the production single-instance and tray source files directly without WinUI or extra packages. It runs nine process-level checks of profile isolation, normalization, concurrent activation, startup races, graceful exit, forced process termination, bounded failure, cancellation, and disposal from a different managed thread. Each run uses its own disposable profile directories under `.runs`; it never activates the user's application or injects input into a window. Only child processes created by the harness are terminated. Crash-dump generation is disabled for all test processes.

`result.json` records a successful run. Notification icon interaction and actual window hide/restore require the application's separate native smoke harness; this process suite only compile-checks the tray service.
