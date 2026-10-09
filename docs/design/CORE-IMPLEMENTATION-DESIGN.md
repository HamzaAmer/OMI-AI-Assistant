# Core Implementation Design

Status: **CORE IMPLEMENTATION DESIGN v1.0 — FROZEN** (accepted with RFC-0003 on 2026-10-09; changes require a new RFC or an explicit superseding design decision — see ADR-0003; conforms to Core Architecture v1.0 and Foundation Architecture v1.0, both frozen)

## Purpose

Design how the frozen Core Architecture will be implemented: as a set of small, deterministic, Core-domain modules that hold semantics and invariants and perform no I/O.

## Scope

Implementation-neutral design only. No code, language, framework, database, message broker, LLM provider, cloud platform, schema, API syntax, exception classes or identifier format. Where this document appears to conflict with a frozen document, the frozen document wins and the conflict is reported.

## Governing rule

**Core contains semantics and invariants. Infrastructure performs I/O.**

Core must be usable, and unit-testable, without a database, network, filesystem, Event Bus, LLM, Agent runtime or any external service.

## Layers

| Layer | Owns | Does not |
|---|---|---|
| **Core** | Rules, state semantics, invariants, deterministic decisions, contract semantics. | Perform I/O, read ambient state, persist, publish, call services, decide authorization. |
| **Application layer** | Loads Task state; supplies explicit context (timestamps, identities, policy decisions, evidence references); invokes Core; persists accepted decisions; emits events; requests audit; coordinates ports. In terms of the frozen architecture, this is where the Task Service, Orchestration Service and other Trusted Platform Services act when they use Core. | Re-implement or bypass Core rules; accept a Core rejection as a success. |
| **Infrastructure** | Databases, brokers, filesystems, network clients, concrete adapters. | Contain lifecycle rules. |

Dependencies point toward Core: Application depends on Core; Infrastructure implements ports used by Application; Core depends on neither (frozen: Core depends on no service implementation).

## Pure Core rule

Core logic is **deterministic given explicit inputs**: the same state, intent and context always produce the same decision.

Core must not directly read the system clock, a random generator, environment variables, the filesystem, a database, the network or any external service. Anything Core needs from outside arrives as an explicit input:

| Needed | Supplied as |
|---|---|
| Timestamp | Explicit context field, by the application layer. |
| New identity (Task, Execution Attempt, Operation, Operation Attempt, Event) | Explicit context field, generated outside Core. |
| Authorization / control context | Explicit context field (a decision or a reference to one), obtained by the application layer from the Policy Engine. Core applies rules to its presence; it does not call the Policy Engine. |
| Reconciliation Disposition, safe-boundary, attempt-termination and completion evidence | Explicit context field (a reference). |
| Configuration | Explicit input; Core has no ambient configuration. |

Core defines the *shape of requirement* ("this transition requires a new Execution Attempt Identity and an executor reference"), never how the value is obtained. No dependency-injection framework is selected or implied: explicit inputs are sufficient for Core, and ports exist only in the application layer (CORE-PORTS.md).

## Core modules

Core-domain modules, not services. They have no lifecycle, no process, no network presence and no persistence. Whether they are one deployable unit or several is not decided (frozen RFC-0002 §7).

### 1. Identity

Owns validation and canonical semantics of: Task Identity, Execution Attempt Identity, Operation Identity, Operation Attempt Identity, Event Identity, Correlation Identity, Causation Identity, and the principal, agent, service and external-system references (and the other canonical references of CORE-CONTRACTS.md).

- Identity values are stable, unambiguous within scope, immutable once assigned, and never reused for a different entity within scope.
- Distinct identity kinds are not interchangeable: an Operation Identity is never accepted where an Operation Attempt Identity is required.
- Scope relationships are checked: Execution Attempt Identity is unambiguous together with its Task Identity; Operation Attempt Identity together with its Operation Identity.
- Core validates and compares identities; it never generates them. No generation algorithm or format is chosen.

### 2. Task Lifecycle

Owns the eight canonical states, the 21 allowed transitions, terminal-state rules (SUCCEEDED, FAILED, CANCELLED never return to active states), WAITING (with Wait Reason) and PAUSED semantics, and transition validation. It consumes the canonical transition table of CORE-TASK-LIFECYCLE.md as its single source of truth.

### 3. Execution Model

Owns Task Execution Attempt, Operation and Operation Attempt semantics; executor lifetime; retry identity rules; Unknown Outcome restrictions.

- At most one active Task Execution Attempt, only while RUNNING, belonging to exactly one Primary Task Executor.
- An Operation retry produces a new Operation Attempt Identity under the same Execution Attempt Identity and the same Operation Identity; it does not change Task state.
- The same Operation Identity may carry across Task Execution Attempts only when the supplied context asserts unchanged intent, target and meaningful parameters, and that the retry is authorized and safe (those determinations are made outside Core; Core checks the assertions are present and consistent).
- A new Operation Identity is required when the logical intended effect materially changes (asserted by context); it is never accepted as a way around an unreconciled Unknown Outcome.
- An Operation with an unreconciled Unknown Outcome (harmful duplication possible) accepts no further Operation Attempt until a Reconciliation Disposition that resolves it is recorded.

### 4. Contract Model

Owns envelope semantics (the capabilities listed in CORE-CONTRACTS.md), contract version semantics (explicit versions, no silent reinterpretation, unknown fields carry no inferred semantics), correlation versus causation rules, and the reference requirements (which envelope fields are required for which contract kinds, including Task, operation, correlation and causation identities where applicable). It defines no serialization, schema or transport.

### 5. Failure Model

Owns the four frozen failure classes: **Transient Failure**, **Policy Failure**, **Unknown Outcome**, **Permanent Failure**, and the Execution Result versus Attempt Termination distinction. No class is added. Failure classification is not Task state. It defines what each class permits: a transient failure permits a retry decision; a Policy Failure is never blindly retried; an Unknown Outcome triggers the Execution Model restriction; a Permanent Failure may support a Task-level FAILED decision.

### 6. Control / Safety Semantics

Owns canonical semantics for pause, resume, cancel, terminality and the frozen "safety and authority enforcement hooks" responsibility, which this design realizes as Core rules requiring supplied control evidence (not as authorization or enforcement logic).

- Pause is reversible; resume returns to READY, never directly to RUNNING; cancellation is terminal.
- Authority is **command-specific, not transition-specific.** The canonical control commands are **PAUSE**, **RESUME** and **CANCEL**. Each requires valid authorization context to be supplied before the application invokes the corresponding Core control transition. Core applies only the deterministic Core rule "this control command is rejected when its required control evidence is absent according to Core semantics".
- **Core is neither the PDP nor the PEP.** The boundary is: the **Policy Engine** produces the policy decision; the **application / execution layer** obtains and supplies the relevant authorization context; **Core** applies only deterministic Core rules that require supplied authorization/control evidence; the **Capability Runtime** remains the Policy Enforcement Point for protected external actions. Core never calls the PDP, never authenticates or validates policy evidence against the Policy Engine, never enforces external authorization and never authorizes an external side effect.
- Other transitions (CREATED → READY, WAITING → READY, READY → RUNNING, and the SUCCEEDED / FAILED conclusions) do **not** universally require authorization evidence merely because they are state transitions. They require the transition evidence listed below and may be subject to policy checks or execution authorization in the application / execution layer depending on context.
- **READY → RUNNING does not itself grant authority to perform protected external actions.** Protected Capability execution remains independently governed at the Capability Runtime / PEP.
- A rejection for absent control evidence is fail closed with respect to the Core control transition only; it is not an authorization decision.
- The frozen requirement that authority is re-evaluated whenever a WAITING Task becomes READY, and before protected execution resumes, is an obligation of the application / execution layer (obtaining fresh policy decisions) and of the Capability Runtime (enforcing at each protected action). Core does not gate WAITING → READY on it.

## Command / Decision model

The pattern for changing Core state:

```
Current State
+ Command / Intent
+ Explicit Context
→ Core Decision
```

- **Current State** is a Task snapshot value supplied by the application layer (loaded from the system of record). It contains no repository revision or version metadata (see State Revision Token).
- **Command / Intent** states what is requested (for example "cancel this Task", "begin an Execution Attempt", "record the failure of this Operation Attempt"). It is not a final API syntax and is not an Event.
- **Explicit Context** carries everything non-deterministic: timestamp, generated identities, policy decision evidence, actor identity, correlation and causation identities, reconciliation or completion evidence, and assertions needed by the rules.
- **Core Decision** conceptually contains:
  - accepted or rejected;
  - the resulting state (if accepted);
  - the required state transition (from, to, Wait Reason where applicable);
  - the invariant violation(s) (if rejected), as structured data;
  - produced **domain facts** (see below);
  - **requested external effects** expressed as requests (for example "audit evidence is required for this change", "this fact must be published"), never performed by Core.

**Critical rule:** Core never performs an external effect. For "Cancel Task", Core may determine the Task should become CANCELLED and produce the facts; persistence, audit and publication happen outside Core.

A rejection is a normal, structured outcome, not an error path that mutates state. Exception classes are not defined here.

## State mutation rule

**Validate first. Produce decision second. Persist later.**

Core operates on values: old state → validate → new state and decision. Core never mutates canonical state in place and then discovers an invariant failure. A rejected command leaves the supplied state unchanged by construction, and an accepted one yields a new state value that the application layer may persist. No programming paradigm is required; the requirement is observable: **no partially applied change is ever representable**.

All invariants relevant to a command are checked before the decision is produced; a decision is all-or-nothing.

## Task transition implementation design

The transition engine is a pure validation of (current Task state, requested target state, transition context). It verifies, in this conceptual order:

1. **Input sanity.** The supplied current state itself satisfies Core invariants (a state that violates them is reported as an inconsistent input, not repaired).
2. **Source and target are canonical states.**
3. **The transition is in the canonical table** (single source of truth: the 21 transitions).
4. **Terminal restrictions.** A terminal source rejects every target, including itself.
5. **Required transition context** is present and well-formed (table below).
6. **Executor and attempt rules** on entering and leaving RUNNING.
7. **Unknown Outcome and reconciliation restrictions**, including the conditional Reconciliation Disposition rule for WAITING (Outcome Reconciliation).
8. **Control evidence** where the request is a PAUSE, RESUME or CANCEL command: the required control authorization context is present and well-formed according to Core semantics. Core does not obtain, authenticate or enforce it.

Only if all pass is a decision accepted. The first failure category found is reported, but the structured failure may list all violations found.

### Required context per transition (conceptual)

| Transition | Required context |
|---|---|
| CREATED → READY | Timestamp; cause. |
| CREATED / READY / RUNNING / WAITING / PAUSED → CANCELLED | CANCEL command with control authorization context; timestamp; cause. If leaving RUNNING: attempt termination (reason `cancelled`). |
| any non-terminal → FAILED | Timestamp; cause identifying the Task-level terminal decision (not an Operation Attempt failure alone). If leaving RUNNING: attempt termination. If the source is WAITING with Wait Reason Outcome Reconciliation: Reconciliation Disposition evidence (see below). |
| READY → RUNNING | Timestamp; a Primary Task Executor reference; a new Execution Attempt Identity (distinct within the Task). Rejected if an executor or active attempt already exists. No authorization evidence is required by Core merely for this transition, and it grants no permission for protected external actions. |
| RUNNING → READY | Timestamp; attempt termination reason (handoff, runtime interruption, recoverable attempt termination, or other executor-releasing condition) with no waiting condition; if handoff, the recorded handoff. Rejected for an operation-level retry rationale and **always rejected where an unreconciled Unknown Outcome exists**. |
| RUNNING → WAITING | Timestamp; a Wait Reason; attempt termination (reason `waiting`). |
| RUNNING → PAUSED | PAUSE command with control authorization context; timestamp; **safe-boundary evidence and attempt-termination evidence** showing the active Task Execution Attempt has reached its safe control boundary and is terminated and its executor released. Until that evidence exists the Task remains RUNNING. |
| RUNNING → SUCCEEDED | Timestamp; attempt termination (reason `completed`); evidence that the goal is complete. |
| WAITING → READY | Timestamp; evidence required by the Wait Reason that the awaited condition has cleared. If Wait Reason is Outcome Reconciliation: Reconciliation Disposition evidence establishing that further execution is safe. |
| WAITING → PAUSED | PAUSE command with control authorization context; timestamp. |
| WAITING → SUCCEEDED | Timestamp; authoritative evidence the goal is complete without further execution. If Wait Reason is Outcome Reconciliation: Reconciliation Disposition evidence confirming the previous success. |
| PAUSED → READY | RESUME command with control authorization context; timestamp. |
| READY → PAUSED | PAUSE command with control authorization context; timestamp. |

This table states what Core requires to be *present and consistent*, not how it is produced or whether it is authorized by the Policy Engine. Control authorization context is required by command (PAUSE, RESUME, CANCEL), not by transition as such.

### Conditional rule: WAITING with Outcome Reconciliation

The requirement for reconciliation evidence is **conditional on Wait Reason**, not universal for WAITING.

If Wait Reason = **Outcome Reconciliation**, then WAITING → READY, WAITING → SUCCEEDED and WAITING → FAILED each require explicit **Reconciliation Disposition** evidence establishing that transition as safe and correct:

| Disposition | Permits |
|---|---|
| Confirmed previous success | WAITING → SUCCEEDED |
| Safe further execution | WAITING → READY |
| Terminal unrecoverable result | WAITING → FAILED |
| Unresolved | Task remains WAITING; no transition is accepted on that basis |

Core validates the supplied disposition context deterministically (present, well-formed, and consistent with the requested target). It does not produce dispositions or run reconciliation. Other Wait Reasons (dependency, external event, approval, human input, scheduled time, retry delay, external system availability) use their own required evidence or condition and need no reconciliation evidence. WAITING → PAUSED and WAITING → CANCELLED remain governed by their commands.

**No unsafe retry may occur while reconciliation is unresolved.** Independently of the lifecycle check, an Operation with an unreconciled Unknown Outcome accepts no further Operation Attempt until a Reconciliation Disposition that resolves it is recorded (Execution Model), so reaching READY by another path (for example via PAUSED) does not enable an unsafe retry.

### Invalid transitions: structured failure categories

Conceptual categories (not an enum, no exception classes):

1. **Non-canonical transition** (source, target pair not in the table, including self-transitions).
2. **Terminal source** (the Task is SUCCEEDED, FAILED or CANCELLED).
3. **Missing or malformed required context.**
4. **Executor / attempt rule violation** (executor present outside RUNNING, missing on entering RUNNING, not released on leaving, a second active attempt, or a duplicate Execution Attempt Identity).
5. **Unknown Outcome / reconciliation restriction** (for example RUNNING → READY with an unreconciled Unknown Outcome; leaving WAITING (Outcome Reconciliation) without the required Reconciliation Disposition; a new Operation Attempt while unreconciled).
6. **Missing control evidence** (a PAUSE, RESUME or CANCEL command without the required control authorization context; a RUNNING → PAUSED request without safe-boundary and attempt-termination evidence). This is a Core rule on supplied context, not an authorization decision.
7. **Inconsistent input state** (the supplied state already violates an invariant).
8. **Unsupported contract version** (the intent or context uses a version Core does not understand).

Each failure names the category, the invariant or rule violated, and the offending inputs, so it can be tested without parsing text.

## Execution Attempt / Operation Attempt design

The execution record held by a Task, as a value, conceptually contains: the Task state; Wait Reason when WAITING; the Primary Task Executor reference (only while RUNNING); the active Task Execution Attempt (only while RUNNING); the history of ended attempts (identities and termination reasons); and, for the active attempt, its Operations and their Operation Attempts with Execution Results and any unreconciled Unknown Outcome.

Rules enforced by the Execution Model (a subset restating frozen semantics as checks):

- Beginning an attempt happens only as part of READY → RUNNING, with a new, distinct Execution Attempt Identity and one executor.
- Ending an attempt happens as part of leaving RUNNING; the executor is released in the same decision.
- Registering an Operation or starting an Operation Attempt requires an active attempt (RUNNING). A transient failure of an Operation Attempt yields a retry decision, never a Task state change.
- Starting an Operation Attempt requires a new Operation Attempt Identity unique within its Operation, and is rejected when the Operation has an unreconciled Unknown Outcome.
- Recording an Unknown Outcome with possible harmful duplication marks the Operation unreconciled and requires, in the same decision, the RUNNING → WAITING (Outcome Reconciliation) transition: attempt ended, executor released. This is one atomic decision, so the Task is never left RUNNING with an unreconciled Operation.
- Recording a Reconciliation Disposition clears the unreconciled mark (unless the disposition is "unresolved") and carries the facts that allow the next Task step (SUCCEEDED, READY, FAILED, or remain WAITING).
- A pending pause request is not an Execution Model fact: a RUNNING Task keeps its attempt and executor until the safe control boundary is reached and the attempt terminates.
- The unreconciled mark is a fact on the Operation (it survives a PAUSED round-trip); it is not a Task state. There is no RECONCILING state.

## Pause semantics

There is no PAUSING state. A pending pause request is **application / orchestration control state**, not canonical Task lifecycle state. Before the safe control boundary the Task remains RUNNING. The Task enters PAUSED only after the active Task Execution Attempt has reached its safe control boundary and has been terminated and its executor released. When the application layer requests the actual RUNNING → PAUSED transition it supplies explicit safe-boundary and attempt-termination evidence (plus PAUSE control authorization context); Core validates that evidence deterministically. How a pending request is tracked and how the executor is told to reach its boundary are application / orchestration concerns outside Core.

## State Revision Token

Core Task state **contains no repository revision or version metadata.** Concurrency control uses a conceptual **State Revision Token**, which is application / repository consistency metadata:

- The Task Repository Port returns a Task snapshot together with an opaque State Revision Token.
- The application layer supplies the token when persisting a Core Decision.
- The repository implementation will later use the token to detect stale or concurrent updates.
- Core does not interpret, generate, increment or depend on the token, and the token never appears in Core state, Core Decisions or Core tests.
- Stale-write rejection belongs outside Core domain semantics.

No optimistic-locking technology and no token format is chosen.

## Domain event production

Core may *produce* domain facts as deterministic outputs. Core never publishes them.

```
Core Decision → Domain Facts → Application layer → Event Publication Port → Event infrastructure
```

Core-owned semantic facts needed to represent state changes (conceptual, not a schema, not yet Events with envelopes):

- Task created.
- Task state changed (from, to, Wait Reason where applicable, cause).
- Execution Attempt started (with executor reference) and ended (with Attempt Termination reason).
- Executor handoff recorded.
- Operation registered.
- Operation Attempt started and concluded (with Execution Result classification).
- Unknown Outcome recorded; Outcome Reconciliation recorded.
- Control action accepted (pause, resume, cancel).

Domain facts are not audit records (the Audit Service owns audit evidence) and not Memory. The application layer wraps them in the Core contract envelope with the identities and timestamp supplied in context. Event semantics beyond state-change facts, topics and the Event Bus are out of scope.

## Time semantics

Core never calls the wall clock. Every timestamp used in transitions, contracts, attempts and operations comes from explicit application context. Core may compare two supplied timestamps but treats them as opaque ordered values; it defines no time library, format, precision or timezone rule. This is required for deterministic testing and replay.

## Identity generation

Core validates and uses identities; it does not generate them. Generation occurs outside Core and the value is passed inward. Required properties of any later generation scheme: **stable, unique within the required scope, immutable once assigned.** Not chosen: UUID, ULID, snowflake identifiers, database sequences.

## Atomicity / consistency requirements

No transactional technology is assumed. For a Task state change, the application layer must eventually coordinate state persistence, operation and audit identity, required audit evidence and event/effect publication without violating frozen semantics. The invariants a later persistence/event design must satisfy:

1. **Decision/state integrity.** A Core decision is applied entirely or not at all; a partial application is never observable as canonical state.
2. **Single writer of lifecycle truth.** Only the Task Service (system of record) records canonical Task state, and only decisions Core accepted. Concurrent decisions computed from a stale state must not both be recorded (the second must be rejected or recomputed), so there is never more than one Primary Task Executor or active Execution Attempt. This is satisfied outside Core through the opaque State Revision Token supplied with the persisted decision.
3. **No effect before durable record.** A protected external effect is never requested on the strength of a Task state that has not been durably recorded.
4. **Audit before protected execution.** Frozen: durable Audit Intent precedes a protected action; the state/audit coordination must not create a window in which a protected action proceeds without it (apart from the frozen Safety-Reducing Emergency Action exception).
5. **No lost facts.** A recorded state change must eventually result in its domain facts being made available for publication (at-least-once is acceptable; a lost fact is not), and publication must be idempotent by Event Identity.
6. **Identity durability.** Identities supplied for a decision (Execution Attempt, Operation Attempt) are durably recorded with the decision so a retry of the *application step* cannot create a second, different attempt for the same intent.
7. **Unknown Outcome durability.** An unreconciled Unknown Outcome is durably recorded before any further attempt could start, including after a crash.
8. **No universal exactly-once claim** (frozen); uncertainty is resolved by Outcome Reconciliation and Audit Reconciliation, not hidden.
9. **Reconstructable.** Given the recorded decisions and their context, the Task state is reproducible (supports replay).

This section states requirements only; the mechanism is a later decision.

## Non-Goals

- Writing code, selecting a language, framework, database, message broker, LLM provider or cloud platform.
- Defining API syntax, schemas, exception classes, serialization, or identifier formats.
- Designing the Event Bus, the Policy Engine, the Audit Service or the Task Service.
- Changing any frozen decision.

## Invariants

- Core is deterministic given explicit inputs and performs no I/O or ambient reads.
- Core never performs an external effect; it produces decisions, facts and effect requests.
- Core is neither the PDP nor the PEP: it never calls the PDP, validates policy evidence against the Policy Engine, enforces external authorization or authorizes external side effects; it only rejects a PAUSE, RESUME or CANCEL control transition when required control evidence is absent.
- Control authorization requirements attach to commands (PAUSE, RESUME, CANCEL), not to state transitions as such; READY → RUNNING grants no permission for protected external actions.
- Core Task state carries no repository revision metadata.
- Validation precedes decision; a decision is all-or-nothing; no partially applied state is representable.
- The canonical transition table is the single source of lifecycle truth.
- Every frozen Core invariant (RFC-0002 §18) is expressible as a Core check and as a test.

## Risks / Failure Modes

- Core grows I/O "for convenience" (ambient time or identity generation), destroying determinism.
- Control-evidence rules drift into authorization logic inside Core, making Core a de facto PDP or PEP.
- READY → RUNNING misread as granting permission for protected external actions.
- The State Revision Token leaks into Core state or logic.
- A pending pause request modeled as a lifecycle state (PAUSING).
- Application layer persists state without going through Core, or ignores a rejection.
- Application layer re-implements transition rules (two sources of truth).
- Stale-state races between concurrent decisions defeat the single-executor invariant.
- The decision structure grows into a general workflow engine (Core creep).
- Domain facts mistaken for audit evidence or for public Events.

## Open Questions

None. See RFC-0003 §24.

## Acceptance Criteria

- The architect confirms the six modules, the pure Core rule, the command/decision model, the transition design and the atomicity requirements.
- No conflict with frozen Foundation or Core Architecture is found in a full consistency read.
- No technology is selected and no code exists.
