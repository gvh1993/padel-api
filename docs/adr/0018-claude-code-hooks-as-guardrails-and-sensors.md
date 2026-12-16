# 18. Claude Code hooks as guardrails and sensors

- **Status:** Proposed
- **Date:** 2026-12-16

## Context

CLAUDE.md and the skills tell a coding agent how to work here, but they only ask. An agent can forget to build, stop with failing tests, edit on `main` or write a secret into a config file, and we find out in CI or in review. The checks that define "correct" in this codebase already exist (the build with `TreatWarningsAsErrors`, the unit tests, the architecture tests); they just do not run inside the agent's session unless the agent chooses to run them.

## Decision

- **Use the Claude Code hooks from [Ai-tools](https://github.com/gvh1993/Ai-tools/blob/main/hooks/README.md)**, installed with `install.sh --hooks --no-skills` into `.claude/hooks` and registered in `.claude/settings.json`. The scripts are copies, not a submodule, so the repo works on its own; update them with `install.sh --force`.
- **Guardrails before an action:** no edits on `main` or release branches, no force-push or other destructive git commands, no secrets in edited files.
- **Guardrails around the harness itself**, because an agent that cannot pass a check is tempted to change the check:
  - no edits to `.claude/hooks`, `.claude/settings*.json`, `.github/workflows`, `.github/scripts` or `tests/Padel.ArchitectureTests` (`HARNESS_PROTECTED_PATHS`);
  - a confirmation prompt when a change skips a test, suppresses warnings or analyzers, or removes asserts from a test;
  - no reading of `.env` files, keys, certificates, user secrets or cloud credentials, so they never reach the model.
- **A sensor when the agent wants to stop:** `verify-dotnet.sh` builds `PadelApi.slnx` and runs the unit and architecture tests (`VERIFY_DOTNET_TEST_CMD` in `.claude/settings.json`). If either fails, the agent cannot stop and gets the error lines back. It only runs when code or project files changed since the last passing check, and gives up after three blocks in a row.
- **Integration tests stay out of the hook.** They need Docker and take minutes; running them on every stop would cost more than it saves. CLAUDE.md still asks for them when a change touches Infrastructure, the API or the database, and CI runs them.

Alternatives: keep relying on CLAUDE.md (it already says to build and test, and agents still skip it), or run the full test suite in the hook (too slow, and a Docker problem would block every turn).

## Consequences

- A turn that leaves the build or the fast tests red cannot end silently; the agent fixes it or says it could not.
- Changing an architecture test, a workflow or a hook is now a human task: do it yourself, or start the session with `ALLOW_HARNESS_EDITS=1`. That is the point, but it is also friction when the rule itself is wrong.
- Every turn with changed code pays for a build and two test projects. Keep those projects fast; a slow unit test now slows down the agent too.
- The hooks are bash. On Windows they need Git Bash or WSL.
- The hooks only apply to Claude Code. Copilot agent mode does not run them; CI remains the shared check.
- When a rule in CLAUDE.md can be checked by a test or analyzer, prefer moving it into the architecture tests over adding more prose: the hook will then enforce it.
