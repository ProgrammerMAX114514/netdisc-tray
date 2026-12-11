# Changelog

All notable changes to this project. The format follows
[keepachangelog.com](https://keepachangelog.com/); versions follow semantic
versioning (`MAJOR.MINOR.PATCH`). Per-release notes live on the
[releases page](https://github.com/ProgrammerMAX114514/netdisc-tray/releases).

## [Unreleased]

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

### Changed

- CI now runs the real build, unit tests, formatting check, text hygiene gate
  and a single-file publish, replacing the previous failing skeleton.
- GitHub Actions moved to Node 24 capable majors: `checkout` v7,
  `setup-dotnet` v6, `cache` v6, `upload-artifact` v7, `setup-python` v7.
- Text hygiene moved from an inline workflow script to `tools/text_hygiene.py`,
  which fixes path splitting and CRLF whitespace detection and exempts Chinese
  documentation (`.zh` file names) from the ASCII rule only.

## [0.1.0]

Not released yet. The first tag will carry the features listed under
`Unreleased`, once switching is verified on hardware.
