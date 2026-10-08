# ADR-0001 — JARVIS Foundation Architecture v1.0 Freeze

Status: **ACCEPTED — FROZEN**

Date: 2026-10-08

Reference: `docs/rfc/RFC-0001-JARVIS-PLATFORM-FOUNDATION.md`

## Why the Foundation is being frozen

Phase 0 produced a consistent, reviewed set of platform-level architecture decisions: three architecture reviews and a terminology closure resolved every Foundation-level question, and RFC-0001 carries no unresolved blocker. Later phases (Core architecture, then implementation) need a stable baseline to conform to. Freezing it prevents silent drift while leaving implementation detail open.

Frozen does not mean finished. JARVIS is not built; no application implementation has started. The freeze fixes architectural direction and vocabulary, not the system.

## Major architectural invariants

- JARVIS is a platform, not a Super Agent. Interfaces are not JARVIS.
- Core remains minimal and contains no domain intelligence; it is not the "brain" and does not persist Task records.
- The platform owns Tasks; the Task Service is their system of record. Orchestration coordinates Tasks but does not own their records.
- A Task has one Primary Task Executor at a time; parallel work uses child Tasks or Workflow branches.
- Planner and Orchestrator are separate (Intelligence Layer vs. Orchestration Service).
- The Policy Engine is the Policy Decision Point; the Capability Runtime is the protected execution boundary and Policy Enforcement Point. No Agent, Planner, Workflow or Adapter bypasses it for protected actions. Intelligence may request actions but not perform privileged side effects directly.
- Authority is deny-by-default and fails closed. Goal authorization does not imply unrestricted Action authorization. Tasks carry authorization context, never standing permission.
- Capability baseline classification may be made stricter by runtime policy, never silently weaker.
- The user is the Primary Human Authority Principal and owns policy authority; Agents may propose but not activate broader authority. Delegation chaining is denied by default in v1.
- Memory, Task Context and Audit are distinct. Audit History belongs to the Audit Service; Audit-Derived Memory is never authoritative.
- The Event Bus is transport, not intelligence. Events do not automatically become Tasks.
- Automations are not automatically Agents or Tasks.
- There is no universal exactly-once guarantee. Reconciliation is an umbrella over Outcome Reconciliation (what actually happened) and Audit Reconciliation (what audit evidence is missing).
- Gold Dash remains an external, frozen, specialized trading engine, reached only through contracts and Adapters, with no hidden bypass.
- Delegated autonomy requires bounded, verifiable authority (Authority Lease, gated), and an explicit Expiry Disposition Policy.
- Protected execution is governed and auditable: no normal protected action begins without durable Audit Intent, with only a narrow Safety-Reducing Emergency Action exception.

## What is included in the freeze

`docs/vision/JARVIS-VISION-v0.1.md`, the thirteen documents in `docs/architecture/`, RFC-0001, and this ADR. Accepted file hashes are recorded in `FOUNDATION-v1.0-MANIFEST.md`.

## What remains intentionally undecided

Implementation-level matters are left to later RFCs: programming languages, frameworks, databases, message brokers, orchestration products, AI frameworks, LLM providers, embedding systems and cloud platforms; schemas and APIs; the Task lifecycle state names; the executor lease/handoff mechanism; the Capability metadata schema; the Authority Lease enforcement mechanism and Expiry Disposition Policy content; the Trading Domain Contract; the Approved Durable Audit Buffer design; and Automation definition ownership. Whether Core is one deployable unit is left to Phase 1.

## Rule for future changes

Changes to frozen Foundation decisions require a new RFC or an explicit superseding architecture decision, recorded in `docs/decisions/`. Implementation must conform to this baseline and may not silently change it. Items in the per-document "Freeze Criteria" sections that need worked examples or integration-specific proof are entry gates for the later RFCs that introduce them and do not reopen the Foundation.
