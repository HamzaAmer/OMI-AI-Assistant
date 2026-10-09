namespace Jarvis.Core.Contracts;

/// <summary>
/// A contract that a consumer supports: a type at an explicit version, and which "where applicable" envelope
/// fields that contract requires. Core knows no domain contract kinds, so the application layer supplies these
/// definitions explicitly; Core only applies them.
/// </summary>
public sealed record ContractDefinition(
    ContractType Type,
    ContractVersion Version,
    bool RequiresInitiatingPrincipal = false,
    bool RequiresTask = false,
    bool RequiresOperation = false,
    bool RequiresCausation = false);