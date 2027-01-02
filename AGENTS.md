# AGENTS.md

Instructions for automated coding agents working in this repository. Read this
file, then `CONTRIBUTING.md`, then `docs/architecture.md` before changing code.
`CONTRIBUTING.md` is the binding process document; this file condenses what an
agent gets wrong most often.

## What this project is

A Windows tray tool that disconnects a machine by disabling its physical network
adapters, and reconnects by enabling them. .NET 10, WinForms `NotifyIcon`, no
installer.

**Current state matters more than the design.** The tree enumerates adapters,
classifies them, writes a log, shows a tray icon with one switch command, and
contains the switching engine: journal, `netsh` with a `pnputil /enable-device`
fallback for enables, rollback and startup reconciliation. The menu command and
startup reconciliation call the same coordinator. A double click on the icon
sends the same request. A refresh on address events and a thirty second poll
reconcile the state against the device state through `Observe`, which never
writes an adapter. Enumeration runs off the UI thread with a five second WMI
timeout; each refresh carries a request sequence and the coordinator version,
and a result superseded by a newer request or a switch is discarded without
reconciling the journal or repainting the menu. Repeated failure,
incomplete-observation and unknown-state warnings are rate-limited to one every
five minutes. Enablement is three-valued: an incomplete WMI observation or
an unknown state never counts as enabled or restored, keeps the journal, and
makes switching and observation fail closed. `--force-enable-all` enables every
disabled physical adapter and clears the journal once all are verified; the Exit
command is disabled while
a switch runs. A disconnect is refused inside a Remote Desktop session, with
`--allow-remote` as the explicit override; reconnect, startup recovery and the
forced enable are never refused. `Start with Windows` in the menu registers or
removes the logon task in memory through the Task Scheduler COM API
(`Schedule.Service`); no task file is written to disk, an existing task with a
different definition is reported as a conflict instead of overwritten, and the
definition is read back after every change. The task runs as the current user
with the highest privileges available to that user (not SYSTEM), and only
accepts an executable inside Program Files. `About` shows the
build version and the repository link. State and logs live under
`%ProgramData%\NetDiscTray`, with a protected SYSTEM/Administrators write and
Users read-only DACL and a High no-write-up label; a pre-created directory,
reparse point, wrong owner or looser ACL refuses startup, and the legacy
User AppData journal is imported once after validation and backed up. Release
artifacts pass a VirusTotal gate
(`tools/vt_scan.py` with `tools/vt-allowlist.json`) before publication. Never
describe planned behaviour in the present tense, in code comments, README, `SECURITY.md`
or a pull request body.

## Non-negotiable design rules

These are load-bearing. A change that violates one will be rejected even if it
makes a test pass.

1. **Ambiguity resolves towards exclusion.** `AdapterClassifier` drops an adapter
   it cannot positively identify as physical. Disabling a virtual adapter breaks
   VPN or container networking; missing a physical one is visible in the read-only
   diagnostics. Do not add an "include virtual adapters" switch, a confidence
   override or a user-supplied filter to work around a classification gap. Fix
   the marker list and add a test instead. The same rule applies to device state:
   when the WMI device view is unavailable or omits the adapter its enablement is
   unknown, never enabled.
2. **The agent never runs a switch.** The development machine is not a test
   target: a successful disconnect ends the session that would report the result.
   Real switching is verified by the owner on hardware, following
   `docs/testing.md`, with a snapshot or restore point and a local console.
   Agent-side verification stops at the read-only selftest. Do not run the tray
   executable, and do not call `DisconnectAsync`, because the code "looks
   correct".
3. **Localized console output is not a contract.** `netsh` and `pnputil` write
   differently depending on the system language, so the switcher uses the exit
   code and a re-read of the adapter state and never parses stdout. The output
   is captured for the log only.
4. **Order of operations.** The state journal is written and flushed before the
   first adapter is touched, and a failed write stops the operation, returns the
   state to `Connected` and reports `JournalWriteFailed`: nothing was touched, so
   `Faulted` would point the next request at a journal that does not exist. Do
   not reorder that to save a round trip.
5. **Failure polarity is inverted in two places, and must stay inverted.**
   `FileAppLog` never throws for a runtime failure, because logging must not take
   the process down: its disposed flag and writer are guarded by the same lock,
   every write path catches non-fatal exceptions, and a field formatter that
   throws is replaced with a fixed token instead of propagating.
   `StateJournal.Write` throws, because a switch must not proceed without a record
   of what to undo. Keep that split.
6. **No device identifiers or personal data on disk.** Nothing read by a human
   or written to disk may carry a MAC address, SSID, IP address, host name, user
   name or a path under a user profile. The log records timestamps, event names
   and fields such as the adapter count; an exception is recorded as its type
   and HRESULT only (never its message), and a failed shell start names the
   target kind (`log_folder`, `about_link`) rather than the path. Every log field
   is sanitized: control characters, whitespace, `=` and quotes become `_`. The
   journal records the connection name, the interface id and the PnP device id,
   and stops there.
7. **Processes are started in exactly two places, always with an argument list.**
   `TrayApplicationContext.TryStartShell` opens the log directory and the About
   dialog's repository link through the shell. `ProcessRunner` runs the
   switching tools (`netsh.exe` and, as an enable fallback, `pnputil.exe`) by
   absolute paths under the system directory (normally
   `%SystemRoot%\System32`), with that directory as the working directory. The
   logon task is registered through the Task Scheduler COM API, not by starting
   a process. Do not add a third site, never concatenate a command line, and
   never start a tool by a bare or relative name.
8. **Text is ASCII and assets are generated.** Every tracked file is ASCII except
   files whose name contains `.zh`; `tools/text_hygiene.py` also enforces a final
   newline, no trailing whitespace and LF line endings, so a "just add a Chinese
   comment" edit fails CI. User visible text lives in `src/NetDisc.App/Strings.cs`
   rather than inline in a form. No binary assets: icons are drawn at runtime by
   `TrayIconFactory`, because an `.ico` or `.png` fails the gate.
9. **Startup preparation is contained.** `StartupBootstrap.Prepare` ensures the
   protected directories and creates the log, and the whole sequence in
   `Program.Main` runs inside the top-level try, including directory preparation
   and log creation. A failure before the log exists is still reported with a
   dialog (none with `--autostart`) and exits with code `2`; never move that
   preparation back outside the boundary or make the fallback message depend on
   the log.
10. **Disposal never waits for a switch or releases its gate.**
    `ToggleCoordinator.Dispose` sets a disposed flag under a short lock and
    returns immediately; it never calls `SemaphoreSlim.Dispose` and never waits
    for an operation in flight. An operation that already holds the gate
    finishes normally and releases it, while later requests and observations
    return `Busy` without touching adapters, the journal or the state.
    `TryEnter` and `Observe` check the disposed flag and acquire the gate under
    the same lock so no request can slip in after disposal.

## Code conventions

- Warnings are errors (`TreatWarningsAsErrors` in `Directory.Build.props`).
  Analysis level is `latest-recommended`. Fix the finding, or suppress it at the
  narrowest scope with a written reason. Never lower the level to get a change
  through.
- `NetDisc.Core` must not reference WinForms. It holds adapter classification,
  process execution, the journal, switching, logging and diagnostics, and is unit
  tested without a UI.

## Before opening a pull request

The gates are build, test, format and text hygiene. `restore` is their
prerequisite, and the selftest is a read-only check that must exit 0 rather than a
gate:

```
dotnet restore NetDisc.slnx --locked-mode
dotnet build NetDisc.slnx -c Release --no-restore
dotnet test tests/NetDisc.Core.Tests/NetDisc.Core.Tests.csproj -c Release --no-build
dotnet format NetDisc.slnx --verify-no-changes --no-restore
python tools/text_hygiene.py
python -m unittest discover -s tests -p "test_*.py"
dotnet run --project tools/NetDisc.Selftest -c Release --no-build -- --status   # read-only, exit 0
```

Restore is locked by the committed `packages.lock.json` files; after changing a
`PackageReference`, run `dotnet restore NetDisc.slnx --force-evaluate` and commit
the lock file. Workflow actions are pinned to full commit SHAs (see
`docs/development.md`).

Report the numbers you actually observed, with the command that produced each.
A test count carried over from another branch is a factual error, and reviews are
permanent. Confirm the branch you are on before quoting a figure.

`tools/NetDisc.Selftest` enumerates and classifies adapters and changes nothing.
When writing about a shell command in documentation, state which of the two it
is: a read-only check, or something that changes network state.

## Commit and pull request mechanics

- Branch from `main` with `feat/`, `fix/`, `docs/`, `ci/`, `test/` or `chore/`.
  Conventional commit prefixes; one logical change per commit.
- Every authored commit must carry a GPG signature. Verify by reading the
  `gpgsig` header of the commit object (`git cat-file -p HEAD | grep -c
  '^gpgsig'`); `%G?` reports "no signature" when the agent is unreachable even
  for a correct signature.
- One pull request at a time. Do not push after a review is requested: apply all
  feedback at once, then request review again.
- Merge with a merge commit only. Squash and rebase rewrite commits under the
  GitHub identity and destroy their signatures. Branch protection enforces this,
  so a squash attempt fails rather than silently rewriting history.
- Read every review body before merging, not only the final approval.
- Findings marked non-blocking or nit still need disposal: fix them here, or
  record why they are deferred. If a review is rejected, fix the cause; do not
  argue the finding down in a reply.

## Environment notes

- The SDK is pinned to 10.0.401 by `global.json` with `rollForward: disable`. A
  different SDK version is a hard error by design, because the SDK bundle also
  selects implicit packages such as `Microsoft.NET.ILLink.Tasks`; do not
  override it to make a build run.
- A local antivirus product has flagged a test assembly as a downloader once
  (one engine out of 69; see `SECURITY.md#antivirus-false-positives`). A symptom
  observed on one development machine, not a repository record: the build fails
  with `MSB3030` because the assembly is deleted from `obj/.../` after the
  compiler writes it, while the `.pdb` beside it survives. The fix is an
  allow-list entry for the repository directory, not a code change. Never
  restructure code or drop a test to satisfy a scanner.
- `.workbuddy/` holds local memory, ledgers, handover notes and the review token
  helper. It is a project asset, not a cache: do not delete it, do not rename its
  files, do not commit it.

## Where things are

| Path | Role |
| --- | --- |
| `src/NetDisc.Core/Adapters/AdapterClassifier.cs` | Ordered decision table, exclusion first; ten rows in `docs/architecture.md` |
| `src/NetDisc.Core/Adapters/WindowsAdapterCatalog.cs` | `NetworkInterface` plus WMI, merged |
| `src/NetDisc.Core/Autostart/` | Executable path allow-list, `ITaskScheduler`/COM `WindowsTaskScheduler`, `AutostartManager` |
| `src/NetDisc.Core/Logging/` | `FileAppLog` (daily log, size rollover, never throws), `AlertThrottle` (five-minute warning limit) |
| `src/NetDisc.Core/Processes/ProcessRunner.cs` | Child process, argument list, bounded streams, deadline and kill-drain timeout |
| `src/NetDisc.Core/State/` | `StateDocument`, `StateJournal` (atomic write, strict validation, read-only `Inspect`), `LegacyJournalMigrator` |
| `src/NetDisc.Core/Storage/` | `ProtectedStorageLayout` policy/validation, `WindowsStorageSecurity` ACL/label creation and readback, `PathSafety` reparse-point checks |
| `src/NetDisc.Core/StartupBootstrap.cs` | Contained startup boundary: protected directories and log creation |
| `src/NetDisc.Core/Switching/` | `ToggleCoordinator`, `NetshAdapterSwitcher` (with `pnputil` enable fallback), `StatusRefreshCoordinator`, `TrayStatusDisplay`, `WindowsSessionProbe`, rollback |
| `src/NetDisc.App/TrayApplicationContext.cs` | Tray icon, menu, switch command, status text |
| `tools/NetDisc.Selftest/` | Read-only diagnostics used by CI |
| `tools/text_hygiene.py` | ASCII, newline, whitespace and line-ending gate |
| `tools/vt_scan.py`, `tools/vt-allowlist.json` | VirusTotal release gate and accepted false-positive engines |
| `.github/workflows/release.yml`, `.github/keys/` | Manual main-only release workflow; release signing public key and pinned fingerprint |
| `docs/architecture.md` | Layers, classification order, switching, tray states |
| `docs/testing.md` | Hardware cases, expected tray state and log line per case |

Documentation written for people keeps a Chinese counterpart: the same name plus
`.zh-CN.md`, both changed in one commit or neither. This file is the exception.
It addresses agents, it has no Chinese reader, and a second copy would be a file
to keep in sync for nobody - do not create `AGENTS.zh-CN.md`.
