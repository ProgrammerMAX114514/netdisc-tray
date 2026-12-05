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

## Blast radius

This tool deliberately changes system state, so a defect is more damaging than
in a read-only utility. Be aware of the following before installing it:

- It requests administrator rights for the whole session, because disabling an
  adapter requires them. The tray process therefore runs elevated at all times.
- It disables physical network adapters. A bug can leave a machine offline.
  Mitigations: the state journal is written before the first adapter is touched,
  the next start re-enables whatever the tool disabled, and
  `--force-enable-all` exists as a manual escape hatch.
- It refuses to run inside a Remote Desktop session unless `--allow-remote` is
  passed, because a disconnected machine would drop the session.
- The logon task runs with highest privileges. The executable path is checked
  against user-writable locations before the task is registered.

## Design boundaries

These are intentional properties, not oversights:

- No network access, no telemetry, no auto-update, no crash upload.
- State and logs stay under `%LOCALAPPDATA%\NetDiscTray`. The journal stores the
  PnP device id and the connection name only: no MAC address, SSID, IP address,
  host name or user name.
- `netsh` is invoked as a child process with an argument list, never a
  concatenated command string. Adapter names come from the operating system and
  are rejected if they contain control characters.
- A global mutex prevents two instances from switching adapters concurrently.
- Binaries are unsigned in the current line. Verify the SHA-256 published with a
  release before running an executable downloaded outside this repository.

## AI-generated code notice

This codebase is generated with AI assistance and has not been extensively
reviewed by a human. Review security-relevant code paths (adapter enumeration,
process launching, scheduled task registration, state file handling) before
relying on this tool in an environment you cannot afford to take offline.
