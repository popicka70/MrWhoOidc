---
trigger: always_on
description: Always use feature/topic branches and pull requests targeting master
---

# Git & PR Workflow

- Always work on a dedicated topic branch (`feat/*`, `fix/*`, `chore/*`, `docs/*`). Never commit or push directly to `master` (even when integrating worktree/swarm commits — create a topic branch first).
- Push the topic branch and open a pull request targeting `master` (`gh pr create --base master`).
- Merge via pull request (`gh pr merge --merge --delete-branch`). Pull request / branch-protection rules may be overridden with `--admin` when merging.
- See [.github/copilot-instructions.md](../../.github/copilot-instructions.md) for the full repository instructions.
