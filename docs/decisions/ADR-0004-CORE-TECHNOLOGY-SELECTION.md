# ADR-0004 — JARVIS Core Technology Selection v1.0

Status: **ACCEPTED — FROZEN**

Date: 2026-10-09

Reference: `docs/rfc/RFC-0004-CORE-TECHNOLOGY-SELECTION.md`

## Decision

**C# 14 on .NET 10 LTS is the canonical implementation technology for the JARVIS Core.**

- Language: C# 14
- Runtime: .NET 10 LTS
- Target framework family: `net10.0`
- Preview language features: **not allowed**
- The Core remains dependency-light and architecture-neutral.

## Why

RFC-0004 evaluated Python 3.14, TypeScript on Node.js 24 LTS, Rust 1.99 and C# on .NET 10 LTS against the frozen Foundation Architecture, Core Architecture and Core Implementation Design. The weighted result was C# 7.88, Rust 7.68, Python 7.40, TypeScript 7.31. The lead architect accepted the primary recommendation for these reasons:

1. Strong domain modeling and type safety for Core invariants.
2. High long-term maintainability and refactoring safety.
3. Strong testing and tooling ecosystem.
4. Excellent Windows development and tooling fit.
5. Better development velocity and lower cognitive cost than Rust for this Core.
6. Future Python Agents remain practical because Agents integrate through language-neutral JARVIS contracts rather than depending directly on the Core library.

## Alternatives recorded

- **Rust is the second choice.** Its stronger compile-time guarantees did not justify its added complexity for this Core.
- **Python** remains a strong future Agent/AI language but is not selected for the canonical Core.
- **TypeScript on Node.js** is not selected for the Core.
- **Performance was not a primary driver**, because the Core is primarily deterministic domain logic.

## What this does and does not decide

This decision selects the primary implementation language and runtime of the **Core** only.

- It does **not** require the entire JARVIS platform, its services or its Agents to use C#.
- The system remains intentionally capable of polyglot Agents and services. Agents integrate through language-neutral JARVIS contracts, not through the Core library.
- It does not select a framework, database, message broker, orchestration product, AI framework, LLM provider, cloud platform, identifier format, serialization format, test library or any package. The Core remains dependency-light, and each such choice requires its own recorded decision.
- It does not alter the frozen Foundation Architecture, Core Architecture or Core Implementation Design. The Core must still be deterministic, infrastructure-free, free of I/O and independent of services, Agents and LLMs; C# is the means of implementing those frozen rules, not a change to them.

## Consequences and obligations

- The closed set of eight Task states, the distinct identity kinds and the executor invariants must be modeled so that undefined values cannot be constructed (C# enums are open, so a plain enum is not sufficient), and tests must assert the state set and the full 64-pair lifecycle matrix.
- Purity (no ambient clock, randomness, filesystem, network or environment access in Core) is enforced by project dependency restrictions and analyzers rather than by convention alone.
- Core must not reference application-layer or infrastructure projects; the dependency direction remains toward Core.
- Version-specific claims in RFC-0004 marked "as understood" are re-checked when the Phase 2 project is set up.

## What remains intentionally undecided

Solution and project layout details, library and package choices (including test and property-testing libraries), analyzer configuration, identifier and serialization formats, the technology of the application layer and infrastructure, and the languages of Agents and other services. These are left to Phase 2 and later RFCs or decisions.

## Rule for future changes

A change to the Core's primary language or runtime requires a new RFC or an explicit superseding architecture decision, recorded in `docs/decisions/`. Implementation must conform to this decision and to the frozen Foundation Architecture, Core Architecture and Core Implementation Design.
