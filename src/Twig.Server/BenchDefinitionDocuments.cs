using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Serialization;

namespace Twig.Server.Definitions;

internal sealed record BenchContent(string Name, ImmutableArray<BenchRule> Rules)
{
    internal static BenchContent Parse(string? name, BenchRuleDocument?[]? rules)
    {
        if (rules is null || rules.Length > 256)
            throw new ArgumentException("Supply a bounded name and a rules array.");
        var parsedName = ParseName(name);
        var parsed = ImmutableArray.CreateBuilder<BenchRule>(rules.Length);
        var effects = new Dictionary<(BenchResource Scope, BenchSelector Selector), BenchRuleEffect>();
        foreach (var document in rules)
        {
            var rule = BenchRule.Parse(document);
            var key = (rule.Resource, rule.Selector);
            if (effects.TryGetValue(key, out var effect) && effect != rule.Effect)
                throw new ArgumentException("A Bench cannot include and exclude the exact same selector.");
            effects[key] = rule.Effect;
            parsed.Add(rule);
        }
        return new(parsedName, parsed.MoveToImmutable());
    }

    internal static string ParseName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= 256 && name == name.Trim() && !name.Any(char.IsControl)
            ? name : throw new ArgumentException("Supply a nonempty bounded Bench name.");

    internal BenchRuleDocument[] ToRules() => Rules.Select(rule => rule.ToDocument()).ToArray();
}

internal enum BenchRuleEffect { Include = 1, Exclude }
internal sealed record BenchResource(string Provider, string Scope);
internal abstract record BenchSelector
{
    private BenchSelector() { }
    internal sealed record Pin(string NativeId) : BenchSelector;
    internal sealed record All : BenchSelector;
    internal sealed record SavedQuery(Guid QueryId) : BenchSelector;
}

internal sealed record BenchRule(BenchRuleEffect Effect, BenchResource Resource, BenchSelector Selector)
{
    internal static BenchRule Parse(BenchRuleDocument? rule)
    {
        if (rule?.Provider is not { } provider || rule.ResourceScope is not { } scope || !CanonicalScope(provider, scope))
            throw new ArgumentException("A Bench rule requires a canonical provider resource scope.");
        var effect = rule.Effect switch
        {
            "include" => BenchRuleEffect.Include,
            "exclude" => BenchRuleEffect.Exclude,
            _ => throw new ArgumentException("A Bench rule must explicitly include or exclude.")
        };
        BenchSelector selector = (rule.Kind, rule.Target) switch
        {
            ("pin", { } item) when CanonicalItem(provider, item) => new BenchSelector.Pin(item),
            ("all", null) => new BenchSelector.All(),
            ("saved-query", { } query) when provider == "ado" && CanonicalGuid(query, out var id)
                => new BenchSelector.SavedQuery(id),
            _ => throw new ArgumentException("A Bench rule must select a supported provider target, not a local seed.")
        };
        return new(effect, new(provider, scope), selector);
    }

    internal BenchRuleDocument ToDocument()
    {
        var effect = Effect switch
        {
            BenchRuleEffect.Include => "include",
            BenchRuleEffect.Exclude => "exclude",
            _ => throw new InvalidDataException("Unknown Bench rule effect.")
        };
        (string Kind, string? Target) selector = Selector switch
        {
            BenchSelector.Pin pin => ("pin", pin.NativeId),
            BenchSelector.All => ("all", null),
            BenchSelector.SavedQuery query => ("saved-query", query.QueryId.ToString("D")),
            _ => throw new InvalidDataException("Unknown Bench selector.")
        };
        return new(effect, Resource.Provider, Resource.Scope, selector.Kind, selector.Target);
    }

    private static bool CanonicalScope(string provider, string scope) => scope.Length <= 256 && provider switch
    {
        "ado" => CanonicalGuid(scope, out _),
        "twig" => scope.StartsWith("twig://", StringComparison.Ordinal) && CanonicalGuid(scope["twig://".Length..], out _),
        "github" => Uri.TryCreate(scope, UriKind.Absolute, out var uri) && uri.Scheme == "https"
            && uri.UserInfo.Length == 0 && scope == uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant(),
        _ => false
    };

    private static bool CanonicalItem(string provider, string item) => provider switch
    {
        "ado" => int.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            && item == id.ToString(CultureInfo.InvariantCulture),
        "twig" => long.TryParse(item, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            && item == id.ToString(CultureInfo.InvariantCulture),
        "github" => item.Length is > 0 and <= 256 && item.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '+' or '/' or '='),
        _ => false
    };

    private static bool CanonicalGuid(string value, out Guid id) =>
        Guid.TryParseExact(value, "D", out id) && id != Guid.Empty && value == id.ToString("D");
}

internal sealed record BenchDefinition(Guid Authority, Guid Id, Guid Owner, string Revision, BenchContent Content)
{
    internal BenchDefinitionDocument ToDocument() =>
        new(Authority, Id, Owner, Revision, Content.Name, Content.ToRules());
}

internal sealed record BenchRuleDocument(string? Effect, string? Provider, string? ResourceScope, string? Kind, string? Target);
internal sealed record BenchCreateDocument(string? Name, BenchRuleDocument?[]? Rules, BenchGrantDocument?[]? Grants);
internal sealed record BenchEditDocument(string? Revision, string? Name, BenchRuleDocument?[]? Rules);
internal sealed record BenchCopyDocument(string? Revision, string? Name);
internal sealed record BenchGrantDocument(Guid Actor, string? Access);
internal sealed record BenchGrant(Guid Actor, bool CanEdit);
internal sealed record BenchDefinitionDocument(Guid Authority, Guid Id, Guid Owner, string Revision, string Name, BenchRuleDocument[] Rules);
internal sealed record BenchActorDocument(Guid Actor, string? TokenHash);
internal sealed record BenchRoleDocument(Guid Authority, string? ListenAddress, int Port,
    string? Database, string? CertificatePfx, BenchActorDocument?[]? Actors);
internal sealed record BenchDefinitionFailure(string Code, string Message);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(BenchCreateDocument))]
[JsonSerializable(typeof(BenchEditDocument))]
[JsonSerializable(typeof(BenchCopyDocument))]
[JsonSerializable(typeof(BenchRoleDocument))]
[JsonSerializable(typeof(BenchDefinitionDocument))]
[JsonSerializable(typeof(BenchRuleDocument[]))]
[JsonSerializable(typeof(BenchDefinitionFailure))]
internal sealed partial class BenchDefinitionJson : JsonSerializerContext;
