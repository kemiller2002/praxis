---
id: GV-CI-BATCH-001
title: CI batching and concurrency
status: canonical
version: 1.1.0
owners:
  - repository-governance
created: 2026-12-05
updated: 2026-12-08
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
- **`main` is grouped per ref and never cancelled.** Its group is
  `...-refs/heads/main`, like any other ref, and `cancel-in-progress` is
  `false` there. One `main` run proceeds and at most one, the newest, waits:
  GitHub replaces an older pending run in the group with a newer one, but never
  cancels the run in progress. A merge gate or release decision that depends on
  a running `main` build is never cancelled by a later push; an intermediate
  `main` commit can go without its own run, and the next run validates it as
  part of the newer tree.
- **No per-commit groups (WI-0129, CIP-001).** Version 1.0.0 of this policy
  keyed `main` by commit (`...-main-<sha>`) so that every `main` commit got its
  own run. That shape starves `main`: every push runs in parallel and none is
  superseded. In Indy-init Rehearsal 6 (R7-REM-004) about 40 `main` runs were
  open at once and `main` had no result for 124 minutes. `conditor ci-policy
  check` rule CIP-001 rejects any group that contains `github.sha`, and the
  portfolio decision is that CIP-001 stands and Praxis conforms (Conditor PR
  #155, which would have exempted the shape, was closed). Neither the
  repository's workflows nor the starter `praxis-validation.yml` that `init`
  installs may key a group by commit.
- **No collision with SHA-keyed groups.** A group built from the SHA alone (such
  as `ci-${sha}`) is shared by every ref at that commit: a scratch branch pushed
  at `main`'s SHA cancelled `main`'s CI in Limen. Every group here is keyed by
  ref, so a branch at `main`'s SHA has a different group from `main` and
  neither cancels nor is cancelled by `main`'s run.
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

## Existing installations

The starter `praxis-validation.yml` is a `shared` file: `init` seeds it, and
`upgrade` leaves a copy that differs from the new starter untouched. A
repository initialized with Praxis 3.27.0 or earlier keeps the per-commit
`main` group after upgrading, and `conditor ci-policy check` keeps reporting
CIP-001 for it, until its `concurrency.group` is changed by hand to
`${{ github.workflow }}-${{ github.event_name }}-${{ github.ref }}`
(`cancel-in-progress` stays `${{ github.ref != 'refs/heads/main' }}`).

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
