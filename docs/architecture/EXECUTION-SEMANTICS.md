# Execution Semantics

Status: **FOUNDATION ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0001 on 2026-10-08; changes require a new RFC or an explicit superseding architecture decision — see ADR-0001)

## Purpose

Define architectural semantics for authority revocation, delivery, retries, duplication and recovery.

## Scope

Conceptual rules. No queue, persistence or retry-library choice, and no retry counts.

## Decisions

### Authority revocation

**Revocation is prospective and controlling.** Once authority is revoked:

- no new protected Action may begin under that authority
- waiting Tasks do not inherit old authority when they resume
- queued actions must be re-authorized before execution
- a running process must stop at the earliest safe control boundary when its authority is no longer valid

JARVIS does **not** claim that every already-started external operation can be undone. If an external side effect has already occurred, JARVIS records the outcome and may perform a separate **compensating action** if one exists and is authorized.

**Compensation is not rollback.** A compensating action is a new action with its own authorization, side effects and audit trail.

Revocation of a delegated Authority Lease prohibits NEW delegated actions. Handling of already-existing external exposure is governed separately by an Expiry Disposition Policy that must be explicit (DELEGATED-EXECUTION.md).

### Policy decision unavailability

If a protected Action requires a new policy decision and the PDP cannot provide a valid one, the Action is not implicitly authorized; the outcome is DENY or PAUSE. This is a policy-class outcome, not a transient failure to be blindly retried: the Action may be re-attempted only by obtaining a valid decision. An action may continue under an existing still-valid, unexpired, unrevoked, in-scope Authority Lease only if the PEP can independently verify those conditions; otherwise it fails closed. PDP unavailability never creates new authority (AUTHORITY-MODEL.md, CAPABILITY-EXECUTION-MODEL.md).

### Audit unavailability and audit failure

For a normal protected Action, if the minimum required durable Audit Intent cannot be established before the external side effect begins, the side effect does not begin; the outcome is DENY or PAUSE according to policy and Task semantics. This is independent of PDP availability and is not a transient failure to be silently worked around by unaudited execution. Absence of audit capability never implicitly authorizes execution. The narrow exception for Safety-Reducing Emergency Actions, and the Audit Gap Incident that follows emergency execution without durable audit persistence, are defined in AUDIT-MODEL.md.

If Audit Intent was durably accepted, execution began and the effect may have occurred, but Audit Completion Evidence cannot be persisted, the operation is preserved as requiring **Audit Reconciliation** (what durable execution evidence is missing?) and, if the external outcome is uncertain, **Outcome Reconciliation** (what actually happened in the external system?). The original protected action is not blindly retried merely because completion audit evidence failed.

### Reconciliation

**Reconciliation** is the umbrella concept: a controlled process used to resolve incomplete, uncertain, divergent or missing authoritative state or evidence after execution, delivery, persistence or external-system uncertainty. Foundation defines two specialized forms:

- **Outcome Reconciliation** determines what actually happened in an external or execution system when JARVIS cannot reliably determine the result of an attempted operation ("What actually happened?"). It may be required before a potentially harmful retry.
- **Audit Reconciliation** restores, completes or correlates missing durable audit evidence for an operation whose audit trail is incomplete ("What authoritative execution evidence is missing or incomplete?"). It does not determine the external business outcome unless that information is needed as evidence and is independently established.

They are separate concerns. An operation may require neither, only Outcome Reconciliation, only Audit Reconciliation, or both. Example: an external action with a known successful outcome but missing completion audit evidence requires Audit Reconciliation, not necessarily Outcome Reconciliation. Example: an action times out and it is not known whether the side effect occurred requires Outcome Reconciliation, and if its audit trail is also incomplete, both. Completing an audit record does not prove an external outcome unless that outcome was independently established. No further reconciliation types are defined at Foundation level.

### Delivery and recovery

**JARVIS must NOT claim universal "exactly once" execution.** For distributed or event-driven processing, the architecture assumes duplication, retry and uncertain outcomes can occur.

Future implementations must therefore support these concepts:

- stable operation identity
- event identity
- deduplication
- idempotency where possible
- effect recording
- Outcome Reconciliation after Unknown outcomes
- Audit Reconciliation after missing audit evidence

For external actions that cannot be safely repeated, the system must not blindly retry. The outcome may need Outcome Reconciliation before another attempt. Examples: a financial action, a trade submission, an external message send, a destructive system operation.

### Failure classes

| Class | Meaning | Retry stance |
|---|---|---|
| **Transient failure** | Failure expected to clear without change. | May be retryable. |
| **Policy failure** | Action denied or authority absent, expired or revoked. | Must not be blindly retried. |
| **Unknown outcome** | It is not known whether the effect occurred. | Requires Outcome Reconciliation before repetition if duplication could be harmful. |
| **Permanent failure** | Cause will not clear. | Retrying without a material change is not useful. |

Retry counts, backoff and timeouts are not frozen.

### Relation to Tasks

Recovery after Agent crash, restart or replacement (see TASK-OWNERSHIP.md) follows these semantics: a resumed Task re-evaluates authority and performs Outcome Reconciliation of uncertain effects before repeating them.

## Non-Goals

- Choosing a queue, log or persistence implementation.
- Freezing retry counts, backoff, timeouts or deduplication windows.
- Guaranteeing rollback of external effects.
- Defining the effect record schema.

## Invariants

- No universal exactly-once claim.
- Revoked authority is never inherited by resumed or queued work.
- Protected Actions are re-authorized at the execution boundary (AUTHORITY-MODEL.md).
- An Unknown outcome is not treated as a failure or as a success.
- Policy failures are not retried without a change in policy, authority or context.
- Effects of protected Actions are recorded.
- Outcome Reconciliation decisions are auditable (AUDIT-MODEL.md).
- Audit Reconciliation does not by itself establish an external outcome, and Outcome Reconciliation does not by itself complete audit evidence.
- PDP unavailability never creates authority.
- Audit unavailability never creates authority; a normal protected action without durable Audit Intent does not begin.
- Missing completion audit evidence is never treated as non-occurrence and never by itself justifies a retry.

## Risks / Failure Modes

- Revocation reaches a long uninterruptible external operation late.
- Outcome Reconciliation depends on an external system that cannot report truth (e.g. unavailable).
- Idempotency is assumed where the external system does not support it.
- "Earliest safe control boundary" is too coarse to be useful for some Capabilities.
- Compensation is unavailable or itself risky.

## Open Questions

- None currently blocking Foundation approval. The definition of "earliest safe control boundary" per Capability is Phase 1 Capability-contract design.

## Freeze Criteria

- Terms consistent with AUTHORITY-MODEL.md, TASK-OWNERSHIP.md and DELEGATED-EXECUTION.md.
- Each failure class has worked examples in an RFC.
- Capability contract expectations (identity, idempotency, control boundaries) agreed in a later RFC.
