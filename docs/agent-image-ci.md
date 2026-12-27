# Agent image CI

The branch-protection ruleset should require the single check named **Agent image verification**.
It runs for every pull request, so unrelated changes receive a cheap passing result. The individual
Pi, Codex, Supervisor, Worker, and completion jobs are intentionally conditional and must not be
listed as required checks: an applicable job is enforced by the aggregate, while an inapplicable job
is expected to be skipped.

Image publication is not a pull-request check. The publication jobs only run on `main` pushes or a
manual dispatch explicitly targeting the `main` ref; a manual dispatch from another branch is
refused by the workflow guard. The repository ruleset should therefore require the aggregate check
only, and should not grant pull-request workflows package write permission.
