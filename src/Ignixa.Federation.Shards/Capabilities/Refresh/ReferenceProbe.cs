namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// The step of the prototype catalog's reference-path certification that refused. Logged by name, so it is part of the
/// diagnostic contract: a refusal names its step and the owners involved, never a value it sent or read.
/// </summary>
internal enum ReferenceProbe
{
    /// <summary>A shard has registered link base aliases, whose stored spellings v1 neither emits nor proves.</summary>
    Aliases,

    /// <summary>
    /// Every witness set is complete, but the owners' common declarations do not project into a view that plans all four
    /// reference operations, such as one owner declaring only the untyped include and another only the typed one.
    /// </summary>
    ViewPlanning,

    /// <summary>A Patient or Observation inventory search failed or broke the search contract, such as a repeated row or cursor.</summary>
    Inventory,

    /// <summary>The Observation strict-handling probe did not prove that an unknown parameter is refused.</summary>
    StrictHandling,

    /// <summary>The Observation <c>_lastUpdated</c> replay probe did not observe a stable replay.</summary>
    LastUpdatedReplay,

    /// <summary>An OR list on a token parameter did not return exactly its arms.</summary>
    TokenAlternatives,

    /// <summary>A reference lookup by absolute form did not return exactly the Observations whose stored spelling names the key.</summary>
    ReferenceLookup,

    /// <summary>The include probe did not fetch exactly each subject from the owner its stored spelling names.</summary>
    Include,

    /// <summary>The distributed forward-chain probe did not resolve or rewrite exactly.</summary>
    ForwardChain,

    /// <summary>The distributed reverse-chain probe did not resolve to exactly the referenced owner's Patient.</summary>
    ReverseChain,

    /// <summary>A shard's pinned count dialect did not answer a known cardinality exactly.</summary>
    CountDialect,

    /// <summary>The probes needed more calls, bytes, rows or time than their ceilings allow, after the witness set was found.</summary>
    Budget,

    /// <summary>A shard's evidence was replaced while the probes ran.</summary>
    EvidenceReplaced,
}
