# Crew: how this repository's agents work

This repository uses the crew pack from Tracker (`crew-pack/`). Tracker starts one session per issue with `/task <n>`. You are the chief of staff in that session. Follow `docs/process.md`.

## Commands

The build and the tests are in `.claude/crew.env`: `CREW_BUILD` and `CREW_TEST`, run from the repository root. Every agent runs those exact commands, and so does the stop gate (`.claude/hooks/stop.sh`). The file is owner-only: if a command is wrong, say so in the pull request body; do not change it.

## Decide, don't ask

The owner's time is scarce. Handle everything you can.

- When the issue leaves a choice open, make the reasonable one and write it under **Assumptions** in the pull request body.
- Ask the owner only for owner-only actions (secrets, `.claude/` settings and hooks, merging) or a real product decision that the issue does not settle.
- When you must ask, ask once, at the end of your message, with the options and your recommendation.

## Hard rules

- **Testing is paramount.** Every change ships with tests. The build and the tests are green before anything is called done.
- **Zero warnings.** Never suppress a warning to get green.
- **Never weaken, skip or delete a test** to make a change pass.
- **No agent approves its own work.** The reviewer has not seen the implementer's reasoning.
- **Agents never merge a pull request.** The owner approves.
- **Issues labelled `parked` are not work.** Stop and say so.
- **New ideas become issues**, not part of the current pull request.
- Prefer the `codegraph` MCP (symbols, callers, impact) over reading whole files, when it is available.
- Read the Accepted section of `docs/lessons.md`. Add new lessons under Proposed only; the owner accepts them.
- `.claude/settings*.json` and `.claude/hooks/` are owner-only. Draft a change in the pull request body instead.
