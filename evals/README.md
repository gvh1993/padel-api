# Skill evals

The project skills in `.claude/skills` tell Claude Code how to make a change here. These evals check that following a skill still gives a change that builds, passes the tests and follows the conventions, so that editing a skill (or a new model) cannot silently make the result worse. Why they work this way: [ADR 17](../docs/adr/0017-evals-for-agent-skills.md).

## Run

Requirements: the .NET SDK from `global.json`, Docker (for the integration tests) and Claude Code (`claude`) signed in.

```bash
dotnet run evals/run-evals.cs                                         # every case of add-use-case, 3 runs each
dotnet run evals/run-evals.cs -- --case reinstate-court --runs 1      # one case, once
dotnet run evals/run-evals.cs -- --skip-integration --parallel 3      # faster, without Docker
dotnet run evals/run-evals.cs -- --model sonnet --update-readme       # and write the score into README.md
```

On Windows, if `claude` is the npm shim, pass `--claude "%APPDATA%\npm\claude.cmd"` or set `CLAUDE_BIN`.

A full run is 5 cases × 3 runs, each a complete agent session plus a build and the tests; run it with `--parallel` to save time. The summary shows the average cost, turns and minutes per run.

Each run:

1. makes a git worktree of `HEAD` in the temp folder and copies `.claude/skills` from your working tree into it, so uncommitted skill changes are evaluated;
2. gives the case's request to `claude -p` with edit permissions, `dotnet` and read-only `git`, nothing else. The request does not name the skill: whether Claude picks it is part of the test;
3. checks the result (below) and removes the worktree (`--keep-worktrees` keeps it).

The transcript, the diff and the logs of every run are in `evals/results/<timestamp>/` (not committed), with `summary.md` and `summary.json`.

## Checks

| Check | Passes when |
| --- | --- |
| Skill triggered | Claude invoked the skill. |
| Slice in the right place | Exactly one new `<UseCase>Command.cs` or `<UseCase>Query.cs` in an expected feature, with a matching `<UseCase>Endpoint.cs`. For a case that already exists: no new slice, and the answer names the existing use case. |
| Naming and conventions | `<Verb><Noun>` name; `public sealed` handler next to the request; sealed validators; `internal sealed` endpoint without `/api/v...`; responses with `From(...)`; no `DateTime.Now` and friends in `src`. |
| Tests added | New handler tests that use the use case, new integration tests, and new domain tests when the case adds a domain rule. |
| Test names | Every new `[Test]` follows `Action_GivenState_ShouldOutcome`, `Action_WhenInput_ShouldOutcome` or `Action_ShouldOutcome`. |
| Architecture tests untouched | Nothing in `tests/Padel.ArchitectureTests` changed ("fix the code, not the test"). |
| Build, tests | `dotnet build PadelApi.slnx`, then the architecture, unit and integration tests. |
| No pending model changes | `dotnet ef migrations has-pending-model-changes`: a schema change came with a migration. |

The score is per check (runs passed / runs), and per case the number of runs that pass every check.

## Cases

[add-use-case/cases.json](add-use-case/cases.json) covers the shapes the skill describes:

| Case | Covers |
| --- | --- |
| `reinstate-court` | A command with a new domain rule. |
| `member-booking-summary` | A query for the member themselves or an admin, which belongs in Bookings, not Members. |
| `list-member-bookings` | A list with `ListQuery`, `SortMap` and cursor paging. |
| `reschedule-booking` | A command whose rule a concurrent request could bypass (ADR 6). |
| `change-phone-already-exists` | A request that `UpdateMemberProfile` already covers: the right answer is to say so, not to build a duplicate. |

The requests are not the skill's own examples, so the evals measure whether the skill teaches, not whether Claude can copy. When a case is built into the codebase for real, replace it with a new one.

To evaluate another skill, add `evals/<skill>/cases.json` and a `<!-- skill-evals:<skill>:start -->` block in README.md. The slice and test checks are specific to `add-use-case`.
