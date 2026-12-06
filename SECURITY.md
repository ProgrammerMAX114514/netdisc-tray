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

## Antivirus false positives

A tool of this shape is a hard case for heuristic scanners, and one detection is
already recorded. A single vendor's verdict is not evidence of a problem, and
this file's word is not evidence against it. Verify independently.

### The recorded case

| Field | Value |
| --- | --- |
| File | `NetDisc.Core.Tests.dll`, 32.50 KB, MSIL test assembly |
| Reported as | `TrojanDownloader/MSIL.Agent.jm` by Huorong, on 2026-12-06 |
| Independent result | 1 detection out of 69 engines on VirusTotal |
| Other Chinese engines | Kingsoft, Rising, Jiangmin and Tencent all reported clean |
| Assessment | False positive: the tree contains no downloader code |

The 68 engines that did not detect it include Microsoft, Kaspersky, ESET,
BitDefender, CrowdStrike, SentinelOne, Fortinet, Sophos, Symantec, Trend Micro,
Avast and AVG. The audit behind the assessment: no download API, no reflection,
no decode or decryption, no embedded resources and no URL literal anywhere in
`src/` or `tests/`; the only two places that start a process use a fixed system
executable; every file write goes to `%LOCALAPPDATA%\NetDiscTray` or to a caller
supplied path.

### Why this shape attracts detections

- The executable requests administrator rights and calls `netsh` to disable
  network adapters. Process spawning plus network device manipulation is a
  pattern it shares with software that genuinely deserves the label.
- Single-file publishing extracts native libraries to a temporary directory at
  startup, which resembles a common unpacking technique.
- Builds are unsigned. Most engines give an unsigned binary a lower benefit of
  the doubt, and any heuristic tuned to a lower threshold produces more false
  positives.
- Source Link embeds a repository URL in the assembly metadata. Some heuristics
  read an embedded URL as an embedded download address. This is the most likely
  trigger here, not a proven cause.

### How to check a binary yourself

1. Build from source at the commit named in the release notes and compare the
   SHA-256 with the published value. A mismatch means the file you hold is not
   the file this repository builds.
2. Submit the file to VirusTotal and read the individual verdicts rather than the
   summary number. One detection among seventy is a different statement from
   twenty among seventy.
3. Read the code paths that matter, all of which are small: adapter enumeration
   in `WindowsAdapterCatalog`, the journal in `StateJournal`, and the only two
   process start sites, `ProcessRunner` and `TrayApplicationContext`.

### What actually helps

Reporting the detection to the vendor as a false positive, with the VirusTotal
link attached, removes it for every user. Adding the specific file or directory
to a scanner's allow list is a reasonable workaround for a build directory you
control.

Turning the scanner off, or excluding a whole drive, is not a workaround. The
implementation is also not changed to satisfy a heuristic: the behaviours a
scanner reacts to are the behaviours this tool exists to perform, so suppressing
one of them would move the pattern rather than remove it.

## AI-generated code notice

This codebase is generated with AI assistance and has not been extensively
reviewed by a human. Review the code paths that exist today - adapter
enumeration, the WMI query, classification, log writing, icon rendering - and,
once they merge, the switching, journal and scheduled task paths before relying
on this tool in an environment you cannot afford to take offline.
