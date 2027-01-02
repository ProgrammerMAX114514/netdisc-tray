# Security Policy

## Supported versions

The latest release, `0.1.1-beta`, is a prerelease. Until a stable tag exists,
the latest prerelease and the tip of `main` are maintained, and behaviour may
change between releases without a deprecation period.

| Version | Supported |
| --- | --- |
| `0.1.1-beta` (prerelease) | current prerelease; fixes land on `main` |
| `0.1.0-beta` | superseded; upgrade to `0.1.1-beta` |
| `main` (unreleased) | fixes land here |

## Reporting a vulnerability

Do not open a public issue for a security problem.

Use the repository **Security** tab, then **Report a vulnerability**, to open a
private security advisory. Please include:

- the affected commit or version,
- the steps to reproduce, or a proof of concept,
- the impact you believe it has, and whether it needs local access.

Acknowledgement is best effort within 7 days. A fix or a documented mitigation
normally follows within 30 days; the advisory is published once a fix ships.

## What the current tree does

The code in this tree enumerates adapters, classifies them, writes a log, and
shows a tray icon with one switch command: `Disconnect` while the machine is
online, `Reconnect` after the tool disabled the adapters. The menu and a double
click on the icon start the same switch, through the same handler and gate.

Disconnecting writes a state journal, then runs
`netsh interface set interface name=... admin=disabled` once per included
adapter, and verifies the device state afterwards instead of trusting the exit
code. If an adapter fails, the adapters already disabled in that operation are
enabled again and the journal is removed, because it would describe a state that
no longer exists. Enabling an adapter uses the same `netsh` form first; when it
is rejected or the state does not change, the switcher falls back to
`pnputil /enable-device <pnp device id>` and re-reads the device state. The Exit
command is disabled while a switch runs.

Both tools are started by absolute path under the system directory (normally
`%SystemRoot%\System32`), and `ProcessRunner` launches every child with that
directory as its working directory and rejects a relative or bare executable
name. The working directory and the search path therefore cannot redirect a tool
the elevated process runs. Output capture is bounded to 4,096 characters per
stream while both pipes are still drained, and one deadline covers start, wait,
kill and drain; after a kill the pipes get a two-second drain window before the
readers are cancelled and the streams closed, so a hanging child, a lingering
descendant or a failing kill cannot block the switcher indefinitely.

State and logs live under `%ProgramData%\NetDiscTray` (the journal is
`state.json`, logs are under `logs`). Before anything is written the tray
requires the root and `logs` directories to be real directories, not junctions
or symbolic links, owned by SYSTEM or Administrators, with a protected DACL
that grants full control only to SYSTEM and Administrators and read/execute to
Users, and a mandatory integrity label of High with no write-up. On first start
the tray creates each directory atomically with that security descriptor and
reads it back; if a directory already exists with another owner, a looser DACL,
a different label or as a reparse point, startup is refused with an error
instead of taking the folder over or falling back to a per-user directory. The
same reparse-point checks guard journal and log access. Users read/execute is
kept so the non-elevated selftest can read `state.json` and the logs. Preparing
the two directories and opening the log run inside the top-level startup
boundary: an unexpected exception becomes a failure result reported with a
dialog (none with `--autostart`) and an exit code of `2` rather than escaping
the process, and the failure detail carries only exception type names, never
messages or paths.

A journal left by earlier builds under `%LOCALAPPDATA%\NetDiscTray\state.json`
is imported once. It is validated by the read-only `Inspect` path, written to
the protected location and read back, copied to
`%ProgramData%\NetDiscTray\legacy\state.json.<timestamp>.bak` with a
`.sha256` checksum, and only then removed from the old location. An invalid
legacy file is renamed `state.json.legacy-invalid-<timestamp>` in the old
directory and is never used for recovery. Old logs are not migrated.

Disconnecting is refused inside a Remote Desktop session. The session flag is
read through `GetSystemMetrics(SM_REMOTESESSION)` before the journal is written
and before any adapter is touched: the request returns `RemoteSessionBlocked`,
logs `toggle.remote_session_blocked`, and leaves the state and adapters exactly
as they were, because disconnecting a remote machine would end the session used
to fix it. Reconnect, startup reconciliation and `--force-enable-all` are never
refused, because they restore connectivity. The override is explicit: starting
the tray with `--allow-remote` lifts the refusal, and the start entry in the
log records both the session flag and whether the override was given. Detection
covers the Windows console and Remote Desktop split only; a third-party remote
control tool that drives the console session is not detected, and that
limitation is stated in `README.md` as well.

The `Start with Windows` menu item registers a logon task named `NetDiscTray`
in memory through the Task Scheduler COM API (`Schedule.Service`), which the
tray calls late bound through `WindowsTaskScheduler`: the current executable
runs at logon with `--autostart`, as the current user named by SID, with
`RunLevel` `HighestAvailable` - the highest privileges available to that user,
not SYSTEM. A SYSTEM task would need a different principal, and Windows ignores
`RunLevel` for SYSTEM, LocalService and NetworkService. The task also uses
`InteractiveToken`, `IgnoreNew` and no execution time limit. Registration itself
needs an elevated process; a standard user cannot register the task. No task
XML or other definition file is written to disk, so no user-writable file can
be swapped in between writing and registering. The task is created with
`TASK_CREATE`, which fails when a task with the name already exists: a matching
task reports the desired state, and a task with the same name but a different
definition is reported as a conflict and left alone. Before anything is
registered, the executable path must pass `ExecutablePathPolicy`: a fully
qualified `.exe` strictly inside `%ProgramFiles%` or `%ProgramFiles(x86)%`. User
profiles, temporary directories and removable drives are rejected, because a
task running with the user's elevated token is only as strong as the file it
launches: anything able to replace the executable would run elsewhere with that
token at the next logon. After creating or deleting the task, the definition is
read back and must match the executable path, `--autostart`, `RunLevel`
`HighestAvailable`, `LogonType` `InteractiveToken`, the user SID, one logon
trigger and one action; a task that does not read back as expected is deleted
and the deletion is confirmed. Unchecking the item deletes the task only if its
definition still has that shape; a conflicting task is reported rather than
removed.

Adapter enablement is three-valued: enabled, disabled and unknown. Only the
WMI device view can report enabled or disabled; an interface with no device row,
a null `NetEnabled`, a failed WMI query or a partial read yields unknown, and a
failed WMI read is recorded as `catalog.wmi_failed` by the tray (the selftest has
no log and reports `observation=incomplete` with `observation_error`). An unknown
state or an incomplete observation is never treated as enabled or restored:
disconnecting, reconnecting, startup reconciliation, the background refresh and
`--force-enable-all` fail closed, keep the journal, and report a failure instead
of claiming success. When the observation is incomplete, a connected state is
shown as `Status: adapter query failed` rather than green, while disconnected,
faulted and busy states keep their own display. A target counts as restored or
gone only when a complete observation shows it so.

Reconnecting and startup reconciliation both read the journal and enable exactly
the adapters it records. With no journal, neither path enables anything: an
explicit reconnect reports that it has no record, and a start does not touch the
machine. Enabling every disabled adapter instead would also undo a disable the
user made outside this tool, and the tool has no way to tell the two apart. The
journal is cleared only after a complete observation confirms every recorded
adapter is enabled or gone. Recovery does not re-classify adapters: a recorded
adapter is restored even when the classifier would now exclude it, because the
journal is only the identity record. The command uses the live snapshot's
connection name and PnP device id. If the journal and the live snapshot both
carry a PnP device id and they differ, recovery fails with `pnp_mismatch`, sets
the state to `Faulted` and keeps the journal; a target absent from a complete
observation counts as restored.

A background refresh, triggered by network address events and a thirty second
poll, re-reads the adapter state. It reconciles and never writes an adapter: when
a complete observation shows every adapter the journal records is enabled again
or is gone, the record is dropped and the state returns to connected, and a
missing journal changes nothing. An incomplete observation or an unknown target
state leaves the journal and the state alone. The only things that run a
switching command remain the switch command, startup reconciliation and the
explicit reset below.

An explicit reset is available as `NetDiscTray.exe --force-enable-all`. It
enables every adapter the classifier includes whose state a complete observation
reports as disabled, including one the user disabled outside this tool, and
removes the journal once all of them and every recorded adapter are verified
enabled. An incomplete observation or an unknown included state exits non-zero
and keeps the journal. It never runs implicitly and needs the tray to be exited
first; when another instance holds the single-instance mutex it does nothing and
says so.

One asymmetry is worth stating plainly: the executable manifest requests
administrator rights, so the process runs with a high integrity token at all
times. That elevation is what lets the menu command disable a device.

The `About` menu item opens a dialog with the build version from the assembly
informational version (the single source is `<Version>` in
`Directory.Build.props`) and a clickable link to the repository. The link opens
through the same shell start site as the log directory. A local build from a
working tree with uncommitted changes shows the version with a `-dirty` suffix.

The realistic failure modes are a wrong classification (an adapter disabled that
should have been left alone), a switch that fails halfway, and a journal that
cannot be written. The last two are handled: rollback restores the adapters
already changed, and a journal that cannot be written stops the operation before
any adapter is touched, leaves the state connected, and reports
`JournalWriteFailed` so the user can retry. Reading a journal validates it
strictly first (at most 1 MiB and 1024 entries, required fields and field
limits); an invalid file is
quarantined by `Read`, while the read-only `Inspect` used by diagnostics leaves
it in place. A wrong classification is not undone automatically: the journal
records what was disabled, so `Reconnect` and the next start restore it, or the
user can run `--force-enable-all` to enable every disabled physical adapter.

## Planned safeguards, not in force yet

None at present. The logon task safeguard, the remote-session refusal and the
release pipeline that were listed here are in the tree and described above.
The planned work that remains - an installer and an uninstaller - does not
change the guarantees stated in this file; the status table in `README.md`
tracks it.

## Design boundaries

Intentional properties of the current code:

- No network access, no telemetry, no auto-update, no crash upload.
- The log stays under `%PROGRAMDATA%\NetDiscTray\logs`. It records timestamps and
  event names, plus the fields each event carries: adapter counts, connection
  names, the requested state, outcomes, exit codes and detail strings. An
  exception is recorded by its type name and HRESULT only, never its message,
  and a failed shell start names the target kind (`log_folder` or `about_link`)
  rather than the path. Event names, keys and values replace control characters,
  whitespace, `=` and quotes with `_`, so field content cannot forge a field or
  a line. The log does not record a MAC address, SSID, IP address, host name or
  user name. Classification reasons appear in the diagnostic report, not the log.
  Logging never throws for a runtime failure: a write that races with disposal is
  skipped under the same lock, non-fatal write failures are swallowed, and a field
  whose formatter throws is recorded as `<unformattable>` without losing the event.
- A global mutex enforces one instance.
- Binaries are unsigned today. Each release publishes `SHA256SUMS.txt` for the
  zip and is scanned on VirusTotal before the GitHub release is created; see
  Release gate below. See "How to check a binary yourself" below for the
  verification steps.

## Antivirus false positives

A tool of this shape is a hard case for heuristic scanners, and two cases are
recorded: a test assembly detected by Huorong and the release executable
detected by SecureAge APEX. A single vendor's verdict is not evidence of a problem, and
this file's word is not evidence against it. Verify independently.

### Test assembly case

| Field | Value |
| --- | --- |
| File | `NetDisc.Core.Tests.dll`, 32.50 KB, MSIL test assembly |
| Reported as | `TrojanDownloader/MSIL.Agent.jm` by Huorong, on 2026-12-06 |
| Independent result | 1 detection out of 69 engines on VirusTotal |
| Other Chinese engines | Kingsoft, Rising, Jiangmin and Tencent all reported clean |
| Assessment | False positive: the tree contains no downloader code |

The 68 engines that did not detect it include Microsoft, Kaspersky, ESET,
BitDefender, Fortinet, Sophos, Symantec and Trend Micro. The audit behind the
assessment: no download API, no reflection, no decode or decryption, no embedded
resources and no URL literal anywhere in `src/` or `tests/` - and none in the
flagged assembly either, which was checked directly. The tree has two process
start sites: `TrayApplicationContext.TryStartShell`, which opens the log directory
through the shell, and `ProcessRunner`, which runs `netsh.exe` and `pnputil.exe`
with an argument list. Every file write goes to `%PROGRAMDATA%\NetDiscTray` or to a
temporary directory a test created for itself.

### Release artifact case

| Field | Value |
| --- | --- |
| File | `NetDiscTray.exe` in the `0.1.0-beta` release, 614,702 bytes, framework-dependent single-file build |
| Reported as | `Malicious` by SecureAge APEX on 2026-12-20 |
| Independent result | 1 detection out of 69 engines on VirusTotal, scanned by the release workflow before publication |
| Other engines | The other 68 engines, including Microsoft, Kaspersky and Huorong, reported clean |
| Assessment | False positive: AI heuristic reacting to the single-file bundle (`overlay` and `obfuscated` tags) |
| Disposition | Accepted in `tools/vt-allowlist.json`; every release is rescanned and any other engine blocks publication |

VirusTotal lists the engine as `APEX` in its API and as SecureAge APEX in its
interface; both names refer to the same engine. No vendor false-positive report
was filed for this case. The release artifact report is at
`https://www.virustotal.com/gui/file/c5d7df59744d56153620963434e7cc93ef6656196aa1395170b2df93cf39df7c`;
an earlier build of the same tree (`a1e3811d...`) gave the same 1/69 verdict.

### Release gate

Releases are started manually from `main` (`workflow_dispatch` with an existing
tag); pushing a tag does not trigger a release. The workflow first verifies that
the tag is an annotated signed tag whose signing primary fingerprint matches the
key recorded in `.github/keys/release-signing-key.fingerprint` and that the tag
commit is an ancestor of `origin/main`. The build job uses no secrets and
read-only permissions and binds its outputs with an `artifact-sha256.json`
manifest; the scan and publish jobs run in the protected `release` environment,
which requires an independent reviewer (`BuddyPRReviewer`), prevents self-review
and allows only `main`.

The release workflow requires a VirusTotal scan before creating a GitHub
release. `tools/vt_scan.py` reads the `VT_API_KEY` environment secret (no
repository-level secret exists), queries by SHA-256, uploads the executable when
its hash has no report yet, and accepts detections only from engines recorded in
`tools/vt-allowlist.json` for the `malicious` or `suspicious` categories. Any
other malicious or suspicious verdict fails the job and no release is created.
The script validates the response before judging it: `data.id` must equal the
local SHA-256, each result must carry a known category, and the per-category
stats must equal the counts derived from the per-engine results. Non-detection
categories (`undetected`, `harmless`, `timeout`, `confirmed-timeout`, `failure`,
`type-unsupported`) are recorded but do not block; unknown categories,
inconsistent stats, malformed responses or invalid allowlists fail closed. The
JSON report is written to the job summary and uploaded as the `virustotal-report`
artifact; the workflow fails closed when the secret is missing. The `0.1.0-beta`
release passed the gate with the allowlisted SecureAge APEX detection and 68
engines reporting clean.

### Why this shape attracts detections

No mechanism is claimed for the recorded verdict: it was not reproduced, and the
engine's rule is not public. What follows describes why binaries from this
project are hard cases for heuristics. The flagged file was a test assembly, so
none of it explains that particular result.

- The executable requests administrator rights and runs `netsh.exe` (and
  `pnputil.exe` as an enable fallback) to switch network adapters. Process spawning plus network device manipulation is a
  pattern it shares with software that genuinely deserves the label.
- Single-file publishing extracts native libraries to a temporary directory at
  startup, which resembles a common unpacking technique.
- Builds are unsigned. Most engines give an unsigned binary a lower benefit of
  the doubt, and any heuristic tuned to a lower threshold produces more false
  positives.

An earlier draft of this section named Source Link as the likely trigger. That
does not survive checking: the flagged assembly contains no URL at all, so a
repository URL cannot be what a scanner reacted to in this file. A source-linked
build does put a repository URL into the adjacent portable PDB, which matters for
a published executable, but it is not an explanation for this case and is not
offered as one.

### How to check a binary yourself

1. Build from source at the commit named in the release notes and compare the
   SHA-256 with the published value. A mismatch means the file you hold is not
   the file this repository builds.
2. Submit the file to VirusTotal and read the individual verdicts rather than the
   summary number. One detection among seventy is a different statement from
   twenty among seventy.
3. Read the code paths that matter, all of which are small: adapter enumeration
   in `WindowsAdapterCatalog`, classification in `AdapterClassifier`, log writing
   in `FileAppLog`, and the only shell start site,
   `TrayApplicationContext.TryStartShell`, which opens the log directory and the
   About dialog's repository link.
   The journal is `src/NetDisc.Core/State/StateJournal.cs`, the code that decides
   what to switch is `src/NetDisc.Core/Switching/ToggleCoordinator.cs`, and the
   only code that runs `netsh.exe` or `pnputil.exe` is
   `src/NetDisc.Core/Switching/NetshAdapterSwitcher.cs` together with
   `src/NetDisc.Core/Processes/ProcessRunner.cs`.

### What actually helps

Reporting the detection to the vendor as a false positive, with the VirusTotal
link attached, can remove it for every user. This project does not wait for that
before releasing: a reviewed entry in `tools/vt-allowlist.json` records each
accepted engine with its reason, and every other detection still blocks the
release. The recorded case, SecureAge APEX, is the only allowlisted entry.
Adding the specific file or directory to a scanner's allow list is a
reasonable workaround for a build directory you control.

Turning the scanner off, or excluding a whole drive, is not a workaround. The
implementation is also not changed to satisfy a heuristic: the behaviours a
scanner reacts to are the behaviours this tool exists to perform, so suppressing
one of them would move the pattern rather than remove it.

## AI-generated code notice

This codebase is generated with AI assistance and has not been extensively
reviewed by a human. Review the code paths that matter - adapter enumeration, the
WMI query, classification, log writing, icon rendering, the switch, the rollback,
the state journal and the logon task path - before relying on this tool in an
environment you cannot afford to take offline.
