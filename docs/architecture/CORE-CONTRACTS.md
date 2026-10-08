# Core Contracts

Status: **CORE ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0002 on 2026-10-09; changes require a new RFC or an explicit superseding architecture decision — see ADR-0002; conforms to Foundation Architecture v1.0, which is frozen)

## Purpose

Define the conceptual identity and reference primitives, correlation and causation, the canonical contract envelope, contract versioning rules, and failure and result semantics owned by Core.

## Scope

Conceptual semantics only. No programming-language types, identifier formats (UUID, ULID, database IDs), serialization formats (JSON, protobuf), transport, schema or API.

## Decisions

### Identity primitives

An identity is a stable, unambiguous name for an entity inside a defined scope. It is never reused for a different entity within that scope.

| Identity | Names |
|---|---|
| **Principal Identity** | A principal that holds authority. In v1 there is one Primary Human Authority Principal per deployment; the model does not preclude more later. |
| **Agent Identity** | A specific Agent. |
| **Service Identity** | A specific platform service (for example Task Service, Capability Runtime). |
| **External System Identity** | A specific external system reached through an Adapter. |

### Canonical references

| Reference | Names |
|---|---|
| **Task Identity** | A Task, for its whole life, across executor changes and attempts. |
| **Execution Attempt Identity** | One Task Execution Attempt: a bounded period during which one Primary Task Executor actively works on a Task while the Task is RUNNING. Unambiguous together with its Task Identity; every Task Execution Attempt has its own distinct identity. |
| **Operation Identity** | One logical Operation: a logical Action intent within Task execution (for example a protected Action). Usable for deduplication, effect recording, audit linking, idempotency and reconciliation. May remain stable across Operation Attempts and across Task Execution Attempts (see below). |
| **Operation Attempt Identity** | One concrete try to execute a logical Operation. Every try has its own distinct identity, unambiguous together with its Operation Identity. |
| **Event Identity** | One Event. |
| **Correlation Identity** | A broader interaction, workflow or execution context (see below). |
| **Causation Identity** | The immediately preceding operation or Event (see below). |
| **Capability Reference** | A Capability definition (and its classification version where relevant). |
| **Resource Reference** | A resource an operation targets. |
| **Policy Reference** | A policy relied on as evidence. |
| **Approval Reference** | An approval relied on as evidence. |
| **Delegation Reference** | A delegation relied on as evidence. |
| **Environment Reference** | An environment such as Demo or Live; never inferred. |

Policy, Approval and Delegation References are context and evidence, never standing permission (Foundation).

### Canonical execution hierarchy

```
Task
└── Task Execution Attempt
    ├── Operation A
    │   ├── Operation Attempt 1
    │   └── Operation Attempt 2
    └── Operation B
        └── Operation Attempt 1
```

- **Task Execution Attempt** (short form: Execution Attempt): a bounded period during which one Primary Task Executor actively works on a Task while the Task is RUNNING.
- **Operation**: one logical Action intent within Task execution.
- **Operation Attempt**: one concrete try to execute that logical Operation.

A Task may have multiple sequential Task Execution Attempts, of which at most one is active at a time. A Task Execution Attempt may contain zero, one or many Operations, and an Operation may have multiple sequential Operation Attempts.

These are distinct concepts with distinct identities: **Task Identity**, **Execution Attempt Identity**, **Operation Identity** and **Operation Attempt Identity**. No identifier format (UUID, ULID or otherwise) is chosen.

### Retry inside the same Task Execution Attempt

An operation-level retry may remain inside the same Task Execution Attempt. Example: Task RUNNING → Execution Attempt E1 → Operation O1 → Operation Attempt OA1 fails transiently → a safe retry is allowed → Operation Attempt OA2 → the Task remains RUNNING and the Execution Attempt remains E1.

The retry carries the **same Execution Attempt Identity**, the **same Operation Identity** and a **new Operation Attempt Identity**. A low-level Operation retry does not require RUNNING → READY → RUNNING and does not create a new Task Execution Attempt.

### Retry across Task Execution Attempts

The Task round-trips through READY only when the **Task Execution Attempt itself ends** and later execution must restart — for example executor handoff, runtime interruption, the Task leaving RUNNING for WAITING or PAUSED, a recoverable Task-level attempt termination, or another condition that releases the Primary Task Executor. Later, READY → RUNNING assigns a Primary Task Executor and begins a **new Task Execution Attempt with a new Execution Attempt Identity**.

The same logical Operation **may retain the same Operation Identity** across different Task Execution Attempts when all of the following hold: the logical intent is unchanged; the target/resource is unchanged; the meaningful parameters are unchanged; the retry remains authorized; and the retry remains safe. Every concrete try still receives a **new Operation Attempt Identity**.

Example: Execution Attempt E1 → Operation O1 → Operation Attempt OA1 → an external condition requires WAITING → E1 ends → Task WAITING → the condition clears → READY → Execution Attempt E2 → the same Operation O1 if still semantically valid → Operation Attempt OA2.

Whether a retry is authorized and safe is determined under existing Foundation rules (retry policy applied by the Orchestration Service, the Capability's baseline repeatability/idempotency classification, and authority re-evaluation at the execution boundary). Core defines the hierarchy and identity semantics only.

This supports idempotency, deduplication, audit correlation and reconciliation.

### When a new Operation Identity is required

A new Operation Identity is required **only when the logical intended effect materially changes**, for example: a different target; materially changed parameters; a different intended side effect; or a new independent Action. Retrying the same logical Operation does not create a new Operation Identity.

### Unknown Outcome and identities

If an Operation Attempt produces an Unknown Outcome and harmful duplication is possible:

- another Operation Attempt is **not** created;
- a new Operation Identity is **not** created to bypass the problem;
- the Task moves RUNNING → WAITING with Wait Reason Outcome Reconciliation;
- the current Task Execution Attempt ends and the Primary Task Executor is released.

Only after Outcome Reconciliation determines a safe next action may execution continue.

### Correlation versus causation

- **Correlation Identity** groups related activity belonging to the same broader interaction, workflow or execution context.
- **Causation Identity** identifies the immediately preceding operation or Event that caused the current operation or Event.

They are not interchangeable. Example: User Goal → Task A → Event B → Task C. All may share one Correlation Identity, while Task C (or the Event that created it) points specifically to Event B as its causation.

### Contract envelope

The Core owns **envelope semantics**; individual domains own their **payload semantics**. A canonical envelope is capable of carrying:

- contract type
- contract version
- message/event/request identity
- timestamp
- actor identity
- initiating principal, where applicable
- Task identity, where applicable
- operation identity, where applicable
- correlation identity
- causation identity, where applicable
- environment
- payload, or a reference to domain-specific content

This is not a schema or serialization. The envelope never carries private chain-of-thought and does not blindly copy sensitive payloads (Foundation audit content rules).

### Contract versioning

- Core contracts are explicitly versioned.
- Frozen contract semantics are not silently changed.
- Additive, backward-compatible evolution is preferred where practical.
- Breaking changes require an explicit new contract version.
- Consumers must not infer semantics from unknown fields.
- No transport or serialization format is selected in Phase 1, and no version-numbering syntax is defined.

### Failure classification

The frozen Foundation classes are carried forward unchanged: **Transient Failure**, **Policy Failure**, **Unknown Outcome**, **Permanent Failure**. No new class is added.

Failure Classification describes **execution outcome semantics**. It is not a Task lifecycle state.

- A transient Operation Attempt failure may be retried inside the same Task Execution Attempt and leaves the Task RUNNING.
- A failure or interruption that ends a Task Execution Attempt may leave the Task non-terminal.
- A Permanent Failure may cause the Task to become FAILED once orchestration determines no valid recovery path exists.
- A Policy Failure is not retried blindly.
- An Unknown Outcome requires Outcome Reconciliation where harmful duplication is possible, and is neither a failure nor a success.

### Execution Result

An **Execution Result** is the known work/effect result of an Operation Attempt (and, in aggregate, of the Task Execution Attempt that contains it). It may indicate: success; a failure classification; an unknown outcome; produced references or artifacts; and external-effect status where applicable. It never contains private chain-of-thought. No schema is defined.

### Execution Result versus Attempt Termination

Execution Result and **Attempt Termination** are distinct. The Execution Result describes the known work/effect outcome. Attempt Termination describes **why a Task Execution Attempt stopped**, and a Task Execution Attempt may terminate without producing a success or failure business result. Conceptual termination reasons (not a frozen enum or schema): completed; waiting; paused; cancelled; handoff; runtime interruption; attempt failure. These reasons do not create Task states; see CORE-TASK-LIFECYCLE.md for how termination relates to Task transitions and executor release.

## Non-Goals

- Choosing identifier formats, serialization, transport, schema, language types or API shapes.
- Defining domain payload semantics.
- Adding failure classes or defining retry counts.
- Defining the audit record (owned by AUDIT-MODEL.md).

## Invariants

- Identity values are stable and unambiguous within their defined scope.
- Task Identity, Execution Attempt Identity, Operation Identity and Operation Attempt Identity are distinct; every Task Execution Attempt has its own Execution Attempt Identity and every Operation Attempt has its own Operation Attempt Identity.
- Operation Identity is stable across legitimate retries of the same logical Operation, inside one Task Execution Attempt or across several.
- An Operation retry inside a Task Execution Attempt neither creates a new Execution Attempt Identity nor requires RUNNING → READY → RUNNING.
- A new Operation Identity is required only when the logical intended effect materially changes, and is never used to bypass Outcome Reconciliation of an Unknown Outcome.
- An Operation Attempt with an Unknown Outcome and possible harmful duplication gets no further Operation Attempt until Outcome Reconciliation determines a safe next action.
- Execution Result and Attempt Termination are distinct concepts.
- Correlation and causation preserve their distinct semantics.
- Core contract versions are never silently reinterpreted.
- Unknown fields do not carry inferred semantics.
- Failure classification is not Task state.
- Results never contain private chain-of-thought.

## Risks / Failure Modes

- Correlation and causation conflated, breaking traceability.
- Envelope growth into a domain-specific dumping ground.
- Silent semantic drift under a stable-looking version.
- Consumers treating unknown fields as meaningful.
- Reusing Operation Identity across genuinely different operations, defeating deduplication.
- Minting a new Operation Identity for a retry of the same logical Operation, defeating idempotency and reconciliation.
- Conflating Operation Attempt with Task Execution Attempt, so operation-level retries churn the Task lifecycle or executor assignment.
- Reusing an Operation Identity across Task Execution Attempts after the intent, target or parameters have materially changed.

## Open Questions

None currently blocking RFC-0002 acceptance.

## Acceptance Criteria

- The architect confirms the identity and reference set, the four-level execution hierarchy, the retry-identity rules, the envelope capabilities and the versioning rules.
- No conflict with Foundation v1.0 is found in a full consistency read.
- RFC-0002 acceptance is recorded in `docs/decisions/`.
