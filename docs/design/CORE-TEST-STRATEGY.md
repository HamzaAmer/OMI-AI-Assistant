# Core Test Strategy

Status: **CORE IMPLEMENTATION DESIGN v1.0 — FROZEN** (accepted with RFC-0003 on 2026-10-09; changes require a new RFC or an explicit superseding design decision — see ADR-0003; conforms to Core Architecture v1.0 and Foundation Architecture v1.0, both frozen)

## Purpose

Design the Core test pyramid before any implementation exists, so that the frozen Core semantics are verifiable and the first implementation slice is defined by its tests.

## Scope

Conceptual test design only. No test framework, library, language, runner or file layout is selected. No test code is written.

## Decisions

### Critical rule

**Core tests run without external infrastructure**: no database, network, filesystem, Event Bus, LLM, Agent runtime, external service, wall clock or random source. Because Core is deterministic given explicit inputs (CORE-IMPLEMENTATION-DESIGN.md), every Core test supplies its own state, intent and context, and asserts on the resulting decision.

### Test pyramid

| Level | Purpose | Infrastructure | When |
|---|---|---|---|
| **Unit tests** | Deterministic Core rules, per module. | None | Slice 1 onward |
| **Table-driven lifecycle tests** | The canonical transition matrix as a dataset. | None | Slice 1 |
| **Invariant tests** | Frozen Core invariants as executable checks. | None | Slice 1 (lifecycle/executor) and later slices |
| **Property-based tests** | Invariants over generated sequences of commands. | None | Recommended from Slice 1 where useful |
| **Contract tests** | Envelope, version, correlation/causation semantics. | None | When the Contract Model slice is built |
| **Integration tests** | Application layer with ports and real infrastructure. | Yes | Deferred until application and infrastructure layers exist |

Integration tests are explicitly out of Core's test scope and out of Slice 1.

### Unit tests

Deterministic unit tests per Core module (Identity, Task Lifecycle, Execution Model, Contract Model, Failure Model, Control / Safety Semantics). Each rule has at least one accepting case and one rejecting case. Rejections are asserted structurally (failure category and violated rule), never by message text.

**Every canonical Task transition is covered.** Each of the 21 transitions has an accepting case with the minimum required context and a rejecting case for each required context item missing or malformed.

**Every invalid transition category is covered** (CORE-IMPLEMENTATION-DESIGN.md): non-canonical transition; terminal source; missing or malformed required context; executor / attempt rule violation; Unknown Outcome / reconciliation restriction; missing control evidence; inconsistent input state; unsupported contract version.

In Slice 1 the reconciliation, safe-boundary and control-authorization cases are exercised through **explicit transition-context fixtures** only; no reconciliation engine, Operation execution or policy machinery exists to test.

### Table-driven lifecycle tests

The canonical transition matrix is a dataset: all 8 × 8 = 64 (source, target) pairs, each marked allowed or not.

| Group | Count | Expected |
|---|---|---|
| Canonical transitions | 21 | Accepted given valid context. |
| Self-transitions | 8 | Rejected (non-canonical; for terminal states, terminal source). |
| Transitions out of a terminal state to a different state | 21 (3 sources × 7 targets) | Rejected (terminal source). |
| Other non-canonical pairs from non-terminal states | 14 | Rejected (non-canonical): CREATED → RUNNING, WAITING, PAUSED, SUCCEEDED; READY → CREATED, WAITING, SUCCEEDED; RUNNING → CREATED; WAITING → CREATED, RUNNING; PAUSED → CREATED, RUNNING, WAITING, SUCCEEDED. |

21 + 8 + 21 + 14 = 64. The dataset is derived from CORE-TASK-LIFECYCLE.md, and a consistency test asserts the implementation's table equals the dataset exactly (no extra, no missing transition). The dataset also records the per-transition context requirements and executor/attempt expectations (assigned on READY → RUNNING; released on every exit from RUNNING).

### Invariant tests

Each frozen Core invariant (RFC-0002 §18 and CORE-TASK-LIFECYCLE.md / CORE-CONTRACTS.md invariants) has at least one explicit test. Minimum examples:

- A terminal Task cannot resurrect or silently restart.
- Only a RUNNING Task may hold a Primary Task Executor; a Task in every other state holds none.
- Leaving RUNNING always ends the active Task Execution Attempt and releases the executor, in the same decision.
- There is never a second active Task Execution Attempt for a Task; a duplicate Execution Attempt Identity is rejected.
- An Operation retry stays inside the same Task Execution Attempt: Task state unchanged, same Execution Attempt Identity, same Operation Identity, new Operation Attempt Identity.
- Operation Attempt Identities are distinct within an Operation; identity kinds are not interchangeable.
- The same Operation Identity can survive valid retries within one attempt and across attempts (when context asserts unchanged intent, target, parameters, authorized and safe); and cannot when those assertions are absent or changed.
- An Unknown Outcome with possible harmful duplication prevents any further Operation Attempt, forces RUNNING → WAITING (Outcome Reconciliation), ends the attempt and releases the executor, and never yields RUNNING → READY; a new Operation Identity does not bypass it.
- The unreconciled mark survives a PAUSED round-trip.
- WAITING → SUCCEEDED without authoritative evidence is rejected; WAITING → READY requires the evidence for its Wait Reason.
- Resume goes WAITING or PAUSED → READY, never directly to RUNNING.
- Action-level policy outcomes do not by themselves select a Task state.

Reconciliation and WAITING:

- A WAITING Task with Wait Reason Outcome Reconciliation cannot leave to READY, SUCCEEDED or FAILED without the required Reconciliation Disposition evidence; the disposition must match the target (confirmed previous success → SUCCEEDED; safe further execution → READY; terminal unrecoverable result → FAILED); an "unresolved" disposition accepts no transition and the Task stays WAITING.
- Ordinary WAITING reasons (for example dependency, scheduled time, approval, retry delay) do not require reconciliation evidence to leave WAITING; they require only their own condition evidence.
- No further Operation Attempt is accepted for an unreconciled Operation, including when the Task reaches READY by another path (for example via PAUSED).

Pause:

- RUNNING → PAUSED requires safe-boundary and attempt-termination evidence (and PAUSE control authorization context); without them the request is rejected and the Task remains RUNNING.
- A pending pause request does not create a PAUSING state: the state set contains exactly the eight canonical states, and Core state carries no pending-pause field.
- After RUNNING → PAUSED no executor and no active attempt exist.

State Revision Token:

- Core Task state, Core decisions and Core inputs contain no repository revision or version semantics; Core behaves identically whatever token the application holds, because Core never receives, interprets, generates or increments it.

Authority boundary:

- PAUSE, RESUME and CANCEL commands are rejected when their required control authorization context is absent or malformed according to Core semantics, and accepted when it is present (Core does not judge whether a policy decision is correct).
- CREATED → READY, WAITING → READY, READY → RUNNING and the SUCCEEDED / FAILED conclusions are accepted without control authorization context when their own transition evidence is valid; they are not rejected merely for lacking it.
- READY → RUNNING does not imply permission for protected Capability execution: the decision grants no permission and contains no authorization outcome for any external action.
- Core is not treated as the PDP or PEP: no Core test requires a Policy Engine, no Core decision authorizes an external side effect, and Core invokes no policy call.

Other frozen invariants:

- A failure classification is not a Task state; no class beyond the four frozen exists.
- Correlation and causation preserve distinct semantics; unknown envelope fields carry no inferred semantics; contract versions are never silently reinterpreted.
- There is no PLANNING, REJECTED or RECONCILING state.

### Purity and determinism tests

- Same state + intent + context produces an identical decision, repeatedly.
- A rejected command leaves the supplied state value unchanged and returns no partially applied state.
- Decisions do not depend on call order across independent Tasks, on the wall clock, or on any random source (supplied timestamps and identities fully determine the result).
- Core consumes no infrastructure: a structural check that Core's dependency set contains no port, infrastructure, service or Agent dependency (frozen dependency direction).

### Property-based tests

Recommended where useful; no library is selected. Candidate properties over generated sequences of valid and invalid commands:

- Every reachable state satisfies all Core invariants (executor and active attempt exist exactly when RUNNING; terminal states absorbing).
- No sequence produces two active attempts or two executors.
- Any rejected command leaves state unchanged.
- Every accepted decision's transition is in the canonical table.
- Operation Attempt Identities in an Operation are pairwise distinct.
- After an unreconciled Unknown Outcome, no accepted sequence reaches a new Operation Attempt for that Operation before a resolving Reconciliation Disposition.
- Replaying the recorded accepted decisions from the initial state reproduces the same final state.

### Contract tests

Validate envelope semantics (required fields per contract kind, identity kind checks, correlation versus causation), contract version semantics (explicit version, unsupported version rejected, additive evolution accepted, unknown fields not interpreted), and Execution Result versus Attempt Termination. No serialization format is used; contract tests operate on abstract values.

### Test data and fixtures

Timestamps, identities and policy evidence are literal test values supplied directly. No test depends on generated randomness unless seeded explicitly, and no fixture requires infrastructure.

### Integration tests (deferred)

Application-layer concerns — port wiring, persistence consistency, stale-state conflicts, audit and event publication coordination, crash and restart behavior — are tested only when those layers exist, against the atomicity requirements of CORE-IMPLEMENTATION-DESIGN.md. They are out of Core scope.

## Non-Goals

- Selecting a test framework, property-testing library, coverage tool or runner.
- Writing test code or fixtures.
- Defining performance or load tests.

## Invariants

- Core tests require no external infrastructure.
- The 64-pair lifecycle dataset is the executable form of the frozen transition table and must equal it.
- Every frozen Core invariant maps to at least one test.
- Tests assert on structured decisions, not on message text.

## Risks / Failure Modes

- The dataset drifts from the frozen table (a transition added or lost silently).
- Tests assert only accepted paths; rejection categories go untested.
- Tests quietly depend on the clock or randomness, losing determinism.
- Property tests generate only valid commands and never exercise rejections.
- Integration concerns are smuggled into Core tests, making them infrastructure-dependent.

## Open Questions

None. See RFC-0003 §24.

## Acceptance Criteria

- The architect confirms the test levels, the transition dataset breakdown and the invariant coverage.
- Every frozen Core invariant is traceable to a planned test.
- No test framework or library is selected.
