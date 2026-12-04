---
name: task
description: Runs the plan → implement → review → PR loop for one GitHub issue. Use for any non-trivial issue.
argument-hint: <issue-number>
---

Run the crew's loop for issue `$ARGUMENTS` (see `docs/process.md`). This runs in the chief's session: subagents can't start subagents.

1. No issue number: ask for one. Then `gh issue view <n>`. If the issue is labelled `parked`, stop and say so.
2. Unrelated changes in `git status`: leave them alone and don't commit them. If they block switching branches, stash them (`git stash push -u -m "<tag>"`) and restore them after the switch.
3. You may run in a session worktree, where `git switch main` fails (main is checked out in the repo root). Run `git fetch origin`, then `git switch -c <kind>/<slug> origin/main` (or `git switch <branch>` if the issue branch exists).
3a. Size the loop (see "Sizing" in `docs/process.md`). If the issue is mechanical (config, docs, one line, or test-only) and the issue text names no design choice, skip steps 4, 6, 7, 8 and 10. Do the change yourself on the issue branch, with tests where they apply. Then run the step 9 build and tests. Say in the PR body that the loop was skipped and why. If you are not sure, run the full loop.
3b. For each subagent you do run, pass the Agent tool's `model` parameter with the model from the issue's `Session:` line. The agents' own `model:` frontmatter is only the default. If the issue has no `Session:` line, use the agent's default.
4. Run the `planner` subagent with the issue. Prefer few tasks; one concern per PR.
5. Do tasks one at a time. Before each, commit your own work on the issue branch (worktrees branch from a committed ref) and record `BASE=$(git rev-parse HEAD)`.
6. Run the `implementer` with the task text verbatim plus "Base branch: `<issue-branch>`". Take `worktreePath` and `worktreeBranch` from the completion notice (fallback: `git worktree list`).
7. `git merge-base --is-ancestor <BASE> <worktreeBranch>` must succeed, and `git -C <worktreePath> status --porcelain` must print nothing (ignored build output doesn't count). Otherwise send the task back or escalate. The reviewer then builds and tests the committed state.
8. Run the `reviewer` with the branch, worktree path, BASE and the task's acceptance tests.
9. APPROVE: confirm `git branch --show-current` is the issue branch. Then `git merge --ff-only <branch>`, or `git merge --no-edit <branch>` if the issue branch moved. On conflict, `git merge --abort` and escalate. Then, from the repo root (a shell inside the worktree blocks removal on Windows), `git worktree remove <path>` and `git branch -d <branch>`. Then run the build and the tests (`CLAUDE.crew.md`) on the issue branch.
10. BLOCK: send the findings back to the implementer (continue the same agent with SendMessage if possible; otherwise start a new one and drop the unmerged old one: `git worktree remove --force <path>`, `git branch -D <branch>`). At most 2 retries per task; a third BLOCK stops and escalates to the owner with the findings summarised.
11. Proposed lessons go in `docs/lessons.md` under Proposed. New ideas become issues (`gh issue create`, concise, with a `Session:` line), not part of this PR.
12. When all tasks are merged: push, then `gh pr create` (concise body, `Closes #<n>`, the reviewer's "proves / does not prove" lines, and an **Assumptions** section: every choice the issue left open, or "None"). Never merge the PR. Never edit `.claude/settings*.json` or `.claude/hooks/` (owner-only); draft the diff in the PR body instead.
13. Clean up leftover worktrees and branches (`git worktree list`, `git branch --merged main`). Keep the open PR's branch. Never remove the current session's own worktree.
14. Finish with a TLDR: done, open, next issue. Do not start another session: Tracker starts the next one.
