# netdisc-tray

Status: workspace initialization complete. Project goals, scope and
implementation details are pending discussion.

## Repository workflow

All changes go through pull requests with an independent reviewer, required
status checks and signed commits. Read CONTRIBUTING.md before the first commit.

The initialization follows the PR review standard v1.0 at
E:\Programs\Standards\PR-Review-Standard. CONTRIBUTING.md records the binding
rules. Local collaboration metadata lives in `.workbuddy/` and is
intentionally not versioned.

## Layout

- `.github/`: CODEOWNERS, pull request template and the inactive CI skeleton
- `CONTRIBUTING.md`: branch, commit, review and merge rules
- `.workbuddy/`: local memory, ledgers, reviewer token helper and the
  branch-protection request body (not versioned)

Project layout, build commands and test commands will be added here once the
development scope is agreed.
