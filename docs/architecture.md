# Architecture

## Layers

```
NetDisc.App (WinForms, requireAdministrator)
    tray icon, menu, single instance guard, startup reconciliation
        |
        v
NetDisc.Core (no WinForms)
    Adapters    AdapterFacts, AdapterClassification, AdapterClassifier,
                AdapterSnapshot, WindowsAdapterCatalog
    Processes   ProcessRunner
    State       StateDocument, StateJournal
    Switching   SwitchTarget, SwitchResult, NetshAdapterSwitcher,
                ToggleState, ToggleCoordinator
    Logging     IAppLog, FileAppLog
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

## Switching

1. Enumerate adapters and keep the classified physical ones that are currently
   enabled, in enumeration order.
2. Write the state journal and flush it to disk before touching any adapter. A
   journal that cannot be written stops the operation while the machine is still
   online.
3. For each adapter: resolve it again by PnP device id, falling back to the
   interface id, then run `netsh interface set interface name=<name>
   admin=disabled|enabled` with an argument list rather than a command string.
   The command has a 20 second timeout; the resulting state is then re-read for up
   to 10 seconds instead of trusting the exit code alone.
4. A connection name that is empty, contains a control character or contains a
   quote is refused before any process starts.
5. If a step fails, the adapters already changed are enabled again without the
   caller's cancellation token. A rollback that also fails leaves the tool in
   `Faulted` and keeps the journal for the next start.

Outcomes: `Succeeded`, `AlreadyInDesiredState`, `AdapterNotFound`, `NameRejected`,
`StateNotObserved`, `TimedOut`, `CommandFailed`. Localized `netsh` output is never
parsed; only exit codes and the observed adapter state are used.

## State journal

Location: `%LOCALAPPDATA%\NetDiscTray\state.json`.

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
atomic: a `.tmp` sibling is written, flushed to disk with `Flush(flushToDisk)`,
then renamed over the target. A file that cannot be parsed, or that carries
another `version`, is renamed to `state.json.corrupt-<timestamp>` so the next
start is not blocked by it again.

Recovery is fail-open. Disabling a device is persisted by the operating system
across reboots, so a tool that is not running must not leave the machine offline:
on start, every adapter recorded with `was_enabled` true is enabled again and the
journal is removed. A missing journal means nothing is touched, which is what
keeps a deliberate disable made outside this tool intact. The trade-off is
explicit - a disconnection does not survive a restart.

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
