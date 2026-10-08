# Policy Governance

Status: **FOUNDATION ARCHITECTURE v1.0 — FROZEN** (accepted with RFC-0001 on 2026-10-08; changes require a new RFC or an explicit superseding architecture decision — see ADR-0001)

## Purpose

Define who owns policy authority, how policy changes are authorized, and the v1 position on delegation chaining.

## Scope

Conceptual only. No UI, policy language syntax or policy engine product.

## Decisions

### Policy authority

JARVIS v1 has one **Primary Human Authority Principal**. That principal owns policy authority. Agents do not.

Agents MAY:

- request authority
- propose policy changes
- explain why a change may be useful

Agents MAY NOT:

- activate broader authority for themselves
- activate broader authority for another Agent
- silently modify protected-action policy
- create unrestricted delegated authority

### Policy changes

- Protected policy changes that **broaden** authority require explicit authorization from the Primary Human Authority Principal.
- Changes that **reduce** authority may be applied automatically only when an existing higher-level policy already permits that behavior. Example: a predefined safety mechanism may automatically suspend trading authority; it may not automatically increase it.
- Every material policy change is auditable (AUDIT-MODEL.md).

### Emergency audit exceptions are protected policy

Policies that define emergency audit exceptions, Safety-Reducing Emergency Actions, or acceptable audit fallback conditions (AUDIT-MODEL.md) are protected policy. Agents may propose changes to them but may not activate broader emergency exceptions themselves. Any policy change that broadens which unaudited emergency actions can execute requires explicit authorization from the Primary Human Authority Principal. Narrowing such exceptions follows the general rule for reducing changes.

### Delegation chaining

**Delegation chaining is denied by default in v1.** A recipient of delegated authority does not automatically gain the right to delegate it onward. Example: Human → delegates bounded authority to Agent A does not imply Agent A may delegate it to Agent B. Re-delegation would require separate explicit authority. General delegation chaining is out of scope for v1; recursive delegation semantics are not built.

## Non-Goals

- Designing an approval or policy UI.
- Designing a policy language or selecting a policy engine product.
- Multi-principal policy governance.
- General or recursive delegation.

## Invariants

- The Primary Human Authority Principal owns policy authority.
- Agents may propose authority changes but cannot activate broader authority themselves.
- Broadening changes require explicit authorization; reducing changes need prior higher-level permission.
- Material policy changes are auditable.
- Delegation chaining is denied by default.
- Emergency audit exceptions are protected policy; broadening the set of unaudited emergency actions requires explicit Primary Human Authority Principal authorization.

## Risks / Failure Modes

- Approval fatigue leads to rubber-stamping proposed changes.
- "Reduce authority" automation is used to disguise a broadening.
- An automatic safety suspension is itself wrongly triggered and causes harm.
- Policy changes taking effect on running Tasks inconsistently.
- Single-principal assumption leaks into identity design and blocks later extension.
- An emergency audit exception is broadened gradually through a series of small proposals.

## Open Questions

- None currently blocking Foundation approval.

## Freeze Criteria

- Consistent with AUTHORITY-MODEL.md, DELEGATED-EXECUTION.md and AUDIT-MODEL.md.
- Definition of "broaden" versus "reduce" confirmed on at least one worked example in an RFC.
