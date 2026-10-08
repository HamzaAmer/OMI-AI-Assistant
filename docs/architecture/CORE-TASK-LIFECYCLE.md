# Core Task Lifecycle

Status: **CORE ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0002 on 2026-10-09; changes require a new RFC or an explicit superseding architecture decision — see ADR-0002; conforms to Foundation Architecture v1.0, which is frozen)

## Purpose

Define the canonical Task lifecycle states, the allowed transitions, the separation between a Task and its Execution Attempts, executor lifetime and handoff, the Unknown Outcome flow, the relationship between action-level policy outcomes and Task state, and the distinction between waiting and pausing.

## Scope

Conceptual semantics only. No state-machine implementation, schema, enum, API, storage, locking or retry counts. Foundation left the Task lifecycle state names undecided (ADR-0001); this document defines them for Phase 1.

## Decisions

### Canonical Task states

| State | Meaning |
|---|---|
| **CREATED** | The Task exists but is not yet eligible for execution. |
| **READY** | The Task is eligible for executor assignment/execution. |
| **RUNNING** | A Primary Task Executor currently owns an active Execution Attempt. |
| **WAITING** | Progress depends on an external condition, dependency, time, approval or input. |
| **PAUSED** | Execution is deliberately suspended by an authorized control action or policy. |
| **SUCCEEDED** | The Task goal completed successfully. (terminal) |
| **FAILED** | The Task has reached a terminal failure condition. (terminal) |
| **CANCELLED** | The Task was intentionally terminated before successful completion. (terminal) |

There is **no PLANNING state** (planning is Planner work, not a universal lifecycle state), **no REJECTED state**, and **no RECONCILING state**.

### Allowed transitions

| From | To | Note |
|---|---|---|
| CREATED | READY | |
| CREATED | CANCELLED | |
| CREATED | FAILED | Task-level terminal decision (see below). |
| READY | RUNNING | A Primary Task Executor is assigned and a new Execution Attempt begins. |
| READY | PAUSED | |
| READY | CANCELLED | |
| READY | FAILED | Task-level terminal decision. |
| RUNNING | READY | Canonical. The Task Execution Attempt itself ends without making the Task terminal and the Task is immediately eligible for a new executor assignment and a new Task Execution Attempt (executor handoff; runtime interruption; recoverable Task-level attempt termination; another condition that releases the Primary Task Executor, with no waiting condition). Not used for an operation-level retry, which stays inside the same Task Execution Attempt. Never used for an Unknown Outcome. |
| RUNNING | WAITING | The active attempt ends; no executor remains. |
| RUNNING | PAUSED | The active attempt ends or reaches its safe control boundary; the executor is released. |
| RUNNING | SUCCEEDED | |
| RUNNING | FAILED | Task-level terminal decision. |
| RUNNING | CANCELLED | |
| WAITING | READY | The awaited condition has cleared but more work remains. |
| WAITING | PAUSED | |
| WAITING | CANCELLED | |
| WAITING | FAILED | Task-level terminal decision. |
| WAITING | SUCCEEDED | Requires authoritative evidence that the goal is complete without further execution (for example established by Outcome Reconciliation in the Unknown Outcome flow). If more work remains, the Task goes to READY instead. |
| PAUSED | READY | Resume returns to READY, never directly to RUNNING. |
| PAUSED | CANCELLED | |
| PAUSED | FAILED | Task-level terminal decision. |

No transition outside this table exists unless added by an explicit review decision.

### Terminal states and Task-level failure

SUCCEEDED, FAILED and CANCELLED never transition back to an active state. A terminal Task is not silently resurrected. If a goal must be attempted again after terminal completion, that requires a **new Task or an explicitly linked successor Task**.

**FAILED is a Task-level terminal decision.** Any non-terminal Task (CREATED, READY, RUNNING, WAITING, PAUSED) may become FAILED if the platform determines that the Task cannot validly continue or recover. Conceptual examples: an impossible prerequisite; a permanently failed dependency; an unrecoverable platform condition; a goal that is permanently impossible under the current Task definition. This does not mean ordinary execution failures fail the Task: Execution Attempt failure and Task failure remain separate.

### Execution hierarchy: Task Execution Attempt, Operation, Operation Attempt

```
Task
└── Task Execution Attempt
    ├── Operation A
    │   ├── Operation Attempt 1
    │   └── Operation Attempt 2
    └── Operation B
        └── Operation Attempt 1
```

A **Task Execution Attempt** (short form: Execution Attempt) is a bounded period during which one Primary Task Executor actively works on a Task while the Task is RUNNING. An **Operation** is one logical Action intent within Task execution. An **Operation Attempt** is one concrete try to execute that logical Operation. They are distinct concepts with distinct identities (CORE-CONTRACTS.md).

- Task and Task Execution Attempt are distinct concepts. A Task may have multiple sequential Task Execution Attempts.
- At most one Task Execution Attempt is active for a Task at a time. It exists only while the Task is RUNNING and belongs to the current Primary Task Executor.
- A Task Execution Attempt may contain zero, one or many Operations.
- An Operation may have multiple sequential Operation Attempts.
- Operations and Operation Attempts exist inside a Task Execution Attempt; they are not Task lifecycle states and do not themselves change Task state.
- A transient Operation Attempt failure does not by itself make the Task FAILED or change its state.
- Retry counts, backoff and timeouts are not defined here.

### Retry semantics

**Operation-level retry inside the same Task Execution Attempt.** Example: Task RUNNING → Execution Attempt E1 → Operation O1 → Operation Attempt OA1 fails transiently → a safe retry is allowed → Operation Attempt OA2 → the Task remains RUNNING and the Execution Attempt remains E1. This does not require RUNNING → READY → RUNNING and does not create a new Task Execution Attempt.

**Retry across Task Execution Attempts.** The Task round-trips through READY only when the Task Execution Attempt itself ends and later execution must restart: executor handoff; runtime interruption; the Task leaving RUNNING for WAITING or PAUSED; a recoverable Task-level attempt termination; or another condition that releases the Primary Task Executor. Conceptually: RUNNING → READY / WAITING / PAUSED → the current Task Execution Attempt ends → the Primary Task Executor is released. Later: READY → RUNNING → new Primary Task Executor assignment → a new Task Execution Attempt Identity. The same logical Operation may keep its Operation Identity in the new attempt if its intent, target and meaningful parameters are unchanged and the retry remains authorized and safe; every concrete try receives a new Operation Attempt Identity. (Example: E1 → O1 → OA1 → WAITING → E1 ends → condition clears → READY → E2 → same O1 → OA2.)

Whether a retry is authorized and safe is determined under existing Foundation rules (retry policy applied by the Orchestration Service, the Capability's baseline repeatability/idempotency classification, and authority re-evaluation at the execution boundary).

### Primary Task Executor lifetime

| Task state | Primary Task Executor | Active Execution Attempt |
|---|---|---|
| CREATED | none | none |
| READY | none | none |
| RUNNING | exactly one | exactly one |
| WAITING | none | none |
| PAUSED | none | none |
| SUCCEEDED / FAILED / CANCELLED | none | none |

- Assignment occurs as part of **READY → RUNNING**: the Primary Task Executor is established and a new Execution Attempt begins.
- When the Task leaves RUNNING for READY, WAITING, PAUSED, SUCCEEDED, FAILED or CANCELLED, the active Execution Attempt ends and the Primary Task Executor is released.
- Resumption always goes WAITING or PAUSED → READY → RUNNING, never directly back to RUNNING.

### Attempt termination and Execution Result

An **Execution Result** describes the known work/effect outcome of an Operation Attempt (and, in aggregate, of the Task Execution Attempt; see CORE-CONTRACTS.md). **Attempt Termination** describes why a Task Execution Attempt stopped. A Task Execution Attempt may terminate without producing a success or failure business result.

Conceptual termination reasons (not a frozen enum or schema): completed; waiting; paused; cancelled; handoff; runtime interruption; attempt failure. They do not create Task states.

Examples:

- Task enters WAITING → the active attempt terminates → no active Primary Task Executor remains.
- Task enters PAUSED → the active attempt terminates or reaches its safe control boundary → the executor is released.
- Executor handoff → the current attempt terminates → the handoff is recorded → the Task becomes READY → a new executor may later start a new attempt.

### Primary executor handoff

Executor replacement is explicit. A new executor never silently takes over an active Task Execution Attempt. Sequence: current Task Execution Attempt terminates → handoff recorded → Task READY → a new Primary Task Executor is assigned at READY → RUNNING → a new Task Execution Attempt (with a new Execution Attempt Identity) begins. No distributed locking or lease mechanism is designed here.

### Unknown Outcome flow

If an Operation Attempt produces an Unknown Outcome and harmful duplication is possible:

1. No further Operation Attempt is created, and no new Operation Identity is created to bypass the problem.
2. The Task moves **RUNNING → WAITING** with Wait Reason **Outcome Reconciliation**. (RUNNING → READY is never used for an Unknown Outcome.)
3. The current Task Execution Attempt ends and the Primary Task Executor is released.
4. The Task does not start another protected attempt until Outcome Reconciliation establishes what happened or determines a safe next action.
5. After Outcome Reconciliation:
   - proven goal success (authoritative evidence that no further execution is needed) → the Task may become SUCCEEDED;
   - safe further work required → the Task becomes READY;
   - unrecoverable terminal failure → the Task becomes FAILED;
   - continued external dependency → the Task may remain WAITING.

There is no separate RECONCILING state.

### Action policy outcome versus Task state

**Action-level policy outcomes do not directly determine Task state.** A DENY of an individual Action does not automatically make the Task PAUSED. The Task consequence is determined by the Task owner / orchestration logic according to these usage rules:

| State | Use |
|---|---|
| **PAUSED** | Only when execution is deliberately suspended by an authorized control or policy action. |
| **WAITING** | When progress cannot continue until some condition may change — for example approval required, a policy condition awaiting change, the PDP or another service temporarily unavailable, a dependency, a scheduled retry, or Outcome Reconciliation. |
| **FAILED** | When the Task has reached a terminal Task-level conclusion and no valid recovery path remains. |
| **RUNNING** | A denied individual Action may leave the Task RUNNING if the executor can legitimately pursue another authorized approach. |

Foundation's action-level "DENY or PAUSE" (PDP or audit capability unavailable) describes what happens to the **Action**, not an automatic Task state; the Task consequence follows the rules above (typically WAITING when a service is temporarily unavailable). Goal authorization does not imply unrestricted Action authorization.

### Waiting and wait reasons

WAITING is one canonical state. There are no separate Task states such as WAITING_FOR_APPROVAL, WAITING_FOR_RESPONSE or WAITING_FOR_EVENT (those Foundation names were illustrative). A WAITING Task carries a conceptual **Wait Reason**. Examples (non-exhaustive): dependency, external event, approval, human input, scheduled time, retry delay, external system availability, Outcome Reconciliation. The exact set and representation are not frozen.

### Waiting versus paused

- **WAITING:** progress cannot continue until a condition is satisfied.
- **PAUSED:** progress could potentially continue, but an authorized control action or policy has suspended it. PAUSED is deliberate suspension, not generic blocking: a Task that is merely blocked on a condition is WAITING.

### Control semantics

- **Cancellation is terminal.**
- **Pause is reversible** through an authorized resume; **resume returns the Task to READY**.
- Authority is re-evaluated before protected execution resumes, and whenever a WAITING Task becomes READY (Foundation: resumed Tasks do not inherit prior authority).
- Pause, resume and cancel are control actions that require authority; Safety-Reducing Emergency Actions remain governed by the Foundation exception.

### Foundation alignment

- Foundation: "A waiting Task holds no executor and consumes no Agent runtime." Consistent with the executor lifetime table.
- Foundation: executor replacement is an explicit lifecycle transition recorded by the Task Service; the Orchestration Service requests changes and the Task Service records them "under Core's rules". This document states those rules conceptually.
- Foundation: failure classes, Unknown Outcome handling and "no blind retry" are unchanged; the Unknown Outcome flow applies them to the lifecycle.

## Non-Goals

- Implementing a state machine, schema or enum.
- Defining retry counts, backoff, timeouts or lease mechanisms.
- Defining the Wait Reason or Attempt Termination enumerations or schemas.
- Defining retry policy for Operation Attempts beyond the identity and lifecycle semantics above.
- Defining parent/child or dependency semantics beyond Foundation.

## Invariants

- Terminal Tasks cannot silently restart.
- WAITING → SUCCEEDED requires authoritative evidence that the goal is complete without further execution; WAITING → READY means the condition cleared but more work remains.
- PAUSED is deliberate authorized suspension, never generic blocking.
- Only one Primary Task Executor exists for a Task at a time, and only while RUNNING.
- Only one Task Execution Attempt is active for a Task at a time, and only while RUNNING.
- Leaving RUNNING always ends the active Task Execution Attempt and releases the executor.
- An Operation retry stays inside the same Task Execution Attempt: it neither requires RUNNING → READY → RUNNING nor creates a new Execution Attempt Identity. The Task round-trips through READY only when the Task Execution Attempt itself ends.
- Every Operation Attempt has its own Operation Attempt Identity; the same logical Operation keeps its Operation Identity across retries only while intent, target and meaningful parameters are unchanged and the retry is authorized and safe.
- Executor assignment occurs only as part of READY → RUNNING; executor change is an explicit, recorded handoff.
- Resume goes WAITING or PAUSED → READY → RUNNING; authority is re-evaluated before protected execution resumes.
- A failed Operation Attempt or an interrupted Task Execution Attempt does not by itself make a Task FAILED.
- An Unknown Outcome with possible harmful duplication creates no further Operation Attempt, moves the Task to WAITING (Outcome Reconciliation), ends the Task Execution Attempt, releases the executor, and never goes to READY directly.
- Action-level policy outcomes do not directly determine Task state.
- There is no PLANNING, REJECTED or RECONCILING Task state.
- Agents cannot override these rules through prompts.

## Risks / Failure Modes

- State explosion by adding per-reason WAITING variants anyway.
- Retry logic creeping into the Task state machine, or operation-level retries churning Task state and executor assignment.
- A successor Task used as a back door to restart terminal Tasks without linkage or authority.
- Handoff races leaving two executors believing they hold the Task.
- Paused Tasks forgotten indefinitely.
- Orchestration treating a policy DENY as an automatic Task pause or failure.
- A Task stuck in WAITING (Outcome Reconciliation) because reconciliation never completes.

## Open Questions

None currently blocking RFC-0002 acceptance.

## Acceptance Criteria

- The architect confirms the states, transitions, executor lifetime and flows above.
- No conflict with Foundation v1.0 is found in a full consistency read.
- RFC-0002 acceptance is recorded in `docs/decisions/`.
