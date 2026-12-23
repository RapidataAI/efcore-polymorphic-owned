using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace PolymorphicOwned.EntityFrameworkCore.Metadata;

/// <summary>
/// The serializable, reflection-free description of the mappings. This is what lives in the model
/// annotation (and therefore the migrations snapshot); <see cref="PolymorphicMapping"/> is rebuilt
/// from it at runtime.
/// </summary>
internal sealed class PolymorphicModelDescriptor
{
    [JsonPropertyName("mappings")]
    public List<PolymorphicMappingDescriptor> Mappings { get; set; } = new();

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public string Serialize() => JsonSerializer.Serialize(this, SerializerOptions);

    public static PolymorphicModelDescriptor Deserialize(string json) =>
        JsonSerializer.Deserialize<PolymorphicModelDescriptor>(json, SerializerOptions)
        ?? new PolymorphicModelDescriptor();
}

internal sealed class PolymorphicMappingDescriptor
{
    [JsonPropertyName("owner")]
    public string OwnerType { get; set; } = string.Empty;

    [JsonPropertyName("nav")]
    public string Navigation { get; set; } = string.Empty;

    [JsonPropertyName("required")]
    public bool Required { get; set; }

    [JsonPropertyName("discriminator")]
    public string DiscriminatorProperty { get; set; } = string.Empty;

    [JsonPropertyName("subtypes")]
    public List<SubtypeDescriptor> Subtypes { get; set; } = new();

    [JsonIgnore]
    public IEnumerable<string> PropertyNames =>
        Subtypes.SelectMany(s => s.Members).Select(m => m.Shadow).Append(DiscriminatorProperty);

    public bool IsUnionOn(Type entityType) =>
        ResolveType(OwnerType) is var owner
        && (owner.IsAssignableFrom(entityType) || entityType.IsAssignableFrom(owner))
        && PolymorphicMapping.IsUnionProperty(owner.GetProperty(Navigation)!);

    public PolymorphicMapping ToRuntime(IReadOnlyModel model)
    {
        var ownerType = ResolveType(OwnerType);
        var navigation = ownerType.GetProperty(Navigation)
            ?? throw new InvalidOperationException(
                $"Polymorphic navigation '{Navigation}' not found on '{ownerType}'.");

        var subtypes = Subtypes.Select(s => s.ToRuntime(PolymorphicMapping.IsUnionProperty(navigation))).ToArray();

        var columnNames = model.GetEntityTypes()
            .Where(e => e.ClrType == ownerType)
            .SelectMany(e => e.GetProperties())
            .GroupBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().GetColumnName(), StringComparer.Ordinal);

        return new PolymorphicMapping(
            ownerType,
            navigation,
            Required,
            DiscriminatorProperty,
            subtypes,
            shadowName => columnNames.GetValueOrDefault(shadowName, shadowName));
    }

    internal static Type ResolveType(string assemblyQualifiedName) =>
        Type.GetType(assemblyQualifiedName, throwOnError: true)!;
}

internal sealed class SubtypeDescriptor
{
    [JsonPropertyName("clr")]
    public string ClrType { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Discriminator { get; set; } = string.Empty;

    [JsonPropertyName("members")]
    public List<MemberDescriptor> Members { get; set; } = new();

    public SubtypeMapping ToRuntime(bool isUnion) => SubtypeMapping.Create(
        PolymorphicMappingDescriptor.ResolveType(ClrType),
        Discriminator,
        Members.ToDictionary(m => m.Member, m => m.Shadow, StringComparer.Ordinal),
        isUnion);
}

internal sealed class MemberDescriptor
{
    [JsonPropertyName("member")]
    public string Member { get; set; } = string.Empty;

    [JsonPropertyName("shadow")]
    public string Shadow { get; set; } = string.Empty;
}
