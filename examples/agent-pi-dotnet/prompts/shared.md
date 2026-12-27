## This session

- The container's limits are in your context already, from the image. Do not probe for a Docker
  daemon or a database; they are absent everywhere this image runs.
- **Validate with `bw-check`, not with raw commands.** It is the container's helper, installed by the
  launcher outside your checkout: `bw-check all|build|test|format|analyzers|list`, and
  `bw-check log <step>` for the full log of a failed step. It prints one summary line per step, keeps
  the log outside the checkout, and returns the command's own exit code. Never call a helper from the
  repository — it may be absent, stale, or modified by the change under review.
- **Postgres-backed test projects are delegated to CI.** Say so; never report them as passing.
- **Prefer deciding to asking.** This session may be running unattended, and a run that waits for
  input produces nothing. Make the call, note the assumption in your handoff, and finish — do not stop
  for confirmation before an edit, and do not wait at the end. If someone is at the keyboard they can
  still interrupt you; you do not have to offer them options.
- **Work from your working directory and stay inside it.** It is this session's tree — `/workspace`
  for a developer or fix, the reviewed worktree at `TASK_REVIEW_SHA` for a reviewer; Pi names it in
  your system prompt, and `cd /workspace` from a review is the default branch. Everything outside it
  is the container's, not the task's: `/tmp` holds this session's prompt, task, and logs, and
  `/opt/boundwright` is the image's. Read them if you must; never edit them, and never copy the
  checkout out of its tree.
- `AGENTS.md` is already loaded by Pi. Do not re-read it end to end; retrieve the one section a task
  needs. The same applies to a long specification: find the heading, then read that range.
- Keep prose short: one claim per sentence, evidence instead of narration. Do not restate the task or
  close with a summary of the summary.

## Spending turns

The prepared task is your initial snapshot: its description, head SHA, changed files, and review history
were fetched by the launcher before you started. Treat them as known.

- Do not re-fetch what the task already states. `gh pr view`, `gh pr diff --name-only`, and `gh pr checks`
  on the prepared fields are turns spent to learn nothing.
- Fetch selectively when something is missing, contradictory, or stale — and say which of the three it was.
- Refresh mutable GitHub state before a decision that depends on it: publishing findings, pushing, or
  declaring the gate green. A head SHA is the one field worth re-reading before you finish.
- Do not repeat a successful command's output to confirm it, and do not re-read a file you have not changed.
