# netdisc-tray

A Windows tray utility that disconnects the machine from the network by
disabling every physical network adapter, and reconnects it by enabling exactly
the adapters it disabled.

Double-click the tray icon to toggle. Right-click for the menu.

Status: the tray shell, adapter classification and read-only diagnostics are in
place. Switching is the next change; see `docs/architecture.md` for the planned
sequence.

## Behaviour

- Scope: all physical adapters (Wi-Fi, Ethernet, USB). Virtual adapters used by
  Hyper-V, VMware, VirtualBox, VPN clients, container runtimes, Npcap and
  Bluetooth PAN are excluded.
- Semantics: disabling an adapter is equivalent to unplugging the cable. Wi-Fi
  must reassociate when it comes back, which normally takes a few seconds.
- Recovery: the adapters disabled by the tool are recorded before the first
  adapter is touched. If the process is killed, the next start re-enables them.
  Disconnection is a runtime mode, not a persisted configuration.
- Privileges: disabling an adapter requires administrator rights, so the
  executable requests elevation once at start.
- Remote sessions: a toggled connection would cut a Remote Desktop session, so
  the operation is refused there unless explicitly allowed.

## Requirements

- Windows 10 or Windows 11, x64.
- Administrator rights.
- No .NET installation is required for the published single-file build.

## Build and test

```
dotnet restore NetDisc.slnx
dotnet build NetDisc.slnx -c Release --no-restore
dotnet test tests/NetDisc.Core.Tests/NetDisc.Core.Tests.csproj -c Release --no-build
dotnet format NetDisc.slnx --verify-no-changes
python tools/text_hygiene.py
```

The SDK version is pinned in `global.json`; the build fails instead of silently
using a different one.

## Layout

- `src/NetDisc.Core`: adapter model, classification, switching, state journal,
  logging, diagnostics. No WinForms dependency.
- `src/NetDisc.App`: tray host, icon rendering, menu, scheduled task
  registration.
- `tests/NetDisc.Core.Tests`: unit tests for the pure logic.
- `tools/NetDisc.Selftest`: read-only diagnostics, safe on CI runners.
- `docs/`: architecture, development and operations notes, in English, with
  `.zh-CN.md` counterparts.

## Diagnostics

```
dotnet run --project tools/NetDisc.Selftest -- --json artifacts/selftest.json
```

Exit codes: `0` success, `2` enumeration failed, `3` a physical adapter was
required but none was found, `4` unexpected failure. The tool never changes
network state.

## Repository rules

Read `CONTRIBUTING.md` before the first commit. Every change goes through a pull
request with an independent reviewer, required status checks and GPG-signed
commits.

Licensed under the Apache License 2.0. See `LICENSE` and `NOTICE`.
