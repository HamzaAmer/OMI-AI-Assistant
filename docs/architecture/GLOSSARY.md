# Glossary

Status: **FOUNDATION ARCHITECTURE v1.0 — FROZEN. Normative for terminology.** (accepted with RFC-0001 on 2026-10-08; changes require a new RFC or an explicit superseding architecture decision — see ADR-0001)

## Purpose

One agreed meaning for each architecture term. If another document disagrees with this glossary, that is a defect to be reported.

## Scope

Terms used across the vision, architecture documents and RFCs. Definitions are conceptual and implementation-neutral.

## Decisions

Terms are listed alphabetically.

**Adapter** — Boundary translator between JARVIS contracts and an external system. Holds no domain decisions.

**Agent** — A specialized decision-making entity with identity, goal/context, state, policies, capabilities, a decision mechanism and a lifecycle. Replaceable; never a Task owner.

**Application Log** — Diagnostic implementation information. Not audit; its presence does not satisfy audit requirements.

**Approved Durable Audit Buffer** — A trusted durable mechanism, possibly supported in the future, capable of accepting minimum audit evidence when the primary Audit Service destination is temporarily unavailable, with later Audit Reconciliation into authoritative audit history. If it exists it must be explicitly trusted, durable, preserve operation identity and required ordering/causation evidence, prevent silent evidence loss, support Audit Reconciliation and remain under platform governance. A volatile in-memory log does not qualify. No technology is chosen.

**Audit** — Authoritative security/operational evidence of what happened. Distinct from application logs, telemetry, Memory and Task Context; not interchangeable with them. Audit History belongs to the Audit Service and is not a Memory category.

**Audit Completion Evidence** — Durable evidence written after execution reaches a known outcome, or after the platform determines the outcome is UNKNOWN. May record success, failure, denied execution, partial result, unknown outcome, external effect status or an Audit and/or Outcome Reconciliation requirement, and references the operation identity and, where applicable, the Audit Intent.

**Audit Gap Incident** — A security/operational condition indicating that an action was permitted under an explicitly authorized emergency exception while normal durable audit persistence was unavailable. It must be created as soon as durable audit capability returns, be explicitly visible, linked to available evidence and resolved through Audit Reconciliation. It is exceptional, never silently ignored, and not equivalent to successful audit recording.

**Audit Intent** — Durable evidence created before a protected external side effect begins, recording that a specific authorized operation is about to be attempted (actor, initiating principal, operation identity, Task/correlation context, Capability/action, target/resource, authorization basis, policy decision, environment, intended execution). It does not prove the side effect occurred.

**Audit Reconciliation** — A form of Reconciliation: the process of restoring, completing or correlating missing durable audit evidence for an operation whose audit trail is incomplete (typical question: "What authoritative execution evidence is missing or incomplete?"; for example after Audit Completion Evidence could not be persisted, or after an Audit Gap Incident). It does not determine the external business outcome unless that information is needed as evidence and is independently established. Distinct from Outcome Reconciliation; an operation may require neither, either, or both.

**Audit-Derived Memory** — A governed, optional Memory entry derived from Audit evidence for future reasoning or user context. It retains provenance to its Audit source, is not the authoritative Audit record, changing or deleting it does not rewrite Audit history, and Agents must not treat it as a substitute for Audit evidence. Its creation is subject to Memory governance.

**Audit Record** — A durable evidence entry held by the Audit Service (Audit Intent and Audit Completion Evidence are kinds of audit evidence). It conceptually includes: audit record identity, timestamp, actor identity, initiating principal if different, Task identity where applicable, operation identity where applicable, correlation identity, causation identity where applicable, Capability/action type, target/resource reference, environment, policy decision, authorization/approval/delegation reference, execution outcome, external effect status, and failure classification where applicable. It holds evidence and references, not private chain-of-thought or blindly copied secrets. Not a storage schema.

**Audit Service** — Trusted Platform Service that maintains durable, logically append-oriented security/operational evidence for important platform actions. Distinct from application logs, telemetry, semantic Memory and private reasoning. For a normal protected action its required durable capability is a precondition of execution: audit availability does not grant authority, and authority does not guarantee audit readiness.

**Authority Lease** — A bounded delegation that is valid only while its conditions remain satisfied. A requirement for safe JARVIS delegated autonomy; not an assumption that any given external engine supports it. May require fail-closed behavior on expiry.

**Automation** — A persistent trigger + policy + target definition that can create, resume or invoke work when conditions are met. Not automatically a Task.

**Baseline Capability Classification** — The minimum safety/effect metadata a Capability definition declares (external side effect, possibly significant, reversibility, repeatability/idempotency, protected resources, elevated authorization). It also states whether the Capability's operations require protected audit handling. Supplied by the Capability owner/definition. Runtime policy may not silently weaken it, including mandatory baseline audit coverage; reducing it requires an explicit, versioned architecture/security change.

**Capability** — A bounded executable action exposed across a controlled execution boundary. It does not independently "think". Also called a Tool.

**Capability Runtime** — The Trusted Execution Service in the Execution Layer that is the primary execution boundary for controlled Capabilities and acts as the Policy Enforcement Point. Not part of Core; does not reason.

**Compensating Action** — A separate, new action that offsets the effect of an earlier external side effect that already occurred. It is not rollback and requires its own authorization.

**Contextual Policy Classification** — The Policy Engine's evaluation of the actual request context. It may make an operation more restrictive than its Baseline Capability Classification (including requiring stronger audit evidence), never silently less.

**Core** — The smallest trusted platform layer. It owns only platform invariants and canonical coordination concepts (identity primitives, canonical Task semantics and state transitions, contract/envelope definitions, authority enforcement hooks/contracts, audit requirements, runtime supervision contracts, safety/control primitives). It contains no domain expertise, performs no specialized reasoning, and is not the durable Task record store.

**Deduplication** — Recognizing and suppressing repeated delivery or execution of the same operation or Event by means of stable operation or event identity. It supports, but does not by itself guarantee, exactly-once behavior; no universal exactly-once claim is made.

**Delegated Execution Session** — A controlled period during which an external autonomous engine is authorized to perform a bounded class of actions under an explicit policy envelope.

**Delegation Chaining** — A recipient of delegated authority delegating it onward. Denied by default in v1; general chaining is out of scope.

**Emergency Control Capability** — A separately modeled, explicitly authorized, policy-controlled, audited Capability, subject to the PEP and reached through an explicit Emergency Adapter, that uses an independent safe control mechanism of an external system when one actually exists. It is never a hidden bypass.

**Event** — A record that something happened. An Event does not automatically become a Task; policy determines whether it is ignored, stored, aggregated, notified, used to resume a Task, or converted into a Task.

**Event Bus** — Infrastructure that transports Events. It is transport, not intelligence.

**Expiry Disposition Policy** — The explicit policy that determines how already-existing external state or exposure is handled when delegated authority expires or is revoked. It must be defined and authorized before delegated execution is enabled; expiry behavior is never implicit.

**External Side Effect** — An action that changes state outside the reasoning component, or changes durable/shared JARVIS state in a meaningful way.

**Function** — A bounded deterministic software operation internal to a component, with no independent identity or lifecycle, no autonomous goals, no independent authority, and normally no uncontrolled external side effect. An operation crossing a security, permission or external-effect boundary should generally be a Capability.

**Idempotency** — The property that performing an operation more than once has the same effect as performing it once. Pursued where possible; not assumed.

**Infrastructure Service** — A service providing transport or storage-like infrastructure, such as Event Bus, telemetry, persistence infrastructure, indexing/search infrastructure, notification infrastructure. Outside Core and not a governance authority.

**Interface** — A human/system interaction surface (desktop, mobile, voice, CLI, API). An interface to JARVIS, not JARVIS itself.

**Irreversible Action** — An action for which JARVIS cannot reliably restore the previous state using a known controlled recovery mechanism. An external "undo" does not by itself make an action reversible.

**JARVIS** — A Personal Intelligence and Agent Operating Platform: a platform that coordinates goals, tasks, events, memory, agents, capabilities, external systems, policies and automation. Intelligent as a system; not a Super Agent.

**Memory** — Governed retained context, knowledge and state intended for future use, provided by the Memory Service. Not an Agent, not synonymous with a vector database, not Task Context, not Audit and not authoritative Audit storage. Audit History is not a Memory category. Access is scoped; writes may require governance.

**Orchestration Service** — The Trusted Platform Service that realizes the Orchestrator.

**Orchestrator** — Executes and supervises plans (dependencies, scheduling, execution progression, waiting/resume, cancellation, retry policy application, recovery coordination, executor assignment/handoff); realized as the Orchestration Service. Deterministic where possible. Coordinates Tasks but does not own their canonical records. Planner ≠ Orchestrator.

**Outcome Reconciliation** — A form of Reconciliation: the process of determining what actually happened in an external or execution system when JARVIS cannot reliably determine the result of an attempted operation (typical question: "What actually happened?"; for example, whether a message was sent, a trade was submitted, or a mutation was applied, or whether a timeout occurred before or after the side effect). It may be required before a potentially harmful retry. Distinct from Audit Reconciliation.

**Planner** — Transforms complex goals into plans, and produces or revises them. Part of the Intelligence Layer. A plan is a proposal and grants no authority.

**Policy Decision Point (PDP)** — The role that determines ALLOW, DENY or REQUIRE_APPROVAL for a requested action. Conceptually the Policy Engine.

**Policy Enforcement Point (PEP)** — The role that ensures the policy decision is enforced before a protected capability executes. Conceptually the Capability Runtime.

**Policy Engine** — The Trusted Platform Service that acts as the PDP. It decides; it does not itself execute actions.

**Policy Governance** — The rules for who owns policy authority and how policy changes are authorized: the Primary Human Authority Principal owns policy authority; Agents may request and propose but not activate broader authority; broadening changes need explicit authorization; reducing changes may be automatic only if an existing higher-level policy permits; material changes are audited.

**Primary Human Authority Principal** — The single human principal that holds ultimate and policy authority in a v1 deployment.

**Primary Task Executor** — The one component accountable for executing a Task at a given moment. A Task has at most one at a time; supporting components and observers may exist; replacement is an explicit lifecycle handoff.

**Reconciliation** — The general (umbrella) architectural concept: a controlled process used to resolve incomplete, uncertain, divergent or missing authoritative state or evidence after execution, delivery, persistence or external-system uncertainty. It is not limited to one domain. At Foundation level two specialized forms are defined: Outcome Reconciliation and Audit Reconciliation. The unqualified word is used only for this umbrella concept; it never silently means either specialized form.

**Safety-Reducing Emergency Action** — A narrowly scoped action whose primary purpose is to reduce, stop or contain an already-existing hazardous or unauthorized operating condition (conceptual examples: pause, halt, revoke, disable delegated execution, activate a kill control; no Capability is classified here). It may proceed without a reachable primary Audit Service only when already authorized by emergency/safety policy, unable to broaden authority or initiate new discretionary activity, aimed at risk reduction or containment, still passing the PEP, and attempting durable fallback audit evidence where available. If no durable audit persistence exists at all, only explicit policy may allow it, and an Audit Gap Incident follows. Never usable for starting new autonomous work, increasing authority, discretionary financial actions, ordinary external communications, broadening delegated execution, ordinary production mutation or convenience operations.

**Significant Action** — An action whose failure, misuse or unintended execution could materially affect money, external communication, durable user data, security, accounts, devices, public state, production systems or important workflows.

**Stronger Authority** — A more restrictive authorization requirement that MAY involve narrower scope, explicit user approval, shorter expiry, stronger identity verification, stricter limits, additional validation, enhanced audit or dual-condition policy.

**Task** — A unit of work owned by the platform, with a lifecycle that survives Agent crash, restart or replacement. Its canonical semantics are defined by Core and its records are custodied by the Task Service. It carries authorization context and evidence, never unrestricted permission.

**Task Context** — Temporary or task-scoped information needed to perform work. Not automatically Long-Term Memory; distinct from Memory and Audit.

**Task Executor** — A component (for example an Agent or Workflow) executing Task work. Replaceable. The accountable one is the Primary Task Executor.

**Task Owner** — The platform. Task Owner ≠ Task Executor.

**Task Service** — The Trusted Platform Service that is the authoritative custodian / system of record for Task records and lifecycle state (identity, parent/child relationships, state, requester, primary executor, dependencies, authorization/approval/delegation references, execution history references, outcome, failure classification, waiting/resume information, correlation information). Conceptual only.

**Telemetry** — Operational measurement / observability data. Not audit; loss of telemetry is not automatically loss of audit.

**Trusted Execution Service** — A trusted service in the Execution Layer that enforces controlled execution; the Capability Runtime is one. Outside Core.

**Trusted Platform Service** — A service outside Core that the platform depends on for governance or coordination: Task Service, Policy Engine, Orchestration Service, Memory Service, Audit Service, Scheduler, Runtime Supervisor. Trusted does not mean inside Core.

**Unknown Outcome** — A failure class in which it is not known whether an attempted operation's effect occurred. It is treated as neither success nor failure, and where duplication could be harmful it requires Outcome Reconciliation before the operation is repeated.

**Workflow** — A predefined deterministic or semi-deterministic sequence of steps. Where it executes effects, those cross the Capability Runtime.

## Non-Goals

- Defining schemas, APIs or class names for any term.
- Introducing terms not used in the architecture documents.

## Invariants

- Each term has one definition.
- Definitions match the architecture documents exactly.

## Risks / Failure Modes

- Glossary and documents drift apart as edits are made to one only.
- Informal use of "agent" or "task" for things the glossary defines otherwise.

## Open Questions

- None specific to terminology.

## Freeze Criteria

- A full cross-read confirms each definition matches PLATFORM-LAYERS.md, AUTHORITY-MODEL.md, COMPONENT-TAXONOMY.md, TASK-MODEL.md, TASK-OWNERSHIP.md, EXECUTION-SEMANTICS.md, DELEGATED-EXECUTION.md, CAPABILITY-EXECUTION-MODEL.md, POLICY-GOVERNANCE.md, AUDIT-MODEL.md and AUTOMATION-MODEL.md.
- Terms added in the Final Foundation Review (Audit Intent, Audit Completion Evidence, Approved Durable Audit Buffer, Safety-Reducing Emergency Action, Audit Gap Incident, Audit Reconciliation, Audit-Derived Memory) match AUDIT-MODEL.md exactly.
