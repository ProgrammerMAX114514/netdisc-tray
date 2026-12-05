# Security Policy

## Supported versions

No release has been published yet. Until the first tag, only the tip of `main`
is maintained, and behaviour may change between commits without a deprecation
period.

| Version | Supported |
| --- | --- |
| `main` (unreleased) | fixes land here |
| first published tag and later | latest minor line only |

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

The code in `main` does not change network state. It enumerates adapters,
classifies them, writes a log, and shows a tray icon whose menu opens the log
folder or exits.

One asymmetry is worth stating plainly: the executable manifest requests
administrator rights already, because the switching feature that follows needs
them. Today that elevation is not used for anything a standard user could not
do, but the process does run with a high integrity token.

The realistic failure modes today are a wrong classification or an unexpected
log entry. They are not an offline machine.

## Planned safeguards, not in force yet

The following are design commitments for the switching change. None of them
exists in the current tree, and a reader must not rely on them until that change
is merged. The status table in `README.md` tracks the same list.

- A state journal written before the first adapter is touched, so a crash leaves
  a record of what to restore.
- A startup pass that re-enables whatever the tool disabled, including after a
  reboot, because a disabled device survives one.
- Rollback of adapters already changed when a later step in the same operation
  fails.
- A `--force-enable-all` escape hatch for the case where the journal is lost.
- Refusal to run inside a Remote Desktop session unless explicitly allowed,
  because disconnecting the machine would drop the session being used to fix it.
- A logon task with highest privileges that validates its executable path
  against user-writable locations before registering.

## Design boundaries

Intentional properties of the current code:

- No network access, no telemetry, no auto-update, no crash upload.
- The log stays under `%LOCALAPPDATA%\NetDiscTray`. It records timestamps, event
  names, adapter connection names, classification reasons and durations. It does
  not record a MAC address, SSID, IP address, host name or user name.
- A global mutex enforces one instance.
- Binaries are unsigned today. When releases exist, each will publish a SHA-256
  and the release notes will explain how to verify it.

## AI-generated code notice

This codebase is generated with AI assistance and has not been extensively
reviewed by a human. Review the code paths that exist today - adapter
enumeration, the WMI query, classification, log writing, icon rendering - and,
once they merge, the switching, journal and scheduled task paths before relying
on this tool in an environment you cannot afford to take offline.
