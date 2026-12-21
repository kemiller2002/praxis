# Praxis cross-branch intake, identifier allocation and conflict prevention

Date captured: 2026-12-21
Authority: Kevin Miller requested that the proposed additional Praxis concurrency requirement be added. Source intake for reconciliation, not a claim of implementation or readiness.
Related canonical draft: RQ-ROS-2026-A032 (PRX-REL-001–012), docs/work-claims.md. Extend the existing work-claim mechanism; do not create a separate ownership system.

## Observed case

Forma main at 67b2b857e0516b0a584254159c6e0d953e244ca0 (PR #233) and experiment/forma-compiler-readiness at 3c5227a241e669cb1ba275ce5cd84c2000e808ff independently processed the same compiler-readiness input. Their common base was a087250fe718e8708a7b0ffda46e7e58387c97ef. A read-only merge-tree check found nine overlapping conflicting paths including intake rename, .ros context/events/queue, requirement/hypothesis/experiment registries and FCR-001 REPORT.md. WI-0079 and WI-0086 identified different work on the two branches. Neither experiment branch was merged to resolve the conflict. No cause attributed to the existing claim implementation without further evidence.

Praxis already supports claim leases, fencing and optimistic revision checks, and a shared Git-ref store for coordination across hosts. Work claims alone may not prevent collision before a new work item exists, or when different items mutate the same source input/identity namespace. Determine whether the controls were used or configured in the actual case, and extend their coverage only where necessary.

## Proposed source requirement PRX-COORD-001 — Concurrent intake and work identity

Prevent duplicate processing of the same input and conflicting allocations/updates of work, requirement, experiment and decision identifiers when independent agents operate from different branches or hosts.

Acceptance obligations:

1. Atomically reserve or claim an input using stable repository/instance identity, immutable source path and digest, and an authoritative cross-branch coordination mechanism. Distinguish duplicate/replayed input from genuinely different amendments. A local lock is insufficient across hosts.
2. Ensure newly allocated identifiers are unique and stable across concurrently diverging branches, or detect and explicitly reconcile conflicts before they become canonical. Never overwrite, renumber or lose previously published provenance silently.
3. Bind each claim or allocation to observed upstream revision, claimant/execution, lease/fencing token and affected scope; reuse the existing Git-ref work claim architecture if suitable. Fail closed on stale, conflicting or unavailable authority where coordination is required.
4. Check current authoritative ownership and overlapping intent before substantial implementation and again at integration/completion. Detect duplicate work across distinct work IDs and conflicting input/registry edits. Allow explicitly disjoint parallel work and document legitimate overlapping review rather than serializing the entire repository.
5. Provide a recovery/reconciliation workflow preserving both branches, exact evidence, history and links; record aliases or explicit supersession where appropriate. Require review for conflicting canonical changes, no destructive force updates, silent work-item reassignment or fabricated completion.
6. Demonstrate deterministic race and integration tests involving two actual checkouts/branches, concurrent intake claims and ID allocations, stale remote state, crash/lease expiry, idempotent replay, disjoint work, and overlapping changes. Verify that two incompatible histories cannot both be declared authoritative without resolution.
7. Evaluate adoption/configuration in representative downstream repositories, including Forma's incident, before claiming prevention. Compare collisions, wasted effort, coordination overhead, recovery cost and availability; preserve compatibility with existing work/claim records.

## Handoff

Claim this input using Praxis and reconcile it against RQ-ROS-2026-A032 and existing identity/intake contracts. Identify whether the gap is capability, configuration or adoption, derive the narrowest canonical extension and tests, and record a decision before implementation. Preserve the existing Forma experiment evidence. No new production deployment, release, or permission to override branch protections is authorized.
