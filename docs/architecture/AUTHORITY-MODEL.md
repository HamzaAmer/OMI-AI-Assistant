# Authority Model

Status: **FOUNDATION ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0001 on 2026-10-08; changes require a new RFC or an explicit superseding architecture decision — see ADR-0001)

## Purpose

Define how permission to act is represented, decided and enforced, on a deny-by-default basis.

## Scope

Conceptual authority rules. No policy language, storage, enforcement technology or risk-scoring algorithm is selected.

## Decisions

**Authority belongs to an action within a context, not permanently to an Agent.**

Conceptual permission structure:

```
WHO
  → MAY DO WHAT
    → USING WHICH CAPABILITY
      → ON WHICH RESOURCE
        → IN WHICH ENVIRONMENT
          → UNDER WHICH LIMITS
            → UNTIL WHEN
```

- Absent an explicit grant, an action is **denied**.
- The Primary Human Authority Principal is the root of all authority and owns policy authority (POLICY-GOVERNANCE.md). v1 assumes one such principal per deployment.

### Policy decision vs. policy enforcement

**Policy Decision Point (PDP)** determines one of: `ALLOW`, `DENY`, `REQUIRE_APPROVAL`. This conceptually belongs to the **Policy Engine** (a Trusted Platform Service).

**Policy Enforcement Point (PEP)** ensures the decision is actually enforced before a protected capability executes. The **Capability Runtime** (a Trusted Execution Service in the Execution Layer) acts as the PEP; see CAPABILITY-EXECUTION-MODEL.md. Core provides the authority enforcement hooks/contracts; no enforcement technology is chosen.

**No Agent, Planner, Workflow or Adapter may bypass the Policy Enforcement Point for protected actions.**

### Fail-closed behavior

For a protected Action requiring a new policy decision, if the required PDP cannot provide a valid decision, the Action MUST NOT be implicitly authorized. The default outcome is DENY or PAUSE. No component may invent an ALLOW because the PDP is unavailable.

A protected Action MAY continue under an existing Delegated Authority / Authority Lease only when the delegation is still valid, has not expired, has not been revoked, the requested action remains within its scope, and the PEP can independently verify those conditions. If the enforcement boundary cannot determine that the delegation remains valid, it fails closed.

PDP unavailable does not equal automatic cancellation of every currently valid delegation. But PDP unavailable must never create new authority.

### Authorization and auditability

For a normal protected action, **both** valid authorization and the required durable audit capability must be satisfied (AUDIT-MODEL.md). **Audit availability does not grant authority. Policy authority does not guarantee audit readiness.**

- Authorized + Auditable → may execute.
- Authorized + Not Auditable → pause / deny.
- Not Authorized + Auditable → deny.
- Not Authorized + Not Auditable → deny.

This applies independently of PDP availability, including to actions continuing under an existing Authority Lease. Absence of audit capability never implicitly authorizes execution. The deliberate exception is a narrowly defined Safety-Reducing Emergency Action under explicit emergency/safety policy; it still passes the PEP, cannot broaden authority and cannot start discretionary activity.

### Task authorization

A Task must NOT own unrestricted executable permissions. It may conceptually carry Authorization Context, Policy References, Approval References and Delegation References. These are **context and evidence, not permanent unrestricted permission.** Every protected Action is re-evaluated at the execution boundary.

Authority is also re-evaluated when:

- a waiting Task resumes
- execution context materially changes
- the environment changes
- resources change
- authority expires
- relevant policy changes

**Authorization of a Goal does not authorize every possible Action that could achieve the Goal.**

### Working definitions of action risk

These are working architectural terms, not a final risk engine.

**External Side Effect.** An action that changes state outside the reasoning component, or changes durable/shared JARVIS state in a meaningful way. Examples: sending a message, executing a trade, modifying a file, changing a calendar event, publishing content, changing a system setting.

**Significant Action.** An action whose failure, misuse or unintended execution could materially affect: money, external communication, durable user data, security, accounts, devices, public state, production systems, or important workflows.

**Irreversible Action.** An action for which JARVIS cannot reliably restore the previous state using a known controlled recovery mechanism. "An API has an undo button" does not automatically make an action architecturally reversible.

**Stronger Authority.** A more restrictive authorization requirement. It MAY involve: narrower scope, explicit user approval, shorter expiry, stronger identity verification, stricter limits, additional validation, enhanced audit, dual-condition policy. The approval UI and risk scoring are not designed yet.

### Classification of actions

Classification as external side effect, significant, irreversible or unsafe to repeat uses two levels (detail in CAPABILITY-EXECUTION-MODEL.md):

- **Baseline Capability Classification:** declared by the Capability definition/owner.
- **Contextual Policy Classification:** the Policy Engine evaluates the actual request context and may make the operation more restrictive, including by requiring stronger audit evidence.

**Runtime policy may elevate restrictions above baseline. It must not silently weaken a Capability's declared minimum safety classification, including mandatory baseline audit coverage.** Reducing a baseline requires an explicit, versioned architecture/security change.

### Policy authorship and delegation

The Primary Human Authority Principal owns policy authority. Agents may request authority and propose policy changes but cannot activate broader authority for themselves or other Agents. Delegation chaining is denied by default in v1. Policies defining emergency audit exceptions, Safety-Reducing Emergency Actions and acceptable audit fallback conditions are protected policy. See POLICY-GOVERNANCE.md.

### Revocation

Revocation is prospective and controlling; see EXECUTION-SEMANTICS.md. Delegated autonomy to external engines uses Authority Leases; see DELEGATED-EXECUTION.md.

### Memory access

Memory access is itself an authorized action: scoped per component and context. No Agent automatically sees all Memory, and memory writes may require governance. Task Context, Memory and Audit are distinct (AUDIT-MODEL.md); Audit-Derived Memory is a governed Memory projection and never the authoritative Audit record.

### Conceptual example: Gold Dash

Gold Dash may be allowed to execute trading only under a defined policy envelope, for example:

- Environment: Demo
- Instrument: XAUUSD
- Risk limits: explicitly defined (no values are defined here)
- Account: explicitly scoped

No actual trading limits are defined in this document. They must come from architecture or the user.

## Non-Goals

- Choosing an authentication or authorization technology.
- Defining a policy language or schema.
- Defining actual risk or trading limits.
- Defining a numeric risk score or the approval UI.

## Invariants

- Least privilege.
- Deny by default.
- Permissions are scoped.
- Sensitive authority can expire.
- Demo permissions never automatically transfer to Live/Production.
- Agents cannot grant themselves permissions.
- Agents cannot grant permissions to other Agents.
- Significant external actions must be audited.
- Irreversible actions require stronger authority.
- The user must be able to revoke authority.
- Goal authorization does NOT imply unrestricted action authorization.
- No Agent, Planner, Workflow or Adapter may bypass the PEP for protected actions.
- Tasks carry authorization context/evidence, never unrestricted permission.
- Protected Actions are re-evaluated at the execution boundary and on the re-evaluation triggers above.
- Intelligence may request actions; it may not directly perform privileged side effects.
- Authorization of a protected Action fails closed if no valid decision or verifiable authority exists.
- PDP unavailability never creates new authority and does not by itself invalidate an independently verifiable, still-valid Authority Lease.
- Runtime policy may elevate but not silently weaken baseline classification.
- For a normal protected action both valid authorization and required durable audit capability are needed; neither implies the other, and absence of audit capability never implies authority.
- Emergency audit exceptions are protected policy; broadening them requires explicit Primary Human Authority Principal authorization.

## Risks / Failure Modes

- Permission sprawl makes the model unreviewable.
- Approval fatigue leads the user to approve everything.
- The PDP becomes a single point of failure or, if bypassed, a silent allow-all.
- Environment (Demo/Live) is mislabeled or inferred rather than explicitly bound.
- Referenced approvals or delegations are treated as standing permission by implementers.
- The PEP cannot independently verify a lease, forcing PAUSE for valid delegated work.
- Audit unavailability pauses authorized work; the emergency exception is misapplied to non-emergency work.
- Baseline classifications are under-declared by Capability owners.
- The working definitions of "significant" are too broad or too narrow in practice.

## Open Questions

- None currently blocking Foundation approval.

## Freeze Criteria

- Working definitions validated against at least one concrete Capability example.
- Consistent with EXECUTION-SEMANTICS.md, DELEGATED-EXECUTION.md, TASK-OWNERSHIP.md, CAPABILITY-EXECUTION-MODEL.md and POLICY-GOVERNANCE.md.
