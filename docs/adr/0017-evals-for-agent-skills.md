# 17. Evals for agent skills

- **Status:** Accepted
- **Date:** 2026-11-27

## Context

The project skills in `.claude/skills` (`add-use-case`, `add-migration`, `adr`) tell a coding agent how to make a change in this codebase. They are code in all but name: when we edit a skill, or a new model arrives, the agent's output can get worse without anyone noticing. Reading a skill does not show whether it works; only running it does. The output also varies from run to run, so one good run proves little.

## Decision

- **Fixed cases, run headless.** `evals/<skill>/cases.json` holds a few realistic requests. `evals/run-evals.cs` (a .NET file-based app, so it needs nothing beyond the SDK) gives each to `claude -p` in a fresh git worktree, three times by default.
- **Objective checks only.** The build, the architecture, unit and integration tests, `has-pending-model-changes`, plus checks on the diff: one new slice in the expected feature, the naming and conventions from CLAUDE.md, new tests with the right names, the architecture tests untouched. We do not let a model grade the code: the existing tests already encode what "good" means here, and a judge would add its own variance.
- **Cases are not the skill's examples**, and one case asks for something that already exists, to catch an agent that builds duplicates.
- **Score per check**, not one number, so a drop points at what broke. The latest score is in README.md with the date, model, commit and a hash of the skill, because without those the numbers cannot be compared.
- **On demand, not in CI.** A run costs tokens and takes hours. Run it after changing a skill or when switching models.

Alternatives: snapshot-comparing the generated code (too brittle: many correct answers), and an LLM judge (subjective, and it would need its own evals).

## Consequences

- A skill change can be backed by numbers: run the evals before and after.
- The checks cover structure and correctness, not design taste. A change that passes every check can still be clumsy; read a few diffs in `evals/results/`.
- When a case gets built for real, it stops testing anything; replace it.
- The slice checks know the layout of this codebase. When the layout changes, update `run-evals.cs` together with the architecture tests.
