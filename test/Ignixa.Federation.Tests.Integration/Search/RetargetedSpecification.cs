using Ignixa.Abstractions;
using Ignixa.Federation.Core.Identity;
using Ignixa.Federation.Core.Search;
using Ignixa.Search.Models;
using Ignixa.Search.Parsing;

namespace Ignixa.Federation.Tests.Integration.Search;

/// <summary>
/// The packaged release semantics with one reference definition's target list replaced, as a host whose package was upgraded
/// between two pages would see it. Everything else, including the definition's identity and expression, is unchanged.
/// </summary>
internal sealed class RetargetedSpecification(IFederationSearchSpecification packaged, ResourceType type, string code, params string[] targets)
    : IFederationSearchSpecification
{
    private readonly SearchParameterInfo _retargeted = Retarget(
        packaged.FindDefinition(type, code) ?? throw new ArgumentException("The definition is not packaged.", nameof(code)), targets);

    public FhirVersion Version => packaged.Version;

    public string PublishedVersion => packaged.PublishedVersion;

    public IFhirSchemaProvider Schema => packaged.Schema;

    public IReadOnlySet<string> AcceptedShardVersions => packaged.AcceptedShardVersions;

    public bool IsResourceType(string name) => packaged.IsResourceType(name);

    public SearchParameterInfo? FindDefinition(ResourceType searched, string name) =>
        searched == type && name == code ? _retargeted : packaged.FindDefinition(searched, name);

    public ParameterTrace? Compile(ResourceType searched, string key, string value, SearchFailureCode notCompiled, out SearchFailureCode failure) =>
        packaged.Compile(searched, key, value, notCompiled, out failure);

    public bool IsPlainReference(SearchParameterInfo definition, ResourceType source) => packaged.IsPlainReference(definition, source);

    public bool IsReferenceValue(string alternative) => packaged.IsReferenceValue(alternative);

    private static SearchParameterInfo Retarget(SearchParameterInfo definition, string[] targets) => new(
        definition.Name,
        definition.Code,
        definition.Type,
        definition.Url,
        definition.Component,
        definition.Expression,
        targets,
        definition.BaseResourceTypes,
        definition.Description);
}
