# Development

## Prerequisites

- .NET SDK 10.0.401, pinned by `global.json` with `rollForward: latestPatch`.
  A different major version is a hard error rather than a silent switch, because
  analyzer and formatter output must match CI.
- Python 3.13 for the text hygiene gate. Any 3.9+ interpreter works.

## Commands

```
dotnet restore NetDisc.slnx
dotnet build NetDisc.slnx -c Release --no-restore
dotnet test tests/NetDisc.Core.Tests/NetDisc.Core.Tests.csproj -c Release --no-build
dotnet format NetDisc.slnx --verify-no-changes
python tools/text_hygiene.py
dotnet publish src/NetDisc.App/NetDisc.App.csproj -c Release -r win-x64 ^
  --self-contained true -p:PublishSingleFile=true -o artifacts/publish
```

Warnings are errors: `TreatWarningsAsErrors` is set in `Directory.Build.props`,
so analyzer findings fail the build locally as well as in CI. Do not lower the
level to get a change through; fix the finding or suppress it at the narrowest
scope with a written reason.

## Text rules

- Every tracked file is ASCII, unless its file name contains `.zh`.
- No UTF-8 byte order mark anywhere.
- A final newline is required.
- No trailing whitespace, including before a CRLF.
- LF line endings, except `.cmd` and `.bat`.

Chinese documentation sits next to its English counterpart with a `.zh-CN.md`
suffix: `README.md` and `README.zh-CN.md`, `docs/architecture.md` and
`docs/architecture.zh-CN.md`. Keeping the marker in the file name means the gate
needs a single rule rather than a directory list.

Source, comments, user visible strings and workflow files stay English and
ASCII. User visible strings live in `src/NetDisc.App/Strings.cs` so a later move
to satellite resources stays mechanical.

## Actions versions

Workflows reference the current major line of each action. Hosted runners have
retired Node.js 20, so the minimum supported majors are `checkout` v5,
`setup-dotnet` v6, `cache` v6, `upload-artifact` v7 and `setup-python` v6.
Raising a major is a separate `ci:` change, and the run must be annotation free
afterwards:

```
gh api repos/<owner>/<repo>/actions/runs/<run-id>/jobs --jq '.jobs[] | "\(.id) \(.name)"'
gh api repos/<owner>/<repo>/check-runs/<job-id>/annotations --jq '.[] | .message'
```

Commit SHA pins are not used. Dependabot is disabled because its commits cannot
carry a GPG signature, so a SHA pin would decay without any update path; a major
tag keeps patch releases flowing while staying reviewable in the diff.

## Diagnostics

```
dotnet run --project tools/NetDisc.Selftest -- --json artifacts/selftest.json
```

`--require-physical` makes the tool exit with code 3 when no adapter reaches
`High` confidence. Do not use that flag on a hosted CI runner: those machines
are virtual, their adapters sit on the `VMBUS` bus, and the classifier excludes
them by design.

## Pull requests

The binding rules are in `CONTRIBUTING.md`. In short:

- Branch from `main` with a `feat/`, `fix/`, `docs/`, `ci/`, `test/` or `chore/`
  prefix; conventional commit messages; one logical change per commit.
- Every commit carries a GPG signature. Commits created by GitHub itself (merge
  commits, "update branch") are exempt because the signature cannot be applied.
- One pull request at a time. Do not push after requesting review.
- Merge with a merge commit only.

## Bootstrap deviation

Branch protection requires three checks, but the initial CI workflow only
exposed `workflow_dispatch`. Protecting `main` before those checks could run
would have blocked every pull request. The first pull request therefore
introduced the buildable skeleton and the real CI together, was approved by the
reviewer by hand, and was merged with a merge commit. Protection was enabled
immediately afterwards, before the second pull request. Recorded here so that
the order is not mistaken for an oversight.
