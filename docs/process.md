# How the crew works

This repository is worked on by a small agent team, started by Tracker. Ported from Kiln's process, December 2026.

```mermaid
flowchart LR
    Owner([Owner]) -->|issue| Tracker[Tracker<br/>starts /task n]
    Tracker --> Chief[Chief of staff<br/>the session]
    Chief --> Planner[planner]
    Planner -->|tasks + tests| Chief
    Chief --> Impl[implementer<br/>own worktree]
    Impl -->|branch + green tests| Reviewer[reviewer]
    Reviewer -->|APPROVE: chief merges branch| PR[Pull request]
    Reviewer -->|BLOCK, at most 2 retries| Impl
    PR --> Owner
    Impl -.->|proposed lesson| Lessons[(docs/lessons.md)]
    Reviewer -.->|proposed lesson| Lessons
    Owner -.->|accept| Lessons
```

## Roles

| Role | Where | Does |
|---|---|---|
| Chief of staff | The session Tracker starts; rules in `CLAUDE.crew.md` | Runs `/task`, delegates, decides what to commit, opens the pull request |
| planner | `.claude/agents/planner.md` | Splits the issue into small tasks, each with its tests |
| implementer | `.claude/agents/implementer.md` | Does one task test-first in its own git worktree; commits on the worktree branch |
| reviewer | `.claude/agents/reviewer.md` | Reviews the branch; blocks on failing, missing or weakened tests and rule breaks; says what the checks prove and do not prove |

## Sizing

The loop costs tokens. Size it to the issue.

A change is **mechanical** if all of these are true:
- It is only config, docs, a one-line fix, or a test-only change.
- The issue text names no design choice, and no ADR is needed.
- It touches no hook or security rule.

For a mechanical change, `/task` skips the planner and the reviewer. The chief makes the change and still runs the build and the tests. The pull request body says that the loop was skipped. If there is doubt, run the full loop.

Each issue states the session it needs: `Session: model=<model> effort=<effort>`. Tracker reads it. The chief passes the model to each subagent; the agents' frontmatter model is only the default.

## Loop

1. The owner picks an issue in Tracker and presses Start.
2. The planner returns tasks, each with tests.
3. For each task: implementer (in a worktree), then reviewer on its branch. On BLOCK, back to the implementer; at most 2 retries, then a third BLOCK escalates to the owner.
4. On APPROVE, the chief merges the task branch into the issue branch. When the issue is done, the chief opens a small pull request. The owner approves it.
5. Proposed lessons go to `docs/lessons.md` under Proposed. The owner moves them to Accepted.

New ideas that come up mid-task go on the queue as an issue, not into the current pull request.

## The stop gate

`.claude/hooks/stop.sh` runs when the session or an implementer tries to stop. If code changed, it may stop only with a warning-free build and green tests. A failure goes back to the agent. A second stop attempt in a row is let through, so a session cannot loop for ever.

For an implementer, the gate checks the implementer's own worktree, and fails closed if it is not under `.claude/worktrees/`. A background implementer that already handed back its report does not see the gate's feedback, so `/task` step 7 checks that its worktree is clean before review.

## Worktrees

Each implementer runs in its own git worktree, so tasks can't disturb the chief's checkout or each other. The chief commits its own work first: worktrees branch from the chief's `HEAD` (`"worktree": {"baseRef": "head"}` in `.claude/settings.json`). On Windows, a shell inside a worktree blocks `git worktree remove`; use `git -C <repo root>`.
