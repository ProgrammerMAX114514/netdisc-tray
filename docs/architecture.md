# Architecture

## Layers

```
NetDisc.App (WinForms, requireAdministrator)
    tray icon, menu (switch, Start with Windows, log folder, About, Exit),
    single instance guard, startup reconciliation, switch command, AboutForm
        |
        v
NetDisc.Core (no WinForms)
    Adapters    AdapterFacts, AdapterClassification, AdapterClassifier,
                AdapterSnapshot, AdapterEnumeration, WindowsAdapterCatalog
    Processes   ProcessRunner
    State       StateDocument, StateJournal, LegacyJournalMigrator
    Storage     ProtectedStorageLayout, WindowsStorageSecurity, PathSafety
    Switching   SwitchTarget, SwitchResult, NetshAdapterSwitcher,
                ToggleState, ToggleCoordinator, StatusRefreshCoordinator,
                TrayStatusDisplay, SessionProbe
    Autostart   AutostartManager, ExecutablePathPolicy, ITaskScheduler,
                WindowsTaskScheduler
    Logging     IAppLog, FileAppLog, AlertThrottle
    Diagnostics SelfTestRunner
    (root)      StartupBootstrap (protected directory and log boundary),
                ProductInfo (version formatting and repository URL)
```

`NetDisc.Core` is a separate project so that every decision can be unit tested
without a message loop and without touching the network stack.

## Adapter classification

`AdapterClassifier.Classify` is a pure function over `AdapterFacts`. Rules are
evaluated in order and exclusion wins:

| Step | Condition | Result |
| --- | --- | --- |
| 1 | connection name is empty | exclude, `NoConnectionName` |
| 2 | interface type is loopback | exclude, `Loopback` |
| 3 | interface type is tunnel | exclude, `Tunnel` |
| 4 | description contains a virtual marker | exclude, `VirtualDescription` |
| 5 | no PnP device id | exclude, `NoPnpDevice` |
| 6 | PnP enumerator is not PCI, USB or SD | exclude, `NonPhysicalEnumerator` |
| 7 | WMI reports `PhysicalAdapter = false` | exclude, `NotPhysicalAdapter` |
| 8 | WMI unavailable, no hardware address | exclude, `NoMacAddress` |
| 9 | WMI unavailable, hardware address present | include, confidence `Medium` |
| 10 | otherwise | include, confidence `High` |

Rationale for the order: description markers catch Bluetooth PAN (reported as
Ethernet) and Wi-Fi Direct, both of which pass weaker checks. The enumerator
whitelist removes `ROOT\`, `SWD\`, `VMBUS\` and `BTHENUM\` devices, which are
software, virtual bus or Bluetooth transports rather than PCI/USB hardware.

Ambiguity is resolved towards exclusion. Disabling a virtual adapter breaks VPN
or container networking, whereas a missed physical adapter is visible through
the read-only diagnostics and can be corrected in a follow-up change.

### Where the enabled state comes from

`WindowsAdapterCatalog` merges two views: `NetworkInterface` for the interface
type and the hardware address, WMI `Win32_NetworkAdapter` for the PnP device id,
the `PhysicalAdapter` flag and `NetEnabled`.

Enablement is three-valued: `Enabled` or `Disabled` from `NetEnabled` on a row
of a complete WMI query, and `Unknown` otherwise. Presence of a network
interface is never evidence of enablement, and a missing WMI row is not evidence
either: Windows keeps returning an interface for a device it has just disabled,
with the media state down, and a WMI read that failed or omitted the row cannot
tell either way. A device that drops out of the network stack entirely is still
listed from its WMI row, with its state taken from `NetEnabled`; that row is how
recovery finds an adapter the tool disabled itself.

Each enumeration carries completeness: `Complete` when both views were read,
`InterfacesOnly` when the WMI device view failed, `DevicesOnly` when the network
stack failed, and `Failed` when neither could be read. A failed WMI query logs
`catalog.wmi_failed` in the tray (the selftest has no log and reports
`observation=incomplete` with `observation_error`) and discards any partial
device rows, so every interface becomes `Unknown` instead of keeping a half-read
answer. When both views fail, `Error` carries both exception type names. Every
caller treats an
incomplete observation or an unknown target state as unusable: no switch is
reported successful, the journal is not cleared, the tray shows that the adapter
query failed, and `--force-enable-all` exits non-zero while keeping the journal.
An adapter is treated as restored or gone only when a complete observation says
so.

## Switching

1. Enumerate adapters and keep the classified physical ones that are currently
   enabled, in enumeration order. The observation must be complete and every
   included adapter must have a known state; otherwise the request fails without
   touching an adapter.
2. Write the state journal and flush it to disk before touching any adapter. A
   journal that cannot be written stops the operation while the machine is still
   online: nothing is touched, the state returns to `Connected`, and the request
   reports `JournalWriteFailed` so the user can retry.
   A disconnect checks the session before it enumerates: inside a Remote Desktop
   session the request returns `RemoteSessionBlocked`, logs `toggle.remote_session_blocked`
   and leaves the state and every adapter untouched, because disabling the
   adapters would drop the session that would have to restore them. The check
   reads `GetSystemMetrics(SM_REMOTESESSION)` through `ISessionProbe`; it covers
   the Windows console and Remote Desktop split only, so a third-party remote
   control tool driving the console session is not detected. `--allow-remote`
   lifts the refusal explicitly. Reconnect, startup recovery and the forced
   enable never consult it, because they restore connectivity.
3. For each adapter: resolve it again by PnP device id, falling back to the
   interface id, then run `netsh interface set interface name=<name>
   admin=disabled|enabled` with an argument list rather than a command string.
   The command has a 20 second timeout; the resulting state is then re-read for up
   to 10 seconds instead of trusting the exit code alone. A target whose observed
   state is `Unknown` is not switched: the result is `StateNotObserved` with
   `state_unknown`, and an incomplete observation returns `StateNotObserved` with
   `observation_incomplete` before any command runs. An enable that `netsh`
   rejects, or that its re-read never observes, retries once with
   `pnputil /enable-device <pnp device id>` against the device node, because a
   disabled device can drop out of the network stack and make `netsh` answer that
   the connection does not exist; the PnP id comes from the fresh snapshot, not
   from the target record, and the fallback result is verified the same way.
   Only an enable has the fallback: a disable that fails leaves the adapter as it
   was, and the journal record stays accurate. When the re-read window expires,
   the result is `StateNotObserved` with `observation_incomplete` if the last
   observation was incomplete or `state_unknown` if the target state was
   unknown; a complete observation showing the target in a known but unchanged
   state carries no detail.
4. A connection name that is empty, contains a control character or contains a
   quote is refused before any process starts.
5. If a step fails, the adapters already changed are enabled again without the
   caller's cancellation token. The enable result is not trusted on its own:
   every target is read back by a complete observation, and the journal is kept
   unless all of them are confirmed enabled. A target that is no longer present
   in a complete observation counts as restored, because the next start could
   never enable it. A rollback that also fails, or whose verification is
   incomplete, leaves the tool in `Faulted` and keeps the journal for the next
   start.

Both tools are started by absolute path under the system directory (normally
`%SystemRoot%\System32`), and `ProcessRunner` launches every child with that
directory as its working directory and rejects a relative or bare executable
name, so the working directory and search path cannot redirect an elevated tool.
Its output capture is bounded: both pipes are drained incrementally and only the
first 4,096 characters per stream are kept. One deadline covers starting the
child, waiting for it, killing it and draining the pipes; after a kill the pipes
get a two-second drain window, after which the readers are cancelled and the
streams closed so a lingering descendant or a failed kill cannot keep the call
blocked.

Outcomes: `Succeeded`, `AlreadyInDesiredState`, `AdapterNotFound`, `NameRejected`,
`StateNotObserved`, `TimedOut`, `CommandFailed`. Localized `netsh` and `pnputil`
output is never parsed; only exit codes and the observed adapter state are used.
When both the `netsh` attempt and the fallback fail, the `netsh` result is
reported.

## Reconnecting

Reconnect reads the journal and enables the adapters recorded with
`was_enabled = true`. It does not re-classify the machine and does not enable an
adapter the journal does not mention; an adapter the classifier would now exclude
is still restored. The journal is only the identity record: the command uses the
live snapshot's connection name and PnP device id. If the journal and the live
snapshot both carry a PnP device id and they differ, recovery returns
`Faulted` with `pnp_mismatch` and keeps the journal. It clears the journal only
after a complete observation verifies every recorded adapter is enabled or gone;
an incomplete observation or an unknown state leaves the tool in `Faulted` and
keeps the journal. A target absent from a complete observation counts as restored,
because the next start could never enable it.

A missing journal is reported as `JournalMissing` and nothing is touched. Once
the journal is gone, a disable this tool performed and a disable the user
performed are indistinguishable, and enabling both would undo a deliberate
action. The dialog says so and points at Windows settings.

`NetDiscTray.exe --force-enable-all` is the explicit way out. It enables every
adapter the classifier includes whose complete observation state is `Disabled` -
including one the user disabled outside this tool - and clears the journal once
every target, including any adapter the journal records that the classifier no
longer includes, is verified enabled. An incomplete observation or an unknown
included state fails closed, keeps the journal and exits non-zero. It exits with
code 0 only on success. It never runs implicitly, and it needs the tray to be
exited first: while another instance holds the single-instance mutex it changes
nothing and says so.

## Tray menu

One command, labelled from the coordinator's state:

| Coordinator state | Icon | Menu item | Status line |
| --- | --- | --- | --- |
| `Connected` | green circle, white tick | `Disconnect` | `Status: connected (N adapters)` |
| `Disconnecting` | amber circle, three dots | disabled | `Status: disconnecting` |
| `Disconnected` | red circle, white slash | `Reconnect` | `Status: disconnected` |
| `Reconnecting` | amber circle, three dots | disabled | `Status: reconnecting` |
| `Faulted` | grey circle, exclamation | `Reconnect` | `Status: faulted, see the log` |

The menu item and a double click on the icon run the same handler, so the two
entries cannot ask for different things or disagree about what is happening. A
request that arrives while another one runs is dropped, and the failure dialog is
shown before the busy flag is cleared, so a second double click cannot start a
switch from behind the dialog.

The icon and the state come from the coordinator; the adapter count comes from a
separate enumeration. When that enumeration fails or is incomplete the tray does
not show the green connected state: a `Connected`/default state is painted as
the grey exclamation icon with `Status: adapter query failed` and the matching
tooltip, while `Disconnected`, `Faulted` and busy states keep their own icon and
status. A failed switch opens a dialog that describes the resulting state, not
the internal outcome name.

The menu item is disabled until the first enumeration finishes, and again while a
switch runs: a request sent before the adapter list is known would race the query
it is about to invalidate. The Exit command is disabled while a switch runs, and
its handler refuses a click that was already queued, because exiting mid-switch
would drop the rest of the operation and the rollback that would restore it.

The menu also carries a checkable `Start with Windows` item. It is not part of
the coordinator state: its check mark comes from querying Task Scheduler (the
`ITaskScheduler` abstraction) at start and after every change, and the item is
disabled while a change runs. A failure opens a dialog; a rejected path explains
that the executable must be inside Program Files. The task itself is described
under Paths.

## Following the machine

The tray state is not only the result of the last request. Windows raises
`NetworkChange.NetworkAddressChanged` for address changes, and the context also
polls every thirty seconds as a backstop for what the event does not report: a
driver reset that leaves the address alone, or an event that arrives before the
device state has settled. Both entries call `RequestRefreshAsync` on
`StatusRefreshCoordinator`, which runs the enumeration off the UI thread and
coalesces a burst of address events into one queued refresh. Every request carries
an increasing sequence number, and a refresh captures `ToggleCoordinator.Version`
before it enumerates. A result that returns after a newer request, after a switch
started, while refreshes are paused for a switch or after the context was disposed
is discarded: it neither calls `Observe` nor repaints the menu. The WMI
connection and query each time out after five seconds, which surfaces as an
incomplete observation.

The refresh calls `ToggleCoordinator.Observe(observation, version)`, which is a
reconcile and not a switch: it compares the journal against the observation and
never writes an adapter, and rejects a snapshot taken before a switch wrote the
journal. When a complete observation shows every recorded adapter is enabled
again or no longer present, the journal describes nothing, so it is dropped and
the state returns to `Connected`. When at least one is still disabled the state
is `Disconnected`. An incomplete observation, an unknown recorded state or a
journal PnP id that differs from the live device leaves the journal and the
state alone. `Faulted` is left alone: an earlier operation
did not finish cleanly, and a poll cannot tell whether the machine is fine, so
only an explicit request or the next start may clear it. Repeated catalog
failure, incomplete-observation and unknown-state warnings are written at most
once every five minutes and reset when the condition clears, so the thirty
second poll cannot flood the log.

## Protected state directory

State and logs live under `%ProgramData%\NetDiscTray` (`state.json`, `logs` and
on demand `legacy`). The root and `logs` directories must be real directories,
not reparse points, owned by SYSTEM or Administrators, with a protected DACL:
SYSTEM and Administrators have full control, BUILTIN\Users has read and execute,
and no other rule exists. The mandatory integrity label is High with no
write-up (`S:(ML;OICI;NW;;;HI)`), inherited by children. Creating a directory
passes that security descriptor to `CreateDirectoryW` so it exists in the
protected state from its first moment; the elevated process enables
SeRestorePrivilege and SeSecurityPrivilege only around that call. After creation
and on every later start, `WindowsStorageSecurity` opens the path with
`FILE_FLAG_OPEN_REPARSE_POINT`, compares the final path, and reads back owner,
DACL and integrity label. A pre-created directory, junction, wrong owner, looser
ACL or different label is refused with an error; the tray never takes the folder
over, repairs its ACL or falls back to a user-writable path. Users read/execute
is deliberate: the non-elevated selftest can read the journal and logs.
Preparing the two directories and opening the log run at a contained startup
boundary: an unexpected failure while preparing either directory or opening the
log becomes a failure result, is shown in an error dialog unless `--autostart`
was passed, and exits with code `2` instead of crashing before a tray icon
appears.

A journal left by earlier builds at `%LOCALAPPDATA%\NetDiscTray\state.json` is
untrusted. `LegacyJournalMigrator` validates it with `StateJournal.Inspect`, writes
the protected copy and reads it back, stores the exact original bytes in
`legacy\state.json.<timestamp>.bak` with a matching `.sha256` file, and only
then deletes the old file. An invalid legacy file is renamed
`state.json.legacy-invalid-<timestamp>` in the old directory and treated as no
journal; old logs are not migrated. Every journal and log path is checked for
reparse points before it is opened or replaced, and journal temporary files use a
random name with `FileMode.CreateNew`.

## State journal

Location: `%ProgramData%\NetDiscTray\state.json`.

```json
{
  "version": 1,
  "mode": "disconnected",
  "updated_utc": "2026-12-05T11:22:33.123Z",
  "entries": [
    {
      "pnp_device_id": "PCI\\VEN_8086&DEV_15B8",
      "interface_id": "{1B2C3D4E-0000-0000-0000-000000000000}",
      "connection_name": "Ethernet",
      "was_enabled": true
    }
  ]
}
```

No MAC address, SSID, IP address, host name or user name is stored. Writing is
atomic: a randomly named `.<guid>.tmp` sibling is created with `CreateNew`,
flushed to disk with `Flush(flushToDisk)`, then renamed over the target.

Reading validates the document strictly before using it: valid JSON of at most
1 MiB, `version` 1, `mode` `disconnected`, a non-blank `updated_utc`, and 1 to
1024 entries. Each entry needs a non-blank `interface_id` whose brace-normalised
value is not empty, a non-blank `connection_name`, a `pnp_device_id` that is
null or a string of at most 512 characters without control characters, and a
boolean `was_enabled`. `StateJournal.Read` renames a file that fails validation
to `state.json.corrupt-<timestamp>` so the next start is not blocked by it
again; an I/O error while opening leaves the file in place. `StateJournal.Inspect`
applies the same validation without creating, logging, renaming or deleting
anything, and is what the selftest's `--status` and `--plan` use.

Recovery is fail-open. Disabling a device is persisted by the operating system
across reboots, so a tool that is not running must not leave the machine offline:
on start, every adapter recorded with `was_enabled` true is enabled again and the
journal is removed. A missing journal means nothing is touched, which is what
keeps a deliberate disable made outside this tool intact. The trade-off is
explicit - a disconnection does not survive a restart.

## Paths

| Purpose | Path |
| --- | --- |
| State | `%ProgramData%\NetDiscTray\state.json` |
| Logs | `%ProgramData%\NetDiscTray\logs\netdisc-yyyyMMdd.log`, plus `netdisc-yyyyMMdd.1.log` once the daily file passes 1 MiB |
| Legacy journal input | `%LOCALAPPDATA%\NetDiscTray\state.json` (read once, never written) |
| Legacy backup | `%ProgramData%\NetDiscTray\legacy\state.json.<timestamp>.bak` with `.sha256` |
| Installation | `%ProgramFiles%\NetDiscTray` |

The installation path is fixed because a scheduled task that runs as the user
with the highest privileges available must not point at a user-writable
directory.

The logon task is named `NetDiscTray` in Task Scheduler. `AutostartManager`
registers the task in memory through the Task Scheduler COM API
(`Schedule.Service`) behind `ITaskScheduler` and `WindowsTaskScheduler`: no task
XML or other file is written to disk, and registration uses `TASK_CREATE`, so an
existing task with the same name is never overwritten. A same-named task with a
different definition is reported as a conflict. The task runs the current
executable with `--autostart` at logon, as the current user (named by SID) with
`RunLevel` `HighestAvailable` - the highest privileges available to that user,
not SYSTEM. The task also uses `InteractiveToken`, `IgnoreNew`, no battery
exclusions and no execution time limit. Before registering,
`ExecutablePathPolicy` requires a fully qualified `.exe` strictly inside
`%ProgramFiles%` or `%ProgramFiles(x86)%`: a task running with the user's
elevated token pointed at a user-writable directory would let anything replace
the executable and run with that token at the next logon. The menu item is
disabled while a change runs, and Exit is disabled for the same period. After
creating or deleting, the definition is read back through the same API and must
match the executable path, `--autostart`, run level, logon type, user SID, one
logon trigger and one action; an unexpected read-back deletes the task and
confirms it is gone. Deleting requires the existing task to have that shape; a
different definition is reported as a conflict.

## Threading

The UI thread owns the notification icon, the menu and the poll timer. Switching
runs behind a single gate inside the coordinator, so two requests from the menu or
the icon, or a request and startup reconciliation, cannot overlap; a rejected
attempt returns `Busy` immediately instead of queuing. `Observe` takes the same
gate, so a refresh cannot run against a half-finished switch. The menu item is
disabled while a switch runs, and the busy glyph is applied before the call,
because the click has to look registered even when `netsh` takes several seconds.
State is derived from the journal and the observed adapter state, never cached
blindly.

Disposing the coordinator is immediate and does not wait for a switch in flight:
the running operation completes and releases the gate normally, while the
coordinator refuses every later request and observation with `Busy` without
touching adapters, the journal or the state, and the semaphore is never disposed
under an operation that still holds it.

A refresh repaints only when the state, the adapter count, the busy flag or the
observation quality changed, so the thirty second poll does not rewrite the same
three controls. A connected state is painted only when the observation was
complete and no included adapter had an unknown state; otherwise the tray shows
the query-failed display through `TrayStatusDisplay`.

Enumeration runs on the thread pool (`WindowsAdapterCatalog`); switching runs on
worker threads as well. The refresh coordinator pauses itself around a switch and
then calls `RefreshNowAsync`, discards results whose request sequence or
coordinator version is stale and refuses new requests after disposal. Results
still reach the controls only through the Windows Forms synchronization context
captured on the first idle callback, with a disposal guard on the way in, so no
control is written from a worker.

## Build version and About

`<Version>` in `Directory.Build.props` is the single source of truth: assembly
metadata, the About dialog and the release workflow check all read it.
`Directory.Build.targets` appends `-dirty` to the informational version when
`git status --porcelain` reports uncommitted changes, so a local build can be
told apart from one built from a clean checkout. `ProductInfo.FormatVersion`
removes the `+<commit>` suffix and moves a trailing `-dirty` onto the display
version (`0.1.1-beta` or `0.1.1-beta-dirty`).

The tray's `About` item opens `AboutForm` with that version and a clickable link
to `ProductInfo.RepositoryUrl`. The link is opened through
`TrayApplicationContext.TryStartShell`, the same shell launch site used for the
log directory, so the application still has exactly two process start sites.

## Release gate

`.github/workflows/release.yml` is started manually from `main`
(`workflow_dispatch` with an existing signed tag), verifies that the annotated
tag signature matches the release public key and fingerprint under
`.github/keys/` and that the tag commit is an ancestor of `origin/main`, builds
in a secretless job, binds the artifacts with a SHA-256 manifest, and runs the
VirusTotal scan and publication in jobs bound to the protected `release`
environment (independent reviewer, self-review prevented, `main` only).
`tools/vt_scan.py` reads `VT_API_KEY` from that environment, accepts detections
only from engines recorded in `tools/vt-allowlist.json`, and blocks publication
on any other malicious or suspicious verdict. The response itself is validated
first: `data.id` must match the local SHA-256, every result category must be
known, and the per-category stats must equal the counts derived from the
per-engine results. Unknown categories, inconsistent stats or malformed
responses fail closed, while the non-detection categories (`undetected`,
`harmless`, `timeout`, `confirmed-timeout`, `failure`, `type-unsupported`) are
recorded without blocking. The release process and the local scan command are in
`docs/development.md`.

## Text policy

Source, scripts, workflow files and English documentation are pure ASCII. Files
whose name contains `.zh` are Chinese documentation and may be UTF-8, but must
still have no byte order mark, a final newline and no trailing whitespace. The
rule lives in `tools/text_hygiene.py` and runs in CI.
