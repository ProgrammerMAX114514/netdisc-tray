# Changelog

All notable changes to this project. The format follows
[keepachangelog.com](https://keepachangelog.com/); versions follow semantic
versioning (`MAJOR.MINOR.PATCH`). Per-release notes live on the
[releases page](https://github.com/ProgrammerMAX114514/netdisc-tray/releases).

## [Unreleased]

## [0.1.1-beta] - 2027-01-02

### Changed

- Adapter enumeration runs off the UI thread and the WMI query times out after
  five seconds; a timeout is an incomplete observation. The post-command state
  wait uses a monotonic clock with a 500 ms re-read interval.
- Status refreshes carry a request sequence and the coordinator version. A
  result superseded by a newer request, a switch, a pause or disposal is
  discarded without reconciling the journal or repainting the tray; bursts of
  address events coalesce into one queued refresh, and a switch pauses refreshes
  until it finishes. Repeated catalog-failure, incomplete-observation and
  unknown-state warnings are limited to one every five minutes and reset when
  the condition clears.
- The hardware test plan now includes TC-27 (the logon task is registered
  through the COM API without a task file and never overwrites a foreign task)
  and TC-28 (a decoy `netsh.exe` or `pnputil.exe` in the tray's working
  directory cannot intercept a switch), and the documentation was reconciled
  with the hardened behaviour.

### Fixed

- `ProcessRunner` drains both output pipes incrementally and keeps only the
  first 4,096 characters per stream instead of reading them to the end into
  memory. One deadline covers starting the child, waiting, killing and draining;
  after a kill the pipes get a two-second drain window, after which the readers
  are cancelled, both streams are closed and the call returns `TimedOut` with
  the captured prefix, so a lingering descendant or a failed kill cannot block
  the switching path indefinitely.
- Adapter enablement is three-valued (enabled, disabled, unknown) and each
  enumeration reports completeness. A missing WMI device row, a null
  `NetEnabled`, a failed WMI query or a partial read is unknown instead of
  falling back to enabled. Incomplete observations and unknown states fail
  closed across disconnect, reconnect, startup recovery, `Observe`, rollback
  verification and `--force-enable-all`: no switch is reported successful, the
  journal is kept, and the tray shows `Status: adapter query failed` instead of
  connected. `NetshAdapterSwitcher` only acts on and verifies a known state from
  a complete observation, and the `pnputil` fallback uses the PnP id from the
  live snapshot. A command whose re-read window expires reports
  `observation_incomplete` or `state_unknown` in its detail when the last
  observation was incomplete or the target state was unknown; a known unchanged
  state carries no detail. A disconnected state keeps its own display when the
  observation is incomplete; only a connected state shows the query-failed
  display.
- A disconnect that cannot write the state journal now clears any journal record
  and returns to `Connected` with `JournalWriteFailed` instead of entering
  `Faulted`. Nothing has been touched at that point, so the tray stays connected
  and the next request retries the disconnect rather than trying to reconnect
  from a journal that was never written. Every non-fatal journal write failure is
  handled and logged as `toggle.journal_write_failed`.
- `FileAppLog` checks and sets its disposed flag under the same lock as the
  writer, so a write that overlaps with `Dispose` cannot reopen the log after it
  was closed. Every write path catches non-fatal exceptions, including non-I/O
  failures from path validation and a failing or disposed stream; a field value
  whose `ToString` or `IFormattable.ToString` throws is recorded as
  `<unformattable>` without losing the event or the other fields, and a null
  field array is tolerated.
- Startup preparation runs inside the top-level boundary, including the
  protected-directory checks and log creation. An unexpected failure while
  preparing either directory or opening the log is reported with an error dialog
  (none with `--autostart`) and exits with code `2` instead of escaping before
  the tray icon appears; the failure detail contains only exception type names,
  never messages or paths.
- Disposing `ToggleCoordinator` no longer disposes the `SemaphoreSlim` under an
  in-flight operation. `Dispose` sets a disposed flag and returns immediately;
  an operation that already holds the gate finishes and releases it normally,
  and later requests and observations are rejected with `Busy` without touching
  adapters, the journal or the state. Disposal and gate acquisition share a lock
  so no request can slip in after disposal.

### Security

- State and logs moved from `%LOCALAPPDATA%\NetDiscTray` to
  `%ProgramData%\NetDiscTray`. The root and `logs` directories must be real
  directories owned by SYSTEM or Administrators with a protected DACL (SYSTEM
  and Administrators full control, Users read/execute) and a High integrity
  no-write-up label; a pre-created directory, junction, wrong owner or looser
  ACL refuses startup instead of being taken over. A valid legacy journal is
  validated, imported, backed up under `legacy\` with a SHA-256 file and only
  then removed; an invalid legacy file is quarantined and not imported. Recovery
  still does not re-classify adapters, uses the live snapshot connection name and
  PnP id, and rejects a journal/live PnP mismatch with `pnp_mismatch`. Journal
  temporary files use random names, and journal and log paths reject reparse
  points.
- The state journal is validated strictly before use: at most 1 MiB and 1024
  entries, required fields, non-blank identifiers and a PnP device id without
  control characters and at most 512 characters. `StateJournal.Read` quarantines
  an invalid file; `StateJournal.Inspect` performs the same validation without
  creating, logging, renaming or deleting anything, and the selftest uses it for
  `--status` and `--plan`.
- The switching tools are started by absolute path under the system directory
  (normally `%SystemRoot%\System32`), and `ProcessRunner` runs every child with
  that directory as its working directory and rejects a relative or bare
  executable name, so the working directory and search path cannot redirect an
  elevated tool.
- `Start with Windows` registers the logon task in memory through the Task
  Scheduler COM API instead of writing a task XML under `%LOCALAPPDATA%` and
  running `schtasks.exe /Create /XML`. The task is created with `TASK_CREATE`
  so an existing definition is never overwritten; a same-named task with a
  different definition is reported as a conflict, and the definition is read
  back after create and delete (a failed read-back removes and confirms the
  task).
- The VirusTotal gate validates the API response before judging it: the report
  id must equal the local SHA-256, every per-engine category must be known, and
  the per-category stats must equal the counts derived from the engine results.
  Detections are limited to `malicious` and `suspicious` and require an
  allowlist match for both engine and category; `undetected`, `harmless`,
  `timeout`, `confirmed-timeout`, `failure` and `type-unsupported` are recorded
  but do not block. Unknown categories, inconsistent stats, malformed responses
  or invalid allowlists fail closed, and the Markdown summary escapes table
  separators and newlines. `tests/test_vt_scan.py` covers these paths and runs
  in the `Text hygiene` CI job.
- Every workflow action is pinned to a full commit SHA with its release version
  in a trailing comment, and every project commits a `packages.lock.json`
  generated with `RestorePackagesWithLockFile`. `NuGet.config` limits restore to
  nuget.org, and local and CI restores run with `--locked-mode`, so project
  files and resolved packages cannot drift apart unreviewed. `global.json` pins
  SDK 10.0.401 exactly (`rollForward: disable`), so SDK-selected implicit
  packages such as `Microsoft.NET.ILLink.Tasks` resolve to the same version
  locally and on the runner.
- Release publishing is started only by `workflow_dispatch` from `main` with an
  existing signed version tag. The workflow verifies the annotated tag with the
  repository public key and pinned fingerprint, requires the tag commit to be an
  ancestor of `origin/main`, builds in a secretless read-only job, binds the
  artifacts with a SHA-256 manifest, scans in a job bound to the `release`
  environment (independent reviewer, self-review prevented, `main` only), and
  publishes through a pinned release action only after re-hashing the zip,
  `SHA256SUMS.txt` and release notes in a second `release`-environment job.
  `VT_API_KEY` lives only in that environment secret.
- Log entries no longer carry exception messages: an exception is recorded by
  its type name and HRESULT only, because a message can embed an absolute path
  and with it a user name. A failed shell start records the target kind
  (`log_folder` or `about_link`) instead of the path. Event names, keys and
  values replace control characters, whitespace, `=` and quotes with `_`, so
  field content cannot forge a field or a line.

## [0.1.0-beta] - 2026-12-20

### Changed

- Publish defaults to a framework-dependent single file of about 0.6 MB that
  needs the .NET 10 Desktop Runtime on the target machine. Add
  `-p:SelfContained=true` for a roughly 103 MB build that carries the runtime.

### Added

- Adapter classification as a pure function: loopback, tunnel, virtual
  description markers, PnP enumerator whitelist, WMI `PhysicalAdapter` flag and
  a no-hardware-address fallback. Ambiguous cases are excluded.
- Adapter enumeration that merges `NetworkInterface` with the WMI device view,
  so disabled devices remain visible to recovery.
- Rolling application log under `%LOCALAPPDATA%\NetDiscTray\logs`, with
  retention and no personal data.
- Read-only diagnostics tool (`tools/NetDisc.Selftest`) with stable exit codes,
  safe on hosted CI runners.
- Tray host: notification icon drawn at runtime in four states, single instance
  guard, `requireAdministrator` manifest with per-monitor DPI awareness, and
  unhandled exception boundaries.
- Switching engine: write-ahead state journal with an atomic write and a
  quarantine for unreadable files, a `netsh` wrapper that passes an argument
  list, times out and verifies the device state, and a coordinator that rolls
  back adapters already changed when a later one fails.
- Startup reconciliation of a journal left by an interrupted run, before the
  tray icon appears.
- One tray menu command that disconnects while connected and reconnects
  otherwise, with busy, disconnected and faulted states, and a dialog that
  describes what happened when a switch fails.
- Hardware test plan in `docs/testing.md` and `docs/testing.zh-CN.md`.
- Double click on the tray icon sends the same switch request as the menu
  command, through the same gate. A request that arrives while one runs is
  dropped, and the failure dialog is shown before the busy flag clears so a
  second double click cannot start a switch from behind it.
- The tray follows the machine: an address change and a thirty second poll
  reconcile the state against the device state, so an adapter enabled outside
  the tool, or a USB adapter that was unplugged, drops the journal and returns
  the icon to connected without a restart. The reconcile never writes an
  adapter, and a faulted state is left for an explicit request or the next
  start.
- Enabling an adapter falls back to `pnputil /enable-device` against the device
  node when `netsh` rejects the command or the state does not change, verified
  through WMI `NetEnabled` like any other switch.
- `NetDiscTray.exe --force-enable-all` enables every disabled adapter the
  classifier includes, clears the journal once all are verified enabled, and
  exits 0 on success. It requires the tray to be exited first.
- The Exit command is disabled while a switch runs and the handler refuses a
  queued click, so the process cannot be closed halfway through an operation.
- `Start with Windows` in the tray menu registers a logon task through
  `schtasks.exe` and a generated XML document, and removes it when unchecked.
  The task runs as the current user (principal named by SID) with the highest
  privileges available to that user, not as SYSTEM. The executable must be
  strictly inside `%ProgramFiles%` or `%ProgramFiles(x86)%`; existence is
  verified after create and delete.
- Release workflow now runs a VirusTotal gate before creating the GitHub release:
  `tools/vt_scan.py` uploads the executable when its hash is unknown, accepts
  detections from engines recorded in `tools/vt-allowlist.json` (currently only
  SecureAge APEX, an AI heuristic false positive on the single-file bundle), and
  fails the job on any other malicious or suspicious verdict. The JSON report is
  uploaded as an artifact and written to the job summary; the job needs the
  repository secret `VT_API_KEY`.
- `About` in the tray menu shows the build version and a clickable GitHub link.
  The version lives in `Directory.Build.props` as the single source of truth for
  assembly metadata, the dialog and the release workflow; a local build from a
  working tree with uncommitted changes appends `-dirty` to the display version.
- Release workflow (`.github/workflows/release.yml`): pushing a signed version
  tag builds and tests the tree, publishes the default framework-dependent
  single file, refuses to publish unless the tag, the `<Version>` in
  `Directory.Build.props` and the executable's `ProductVersion` agree, packages
  `netdisc-tray.win64.zip` with `SHA256SUMS.txt`, and creates the GitHub
  release with notes from `.github/release-notes/<tag>.md` when present.
- Disconnecting is refused inside a Remote Desktop session (`RemoteSessionBlocked`,
  log event `toggle.remote_session_blocked`): nothing is written or touched.
  Reconnect, startup recovery and `--force-enable-all` are always allowed, and
  `--allow-remote` lifts the refusal explicitly. The check reads the Windows
  session flag, so a third-party remote control tool is not detected.

### Changed

- Reconnect no longer enables every disabled physical adapter when the state
  journal is missing. It reports `JournalMissing` and touches nothing, because
  after the journal is gone a disable this tool made and a disable the user made
  are indistinguishable. The previous behaviour contradicted the guarantee
  stated in `SECURITY.md`.
- The status line reads `Status: connected (no adapters)` instead of
  `(0 adapters)` when no physical adapter is enabled.

- CI now runs the real build, unit tests, formatting check, text hygiene gate
  and a single-file publish, replacing the previous failing skeleton.
- GitHub Actions moved to Node 24 capable majors: `checkout` v7,
  `setup-dotnet` v6, `cache` v6, `upload-artifact` v7, `setup-python` v7.
- Text hygiene moved from an inline workflow script to `tools/text_hygiene.py`,
  which fixes path splitting and CRLF whitespace detection and exempts Chinese
  documentation (`.zh` file names) from the ASCII rule only.

### Fixed

- A disabled adapter was reported as enabled as long as the network stack kept
  returning its interface, so a switch could not observe its own result and
  failed with `StateNotObserved` on a device it had just disabled. The enabled
  flag now comes from WMI `NetEnabled`, not from the presence of an interface.
- A failed switch cleared the journal when the rollback list happened to be
  empty, which claimed the machine had been restored while the first adapter
  could still be offline. The outcome is now verified by reading the adapters
  back, and the journal is kept unless every target is confirmed enabled.
- An adapter that disappeared before the rollback is no longer treated as a
  failed restore, so an unplugged USB adapter cannot pin the state at `Faulted`.

