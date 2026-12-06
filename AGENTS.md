# AGENTS.md

Instructions for automated coding agents working in this repository. Read this
file, then `CONTRIBUTING.md`, then `docs/architecture.md` before changing code.
`CONTRIBUTING.md` is the binding process document; this file condenses what an
agent gets wrong most often.

## What this project is

A Windows tray tool that disconnects a machine by disabling its physical network
adapters, and reconnects by enabling them. .NET 10, WinForms `NotifyIcon`, no
installer.

**Current state matters more than the design.** `main` enumerates adapters,
classifies them, writes a log and shows a tray icon. It does **not** change
network state: there is no `netsh` call, no state journal and no rollback in the
tree. The switching engine exists only on the `feat/toggle-engine` branch and is
blocked on virtual machine verification. Never describe planned behaviour in the
present tense, in code comments, README, `SECURITY.md` or a pull request body.

## Non-negotiable design rules

These are load-bearing. A change that violates one will be rejected even if it
makes a test pass.

1. **Ambiguity resolves towards exclusion.** `AdapterClassifier` drops an adapter
   it cannot positively identify as physical. Disabling a virtual adapter breaks
   VPN or container networking; missing a physical one is visible in the read-only
   diagnostics. Do not add an "include virtual adapters" switch, a confidence
   override or a user-supplied filter to work around a classification gap. Fix
   the marker list and add a test instead.
2. **Never disable an adapter outside a virtual machine.** The development
   machine is not a test target. Real switching needs a snapshot you can revert,
   a second control channel that does not use the NIC under test, and evidence
   written to disk before the network drops. Do not run it because the code
   "looks correct".
3. **Localized console output is not a contract.** `netsh` writes differently
   depending on the system language. Use the exit code and a re-read of the
   adapter state; never parse stdout.
4. **Order of operations.** The state journal is written and flushed before the
   first adapter is touched. If that write fails, the operation stops. Do not
   reorder this to save a round trip.
5. **Failure polarity is deliberate and inverted in two places.**
   `StateJournal.Write` throws, because a switch must not proceed without a
   record of what to undo. `FileAppLog` never throws, because logging must not
   take the process down. Keep both properties.
6. **No device identifiers on disk.** Logs and the journal carry timestamps,
   event names, connection names, PnP device ids and classification reasons. They
   never carry a MAC address, SSID, IP address, host name or user name.
7. **One process start site, no shell string building.** Arguments go through
   `ArgumentList`. Do not add a second place that launches an executable, and do
   not concatenate a command line.

## Code conventions

- Source, comments, workflow files and user visible strings are English and
  ASCII. Every tracked file is ASCII except files whose name contains `.zh`.
  Chinese documentation is a sibling file: `README.zh-CN.md` next to `README.md`.
  The gate is `tools/text_hygiene.py`; it also checks the final newline, trailing
  whitespace and line endings, so a "just add a Chinese comment" edit fails CI.
- User visible text lives in `src/NetDisc.App/Strings.cs`. Do not inline a
  literal in a form or menu; add it to `Strings` so the later move to satellite
  resources stays mechanical.
- Warnings are errors (`TreatWarningsAsErrors` in `Directory.Build.props`).
  Analysis level is `latest-recommended`. Fix the finding, or suppress it at the
  narrowest scope with a written reason. Never lower the level to get a change
  through.
- `NetDisc.Core` must not reference WinForms. It holds classification, the
  journal, process execution, switching and logging, and is unit tested without
  a UI.
- No binary assets in the repository. Icons are drawn at runtime by
  `TrayIconFactory` because a `.ico` or `.png` would fail the ASCII gate.

## Before opening a pull request

All four commands must pass locally, and the fifth must exit 0:

```
dotnet restore NetDisc.slnx
dotnet build NetDisc.slnx -c Release --no-restore
dotnet test tests/NetDisc.Core.Tests/NetDisc.Core.Tests.csproj -c Release --no-build
dotnet format NetDisc.slnx --verify-no-changes
python tools/text_hygiene.py
dotnet run --project tools/NetDisc.Selftest -c Release    # read-only, exit 0
```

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

- The SDK is pinned to 10.0.401 by `global.json` with `latestPatch` roll
  forward. A different major version is a hard error by design, so do not
  override it to make a build run.
- A local antivirus product has flagged a test assembly as a downloader once
  (one engine out of 69; see `SECURITY.md#antivirus-false-positives`). The
  symptom is `MSB3030` with a missing `obj/.../*.dll` while the `.pdb` exists.
  The fix is an allow-list entry for the repository directory, not a code change.
  Never restructure code or drop a test to satisfy a scanner.
- `.workbuddy/` holds local memory, ledgers, handover notes and the review token
  helper. It is a project asset, not a cache: do not delete it, do not rename its
  files, do not commit it.

## Where things are

| Path | Role |
| --- | --- |
| `src/NetDisc.Core/Adapters/AdapterClassifier.cs` | Ordered decision table, exclusion first; ten rows in `docs/architecture.md` |
| `src/NetDisc.Core/Adapters/WindowsAdapterCatalog.cs` | `NetworkInterface` plus WMI, merged |
| `src/NetDisc.Core/Logging/FileAppLog.cs` | Daily log, size rollover, never throws |
| `src/NetDisc.Core/State/` | `StateJournal`, atomic write (engine branch only) |
| `src/NetDisc.Core/Switching/` | `ToggleCoordinator`, `NetshAdapterSwitcher` (engine branch only) |
| `src/NetDisc.App/TrayApplicationContext.cs` | Tray icon, menu, status text |
| `tools/NetDisc.Selftest/` | Read-only diagnostics used by CI |
| `tools/text_hygiene.py` | ASCII, newline, whitespace and line-ending gate |
| `docs/architecture.md` | Layers, classification order, planned switching |

Chinese counterparts use the same name plus `.zh-CN.md`. Change both in one
commit, or neither.
