# Audit Model

Status: **FOUNDATION ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0001 on 2026-10-08; changes require a new RFC or an explicit superseding architecture decision — see ADR-0001)

## Purpose

Define the minimum architectural audit guarantee, the Audit Service, and the behavior of protected execution when audit capability is or is not available.

## Scope

Conceptual only. No storage schema, database, queue, file system, journal technology, API, implementation transaction, or cryptographic tamper-evidence design.

## Decisions

### Audit Service

The **Audit Service** is a **Trusted Platform Service**. It conceptually maintains durable security/operational evidence for important platform actions. **Audit History belongs to the Audit Service; it is not a Memory category.**

### Audit vs. logs, telemetry, Memory and Task Context

| Concept | What it is |
|---|---|
| **Audit** | Authoritative security/operational evidence. |
| **Application log** | Diagnostic implementation information. |
| **Telemetry** | Operational measurement / observability data. |
| **Memory** | Governed retained knowledge, context and state. |
| **Task Context** | Task-scoped working information. |

These may reference one another. They are not interchangeable. Loss of telemetry is not automatically loss of audit. The presence of application logs does not satisfy audit requirements. Semantic Memory must not become authoritative audit storage, and audit history is not an Agent's general semantic memory. Audit is also distinct from private reasoning and chain-of-thought, which are not recorded. A fact may exist in more than one only when governance explicitly requires it.

### Audit is part of the protected execution contract

For normal protected external side effects, auditability is not best-effort logging. A protected action must have sufficient durable audit capability available **before** the external side effect begins. Conceptual flow (not an implementation transaction):

```
Protected Action Request
  → Authorization / Policy Evaluation
    → Audit Intent Acceptance
      → Protected Execution
        → Outcome / Effect Recording
          → Audit Completion Evidence
```

JARVIS must be able to establish durable audit evidence for protected execution.

**Audit Intent** is durable evidence created before a protected external side effect begins, recording that a specific authorized operation is about to be attempted. Conceptually it identifies: actor, initiating principal, operation identity, Task/correlation context when applicable, Capability/action, target/resource, authorization basis, policy decision, environment, and intended execution. It does not prove the side effect occurred; it proves JARVIS authorized and attempted to begin a controlled operation.

**Audit Completion Evidence** is durable evidence written after execution reaches a known outcome, or after the platform determines the outcome is UNKNOWN. It may record: success, failure, denied execution, partial result, unknown outcome, external effect status, an Audit and/or Outcome Reconciliation requirement. It references the operation identity and, where applicable, the Audit Intent.

### Normal protected actions: audit fails closed

If JARVIS cannot establish the minimum required durable Audit Intent before the protected side effect begins, **the external side effect MUST NOT begin**. The outcome is DENY or PAUSE according to policy and Task semantics. The system must not silently downgrade to unaudited execution. This applies independently of PDP availability.

**Audit availability does not grant authority. Policy authority does not guarantee audit readiness.** For a normal protected action both must hold:

| Authorization | Auditable | Result |
|---|---|---|
| Authorized | Auditable | may execute |
| Authorized | Not auditable | pause / deny |
| Not authorized | Auditable | deny |
| Not authorized | Not auditable | deny |

Absence of audit capability never implicitly authorizes execution.

### Approved Durable Audit Buffer

An **Approved Durable Audit Buffer** may later be supported: a trusted durable mechanism capable of accepting minimum audit evidence when the primary Audit Service destination is temporarily unavailable, with later Audit Reconciliation into authoritative audit history. It is a concept only; no technology is chosen. If one exists it must be explicitly trusted, durable, preserve operation identity, preserve ordering/causation evidence where required, prevent silent evidence loss, support Audit Reconciliation, and remain under platform governance. **A volatile in-memory log is not sufficient** to satisfy durable audit requirements.

### Safety-Reducing Emergency Action exception

Audit infrastructure failure must not automatically prevent JARVIS from reducing immediate risk. A **Safety-Reducing Emergency Action** is a narrowly scoped action whose primary purpose is to reduce, stop or contain an already-existing hazardous or unauthorized operating condition. Conceptual examples (not Capability classifications): pause, halt, revoke, disable delegated execution, activate a kill control.

It MAY proceed when the primary Audit Service is unavailable ONLY when:

- it is already authorized by applicable emergency/safety policy,
- it cannot broaden authority,
- it cannot initiate new discretionary activity,
- its purpose is risk reduction or containment,
- execution still passes the Policy Enforcement Point, and
- the system attempts to create durable fallback audit evidence where available.

**The audit system must never become the reason JARVIS is unable to revoke authority or stop dangerous autonomous activity.**

**Total audit persistence failure.** If both the primary Audit Service and every Approved Durable Audit Buffer are unavailable, a Safety-Reducing Emergency Action MAY still proceed only if existing policy explicitly authorizes execution under that failure condition. The exception is narrow and may NEVER be used for: starting new autonomous work, increasing authority, executing discretionary financial actions, sending ordinary external communications, broadening delegated execution, ordinary production mutation, or convenience operations.

### Audit Gap Incident

When emergency execution occurs without durable audit persistence, JARVIS must create an **Audit Gap Incident** as soon as durable audit capability becomes available. It is a security/operational condition indicating that an action was permitted under an explicitly authorized emergency exception while normal durable audit persistence was unavailable. It must be explicitly visible, resolved through Audit Reconciliation when audit capability returns, linked to available operation/context evidence, treated as exceptional, and never silently ignored. It is not normal behavior and is not equivalent to successful audit recording. No incident-management subsystem is designed here.

### Audit failure after effect execution

Suppose Audit Intent was durably accepted, external execution began, the side effect may have occurred, and Audit Completion Evidence cannot immediately be persisted. The system must not pretend the operation never happened. It preserves the operation as requiring **Audit Reconciliation** and, if the external outcome is uncertain, also **Outcome Reconciliation**. Both are specialized forms of the umbrella concept Reconciliation (defined in EXECUTION-SEMANTICS.md and GLOSSARY.md). They are separate concerns:

- **Audit Reconciliation** answers: what authoritative execution evidence is missing or incomplete? It restores, completes or correlates the durable audit trail.
- **Outcome Reconciliation** answers: what actually happened in the external system?

An operation may require neither, only one, or both. If the external outcome is known (for example, a known success) but completion evidence is missing, only Audit Reconciliation is required. If the outcome is uncertain, Outcome Reconciliation is required, and if the audit trail is also incomplete, both are. Completing an audit record does not prove an external outcome unless that outcome was independently established.

The original protected action must not be blindly retried merely because completion audit evidence failed (EXECUTION-SEMANTICS.md).

### Audit-Derived Memory

Governed information derived from audit evidence MAY later be projected into Memory. **Audit-Derived Memory** is a governed Memory entry derived from Audit evidence for future reasoning or user context. It is optional; it retains provenance to its Audit source; it is not the authoritative Audit record; deleting or changing the Memory projection does not rewrite Audit history; Agents must not treat it as a substitute for authoritative Audit evidence; and its creation remains subject to Memory governance. Example: Audit records that a Task completed at a specific time; Memory may retain that a recurring workflow has historically succeeded. The mechanism is not implemented or designed here.

### Minimum audit coverage

At minimum, audit MUST cover:

- protected external actions (Audit Intent and Audit Completion Evidence)
- policy decisions affecting protected actions
- approvals
- authority grants
- authority revocations
- delegated execution session start/stop/expiry
- material policy changes
- primary executor changes
- important Task lifecycle transitions
- safety-control activation
- significant Memory governance actions
- emergency-control attempts
- Outcome Reconciliation decisions
- Audit Gap Incidents and Audit Reconciliation outcomes

### Minimum conceptual Audit Record fields

An **Audit Record** conceptually includes:

- audit record identity
- timestamp
- actor identity
- initiating principal, if different
- Task identity, where applicable
- operation identity, where applicable
- correlation identity
- causation identity, where applicable
- Capability/action type
- target/resource reference
- environment
- policy decision
- authorization/approval/delegation reference
- execution outcome
- external effect status
- failure classification, where applicable

Audit Intent and Audit Completion Evidence are kinds of audit evidence. This list is not a storage schema.

### Content rules

- Private chain-of-thought is not recorded.
- Sensitive payloads are not blindly copied into audit records. Records capture evidence and references, not unnecessary secrets.
- Audit history is logically append-oriented from the application perspective. Corrections create new audit evidence; historical security evidence is not silently rewritten.
- Cryptographic tamper-evidence is not designed yet.

## Non-Goals

- Defining a record schema, storage, retention, buffer technology or tamper-evidence.
- Replacing logs or telemetry.
- Providing semantic recall to Agents.
- Designing an incident-management subsystem.
- Classifying specific future Capabilities as Safety-Reducing Emergency Actions.

## Invariants

- Audit is separate from application logs, telemetry, Memory and Task Context.
- Audit History belongs to the Audit Service and is not a Memory category.
- A normal protected action does not begin its external side effect without durable Audit Intent; otherwise DENY or PAUSE.
- No audit capability does not produce implicit authority to execute; audit availability does not grant authority; both authorization and required auditability are needed.
- A volatile in-memory log does not satisfy durable audit requirements.
- The only exception is a narrowly defined Safety-Reducing Emergency Action under explicit policy, and it follows an Audit Gap Incident rule when no durable audit persistence exists.
- An operation with accepted Audit Intent and unrecorded completion is never treated as not having happened; it requires Audit Reconciliation (and Outcome Reconciliation if uncertain), and is not blindly retried.
- Audit records hold evidence and references, not private reasoning or blindly copied secrets.
- Audit history is append-oriented; corrections add evidence.
- Audit-Derived Memory is never the authoritative Audit record.

## Risks / Failure Modes

- Audit becomes a bottleneck or single point of failure for protected actions, causing frequent PAUSE.
- The Safety-Reducing Emergency Action exception is stretched to cover discretionary actions.
- An Audit Gap Incident is never created or never resolved through Audit Reconciliation.
- Completing an audit record is mistaken for proof of the external outcome.
- Over-collection of sensitive payloads into audit.
- Under-coverage as new Capabilities appear.
- Audit-Derived Memory is mistaken for authoritative evidence.
- An Approved Durable Audit Buffer is treated as trusted without governance, or diverges from authoritative history.

## Open Questions

- None currently blocking Foundation approval.

## Freeze Criteria

- Consistent with CAPABILITY-EXECUTION-MODEL.md, POLICY-GOVERNANCE.md, TASK-MODEL.md, EXECUTION-SEMANTICS.md, AUTHORITY-MODEL.md and GLOSSARY.md.
- Coverage list reviewed against each Security Invariant in RFC-0001.
