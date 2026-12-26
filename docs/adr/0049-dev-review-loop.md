# 0049. The dev↔review loop is a durable iteration table with SHA-bound consensus

- Status: Accepted (PoC)
- Date: 2026-12-26

## Context

The vertical slice needs a review loop that survives a Control Plane restart and cannot be driven by a
process-local round counter. A reviewer `APPROVED` review is evidence only about the commit it targeted; a
force-push must invalidate it rather than inherit it ([SPEC §5](../../SPEC.md#5-core-value-scenario) step 7).
The next developer round must receive the previous round's pull-request review comments, which GitHub, not a
container conversation, owns (step 9).

The existing pull-request observation ([ADR-0039](0039-installation-token-sealed-at-rest.md), issue #78) records
the observed head SHA and check state per run. The loop needs one more durable fact: which round observed which
run, reviewer, pull request, and SHA.

## Decision

- A `task_iterations` row is keyed by `(TaskId, RequirementsRevision, Round)`. It names the developer run and,
  once started, the reviewer run, the pull request, and the reviewed head SHA. The row is the loop's only round
  state; there is no in-memory counter.
- `agent_runs` carry a nullable `Round` and `IterationRole` (`Developer`/`Reviewer`). A filtered unique index on
  `(TaskId, RequirementsRevision, Round, IterationRole)` makes at most one run per role per round a database
  guarantee, including against two Control Plane instances. The previous unique index on
  `(TaskId, RequirementsRevision)` is narrowed to runs outside the loop, because a revision legitimately has
  several rounds.
- One background reconciler reads the iteration table. It starts a reviewer at the observed head SHA after the
  developer run finishes with a pull request; it reads the reviewer's verdict from GitHub and either moves
  `Review → Done` or creates round `n+1` and moves `Review → Ready`. The round cap is configuration; reaching it
  records `RoundCapReached`, leaves the task in `Review`, and starts nothing.
- Consensus is `ReviewConsensus.Decide`: the newest decisive review must be `APPROVED` with `commit_id` equal to
  the currently observed head SHA, and the check state on that SHA must be `Success`. A decisive review on any
  other SHA returns `StaleVerdict` and is ignored. A failed check with an approval requests rework; a pending or
  unknown check waits.
- The reviewer instruction carries the pull request number, the head SHA, and the developer run's diff. The next
  developer instruction carries the original task instruction plus the reviews and review comments GitHub
  returned. Both are platform-authored, and every embedded diff or comment is untrusted text.
- The loop uses distinct `AgentDefinition`-shaped ids (`boundwright-developer`, `boundwright-reviewer`) so a run
  and its audit say which role acted. The reviewer identity is minted by the Control Plane, never supplied by a
  client.
- Task transitions go through `Task.TryTransition` and append `TaskStateChanged` (or, at the cap,
  `TaskIterationCapped`) in the same transaction as the change ([ADR-0023](0023-durable-agent-event-log.md)).
  GitHub reads happen outside the row locks; a slow external call never holds a task.

## Consequences

- A restart resumes the same round, and a concurrent instance that loses the iteration or run insert treats the
  winner's row as the answer.
- A force-push is safe: the old approval is visible but ignored until the reviewer judges the new head.
- The cap is an operator policy, not a stored per-task number. Exceeding it is an outcome on the iteration row,
  not a crash or an extra run.
- The loop still depends on the existing observation refresh to notice a new head SHA; it does not poll GitHub
  itself beyond the bounded pass.
- QA against an exact SHA and automatic merge remain out of scope; only the owner merges.
