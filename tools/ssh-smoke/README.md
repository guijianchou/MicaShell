# SSH integration smoke tests

This harness runs the production `TerminalSsh.Core` transport against a real SSH server bound only to `127.0.0.1` on a dynamically selected port. It uses generated disposable Ed25519 keys and fixed test-only credentials, never the user's SSH configuration or remote hosts. The server process is terminated in `finally`.

Requirements: .NET 10 SDK and Python 3.10+ with `venv`. From the repository root:

```powershell
.\tools\ssh-smoke\run.ps1 -Python 'C:\path\to\python.exe'
```

Use `-WorkspaceOnly` to run only SFTP and telemetry checks while diagnosing a change. The default command always runs the full suite.

The runner installs pinned AsyncSSH and bcrypt into an isolated `.venv` under this directory. It disables inherited .NET crash-dump settings for test child processes and restores the calling PowerShell environment afterward. Prefer this runner on machines with shared crash-dump paths. After dependencies are installed, the direct command is:

```powershell
dotnet run --project tools\ssh-smoke\SshSmoke.csproj -- tools\ssh-smoke\.venv\Scripts\python.exe tools\ssh-smoke
```

The test exits nonzero on any failure and prints each passed check. Successful runs retain `result.json` and generated fixture keys in `.runs/<run-id>/`, which is ignored by Git. These keys authenticate only to the already-terminated test process.

The 31 checks cover:

1. Password authentication, interactive PTY, and UTF-8 input/output.
2. Remote PTY window-size changes.
3. Recovery after forced transport termination, including usable input/output afterward.
4. Manual disconnect suppressing reconnection.
5. Known-host trust persistence across session/store instances.
6. Rejection of a changed host key without an override prompt or retries.
7. Rejection of an invalid password without retries.
8. OpenSSH Ed25519 private-key authentication.
9. Encrypted OpenSSH Ed25519 private-key authentication.
10. Normal remote shell exit without reconnection.
11. Immediate remote shell exit and delivery of final output.
12. Cancellation while host-key confirmation is pending.
13. Host-key confirmation taking longer than the SSH handshake timeout.
14. Server disappearance causing the configured bounded retry policy to finish.
15. Cancellation during reconnect backoff.
16. SFTP connection with persisted trust, home resolution, and directory metadata.
17. Creating/listing a Unicode directory.
18. Uploading/downloading binary bytes with Unicode file paths.
19. Replacing existing transfer targets without temporary-file residue.
20. Renaming/deleting files and removing empty directories.
21. Cancelling a live download while preserving its existing local target.
22. Cancelling a live upload while preserving its existing remote target.
23. Parsing deterministic Linux metric output delivered over an SSH exec channel, including CPU deltas and KiB-to-byte conversion.
24. Rejecting a changed host key for SFTP connections.
25. Refusing to overwrite an existing remote file without explicit replacement.
26. Preserving a destination created by another actor while an upload is in flight.
27. Refusing to overwrite an existing local file without explicit replacement.
28. Reading server identity, CPU model/core count, load and network rates without first opening SFTP.
29. Independent monitor connections reject changed server keys.
30. CPU and network sampling baselines reset after the monitor transport reconnects.
31. Monitoring still works for an account whose SFTP subsystem is disabled.

The SFTP server is rooted in the temporary run directory. Fixture delays make cancellation occur during an actual file transfer. Cancellation must complete within five seconds and preserve the final target. The upload test reconnects and permits up to twenty seconds for Windows server handles to drain before asserting temporary-file cleanup; ordinary workspace operations must remain usable meanwhile. If an application exits before reconnecting, an interrupted upload can leave a hidden `.partial` on the remote server.

The fixture implements an SSH shell protocol for assertions, not a full operating-system shell. Linux telemetry values are deterministic responses over a real SSH exec channel; these checks validate command transport and parsing, not measurement of a real Linux host. They do not validate remote `tmux`, Windows rendering/input behavior, WAN/proxy/firewall behavior, or time to detect a silent TCP black hole. In particular, reconnection establishes a new shell unless remote session persistence such as `tmux` is available.
