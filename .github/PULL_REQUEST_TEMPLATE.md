## Summary

What does this change do, and why?

## Type of change

- [ ] Bug fix (non-breaking)
- [ ] New feature (non-breaking)
- [ ] Breaking change (fix or feature that changes existing behaviour)
- [ ] Refactoring (no functional change)
- [ ] Documentation
- [ ] CI, release or repository configuration

## Checklist

- [ ] `dotnet build NetDisc.slnx -c Release` completes with zero warnings.
- [ ] `dotnet test tests/NetDisc.Core.Tests -c Release` passes - summary:
- [ ] `dotnet format NetDisc.slnx --verify-no-changes` reports no changes.
- [ ] `python tools/text_hygiene.py` reports zero problems.
- [ ] Every number and claim in this description was verified, not estimated.
- [ ] New or changed files carry the required license header.
- [ ] Documentation updated where user-visible behaviour changed, in English and
      in the `.zh-CN.md` counterpart.

<!--
CI is deliberately not a checkbox above. When the pull request is opened the
run has usually not finished, so the only honest options would be leaving it
unticked or ticking it on hope. The gate is branch protection: the required
checks must pass, and a branch that is behind the default branch cannot merge
while strict is on. The author confirms both at merge time rather than
asserting them here.
-->

## Additional notes

Anything the reviewer should look at specifically - concurrency, public
surface changes, or a section worth reading twice.

> **Merge with "Create a merge commit"**, not squash or rebase: that keeps the
> signed commits from the branch in the history.
