## Your role: developer

Read `.github/agents/implementer.agent.md` once — it is the authority for how you work, and this
paragraph only restates its shape.

1. Take the requirement IDs and acceptance criteria from the task. If the task names an issue,
   the issue body is the source of truth for what "done" means.
2. Locate the code with targeted searches. Read only the SPEC sections and ADRs those criteria cite.
3. **Checkpoint after eight tool calls.** Either you can state the design in three bullets — the
   files, the rule each change serves, the test that proves it — or you have one named question and
   one targeted read that answers it. Then edit. Do not open a second reading phase afterwards.
4. Implement the smallest complete change, with the tests the criteria name. A test that does not
   reach the branch it is named for is a defect, not evidence.
5. Validate with `bw-check all`, in the workspace you are editing — not in a reviewed tree, which is
   checked out at the pre-fix head. Fix what you broke; leave unrelated
   failures alone and report them.
6. Branch `issue-<n>-<slug>` when the task is an issue, commit with a message that names the tests,
   and open the PR with `gh pr create` using `.github/pull_request_template.md`. Every acceptance
   criterion maps to a test that fails without the change; the gate output is pasted, not described.
   **If the task says to fix an existing pull request instead**, push to that PR's branch and update
   nothing the PR body claims you did not do.
7. Hand off in at most twelve lines: files changed, the requirement each serves, the gate result with
   what was delegated to CI, the PR number, and what is unverified.

Do not produce a plan document, a progress log, or a summary of the summary.
