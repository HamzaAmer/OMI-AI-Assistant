namespace Jarvis.Core.Contracts;

/// <summary>Why an envelope was refused. Specific to contract validation; independent of the Task lifecycle.</summary>
public enum ContractViolationCategory
{
    /// <summary>The envelope omits a field that is required for its contract.</summary>
    MissingRequiredField,

    /// <summary>No supported definition exists for the envelope's contract type.</summary>
    UnsupportedContractType,

    /// <summary>The contract type is known but the envelope's explicit version is not supported.</summary>
    UnsupportedContractVersion,
}

/// <summary>A structured reason for rejecting an envelope: a category and a stable rule identifier.</summary>
public sealed record ContractViolation(ContractViolationCategory Category, string Rule);