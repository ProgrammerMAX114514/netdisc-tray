# Architecture

## Layers

```
NetDisc.App (WinForms, requireAdministrator)
    tray icon, menu, single instance guard, scheduled task registration
        |
        v
NetDisc.Core (no WinForms)
    Adapters   AdapterFacts, AdapterClassifier, WindowsAdapterCatalog
    Switching  NetshCommand, ProcessRunner, NetshAdapterSwitcher   (next change)
    State      ToggleCoordinator, ModeState                        (next change)
    Journal    StateDocument, StateJournal                         (next change)
    Logging    IAppLog, FileAppLog
    Diagnostics SelfTestRunner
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

## Switching (planned)

1. Enumerate adapters, keep the classified physical set, snapshotted with the
   current enabled state.
2. Write the state journal and flush it to disk before touching any adapter.
3. For each adapter, in order: Ethernet before Wi-Fi when disconnecting, Wi-Fi
   before Ethernet when reconnecting.
4. Run `netsh interface set interface name=<name> admin=disabled|enabled` with
   an argument list rather than a command string, wait with a timeout, then
   verify the resulting state instead of trusting the exit code alone.
5. Roll back the adapters already changed if any step fails; a failed rollback
   leaves the tool in `Faulted` and the journal is kept for the next start.

Failure classes: `AccessDenied`, `AdapterMissing`, `DriverRejected`, `Timeout`,
`VerificationFailed`. Localized `netsh` output is never parsed; only exit codes
and the observed adapter state are used.

## State journal (planned)

Location: `%LOCALAPPDATA%\NetDiscTray\state.json`.

```json
{
  "schema_version": 1,
  "mode": "Disconnected",
  "phase": "Completed",
  "updated_utc": "2026-12-05T11:22:33.123Z",
  "adapters": [
    {
      "pnp_device_id": "PCI\\VEN_8086&DEV_15B8",
      "connection_name": "Ethernet",
      "was_enabled": true,
      "disabled_by_us": true,
      "verified": true
    }
  ]
}
```

No MAC address, SSID, IP address or user name is stored. Writing is atomic: a
temporary file in the same directory, flushed with `FileOptions.WriteThrough`,
then renamed over the target.

Recovery is fail-open. Disabling a device is persisted by the operating system
across reboots, so a tool that is not running must not leave the machine
offline: on start, every adapter recorded as disabled by the tool is enabled
again and the journal is removed. The trade-off is explicit - a deliberate
disconnection does not survive a crash or a reboot.

## Paths

| Purpose | Path |
| --- | --- |
| State | `%LOCALAPPDATA%\NetDiscTray\state.json` |
| Logs | `%LOCALAPPDATA%\NetDiscTray\logs\netdisc-yyyyMMdd.log`, plus `netdisc-yyyyMMdd.1.log` once the daily file passes 1 MiB |
| Installation | `%ProgramFiles%\NetDiscTray` |

The installation path is fixed because a scheduled task that runs with highest
privileges must not point at a user-writable directory.

## Threading

The UI thread owns the notification icon. Switching runs behind a single gate
so that a double click, a menu command and a timer tick cannot overlap; a
rejected attempt returns `Busy` immediately instead of queuing. State is
derived from the journal and the observed adapter state, never cached blindly.

## Text policy

Source, scripts, workflow files and English documentation are pure ASCII. Files
whose name contains `.zh` are Chinese documentation and may be UTF-8, but must
still have no byte order mark, a final newline and no trailing whitespace. The
rule lives in `tools/text_hygiene.py` and runs in CI.
