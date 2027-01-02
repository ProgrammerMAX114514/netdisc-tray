# Testing on hardware

The unit tests cover classification, the journal, process execution, switching,
logging, autostart and the coordinator against fakes. They cannot show that
`netsh` disables the adapters this machine really has, or that Windows keeps
them disabled across a restart. Both questions need real adapters.

Run these cases on a machine you can restore: a virtual machine with a snapshot,
or a physical machine with a restore point and a local console. A tester who
loses connectivity loses a remote session with it.

## What a switch changes

Disconnecting runs once per included adapter:

```
netsh interface set interface name="<connection name>" admin=disabled
```

The result is verified against the device state, not against the exit code. The
state journal is written before the first adapter is touched. Nothing else is
modified: no firewall rule, no DNS setting, no route entry.

Reconnecting enables the adapters recorded in the journal and then deletes it.

Enabling an adapter runs netsh first. If netsh rejects the command, or the state
does not change within the observation window, the switcher runs
`pnputil /enable-device <pnp device id>` against the device node and re-reads the
state.

## Order of the cases

Cases TC-01 to TC-04 and TC-24 are read-only and can run in any order. TC-05 takes the
machine offline; TC-06 to TC-09, TC-15, TC-17, TC-18 and TC-19 depend on it, so
run them after it and before reconnecting. TC-20 starts with at least one
disabled physical adapter and the tray exited. TC-21 requires starting the tray
inside a Remote Desktop session and does not take the machine offline. TC-22,
TC-23 and TC-27 exercise Start with Windows and do not touch adapters; TC-23
needs the executable copied into Program Files, and TC-27 creates and removes
the logon task and signs out. TC-25 makes the WMI device view
unavailable and must run only on a disposable virtual machine or a machine where
stopping WMI is acceptable; it is not read-only and can break other tools while
the service is stopped. TC-28 starts the tray from a folder holding decoy tool
files and performs a disconnect and reconnect, so it takes the machine offline;
run it from a local console. Run TC-05 only from a local console, or on a
machine whose loss of connectivity you can tolerate. TC-26, TC-29 and TC-30
modify state files or directory security and are not read-only; run them only on
a disposable virtual machine or a snapshot you can restore.

## Cases

### TC-01 Classify without touching anything

Steps:

1. Open a terminal without elevation.
2. Run `dotnet run --project tools/NetDisc.Selftest -c Release -- --plan`.
3. Run `Get-NetAdapter | Format-Table Name, Status, AdminStatus` before and
   after.

Expected:

- Exit code `0`, no elevation prompt, no UAC dialog.
- The plan lists every included adapter with `keep`, each excluded one with
  `skip` and a reason; the `plan` line ends with `observation=complete`.
- `Get-NetAdapter` output is identical before and after.
- No file appears or changes under `%PROGRAMDATA%\NetDiscTray`.

Record: the adapter names in the plan, and whether the count matches the number
of physical adapters the machine has.

### TC-02 Status and journal are readable without elevation

Steps:

1. Run `dotnet run --project tools/NetDisc.Selftest -c Release -- --status`.
2. Run it again after TC-05 (disconnected) if the tool is still built.

Expected: exit code `0`, no prompt, and the output reports whether a state
journal exists and what it contains, followed by `observation=complete` or
`observation=incomplete`. A missing journal is not an error. The protected data
folder grants Users read/execute specifically so this check works without
elevation; no file is created, renamed or deleted by the selftest.

### TC-03 Launch from a fresh profile

Steps:

1. Delete `%PROGRAMDATA%\NetDiscTray\state.json` if it exists.
2. Start the published executable. Accept the elevation prompt.
3. Hover the tray icon, then right click it.

Expected:

- One tray icon appears within a second: green circle with a white tick.
- Tooltip reads `NetDisc: connected, <N> adapters`, where N is the number of
  enabled physical adapters.
- The menu contains, from top to bottom: a greyed status line reading
  `Status: connected (<N> adapters)`, `Disconnect`, a separator,
  `Start with Windows`, `Open log folder`, `About`, `Exit`.
- `Disconnect` is enabled and clickable.
- The log contains `app.start` followed by `catalog.snapshot` with
  `adapters=` and `physical_enabled=`.

### TC-04 Single instance

Steps:

1. With the tray running, start the executable a second time.

Expected: a message box says `NetDisc Tray is already running.`; the second
process exits with code `1`; the first tray icon is unaffected; the log gains
`app.already_running`.

### TC-05 Disconnect from the menu

This case removes connectivity. Do not run it over RDP or any remote session.

Steps:

1. Note the current `Get-NetAdapter` state.
2. Right click the tray icon and choose `Disconnect`.
3. Wait for the menu to become usable again.

Expected:

- Immediately after the click: the icon turns amber with three dots, the status
  line reads `Status: disconnecting`, `Disconnect` is greyed out.
- Within a few seconds: the icon becomes red with a white slash, the status line
  reads `Status: disconnected`, the menu item now reads `Reconnect`.
- Tooltip reads `NetDisc: disconnected`.
- Windows reports no network; a browser request fails.
- The log contains `adapter.switched` for each adapter, then
  `toggle.disconnected` with `adapters=<N>`, then
  `tray.toggle state=Disconnected outcome=Completed`.
- `%PROGRAMDATA%\NetDiscTray\state.json` exists and contains `version=1`,
  `mode=disconnected`, `updated_utc`, and one entry per adapter with
  `pnp_device_id`, `interface_id`, `connection_name`, `was_enabled=true`.
- No error dialog appears.

Record: the exact `adapters=` count, and the adapter names that disappeared.

The count covers adapters that were enabled when the switch started. A device
that was already disabled is not a target: it must not be disabled again, and it
must not appear in the journal.

### TC-06 Adapter state while disconnected

Steps:

1. While disconnected, run `Get-NetAdapter | Format-Table Name, Status, AdminStatus`.

Expected: every included adapter reports `Disabled` / `Disabled`. Loopback,
tunnel and virtual adapters are untouched: their status is whatever it was
before TC-05. `Get-NetAdapter` still runs because it is a local query.

Record: the status of each adapter, named, and whether any virtual adapter
changed.

### TC-07 Reconnect from the menu

Steps:

1. Right click the tray icon and choose `Reconnect`.
2. Wait for the menu to become usable again.
3. Open a browser tab.

Expected:

- The icon turns amber, the status line reads `Status: reconnecting`, then the
  icon returns to green and the status line to
  `Status: connected (<N> adapters)`.
- The menu item reads `Disconnect` again.
- The log contains `adapter.switched` for each adapter, then
  `toggle.reconnected` with `adapters=<N>`.
- `state.json` is gone.
- Connectivity returns. Wi-Fi may take several seconds to reassociate with the
  saved network; Ethernet returns as soon as the adapter is enabled.
- No error dialog appears.

### TC-08 Kill the process while disconnected, then restart

This is the fail-open case: a process that dies while the machine is offline
must not leave it offline.

Steps:

1. Disconnect with TC-05.
2. Confirm `state.json` exists and the machine is offline.
3. Terminate the process without letting it exit cleanly, for example
   `taskkill /IM NetDiscTray.exe /F`.
4. Confirm the machine is still offline and `state.json` still exists.
5. Start the executable again.

Expected:

- The log gains `toggle.recovering_on_start` with `adapters=<N>`, then
  `toggle.recovered_on_start`, then `app.recovery outcome=Completed`.
- Adapters are enabled before the tray icon appears, so the icon never shows
  disconnected after recovery.
- `state.json` is deleted.
- Connectivity returns without any menu action.

### TC-09 Restart the machine while disconnected

Windows keeps a disabled device disabled across a restart. This case proves the
journal survives it.

Steps:

1. Disconnect with TC-05.
2. Restart Windows normally.
3. Sign in, then start the executable. `Start with Windows` exists but is not
   yet verified on hardware (TC-23); unless it is enabled, this is a manual step.
4. Repeat TC-05 and TC-07 once more to confirm the engine still works after the
   restart.

Expected: same as TC-08. Adapters are enabled during startup reconciliation, the
journal is deleted, and the tray shows connected.

### TC-10 Nothing to disable

Steps:

1. Disable every physical adapter from Device Manager.
2. Start the tray application and choose `Disconnect`.

Expected:

- No journal file is written.
- The status line stays `Status: connected (no adapters)` and no error dialog
  appears.
- The log contains `toggle.nothing_to_disable`.
- Enabling the adapters again from Device Manager restores connectivity.

### TC-11 A corrupt journal is quarantined

Steps:

1. Disconnect with TC-05, or create the directory by starting the application
   once.
2. Stop the application.
3. Write plain text that is not JSON into
   `%PROGRAMDATA%\NetDiscTray\state.json`.
4. Start the application.

Expected:

- The file is renamed to `state.json.corrupt-<timestamp>`.
- The application starts normally, shows the green icon, and enables nothing.
- The log contains `state.quarantined`.

### TC-12 The log holds no personal data

Steps: open the newest file in `%PROGRAMDATA%\NetDiscTray\logs` after TC-05,
TC-07 and TC-24.

Expected: each line is a timestamp, a level, an event name and zero or more
`key=value` tokens separated by single spaces. Fields are the ones each event
carries: adapter counts, connection names, the requested state, outcomes, exit
codes and detail strings. Classification reasons appear in the diagnostic report,
not the log. No MAC address, SSID, IP address, host name, user name or absolute
path appears. A failed shell start logs `shell.open_failed` with a `target`
field naming only the kind (`log_folder` or `about_link`), never the path. An
exception is logged as `exception=<type>` and `hresult=0x<hex>` only; no
`message=` field is written. Within a field name or value, control characters,
CR, LF, TAB, spaces, `=` and quotes are replaced by `_`, so a connection name or
other field content cannot inject a field or start a new line.

### TC-13 Not every failure can be produced by hand

The paths below are covered by unit tests and are listed here so a tester does
not mistake them for untested code:

- The state journal cannot be written before any adapter is touched
  (`toggle.journal_write_failed`); the state stays connected and the next
  request retries the disconnect.
- `netsh` returning a non-zero exit code, or the state not changing after it
  returns (`adapter.command_failed`, `adapter.state_not_observed`).
- A connection name containing a quote or a control character
  (`adapter.rejected`, `toggle.disable_rejected`).
- A `netsh` call that hangs past the timeout (`adapter.timeout`).
- A switch that fails after one adapter was already disabled, followed by
  rollback (`toggle.rollback_started`, `toggle.rollback_completed` or
  `toggle.rollback_incomplete`).
- An unexpected failure while preparing the protected directories or opening
  the log at startup: the process shows a startup error dialog (none with
  `--autostart`) and exits with code `2` instead of crashing silently.
- A toggle request or observation after the coordinator is disposed, or
  disposal while a switch is in flight: the in-flight switch completes and later
  requests return `Busy` without an `ObjectDisposedException`.
- A logon task that does not read back as the requested definition after
  creation or deletion (`autostart.enable_unverified`,
  `autostart.disable_unverified`, `autostart.cleanup_failed`): the task is
  removed and its removal confirmed, or the failure is reported instead of an
  unverified task being left behind.
- A child process that floods both pipes or leaves a descendant holding them
  open past the deadline: output is capped at 4,096 characters per stream and
  the call returns `TimedOut` after the two-second kill-drain window without an
  unobserved task exception.
- A log write racing with disposal, a failing write, or a field formatter that
  throws: the write is skipped or swallowed, and the field becomes
  `<unformattable>` without losing the event.

Do not try to provoke these by editing the registry or the driver state.

### TC-14 One adapter already disabled is not a target

Steps:

1. Disable one physical adapter from Device Manager, leaving the others enabled.
2. Choose `Disconnect`.
3. Inspect `state.json` and the log.
4. Choose `Reconnect`.

Expected:

- `adapters=` equals the number of adapters that were enabled, not the total.
- The journal has one entry per adapter that was disabled by this operation, and
  none for the adapter that was already off.
- The already-disabled adapter is still disabled after the reconnect: the tool
  restores what it changed, not everything that is off.
- The status line after the disconnect does not count the adapter that was
  already disabled.

### TC-15 Reconnect without a journal changes nothing

This is the guarantee behind `SECURITY.md`: the tool never enables an adapter it
has no record of.

Steps:

1. Disconnect with TC-05.
2. Exit the application from the menu.
3. Delete `%PROGRAMDATA%\NetDiscTray\state.json`.
4. Start the application again and choose `Reconnect`.

Expected:

- A dialog says there is no record of an earlier disconnect and that nothing was
  changed.
- The adapters stay disabled, the network stays down.
- The status line and the icon stay in the faulted state.
- The log contains `toggle.journal_missing_on_reconnect`, and no
  `adapter.command` follows it.
- No journal is created.

Recover by enabling the adapters from Device Manager, or with
`netsh interface set interface name="<connection name>" admin=enabled`.

### TC-16 Double click runs the same request

Steps:

1. Start the application and confirm the menu reads `Disconnect`.
2. Close the menu, then double click the tray icon.
3. While the icon is amber, double click it again.
4. Once the state settles, double click again to reconnect.

Expected:

- Step 2 produces the same sequence as TC-05: amber icon, then red, the journal
  written, `tray.toggle state=Disconnected outcome=Completed` and one
  `adapter.command` per adapter.
- Step 3 adds nothing: no second `adapter.command`, no second `tray.toggle`, no
  error dialog.
- Step 4 behaves as TC-07 and leaves the journal deleted.
- Double clicking while the failure dialog is open does not start a switch behind
  it.

### TC-17 An adapter enabled outside the tool turns the tray back to connected

Steps:

1. Disconnect as in TC-05 and confirm in `Get-NetAdapter` that the adapters are
   disabled.
2. Enable one of them from Device Manager. Do not touch the tray.
3. Wait up to thirty seconds.

Expected:

- If more than one adapter was disabled, the icon stays red and the journal stays
  on disk: the record still describes the machine, because one target is still
  disabled.
- Once the last recorded adapter is enabled, the icon turns green and the menu
  reads `Disconnect` without a restart.
- `state.json` is gone, and the log gains
  `toggle.observed_restored adapters=N`.
- No `adapter.command` line is written for the refresh: it reads the device state
  and never runs `netsh`.

Record: how long the change took to appear, and whether it arrived after the
address event or only on the thirty second poll.

### TC-18 A refresh never enables anything

Steps:

1. Disconnect as in TC-05 and confirm the adapters are disabled.
2. With the tray still running, delete `state.json` by hand.
3. Wait up to thirty seconds.

Expected:

- The icon stays red and the menu keeps reading `Reconnect`. A missing journal is
  not evidence of anything, so the refresh leaves the state as it was.
- No `adapter.command` is written and no adapter becomes enabled.
- Reconnect now reports `JournalMissing` as in TC-15: the explicit path and the
  refresh agree that the tool does not guess.

Record: the icon state, and whether any `adapter.command` line appeared.

### TC-19 Exit is unavailable while a switch runs

Steps:

1. With the machine connected, right click the tray icon and confirm `Exit` is
   enabled.
2. Close the menu, click `Disconnect`, and while the icon is amber open the
   menu again.
3. Wait until the state settles, then open the menu again.

Expected:

- Step 2: `Exit` is greyed out while the switch runs.
- Step 3: `Exit` is enabled again, whether the switch succeeded or opened the
  failure dialog.
- The log has no `app.exit_blocked` line unless a click was already queued when
  the switch started.

Record: whether `Exit` reappeared enabled after a successful switch and after a
failed one.

### TC-20 Force reset enables every disabled physical adapter

Steps:

1. Start with at least one physical adapter disabled, for example after TC-05.
2. Exit the tray from the menu.
3. From an elevated prompt run `NetDiscTray.exe --force-enable-all`.
4. Check `%ERRORLEVEL%`, then start the tray again.

Expected:

- Exit code 0 when every disabled included adapter was verified enabled, 1
  otherwise.
- `Get-NetAdapter -Physical` shows the adapters enabled; excluded virtual
  adapters keep their state.
- `state.json` is removed and the tray starts `Status: connected (N adapters)`.
- The log has `toggle.force_enable_started`, `toggle.force_enabled` and
  `app.force_enable_all state=Connected outcome=Completed`.
- Where `netsh` rejected the enable, the log shows `adapter.enable_fallback`,
  `adapter.fallback_command` and then `adapter.switched`.
- Running it while the tray is still open shows a message that the tray must be
  exited first, exits 1, and logs `app.already_running`.

Record: exit code, the adapter states before and after, and whether
`adapter.enable_fallback` appeared.

### TC-21 Disconnect is refused inside a Remote Desktop session

Steps:

1. Connect to the machine over Remote Desktop and sign in.
2. Start the tray inside the session and confirm `Status: connected`.
3. Click `Disconnect` (or double click the icon).
4. Exit the tray and start `NetDiscTray.exe --allow-remote`, then continue only
   if you want to verify the override.

Expected:

- Step 3: a dialog explains that disconnect is disabled inside a Remote Desktop
  session and that nothing was changed; the icon stays green and the menu still
  reads `Disconnect`.
- `Get-NetAdapter -Physical` is unchanged, no `adapter.command` line appears and
  `state.json` is not created.
- The log has `toggle.remote_session_blocked` and the `app.start` line carries
  `remote_session=true allow_remote=false`.
- After restarting with `--allow-remote`, `app.start` carries
  `remote_session=true allow_remote=true` and a disconnect proceeds.

Record: the outcome shown in the dialog, whether any adapter changed, and the
`app.start` fields.

### TC-22 Start with Windows refuses an executable outside Program Files

Steps:

1. Start the tray from a location outside Program Files, for example the build
   output under `artifacts\`.
2. Right click the icon and click `Start with Windows`.

Expected:

- A dialog says the logon task runs as the current user with the highest
  privileges available to that account, not as SYSTEM, and the executable must
  be inside Program Files.
- `schtasks /Query /TN NetDiscTray` exits non-zero: no task was created.
- The log has `autostart.path_rejected reason=outside_program_files`,
  `tray.autostart enabled=true outcome=PathRejected`, and no `autostart.enabled`.
- The menu item is not checked.

Record: the dialog text and the `autostart.path_rejected` line.

### TC-23 Start with Windows registers and removes the logon task

Steps:

1. Copy the published `NetDiscTray.exe` to `%ProgramFiles%\NetDiscTray\` and
   start it from there (elevated, as usual).
2. Click `Start with Windows`. Confirm the item is checked afterwards.
3. From an elevated prompt run
   `Get-ScheduledTask -TaskName NetDiscTray | Format-List Principal, Triggers, Actions, Settings`
   (or `schtasks /Query /TN NetDiscTray /XML`) and inspect the task definition.
4. Sign out and sign back in. Confirm the tray appears without a dialog.
5. Click `Start with Windows` again to clear the check mark.
6. Run `schtasks /Query /TN NetDiscTray` again.
7. Optional conflict check: create a different task with the same name
   (`schtasks /Create /TN NetDiscTray /TR "notepad.exe" /SC ONLOGON /F`),
   click `Start with Windows`, then delete that task
   (`schtasks /Delete /TN NetDiscTray /F`).

Expected:

- Step 2: `autostart.enabled task=NetDiscTray` and
  `tray.autostart enabled=true outcome=Completed`; no `autostart-task.xml` or
  other task definition file exists under `%PROGRAMDATA%\NetDiscTray`.
- Step 3: the logon trigger is enabled, principal `UserId` is the SID
  (`S-1-5-...`), `RunLevel` is `HighestAvailable`, `LogonType` is
  `InteractiveToken`, `ExecutionTimeLimit` is `PT0S`, `MultipleInstances` is
  `IgnoreNew`, and there is one action (path at the Program Files executable,
  arguments `--autostart`) and one trigger. No user name appears in the
  definition.
- Step 4: the tray starts silently (`app.start` in the log; no "already running"
  dialog).
- Step 5: `autostart.disabled task=NetDiscTray`; step 6 exits non-zero.
- Step 7: a failure dialog appears, the log has `autostart.task_conflict`, the
  existing decoy task is left unchanged rather than overwritten, and no
  `autostart.enabled` is logged.
- While the change is in flight, `Start with Windows` and `Exit` are greyed out.

Record: the principal, action and trigger lines, whether logon started the
tray, the check mark state after each click, and the conflict result in step 7.

### TC-24 About dialog

Steps:

1. Right-click the tray icon and choose `About`.
2. Read the version line and click the GitHub link.
3. Close the dialog with `OK`.

Expected:

- A dialog titled `About NetDisc Tray` shows `NetDisc Tray`, a `Version <text>`
  line and the link `https://github.com/ProgrammerMAX114514/netdisc-tray`.
- `<text>` matches the `<Version>` in `Directory.Build.props` (for example
  `0.1.1-beta`); a local build from a working tree with uncommitted changes
  shows `0.1.1-beta-dirty` instead.
- Clicking the link opens the repository in the default browser; if the shell
  cannot open it, the log gains `shell.open_failed`.
- No adapter, journal or state file changes.

Record: the exact version text and whether the link opened.

### TC-25 Device view unavailable fails closed and keeps the journal

Run this case only on a disposable virtual machine or a machine whose WMI service
may be stopped; stopping WMI can break other tools. Use a local console. It first
checks the query-failed display while the tray is connected, then the
disconnected display and fail-closed paths while a journal is loaded.

Steps:

1. Start the tray while the machine is connected and no state journal exists.
   From an elevated prompt stop the WMI service, for example
   `Stop-Service Winmgmt -Force`, or otherwise make the `Win32_NetworkAdapter`
   query fail.
2. Wait up to 30 seconds for the poll to refresh, then inspect the tray icon and
   menu. Run the selftest with `--status` and `--plan`.
3. Restore WMI (`Start-Service Winmgmt`) and wait for the next poll; the tray
   returns to the green connected display.
4. Click `Disconnect`, and confirm the adapter is disabled and
   `%PROGRAMDATA%\NetDiscTray\state.json` exists. Leave the tray running.
5. Stop the WMI service again.
6. Wait up to 30 seconds for the poll to refresh, then inspect the tray icon,
   menu and selftest `--status` / `--plan`.
7. Click `Reconnect` in the tray while WMI is still unavailable.
8. Exit the tray, then from an elevated prompt run
   `NetDiscTray.exe --force-enable-all` while WMI is still unavailable.
9. Restore WMI (`Start-Service Winmgmt`), start the tray again, and let startup
   reconciliation run (or click `Reconnect`).

Expected:

- Step 2: the tray shows the grey exclamation icon with
  `Status: adapter query failed` and `NetDisc: adapter query failed`, not
  green/connected. The log gains `catalog.wmi_failed`; the coordinator does not
  log `toggle.observation_incomplete` yet because there is no journal to
  reconcile, and it starts from step 6 once a journal is loaded. `state.json`
  stays absent. The selftest exits 0; `--status` prints
  `state=connected journal=missing observation=incomplete`, `--plan` includes
  `observation=incomplete`, and neither changes any file.
- Step 4: `state.json` exists and the adapter is disabled.
- Step 6: the loaded journal still describes disabled adapters, so the tray
  keeps the disconnected display - red icon, `Status: disconnected`, tooltip
  `NetDisc: disconnected` - and does not paint the query-failed display over it;
  that display belongs to a connected state. The log gains `catalog.wmi_failed`
  and, now that a journal is loaded, `toggle.observation_incomplete`; it shows
  no `toggle.observed_restored`, `state.json` still exists and the adapter stays
  disabled. The selftest exits 0; `--status` prints
  `state=disconnected journal=loaded observation=incomplete`, `--plan` includes
  `observation=incomplete`, and neither changes any file.
- Step 7: a failure dialog appears, the state is `Faulted`, the log has
  `adapter.observation_incomplete` and no `toggle.reconnected`, the journal
  stays, and the adapter stays disabled.
- Step 8: `--force-enable-all` exits non-zero, logs
  `toggle.observation_incomplete`, keeps `state.json`, and leaves the adapter
  disabled.
- Step 9: once WMI is restored the journal is recovered (start recovery logs
  `toggle.recovered_on_start` and `app.recovery`, or `Reconnect` logs
  `toggle.reconnected`), the journal is removed, and the adapter is enabled
  again.

Record: the tray status text and icon in steps 2 and 6, the exact selftest
lines, the `--force-enable-all` exit code, whether the journal survived each
step, and when the adapter came back.

### TC-26 Tampered, empty and legacy journals are quarantined or migrated safely

Run only on a disposable virtual machine or a snapshot you can restore. This case
modifies state files under `%PROGRAMDATA%\NetDiscTray` and
`%LOCALAPPDATA%\NetDiscTray`.

Steps:

1. On a fresh snapshot start the tray once (elevated), then exit it. Save a copy
   of a valid journal produced by TC-05 for step 3.
2. Overwrite `%PROGRAMDATA%\NetDiscTray\state.json` with plain text that is not
   JSON, then start the tray. Repeat with `entries: []` and with an entry whose
   `interface_id` is `{}`. Exit the tray after each attempt.
3. Stop the tray, remove `%PROGRAMDATA%\NetDiscTray\state.json`, copy the saved
   valid journal to `%LOCALAPPDATA%\NetDiscTray\state.json`, and start the tray.
4. Stop the tray, remove the protected journal, write plain text that is not JSON
   to `%LOCALAPPDATA%\NetDiscTray\state.json`, and start the tray.
5. Inspect `%LOCALAPPDATA%\NetDiscTray\logs` and `%PROGRAMDATA%\NetDiscTray`.

Expected:

- Step 2: the tray starts without crashing and shows the connected or recovered
  state appropriate to the machine; each invalid file is renamed to
  `state.json.corrupt-<timestamp>` in the protected directory; the log contains
  `state.quarantined` with `reason=invalid_json` (or `empty_entries`,
  `invalid_entry`) and no adapter is touched by quarantine.
- Step 3: `%PROGRAMDATA%\NetDiscTray\state.json` contains the same entries and
  is read back as `journal=loaded`; the old file is gone; a backup
  `legacy\state.json.<timestamp>.bak` and its `.sha256` file exist under the
  protected directory, and the SHA-256 in the `.sha256` file matches both the
  backup and the copied original; the log has `state.legacy_migrated` with an
  `entries=` count. Startup recovery then runs as usual.
- Step 4: the invalid legacy file is renamed
  `%LOCALAPPDATA%\NetDiscTray\state.json.legacy-invalid-<timestamp>` in the old
  directory; no protected `state.json` is created from it; the log has
  `state.legacy_invalid` with `reason=invalid_json`; the tray starts connected and
  touches no adapter.
- Step 5: old log files stay under `%LOCALAPPDATA%\NetDiscTray\logs` and are not
  copied to `%PROGRAMDATA%\NetDiscTray`.

Record: each quarantine file name and reason, whether the backup checksum
matched, the migration log line, and the tray state after each start.

### TC-27 Start with Windows registers through COM without writing a task file

TC-23 covers the menu behaviour of the logon task. This case covers the
registration guarantees behind it: the task exists only in Task Scheduler, no
task definition file is written anywhere, creation uses `TASK_CREATE` and never
overwrites a same-named task, the definition is read back after every change,
and removal only deletes a task with the expected shape. Run it where changing
the logon task is acceptable; it signs out and back in.

Steps:

1. On a fresh snapshot, confirm `schtasks /Query /TN NetDiscTray` exits
   non-zero. Copy the published `NetDiscTray.exe` to
   `%ProgramFiles%\NetDiscTray\` and start it from there (elevated, as usual).
2. List the files under `%PROGRAMDATA%\NetDiscTray`, `%LOCALAPPDATA%\NetDiscTray`
   (if it exists) and `%ProgramFiles%\NetDiscTray`, and count the `*.xml` files
   in them. Old builds wrote a generated task file to
   `%LOCALAPPDATA%\NetDiscTray\autostart-task.xml`.
3. Click `Start with Windows` and wait for the check mark and the log lines.
   List the same three directories again.
4. From an elevated prompt inspect the task:
   `Get-ScheduledTask -TaskName NetDiscTray | Format-List Principal, Triggers, Actions, Settings`
   (or `schtasks /Query /TN NetDiscTray /XML`).
5. Sign out and sign back in.
6. Click `Start with Windows` again to clear the check mark, then run
   `schtasks /Query /TN NetDiscTray`.
7. With the menu item now unchecked, create a foreign task with the same name:
   `schtasks /Create /TN NetDiscTray /TR "notepad.exe" /SC ONLOGON /F`. Click
   `Start with Windows` in the tray (the menu still shows it unchecked until it
   re-reads the task) and wait for the outcome.
8. Restart the tray so the menu re-reads the task, now showing checked because a
   task with that name exists. Click `Start with Windows` and wait for the
   outcome. Then clean up with `schtasks /Delete /TN NetDiscTray /F`.

Expected:

- Step 3: `autostart.enabled task=NetDiscTray` and
  `tray.autostart enabled=true outcome=Completed`; the definition matches the
  shape listed in TC-23 step 3 (SID principal, `HighestAvailable`,
  `InteractiveToken`, one enabled logon trigger, one action with `--autostart`,
  `PT0S`, `IgnoreNew`). No `autostart-task.xml`, no new `.xml` file and no other
  task definition file appears under any of the three directories, before or
  after the change: the definition exists only in Task Scheduler.
- Step 5: the tray starts from the logon task without a UAC prompt or an
  "already running" dialog; the log gains `app.start`.
- Step 6: `autostart.disabled task=NetDiscTray`; `schtasks /Query` exits
  non-zero, confirming the read-back saw the task gone.
- Step 7: a failure dialog says a different task named `NetDiscTray` already
  exists; the log has `autostart.task_conflict task=NetDiscTray`,
  `tray.autostart enabled=true outcome=CommandFailed detail=task_conflict` and
  `tray.autostart_failed`, and no `autostart.enabled`. The foreign task is
  unchanged (`schtasks /Query /TN NetDiscTray /FO LIST /V` still runs
  `notepad.exe`); after the dialog closes, the item re-reads the task and shows
  checked, because a task with that name exists even though the app does not own
  it.
- Step 8: a failure dialog appears again; the log has
  `autostart.task_conflict task=NetDiscTray` and
  `tray.autostart enabled=false outcome=CommandFailed detail=task_conflict`;
  no `autostart.disabled`; the foreign task is still present and unchanged.

Record: the file listings before and after step 3, the task definition in step
4, the log lines for steps 3, 6, 7 and 8, and whether the foreign task survived
both directions.

### TC-28 A decoy tool in the working directory cannot intercept a switch

The switching tools are started by absolute path under `%SystemRoot%\System32`
with that directory as their working directory. A `netsh.exe` or `pnputil.exe`
planted in the directory the tray was started from must be ignored. Run this
case on a disposable virtual machine or a snapshot you can restore, from a
local console: it disconnects the machine.

Steps:

1. Create `C:\Temp\cwd-decoy` and put two plain-text files in it named
   `netsh.exe` and `pnputil.exe`, for example
   `Set-Content C:\Temp\cwd-decoy\netsh.exe 'decoy'` and the same for
   `pnputil.exe`. Record their contents and SHA-256 hashes.
2. From an elevated prompt start the tray with that folder as its working
   directory, for example
   `Start-Process -FilePath "C:\Program Files\NetDiscTray\NetDiscTray.exe" -WorkingDirectory C:\Temp\cwd-decoy`.
3. Confirm the menu reads `Disconnect`. Click `Disconnect`, wait for the menu to
   settle, and confirm the adapters are disabled.
4. Click `Reconnect`, wait for the menu to settle, and confirm connectivity
   returns.
5. Inspect the log and the decoy folder.

Expected:

- Steps 3 and 4 behave exactly as TC-05 and TC-07: the real adapters are
  disabled and enabled again, `adapter.command` and `adapter.switched` appear
  for each adapter, `toggle.disconnected` and `toggle.reconnected` follow, and
  no error dialog appears.
- The decoys are never executed: no `adapter.command_failed`, no failure dialog
  and no "not a valid Win32 application" error. A switch that had picked up
  either decoy would fail with `adapter.command_failed`, because the decoy is
  not a valid executable; the switch succeeding proves the tools came from
  `%SystemRoot%\System32`.
- Both decoy files are unchanged (same contents and hashes) and no new file
  appears next to them.
- If the enable fallback to `pnputil` happens during step 4 (the log shows
  `adapter.enable_fallback`), it also succeeds against the system tool for the
  same reason.

Record: the log lines for both switches, any `adapter.command_failed`,
`adapter.enable_fallback` or failure dialog, and the decoy hashes before and
after.

### TC-29 Protected data folder is verified and a pre-created or relaxed folder is refused

Run only on a disposable virtual machine or a snapshot you can restore; this case
changes directory ownership, DACLs and junctions. Use an elevated prompt unless a
step says otherwise.

Steps:

1. On a fresh snapshot, confirm `%PROGRAMDATA%\NetDiscTray` does not exist. Start
   the tray elevated, then exit it.
2. Run `Get-Acl "%PROGRAMDATA%\NetDiscTray" | Format-List Owner, Sddl` and
   `icacls "%PROGRAMDATA%\NetDiscTray"`; repeat for the `logs` subdirectory.
3. From a non-elevated prompt run
   `dotnet run --project tools/NetDisc.Selftest -c Release -- --status`.
4. Stop the tray if it is running, rename `%PROGRAMDATA%\NetDiscTray` to
   `%PROGRAMDATA%\NetDiscTray.good`, create a normal directory `C:\Temp\decoy`
   and a junction with
   `mklink /J "%PROGRAMDATA%\NetDiscTray" C:\Temp\decoy`. Start the tray.
   Remove the junction afterwards and restore the good directory.
5. Create `%PROGRAMDATA%\NetDiscTray` with the default owner/ACL (for example from
   an unelevated shell or by running
   `icacls "%PROGRAMDATA%\NetDiscTray" /grant *S-1-5-32-545:(OI)(CI)M`), then start
   the tray. Restore the snapshot afterwards.
6. Repeat step 4, but start the executable with `--autostart` (the flag the
   logon task passes). Remove the junction afterwards and restore the good
   directory.

Expected:

- Step 2: both directories exist; owner is `BUILTIN\Administrators` or
  `NT AUTHORITY\SYSTEM`; the SDDL has a protected DACL (`D:P`) with only SYSTEM
  and Administrators full control and Users read/execute (`0x1200a9`), and the
  label `S:(ML;OICI;NW;;;HI)`; no extra allow or deny rule exists.
- Step 3: exit code `0`, no elevation prompt, and the line reads the journal and
  `observation=` state; no file in the protected folder changes.
- Step 4: an error dialog reports that the data folder is not safe to use and
  names `reparse_point`; the process exits with code `2`; `C:\Temp\decoy` is
  untouched; no log or journal is written; no fallback directory appears under
  `%LOCALAPPDATA%\NetDiscTray`.
- Step 5: startup is refused with an error naming the failed owner or ACL check
  (`owner_not_protected`, `dacl_rights`, `dacl_rule_count`, ...); the directory is
  not taken over, its ACL is not repaired and the process exits with code `2`.
- Step 6: the process exits with code `2` and shows no dialog; the refusal is
  silent, with no tray icon and no log or journal written.

Record: the owner and SDDL strings, selftest output, the error detail and exit
code for each negative case, and confirmation that the directory and decoy were
unchanged.

### TC-30 Recovery restores an adapter the classifier now excludes

Run only on a disposable virtual machine or a snapshot you can restore. Use an
elevated prompt.

Steps:

1. Start the tray, click `Disconnect`, and confirm the journal records the
   adapter. Exit the tray.
2. Without changing the adapter's PnP device id, change its driver description so
   that the live classification table now excludes it (for example a test driver
   whose description contains a virtual-adapter marker such as `Virtual`). Note
   whether the PnP device id stayed the same.
3. Start the tray and let startup reconciliation run.
4. Repeat steps 1-2 with the tray left running, then click `Reconnect` instead of
   restarting.
5. If the driver change also changed the PnP device id, repeat once and observe
   the refusal path.

Expected:

- Step 3: startup recovery still enables the adapter recorded in the journal even
  though the classifier now excludes it; the journal is removed; the log shows
  `toggle.recovered_on_start` and `adapter.switched`; the tray shows connected.
- Step 4: `Reconnect` behaves the same way; the log shows `toggle.reconnected`;
  the journal is removed; the tray shows connected.
- The switch log line reports the live connection name from the snapshot, not the
  name stored in the journal; the `netsh` command uses that live name and the live
  PnP id is used by the fallback.
- Step 5 (PnP changed): recovery refuses with `Faulted` and `detail=pnp_mismatch`,
  logs `toggle.restore_pnp_mismatch`, leaves the journal in place and does not
  enable the mismatched device.

Record: whether the adapter came back, the log lines (including the connection
name in `adapter.command`), journal presence, and the result of the PnP-change
case.

## Recovering without the tray

If the tray cannot be used, enable the adapters from an elevated prompt. Use the
connection names shown by `Get-NetAdapter`:

```
netsh interface set interface name="<connection name>" admin=enabled
```

Device Manager works too: right click the adapter, `Enable device`. Enabling an
adapter the tool never touched is harmless; the journal is cleared on the next
successful start.

If a failed switch shows the dialog that says at least one adapter kept its new
state, the journal is still on disk by design: start the application again and
startup reconciliation enables exactly what the journal records. Do not delete
`state.json` to make the dialog go away.

## What to send back

For each case: pass or fail, the exact text of the status line and menu item, the
adapter counts, and the log lines named above. A screenshot of the tray icon in
each state is more useful than a description. If a case fails, keep
`state.json` and the log file; they are the only evidence of what the tool
believed it was doing.
