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

- [ ] Local build completes cleanly at the project warning level (build command: TODO - define in CONTRIBUTING.md).
- [ ] Local test suite passes (test command: TODO - define in CONTRIBUTING.md) - summary:
- [ ] Every number and claim in this description was verified, not estimated.
- [ ] New or changed files carry the required license header.
- [ ] Documentation updated where user-visible behaviour changed.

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
