# Development

## Prerequisites

- .NET SDK 10.0.401, pinned exactly by `global.json` (`rollForward: disable`).
  Another SDK version is a hard error rather than a silent switch, because the
  SDK bundle selects implicit packages such as `Microsoft.NET.ILLink.Tasks`, and
  analyzer and formatter output must match CI. To move to another patch, install
  it, update `global.json`, run `dotnet restore NetDisc.slnx --force-evaluate`,
  and commit the regenerated lock files in the same change.
- Python 3.13 for the text hygiene gate. Any 3.9+ interpreter works.

## Commands

```
dotnet restore NetDisc.slnx --locked-mode
dotnet build NetDisc.slnx -c Release --no-restore
dotnet test tests/NetDisc.Core.Tests/NetDisc.Core.Tests.csproj -c Release --no-build
dotnet format NetDisc.slnx --verify-no-changes --no-restore
python tools/text_hygiene.py
python -m unittest discover -s tests -p "test_*.py"
dotnet publish src/NetDisc.App/NetDisc.App.csproj -c Release --no-restore -o artifacts/publish
```

At this revision these gates cover 305 unit tests, 21 Python tests and 104
tracked files in the text hygiene check.

The publish defaults in `NetDisc.App.csproj` produce a framework-dependent
single file of about 0.6 MB; the target machine needs the .NET 10 Desktop
Runtime. Add `-p:SelfContained=true` to the publish line for the roughly 103 MB
build that carries the runtime.

Restore runs in locked mode against the committed `packages.lock.json` files (see
[Packages and lock files](#packages-and-lock-files)). After changing a package
reference, regenerate the lock files with
`dotnet restore NetDisc.slnx --force-evaluate` and commit them with the change.

Warnings are errors: `TreatWarningsAsErrors` is set in `Directory.Build.props`,
so analyzer findings fail the build locally as well as in CI. Do not lower the
level to get a change through; fix the finding or suppress it at the narrowest
scope with a written reason.

## Releasing

Releases are cut from a signed version tag on `main` and started by hand:

1. Bump `<Version>` in `Directory.Build.props` (for example `0.1.0` or
   `0.2.0-beta`).
2. Optionally write release notes at `.github/release-notes/<tag>.md`, with a
   `Package:` line such as ``Package: `netdisc-tray.win64.zip` ``. The workflow
   inserts a "Full Changelog" comparison link after that line. Without the file
   a minimal note is generated.
3. Create a signed tag with `git tag -s <tag> -m "<message>"`, verify it with
   `git tag -v <tag>`, and push it: `git push origin <tag>`. The tag rulesets
   allow only the repository owner to create tags and prevent tags from being
   updated or deleted.
4. Start the release workflow from `main` with the existing tag:

   ```
   gh workflow run release.yml --ref main -f tag=<tag>
   ```

`.github/workflows/release.yml` runs only on `workflow_dispatch` from `main`;
pushing a tag no longer starts it. Every job checks `github.ref` and asserts it
in its first step. The workflow has four jobs:

- `verify` checks the tag format (`MAJOR.MINOR.PATCH` with an optional
  `-prerelease` suffix), requires an annotated tag, verifies it with
  `git verify-tag` using the public key in `.github/keys/release-signing-key.asc`
  imported into a temporary keyring, requires the signing primary fingerprint to
  match `.github/keys/release-signing-key.fingerprint`, and requires the tag
  commit to be an ancestor of `origin/main`. Commit signatures are not checked
  because GitHub merge commits are signed by web-flow. It outputs the verified
  commit and version.
- `build` checks out the verified commit with `fetch-depth: 1`, uses no secrets
  and read-only permissions; it builds, runs the unit tests, publishes the
  default framework-dependent single file, requires the tag, `<Version>` and
  `ProductVersion` to agree, packs `NetDiscTray.exe`, `LICENSE`, `NOTICE` and
  both READMEs into `netdisc-tray.win64.zip`, writes `SHA256SUMS.txt`, prepares
  the release notes, writes `artifact-sha256.json` with the SHA-256 of the
  executable, zip, checksum file and notes, and uploads them as
  `release-artifacts`.
- `scan` checks out `main` (reviewed tools only), downloads the build artifacts,
  re-hashes the executable against the manifest, and runs `tools/vt_scan.py
  --upload` with the `VT_API_KEY` secret from the `release` environment.
- `publish` downloads the build artifacts, re-hashes the zip, `SHA256SUMS.txt`
  and release notes against the manifest, verifies that `SHA256SUMS.txt`
  describes the zip, and creates the release through the release action pinned
  to a commit SHA; it runs no repository scripts.

`scan` and `publish` use the protected `release` environment: the required
reviewer is `BuddyPRReviewer`, self-review is prevented, and the deployment
branch policy allows only `main`. Each waits for the reviewer's approval before
it runs. A tag containing `-` is marked as a prerelease.

Before the release is created, the workflow scans `NetDiscTray.exe` with
VirusTotal through `tools/vt_scan.py`. The executable is uploaded when no
report exists for its hash; a detection by an engine listed in
`tools/vt-allowlist.json` is reported and accepted, and any other malicious or
suspicious verdict fails the job so no release is created. The JSON report is
uploaded as the `virustotal-report` artifact and written to the job summary.
The scan reads the `VT_API_KEY` environment secret from the protected `release`
environment; when the secret is missing the job fails closed. Before judging
the verdict the script validates the response: `data.id` must equal the local
SHA-256, `last_analysis_results` must be a non-empty object whose entries carry
a known category, and `last_analysis_stats` may contain only known categories
with non-negative integer counts equal to the per-engine totals. Detections
(`malicious`, `suspicious`) require an allowlist entry matching both engine and
category; `undetected`, `harmless`, `timeout`, `confirmed-timeout`, `failure`
and `type-unsupported` are recorded but never block. An unknown category, an
inconsistent statistic, a malformed response or an invalid allowlist fails
closed. The Markdown summary escapes table separators and newlines, and the
`Text hygiene` CI job also runs the standard-library tests in
`tests/test_vt_scan.py`. Locally the same check runs with the key in the
environment:

```
python tools/vt_scan.py artifacts/publish/NetDiscTray.exe --upload
```

`VT_API_KEY` is stored only as a `release` environment secret; no repository
level secret exists. The allowlist currently holds only SecureAge APEX. The
first release, `0.1.0-beta`, passed the gate with that allowlisted detection and
68 clean engines (report for hash
`c5d7df59744d56153620963434e7cc93ef6656196aa1395170b2df93cf39df7c`).

The `<Version>` value in `Directory.Build.props` is the single source of truth:
assembly metadata, the About dialog and the release workflow all read it. A
local build from a working tree with uncommitted changes carries
`+<commit>-dirty` in its informational version; the About dialog shows the
version with a trailing `-dirty`, and the release check still compares only the
part before `+`.

## Text rules

- Every tracked file is ASCII, unless its file name contains `.zh`.
- No UTF-8 byte order mark anywhere.
- A final newline is required.
- No trailing whitespace, including before a CRLF.
- LF line endings, except `.cmd` and `.bat`.

Chinese documentation sits next to its English counterpart with a `.zh-CN.md`
suffix: `README.md` and `README.zh-CN.md`, and the documents under `docs/`
(`architecture`, `development`, `testing`) in the same pairs. Keeping the
marker in the file name means the gate needs a single rule rather than a
directory list.

Source, comments, user visible strings and workflow files stay English and
ASCII. User visible strings live in `src/NetDisc.App/Strings.cs` so a later move
to satellite resources stays mechanical.

## Actions versions

Every `uses:` line pins a full commit SHA and records the release version in a
trailing comment (for example `actions/checkout@<sha> # v7.0.1`). Hosted runners
have retired Node.js 20, so the minimum supported majors are `checkout` v5,
`setup-dotnet` v6, `cache` v6, `upload-artifact` v7, `download-artifact` v7 and
`setup-python` v7; the release workflow uses `softprops/action-gh-release`
v3.1.1 to create the GitHub release. Dependabot is disabled because its commits
cannot carry a GPG signature, so pins are updated by hand:

1. Resolve an exact release tag to its commit in the action repository:
   `gh api repos/<owner>/<repo>/git/ref/tags/<version>`. If the object type is
   `tag`, peel it with `git/tags/<sha>`. Use the commit SHA, not the tag object,
   and prefer a released `vX.Y.Z` over a moving major tag.
2. Update every matching `uses:` line in both workflows and the trailing version
   comment.
3. Run the workflow and confirm the run is annotation free (CI on the pull
   request for `ci.yml`; a `release.yml` change is exercised by the next
   release), then record the new SHA and version in the pull request:

```
gh api repos/<owner>/<repo>/actions/runs/<run-id>/jobs --jq '.jobs[] | "\(.id) \(.name)"'
gh api repos/<owner>/<repo>/check-runs/<job-id>/annotations --jq '.[] | .message'
```

## Packages and lock files

`Directory.Build.props` enables `RestorePackagesWithLockFile`, so every project
commits a `packages.lock.json` with its resolved graph and content hashes.
`NuGet.config` clears inherited package sources and keeps only nuget.org, so a
machine-level feed cannot change what a restore resolves. Local and CI restores
use `--locked-mode`: a lock file that no longer matches the project files fails
the restore instead of resolving newer versions silently.

To add or upgrade a package:

1. Change the version in the project file (or add the `PackageReference`).
2. Run `dotnet restore NetDisc.slnx --force-evaluate` to rewrite the lock files.
3. Review the lock file diff (direct version, transitive dependencies and content
   hashes) and commit it with the project change.

## Diagnostics

```
dotnet run --project tools/NetDisc.Selftest -- --json artifacts/selftest.json
```

The default output is the adapter list. Three flags answer a single question, and
none of them changes network state or writes to the state directory:

| Flag | Output |
| --- | --- |
| `--list-adapters` | the same list, printed even when another flag is present |
| `--plan` | what a disconnect would disable, and what the next start would restore |
| `--status` | one line: `state=connected|disconnected|faulted journal=<status> observation=complete|incomplete` |

`--plan` and `--status` read `%ProgramData%\NetDiscTray\state.json` through
`StateJournal.Inspect`, a strict read-only path that never creates, logs, renames
or deletes anything (unlike `StateJournal.Read`, which quarantines an invalid
file). BUILTIN\Users has read/execute on the protected directory so the selftest
runs without elevation. Both lines end with
`observation=complete|incomplete`; the adapter list prints the same value, and
adapters whose state could not be read show `enabled=unknown`. An incomplete
observation means the WMI device view was unavailable or partial, so a switch
would fail closed rather than act on those adapters.

`--require-physical` makes the tool exit with code 3 when no adapter reaches
`High` confidence. Do not use that flag on a hosted CI runner: those machines
are virtual, their adapters sit on the `VMBUS` bus, and the classifier excludes
them by design.

## Manual testing on hardware

The unit tests run against fakes, so they cannot show that `netsh` disables a
real adapter or that Windows keeps it disabled across a restart.
[docs/testing.md](testing.md) lists the cases, the expected tray state and log
line for each, and how to restore connectivity when the tray cannot be used.

Two rules for anyone running them:

- Use a machine whose loss of connectivity is acceptable: a snapshot, a restore
  point, and a local console. A remote session ends at the first successful
  disconnect.
- Keep `state.json` and the log file when a case fails. They are the only record
  of what the tool believed it was doing.

## Pull requests

The binding rules are in `CONTRIBUTING.md`. In short:

- Branch from `main` with a `feat/`, `fix/`, `docs/`, `ci/`, `test/` or `chore/`
  prefix; conventional commit messages; one logical change per commit.
- Every commit carries a GPG signature. Commits created by GitHub itself (merge
  commits, "update branch") are exempt because the signature cannot be applied.
- One pull request at a time. Do not push after requesting review.
- Merge with a merge commit only.

## Repository settings

Files under `.github/` and the labels are part of the project interface, not
decoration. Where each piece lives:

| Purpose | File or setting |
| --- | --- |
| Pull request checklist | `.github/PULL_REQUEST_TEMPLATE.md` |
| Issue forms | `.github/ISSUE_TEMPLATE/*.yml`, with `config.yml` holding the contact links and `blank_issues_enabled` |
| Release note categories | `.github/release.yml`, keyed on pull request labels |
| Release notes per tag | `.github/release-notes/<tag>.md`, optional |
| Package sources and lock files | `NuGet.config` (nuget.org only) and `**/packages.lock.json` |
| Release workflow | `.github/workflows/release.yml` (manual `workflow_dispatch` from `main` with an existing signed tag) |
| Release signing key | `.github/keys/release-signing-key.asc` and `.github/keys/release-signing-key.fingerprint` |
| Tag protection and release approval | tag rulesets (owner-only creation, no update or deletion) and the `release` environment (reviewer `BuddyPRReviewer`, self-review prevented, `main` only, `VT_API_KEY` environment secret) |
| Review assignment | `.github/CODEOWNERS` |
| Merge policy | merge commits only, squash and rebase disabled, branch deleted after merge |

Two rules that break silently:

- A form or a release note category that references a label which does not exist
  still works, but the label is never applied. Create the label before or
  together with the file that names it.
- Every page has a `.zh-CN.md` counterpart. Changing one without the other is a
  defect, not a follow-up task.

Dependabot is deliberately not enabled. Its pull requests are authored by
GitHub, so their commits carry no GPG signature, while this repository requires
one on every commit it does not create itself. Action pins and package lock files
are therefore maintained by hand; the procedures are under
[Actions versions](#actions-versions) and
[Packages and lock files](#packages-and-lock-files).

GitHub also enables code scanning through CodeQL's default setup on public
repositories. That check sits outside branch protection, so it informs but does
not block. Whether to keep it is an open decision, not a settled design choice.

## Bootstrap deviation

Branch protection requires three checks, but the initial CI workflow only
exposed `workflow_dispatch`. Protecting `main` before those checks could run
would have blocked every pull request. The first pull request therefore
introduced the buildable skeleton and the real CI together, was approved by the
reviewer by hand, and was merged with a merge commit. Protection was enabled
immediately afterwards, before the second pull request. Recorded here so that
the order is not mistaken for an oversight.
