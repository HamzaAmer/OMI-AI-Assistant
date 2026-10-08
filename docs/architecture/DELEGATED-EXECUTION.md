# Delegated Execution

Status: **FOUNDATION ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0001 on 2026-10-08; changes require a new RFC or an explicit superseding architecture decision — see ADR-0001)

## Purpose

Define how JARVIS lets an autonomous external engine act within bounded authority, using Gold Dash as the motivating case, without forcing the engine's internal activity into the Task abstraction and without assuming the engine can already honor lease semantics.

## Scope

Conceptual. No Trading Contract API, no heartbeat intervals, no trading limits, no lease implementation, no trading strategy.

## Decisions

### Gold Dash is autonomous

Gold Dash is an autonomous external specialized engine (classification: External Specialized Trading Engine). **Each Gold Dash trade is not modeled as a separate JARVIS Task** merely to fit the Task abstraction.

### Delegated Execution Session

A **Delegated Execution Session** is a controlled period during which an external autonomous engine is authorized to perform a bounded class of actions under an explicit policy envelope.

```
JARVIS
  → Delegated Authority
    → Trading Contract
      → Gold Dash Adapter
        → Gold Dash
```

The authority may be constrained by: environment, account, instruments, allowed action class, risk policy, time/expiry, operational state. No actual trading limits are defined here.

During a session, Gold Dash may independently generate multiple trades within its authorized envelope. Each may produce Events back to JARVIS. Conceptual examples (names not frozen): TradeOpened, TradeModified, TradeClosed, RiskLimitReached, EnginePaused, EngineFailure.

A JARVIS Task may manage or supervise the session. **Individual trades are not automatically JARVIS Tasks.** Engine Events follow the normal Event rules. Session start/stop/expiry is audited (AUDIT-MODEL.md).

### Control boundary

**The Adapter remains the official control boundary.** No hidden direct-control paths around the Adapter. The future Trading Contract must support conceptual control operations: status, start / enable delegated execution, pause, stop / halt, health. Exact API names are not frozen.

### Emergency control

No hidden bypass path is allowed. If an external system exposes an independent safe control mechanism, it may be modeled as a separate **Emergency Control Capability** reached via an explicit Emergency Adapter, separately authorized, policy-controlled, audited and subject to the PEP (CAPABILITY-EXECUTION-MODEL.md). No such interface is assumed or invented for Gold Dash. If none exists, JARVIS honestly reports loss of control.

Actions that pause, halt, revoke or disable delegated execution reduce risk and may be authorized by applicable emergency/safety policy as Safety-Reducing Emergency Actions, which may proceed under audit failure only within the narrow exception in AUDIT-MODEL.md (they pass the PEP, cannot broaden authority, and cannot start or widen delegated activity). Starting, enabling or broadening delegated execution is never covered by that exception and requires normal durable audit. Which specific Capabilities qualify is not classified here.

### Delegation chaining

Delegation chaining is denied by default in v1. A recipient of delegated authority (including a supervising Agent or the engine) does not gain the right to delegate it onward (POLICY-GOVERNANCE.md).

### Authority Lease

JARVIS cannot guarantee immediate control over an unavailable external system. An **Authority Lease** is a bounded delegation that is valid only while its conditions remain satisfied. Heartbeat intervals and implementation are not defined. For safety-critical delegated systems, future policy may require fail-closed behavior after lease expiry.

**An Authority Lease is a requirement for safe JARVIS delegated autonomy. It is not an assumption that Gold Dash already supports it.** Gold Dash remains frozen; JARVIS must not modify Gold Dash merely to satisfy this architecture phase.

Lease enforcement may eventually be provided by the integration boundary, an Adapter, an external supervisory mechanism, or native engine support. No implementation choice is approved.

**Gate:** before autonomous delegated execution is enabled for Gold Dash (or any integration), the integration must prove that the actual control boundary can enforce the required lease semantics. If it cannot reliably prevent NEW delegated actions after authority expiry/revocation, JARVIS must NOT enable autonomous delegated execution for that integration. It may still support observation, analysis, reporting and manually authorized operations, depending on future contracts.

Losing JARVIS connectivity must not silently create permanent unlimited authority.

### Lease expiry and existing exposure

Lease expiry or revocation raises two separate questions:

1. Can the external engine initiate NEW actions? **No.** New delegated protected actions must not begin.
2. What happens to ALREADY-EXISTING exposure/state (open trade, active external job, outstanding operation, partially completed workflow)?

The second is governed by an **Expiry Disposition Policy**: it determines how existing state is handled when delegated authority ends. Conceptual strategies include: continue only the minimum management necessary to reach a safe terminal state; freeze further modification; request human intervention; execute an explicitly authorized safe-exit action. These are examples only. This document does not choose a Gold Dash trading strategy and does not decide whether open trades close, hold, change stops or remain untouched; that is a later Trading Domain Contract decision.

**Expiry behavior for existing exposure must never be implicit.** It must be explicitly defined and authorized before delegated execution is enabled.

## Non-Goals

- Implementing or specifying the Gold Dash integration.
- Defining the Trading Contract's operations or message shapes.
- Defining risk limits, instruments, accounts or trading strategy.
- Modifying Gold Dash or requiring changes to it.
- Defining heartbeat or lease durations or the lease mechanism.
- Inventing an emergency interface for Gold Dash.

## Invariants

- Delegated authority is explicit, bounded and revocable.
- Delegated authority is environment-scoped; Demo delegation never transfers to Live.
- Delegated authority attaches to a Session, not permanently to the engine.
- The Adapter is the official control boundary; no hidden bypass exists.
- Emergency control exists only as an explicit governed Capability/Adapter path.
- Gold Dash remains frozen and external; it is not assumed to support Authority Lease.
- Autonomous delegated execution is blocked until lease enforcement is proven.
- Lease expiry or revocation prohibits new delegated actions.
- Existing exposure is governed separately by an explicit Expiry Disposition Policy.
- Loss of connectivity must not create permanent unlimited authority.
- Delegation chaining is denied by default.
- Revocation is prospective (EXECUTION-SEMANTICS.md); effects already occurred are recorded and may be compensated, not rolled back.

## Risks / Failure Modes

- No integration boundary can enforce lease semantics for a frozen engine; autonomous delegation stays disabled.
- The engine's own safeguards are the only effective control when JARVIS cannot reach it.
- Event loss or duplication causes JARVIS's view of engine state to diverge from truth; Outcome Reconciliation of what the engine actually did is required.
- An Expiry Disposition Policy chosen later is itself harmful (e.g. forced exit at a bad time, or freeze with unmanaged exposure).
- The Session abstraction is reused for engines that do not fit it.

## Open Questions

- None at Foundation level. Lease enforcement mechanism, Expiry Disposition Policy content and Trading Domain Contract are later decisions with defined gates above.

## Freeze Criteria

- Trading Contract and Adapter RFC written and reviewed.
- Lease enforcement proven at the control boundary for the target integration.
- Expiry Disposition Policy defined and authorized for the integration.
- Consistent with AUTHORITY-MODEL.md, EXECUTION-SEMANTICS.md, CAPABILITY-EXECUTION-MODEL.md and AUDIT-MODEL.md.
