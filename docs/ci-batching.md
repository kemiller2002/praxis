---
id: GV-CI-BATCH-001
title: CI batching and concurrency
status: canonical
version: 1.0.0
owners:
  - repository-governance
created: 2026-12-05
updated: 2026-12-05
review_cycle: quarterly
supersedes: []
superseded_by: []
related_documents:
  - AGENTS.md
  - docs/work-protocol.md
  - docs/governance/verified-merge.md
tags: [ci, concurrency, agents]
---

# CI batching and concurrency

Git commits are durability events. CI runs are validation events. Praxis keeps
the two cadences apart so agents can push incrementally, as the checkpoint
protocol asks, without starting a full remote build for every push (`WI-0106`,
issue #121; Rehearsal 6 started 144 runs in seven hours).

## What the workflows do

| Workflow | Concurrency group | Cancels superseded runs | Quiet period |
| --- | --- | --- | --- |
| `praxis-validation.yml` | `praxis-validation-<event>-<ref>` | branches and pull requests: yes; `main`: never | 10 minutes, branches and pull requests only |
| `site.yml` | `public-site-<event>-<ref>` | branches and pull requests: yes; `main`: never | none |
| starter `praxis-validation.yml` | `<workflow>-<event>-<ref>` | branches and pull requests: yes; `main`: never | none (`push` is limited to `main`) |

- **Per-ref groups.** `pull_request` and `push` runs have different `github.ref`
  values (`refs/pull/N/merge`, `refs/heads/...`), and the event name is part of
  the group, so the two never cancel each other. Different refs never cancel
  one another.
- **`main` is never cancelled.** Its group is `...-main-<sha>`, so every commit
  on `main` gets its own run and `cancel-in-progress` is `false` there. A merge
  gate or release decision that depends on a `main` run is never cancelled by a
  later push.
- **No collision with SHA-keyed groups.** A group built from the SHA alone (such
  as `ci-${sha}`) is shared by every ref at that commit: a scratch branch pushed
  at `main`'s SHA cancelled `main`'s CI in Limen. Branch groups here are keyed by
  ref, and the `main-` prefix cannot equal a ref (`refs/...`), so a branch at
  `main`'s SHA neither cancels nor is cancelled by `main`'s run.
- **Debounce.** A `debounce` job sleeps 600 seconds before any other job starts
  (every other job `needs: debounce`). A newer push cancels the whole run,
  including the sleeping job, so the window restarts from the newest commit and
  only the newest eligible run reaches the build and tests. The job always runs
  and only its step is conditional, because a skipped `needs` dependency would
  skip the dependants. It occupies one hosted runner while it waits; that cost is
  far smaller than the build and test matrix it prevents.
- **Timeouts.** Every job has `timeout-minutes`, about twice the longest observed
  duration (the slowest, `validate`, took 27 minutes), so a hung job cannot
  consume a runner for the six-hour default.

## What stays immediate

Runs on `main`, `workflow_dispatch`, release and publishing workflows
(`native-release.yml`, `release.yml`, `ros-fs-assets.yml`), `deploy-pages.yml`,
and the Praxis remote and inbox workflows (`praxis-remote*.yml`) have no
quiet period: they are command, control, or publication paths. Their existing
groups are unchanged.

The workflow-level `permissions` of `praxis-validation.yml` (read-only token,
WI-0117) are unchanged; the verified merge gate (`praxis-merge-gate`) is a
separate workflow read from the protected branch and is not touched by this
policy.

## Agent behavior

Agents keep making cohesive commits, pushes and checkpoints. They do not wait
for GitHub Actions after every push; they continue with the next independent
slice and validate locally. Remote status is normally checked once, after the
final push and checkpoint, with an earlier check only for a concrete reason: the
result decides the next step, a high-risk boundary, or a merge, release or
external gate needs it. A branch's required validation can take at least ten
minutes to start; a queued, cancelled or missing run is reported as such, never
inferred to be a pass.

Debouncing changes scheduling, not acceptance criteria.
