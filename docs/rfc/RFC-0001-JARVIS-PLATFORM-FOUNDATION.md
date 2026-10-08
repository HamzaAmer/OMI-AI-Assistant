# RFC-0001: JARVIS Platform Foundation

Status: **ACCEPTED — FROZEN**

## Acceptance

- **Foundation version:** 1.0
- **Acceptance date:** 2026-10-08
- **Status:** FROZEN
- **Scope:** JARVIS Foundation Architecture (this RFC, the Vision, and the documents in `docs/architecture/`)
- **Decision record:** `docs/decisions/ADR-0001-FOUNDATION-ARCHITECTURE-FREEZE.md`; accepted file hashes: `docs/decisions/FOUNDATION-v1.0-MANIFEST.md`.
- **Change rule:** future changes to frozen Foundation decisions require a new RFC or an explicit superseding architecture decision. Implementation must conform to the frozen baseline and may not silently change it. Implementation details not defined by Foundation remain open for later RFCs.
- **Freeze Criteria sections:** the "Freeze Criteria" sections in this RFC and in the individual documents are retained as the historical record of the review. Items that call for worked examples or integration-specific proof (for example a concrete Capability classification, a proven lease enforcement mechanism, or a defined Expiry Disposition Policy) are carried forward as entry gates for the later RFCs that introduce them; they do not reopen the Foundation.

## Overview

This RFC consolidates the Foundation Architecture. Where it summarizes, the linked architecture documents in `docs/architecture/` are the detailed source; terminology follows `GLOSSARY.md`.

## 1. Summary

JARVIS is a Personal Intelligence and Agent Operating Platform. It coordinates goals, tasks, events, memory, specialized agents, capabilities, external systems, policies and automation, under the ultimate authority of the user. The Core is a small trusted kernel; intelligence lives outside it and is replaceable; every meaningful external side effect crosses a policy-enforced execution boundary (the Capability Runtime).

## 2. Motivation

A single monolithic agent concentrates intelligence, authority and state, making it hard to trust, replace or audit. A platform that owns orchestration, authority and Tasks while treating specialized intelligence as replaceable components scales in understandability and safety. An existing external trading engine (Gold Dash) must be integrated without being absorbed into, or distorting, the platform.

## 3. Goals

- Adding a new Agent does not require modifying Core.
- Replacing an Agent does not destroy the Task it was working on.
- External systems connect only through contracts/adapters.
- Important actions are traceable.
- JARVIS remains understandable as it scales.

## 4. Non-Goals

- Not a chatbot or LLM wrapper; not a Super Agent; not a trading application.
- No autonomous self-modification.
- No technology selection (languages, frameworks, databases, brokers, orchestration products, AI frameworks, LLM providers, embedding systems, cloud).
- No multi-user account management in v1.
- No implementation in this RFC.

## 5. Platform Boundaries

See SYSTEM-BOUNDARIES.md and PLATFORM-LAYERS.md. Five conceptual layers:

- **Core / Kernel:** canonical invariants, canonical Task semantics, identity primitives, authority hooks/contracts, safety/control primitives.
- **Trusted Platform Services:** Task Service, Policy Engine, Orchestration Service, Memory Service, Audit Service, Scheduler, Runtime Supervisor.
- **Infrastructure Services:** Event Bus, telemetry, persistence infrastructure, indexing/search infrastructure, notification infrastructure.
- **Intelligence Layer:** Planner, Agents, Reasoners.
- **Execution Layer:** Capability Runtime (Trusted Execution Service), Capabilities, Workflows where they execute effects, Adapters, External Systems.

Core contains no domain expertise. v1 has one Primary Human Authority Principal per deployment.

## 6. Component Model

See COMPONENT-TAXONOMY.md. Preference order: Function → Capability → Workflow → Agent (least intelligent sufficient mechanism). UNDERSTAND, DECIDE, ACT and LEARN are platform-level outcomes fulfilled by combinations of components; the Core is not the brain. JARVIS is intelligent as a system; the Core does not need to be intelligent. Planner ≠ Orchestrator; the Orchestrator is the Orchestration Service and stays deterministic where possible.

## 7. Authority Model

See AUTHORITY-MODEL.md, CAPABILITY-EXECUTION-MODEL.md and POLICY-GOVERNANCE.md.

- Deny by default; authority belongs to an action in a context.
- The Policy Engine is the PDP (ALLOW / DENY / REQUIRE_APPROVAL). The Capability Runtime is the PEP. No requester bypasses it for protected side effects.
- **Fail-closed:** if a needed PDP decision is unavailable, the action is not implicitly authorized (DENY or PAUSE). An action may continue under an existing Authority Lease only if the lease is valid, unexpired, unrevoked, in scope, and independently verifiable by the PEP. PDP outage never creates new authority.
- **Two-level classification:** Capabilities declare a Baseline Capability Classification; the Policy Engine applies a Contextual Policy Classification that may only elevate restrictions. Reducing a baseline requires an explicit, versioned architecture/security change.
- **Policy authorship:** the Primary Human Authority Principal owns policy authority. Agents may request and propose but cannot activate broader authority. Broadening changes need explicit authorization; reducing changes may be automatic only if an existing higher-level policy permits.
- **Delegation chaining** is denied by default in v1.
- **Audit and authority:** for a normal protected action, valid authorization and required durable audit capability are both necessary; neither implies the other (AUDIT-MODEL.md). Capability baseline declarations must eventually state whether operations require protected audit handling; runtime policy may require stronger audit evidence but must not silently reduce mandatory baseline audit coverage. Policies defining emergency audit exceptions and Safety-Reducing Emergency Actions are protected policy: Agents may propose but not activate broader exceptions, and broadening requires explicit Primary Human Authority Principal authorization.
- Working definitions: External Side Effect, Significant Action, Irreversible Action, Stronger Authority. Goal authorization does not authorize every Action that could achieve the Goal.

## 8. Task Ownership

See TASK-MODEL.md and TASK-OWNERSHIP.md.

- The platform owns Tasks; Agents execute them. Core defines canonical Task semantics but does not persist Task records. The **Task Service** is the system of record. The Orchestration Service coordinates but does not own Task records.
- **A Task has at most one Primary Task Executor at a time.** Parallel work uses child Tasks, Workflow branches or dependent Tasks. Executor replacement is an explicit handoff.
- Tasks carry authorization context and references as evidence, never unrestricted permission; protected Actions are re-evaluated at the execution boundary, including on resume.

## 9. Event Model

An Event does not automatically become a Task. By policy it may be ignored, stored, aggregated, notified, used to resume a Task, or converted into a Task. The Event Bus is transport, not intelligence.

## 10. Automation Model

See AUTOMATION-MODEL.md. An Automation is a persistent trigger + policy + target; it is not automatically a Task. Outcomes: ignore, notify, resume Task, create Task, invoke Workflow. Monitoring rules are normally Automations, not Agents.

## 11. Memory Principles

Memory is a Platform Service (Memory Service), not an Agent, and is not synonymous with a vector database. Possible categories: Working, Episodic, Semantic, Procedural, User Profile, Agent State. Access is scoped; no Agent sees all Memory automatically; writes may require governance. **Task Context, Memory and Audit are distinct:** Task Context is task-scoped working information; Memory is governed retained knowledge; Audit is evidence (AUDIT-MODEL.md). Audit History belongs to the Audit Service and is not a Memory category. Task Context is not automatically promoted to Memory; Memory is not authoritative Audit storage; Audit is not general semantic memory. **Audit-Derived Memory** — a governed, optional Memory entry derived from Audit evidence — keeps provenance to its Audit source, is not the authoritative Audit record, does not rewrite Audit when changed or deleted, must not be treated by Agents as a substitute for Audit evidence, and is subject to Memory governance. Private chain-of-thought is not stored; explainability relies on structured decision evidence. No storage technology is chosen.

## 12. Delegated External Execution

See DELEGATED-EXECUTION.md. An autonomous external engine acts within a Delegated Execution Session under an explicit policy envelope, reached via Delegated Authority → Trading Contract → Adapter → engine. Individual external trades are not automatically Tasks; the engine emits Events.

- An Authority Lease is a requirement for safe delegated autonomy, not an assumption that the engine supports it.
- **Gate:** autonomous delegated execution is not enabled for an integration until the control boundary is proven able to prevent NEW delegated actions after expiry/revocation; otherwise only observation, analysis, reporting and manually authorized operations are possible.
- Lease expiry prohibits new delegated actions. Existing exposure is governed by an explicit **Expiry Disposition Policy**, never implicit, defined and authorized before delegated execution is enabled. No trading strategy is chosen here.

## 13. Failure / Recovery Principles

See EXECUTION-SEMANTICS.md. Revocation is prospective and controlling; compensation is not rollback. No universal exactly-once claim. Support stable operation identity, event identity, deduplication, idempotency where possible, effect recording and Reconciliation. **Reconciliation** is the umbrella concept: a controlled process to resolve incomplete, uncertain, divergent or missing authoritative state or evidence. Foundation defines two forms: **Outcome Reconciliation** (what actually happened in an external or execution system) and **Audit Reconciliation** (what authoritative audit evidence is missing or incomplete). An operation may need neither, either or both; Audit Reconciliation alone does not establish an external outcome. Failure classes: transient, policy, unknown outcome, permanent; an Unknown outcome may require Outcome Reconciliation before harmful repetition. No blind retry of unsafe actions. PDP unavailability yields DENY or PAUSE, not a blind retry. Audit unavailability for a normal protected action likewise yields DENY or PAUSE. If Audit Intent was accepted and the effect may have occurred but Audit Completion Evidence cannot be persisted, the operation requires Audit Reconciliation (missing durable evidence) and, if the external outcome is uncertain, also Outcome Reconciliation (what happened externally); it is not treated as not having happened and is not blindly retried.

### Audit principles

See AUDIT-MODEL.md. Audit is part of the protected execution contract: Protected Action Request → Authorization / Policy Evaluation → Audit Intent Acceptance → Protected Execution → Outcome / Effect Recording → Audit Completion Evidence (conceptual, not an implementation transaction). Audit Intent is durable evidence that an authorized operation is about to be attempted; Audit Completion Evidence records a known or UNKNOWN outcome. An Approved Durable Audit Buffer may later accept minimum evidence when the primary Audit Service is unavailable and must be trusted, durable, identity-preserving, supportive of Audit Reconciliation and governed; no technology is chosen. Emergency execution without durable audit persistence creates an Audit Gap Incident when audit capability returns.

## 14. Gold Dash Boundary

Gold Dash is an External Specialized Trading Engine, completed and architecturally frozen, running on Demo. It is not copied, imported or modified, and JARVIS must not modify it to satisfy this architecture phase. The Adapter is the official control boundary. There is no hidden bypass; an **Emergency Control Capability** may exist only as an explicit, governed, audited path through an Emergency Adapter if the engine actually exposes an independent safe control mechanism, and none is assumed. If none exists, JARVIS reports loss of control honestly. Control operations conceptually include status, start/enable, pause, stop/halt, health; names are not frozen.

## 15. Security Invariants

- Least privilege; deny by default; scoped, expiring sensitive authority.
- Demo permissions never transfer to Live/Production.
- Agents cannot grant permissions to themselves or other Agents; Agents cannot activate broader authority.
- Delegation chaining is denied by default.
- Intelligence may request actions; it may not bypass execution policy to directly perform privileged side effects.
- No Agent, Planner, Workflow or Adapter bypasses the Policy Enforcement Point for protected actions.
- Protected-action authorization fails closed when no valid decision or verifiable authority exists; PDP outage never creates authority.
- Runtime policy may elevate restrictions but not silently weaken baseline classification.
- Significant external actions are audited; irreversible actions require stronger authority; material policy changes and authority grants/revocations are audited.
- A normal protected action does not begin its external side effect without durable Audit Intent (DENY or PAUSE otherwise). No audit capability never implies authority; audit availability does not grant authority; both valid authorization and required auditability are needed, independently of PDP availability.
- A volatile in-memory log does not satisfy durable audit requirements.
- The only audit exception is a narrowly scoped Safety-Reducing Emergency Action under explicit policy that passes the PEP, cannot broaden authority or start discretionary activity; total audit persistence failure requires explicit policy and produces an Audit Gap Incident.
- Emergency audit exceptions are protected policy; broadening them requires explicit Primary Human Authority Principal authorization.
- Audit is distinct from application logs, telemetry, Memory and Task Context; Audit History is not a Memory category.
- The user can revoke authority; revocation is prospective and controlling.
- Tasks never own unrestricted permission; authority is re-evaluated on resume and material change.
- Memory access is scoped; no automatic access to all Memory.
- No hidden direct-control or emergency bypass paths around Adapters and the Capability Runtime.
- Autonomous delegated execution is blocked until lease enforcement is proven.

## 16. Risks

- Core creep; trusted services becoming a second Core.
- Over-use of agents where deterministic logic suffices.
- Task Service as a bottleneck or single point of failure; shadow Task state in the Orchestration Service.
- PEP may be unable to independently verify a lease, forcing PAUSE.
- Frozen external engine may never support lease enforcement, leaving autonomous delegation disabled.
- Unknown outcomes and duplicate delivery producing duplicate external effects.
- Under-declared baseline classifications; approval fatigue; permission sprawl.
- Audit becoming a bottleneck or single point of failure for protected actions (frequent PAUSE).
- The Safety-Reducing Emergency Action exception being stretched to non-emergency work.
- Audit Gap Incidents never created or never resolved through Audit Reconciliation; an Approved Durable Audit Buffer diverging from authoritative history.
- Audit-Derived Memory mistaken for authoritative evidence.
- Glossary/document drift.

## 17. Alternatives Rejected

- **A single Super Agent as the platform:** rejected; concentrates authority and prevents replacement.
- **Core as the "brain" performing UNDERSTAND/DECIDE:** rejected.
- **Core or the Orchestration Service as the Task record store:** rejected; the Task Service is the system of record.
- **Multiple concurrent primary executors per Task:** rejected; parallelism uses child Tasks or branches.
- **Modeling every Gold Dash trade as a Task:** rejected; distorts the abstraction and floods the Task model.
- **Tasks holding standing permissions:** rejected; authority is re-evaluated at the execution boundary.
- **Runtime policy that can weaken a Capability's baseline classification:** rejected.
- **A hidden emergency control path:** rejected.
- **Implicit lease-expiry behavior for open exposure:** rejected.
- **Claiming universal exactly-once execution:** rejected.
- **Treating Memory as a vector database, an Agent, or an audit store:** rejected.
- **Best-effort audit logging for protected actions, or silent downgrade to unaudited execution:** rejected; auditability is part of the protected execution contract.
- **Audit History as a Memory category:** rejected; it belongs to the Audit Service (Audit-Derived Memory is a governed projection only).
- **Letting audit failure block risk-reducing emergency actions:** rejected; a narrow Safety-Reducing Emergency Action exception exists.
- **Retrying a protected action merely because completion audit evidence failed:** rejected.
- **Starting with multi-user account management or general delegation chaining:** deferred; not precluded.

## 18. Open Questions

None currently blocking Foundation approval.

Resolved items are not retained here. Implementation-level questions belong to later RFCs and do not block RFC-0001: lease enforcement mechanism, Expiry Disposition Policy content, Trading Domain Contract, Capability metadata schema, executor handoff mechanism, minimum lifecycle conditions, ownership of Automation definitions, Approved Durable Audit Buffer design and placement, audit record schema, Audit-Derived Memory mechanism.

## 19. Freeze Criteria

- All architecture documents pass a full consistency read from disk with no unresolved contradictions.
- No unresolved Foundation-level architecture questions remain (§18); implementation-level questions are deferred to later RFCs.
- The audit decisions (Audit Intent, audit fail-closed, Safety-Reducing Emergency Action exception, Audit Gap Incident, Outcome Reconciliation and Audit Reconciliation under the umbrella concept Reconciliation) are accepted by the architect.
- Glossary matches the documents exactly.
- Each Security Invariant is expressible as a verifiable check.
- The architect records acceptance as a decision in `docs/decisions/`. Satisfied: the architect accepted this RFC on 2026-10-08 and the decision is recorded in ADR-0001.

## References

`docs/vision/JARVIS-VISION-v0.1.md`; `docs/architecture/`: SYSTEM-BOUNDARIES, PLATFORM-LAYERS, AUTHORITY-MODEL, COMPONENT-TAXONOMY, TASK-MODEL, TASK-OWNERSHIP, EXECUTION-SEMANTICS, DELEGATED-EXECUTION, CAPABILITY-EXECUTION-MODEL, POLICY-GOVERNANCE, AUDIT-MODEL, AUTOMATION-MODEL, GLOSSARY.
