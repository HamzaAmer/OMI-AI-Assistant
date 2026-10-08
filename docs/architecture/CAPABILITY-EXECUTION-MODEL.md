# Capability Execution Model

Status: **FOUNDATION ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0001 on 2026-10-08; changes require a new RFC or an explicit superseding architecture decision — see ADR-0001)

## Purpose

Define the Capability Runtime as the protected execution boundary, how Capabilities and actions are classified, and how emergency control is modeled without hidden bypass paths.

## Scope

Conceptual only. No APIs, programming interfaces, runtime technology or classification schema.

## Decisions

### Capability Runtime

The **Capability Runtime** is a **Trusted Execution Service** located in the **Execution Layer**. It is **not part of Core**. Core provides platform contracts and invariants that the Capability Runtime must obey. It is the primary execution boundary for controlled Capabilities and acts as the Policy Enforcement Point (PEP).

Conceptual protected execution path:

```
Requester
  → Capability Request
    → Capability Runtime
      → Policy Enforcement Point
        → authorized Capability execution
          → optional Adapter
            → External System
```

The Requester may be an Agent, Planner-controlled execution, a Workflow, Automation-triggered work, or a Trusted Platform Service. **No requester bypasses the Capability Runtime for protected side effects.**

The Capability Runtime conceptually provides:

- request validation
- operation identity handling
- authorization enforcement
- policy decision consumption
- approval/delegation verification
- execution boundary control
- effect/result recording hooks
- audit emission
- failure classification handoff

It is not responsible for reasoning.

### Audit in the protected execution contract

Audit is part of the protected execution contract (AUDIT-MODEL.md). Conceptually: Protected Action Request → Authorization / Policy Evaluation → Audit Intent Acceptance → Protected Execution → Outcome / Effect Recording → Audit Completion Evidence. For a normal protected action, if the Capability Runtime cannot establish the minimum required durable Audit Intent before the external side effect begins, the side effect MUST NOT begin; the outcome is DENY or PAUSE according to policy and Task semantics. This holds independently of PDP availability: valid authorization and required durable audit capability must both be satisfied. Neither implies the other. The one exception is a narrowly scoped Safety-Reducing Emergency Action (AUDIT-MODEL.md), which still passes the PEP and attempts durable fallback audit evidence where available.

If the external effect may have occurred but Audit Completion Evidence cannot be persisted, the Capability Runtime must not treat the operation as not having happened and must not blindly retry it; the operation requires Audit Reconciliation (missing durable evidence) and, if the external outcome is uncertain, also Outcome Reconciliation (what actually happened). Completing the audit evidence does not itself establish the external outcome.

### Fail-closed behavior

For a protected Action requiring a new policy decision, if the required PDP cannot provide a valid decision, the Action **must not be implicitly authorized**. The default outcome is **DENY or PAUSE**. No component may invent an ALLOW because the PDP is unavailable.

A protected Action MAY continue under an existing Delegated Authority / Authority Lease only when all hold:

- the delegation is still valid
- it has not expired
- it has not been revoked
- the requested action remains within its scope
- the PEP can independently verify these conditions

If the enforcement boundary cannot determine that the delegation remains valid, it fails closed. PDP unavailability does not automatically cancel every currently valid delegation, but it must never create new authority.

### Two-level classification

**Baseline Capability Classification.** Every Capability definition must eventually declare baseline safety/effect metadata. Conceptually this may include: whether it can create an external side effect; whether the effect may be significant; reversibility characteristics; repeatability/idempotency characteristics (including whether it is unsafe to repeat); whether it can affect protected resources; whether it requires elevated authorization; whether its operations require protected audit handling. The Capability owner/definition supplies the baseline. No schema is defined.

**Contextual Policy Classification.** The Policy Engine evaluates the actual request context and MAY make an operation more restrictive. Examples: a normally low-impact file modification becomes significant if the target is a production configuration; drafting an email differs from sending an external message; a Demo trading action differs from a Live trading action.

Contextual Policy Classification may also elevate audit requirements; runtime policy may require stronger audit evidence.

**Runtime policy may elevate restrictions above baseline. It must not silently weaken a Capability's declared minimum safety classification, including its mandatory baseline audit coverage.** Reducing a baseline requires an explicit, versioned architecture/security change, not ordinary runtime policy.

### Emergency control

**No hidden bypass path is allowed.** The architecture MAY support a separately modeled **Emergency Control Capability** when an external system exposes an independent safe control mechanism. It must be explicitly modeled, separately authorized, policy-controlled, audited, visible in architecture, subject to the PEP, and represented through an explicit Adapter/contract boundary.

```
Normal path:    Capability Runtime → Primary Adapter → External System
Emergency path: Capability Runtime → Emergency Control Capability
                  → Emergency Adapter → External System Emergency Interface
```

This applies only if such an interface actually exists. None is assumed for Gold Dash. If no sanctioned emergency control mechanism exists, JARVIS honestly reports loss of control rather than bypassing the architecture. Emergency-control attempts are audited (AUDIT-MODEL.md).

## Non-Goals

- Defining APIs, request/response shapes or runtime technology.
- Defining the baseline classification schema.
- Inventing an emergency interface for any external system.
- Making the Capability Runtime reason or plan.

## Invariants

- The Capability Runtime is in the Execution Layer, not Core.
- It is the protected execution boundary and PEP.
- No protected external side effect bypasses policy enforcement.
- Baseline classification exists independently of runtime context.
- Runtime policy may make execution more restrictive but may not silently weaken the minimum safety classification.
- PDP outage never creates new authority.
- A normal protected action does not begin its external side effect without durable Audit Intent; absence of audit capability yields DENY or PAUSE and never implicit authority.
- Runtime policy may not silently reduce mandatory baseline audit coverage.
- No hidden emergency bypass exists; emergency control is an explicit governed Capability/Adapter path.

## Risks / Failure Modes

- The Capability Runtime becomes a bottleneck or an unreviewed place for domain logic.
- Capability owners under-declare baseline metadata.
- The PEP's independent verification of a lease is weaker than assumed.
- An emergency path is itself misused or becomes a de facto bypass.
- Classification drift between baseline and contextual rules.
- Audit unavailability causes frequent PAUSE of protected work.
- The Safety-Reducing Emergency Action exception is used for non-emergency work.

## Open Questions

- None currently blocking Foundation approval. Metadata schema and verification mechanisms are Phase 1 design.

## Freeze Criteria

- Consistent with AUTHORITY-MODEL.md, EXECUTION-SEMANTICS.md, DELEGATED-EXECUTION.md and AUDIT-MODEL.md.
- At least one concrete Capability example classified at both levels in an RFC.
