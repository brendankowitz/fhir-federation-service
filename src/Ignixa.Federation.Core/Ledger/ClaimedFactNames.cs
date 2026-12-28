namespace Ignixa.Federation.Core.Ledger;

/// <summary>
/// The fact names of the ledger's claim records. A <c>Claimed</c> record carries all of them; a <c>ClaimFacts</c>
/// record carries the common facts (fingerprint, caller scope hash, grant digest, interaction kind) with the same values
/// as its <c>Claimed</c> record. Stored text: renaming one changes every record that carries it.
/// </summary>
public static class ClaimedFactNames
{
    /// <summary>The admission ID, lowercase <c>D</c> form. <c>Claimed</c> only.</summary>
    public const string AdmissionId = "admissionId";

    /// <summary>The keyed request fingerprint. Common to every ledger record.</summary>
    public const string Fingerprint = "fingerprint";

    /// <summary>The keyed caller scope digest. Common to every ledger record.</summary>
    public const string CallerScopeHash = "callerScopeHash";

    /// <summary>The keyed digest of the effective grant. Common to every ledger record.</summary>
    public const string GrantDigest = "grantDigest";

    /// <summary>The interaction kind. Common to every ledger record.</summary>
    public const string InteractionKind = "interactionKind";

    /// <summary>
    /// The SHA-256 (lowercase hex) of the claim's sealed claim facts, as <see cref="Evidence.ProtectedPayload.ComputeCiphertextHash"/>
    /// computes it. <c>Claimed</c> only.
    /// </summary>
    public const string ClaimFactsHash = "claimFactsHash";
}
