namespace Ignixa.Federation.Shards.Capabilities.Refresh;

/// <summary>
/// The step of the prototype catalog's reference-path certification that refused. Logged by name, so it is part of the
/// diagnostic contract: a refusal names its step and the owners involved, never a value it sent or read.
/// </summary>
internal enum ReferenceProbe
{
    /// <summary>A shard has registered link base aliases, whose stored spellings v1 neither emits nor proves.</summary>
    Aliases,

    /// <summary>A Patient or Observation inventory search failed or broke the search contract.</summary>
    Inventory,

    /// <summary>The Observation strict-handling probe did not prove that an unknown parameter is refused.</summary>
    StrictHandling,

    /// <summary>The Observation <c>_lastUpdated</c> replay probe did not observe a stable replay.</summary>
    LastUpdatedReplay,

    /// <summary>A Patient id is held by both owners, but the witness set around it is incomplete.</summary>
    MissingWitness,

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

    /// <summary>The probes needed more calls, bytes, rows or time than their ceilings allow.</summary>
    Budget,

    /// <summary>A shard's evidence was replaced while the probes ran.</summary>
    EvidenceReplaced,
}
