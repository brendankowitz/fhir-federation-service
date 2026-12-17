namespace Ignixa.Federation.Core.Configuration;

/// <summary>The <c>Federation:Writes</c> section: owner-qualified writes (vNext V1).</summary>
public sealed class WriteOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether owner-qualified writes are admitted. Off by default: the host then refuses
    /// every write as v1 does, before authentication, and never acquires a mutation credential.
    /// </summary>
    public bool Enabled { get; set; }
}
