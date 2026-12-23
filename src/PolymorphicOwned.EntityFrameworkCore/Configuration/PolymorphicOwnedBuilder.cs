using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PolymorphicOwned.EntityFrameworkCore.Internal;
using PolymorphicOwned.EntityFrameworkCore.Metadata;

namespace PolymorphicOwned.EntityFrameworkCore.Configuration;

/// <summary>
/// Fluent configuration for a polymorphic owned value object mapped inline onto the owner's table.
/// </summary>
/// <typeparam name="TValue">The interface or abstract base type of the value object.</typeparam>
public sealed class PolymorphicOwnedBuilder<TValue>
    where TValue : class
{
    private readonly List<(Type Type, string Discriminator)> _subtypes = new();
    private readonly List<MemberOverride> _overrides = new();

    private string? _discriminatorPropertyName;
    private string? _discriminatorColumnName;
    private bool _isRequired = true;
    private bool _collapseSharedMembers;

    internal PolymorphicOwnedBuilder(PropertyInfo navigation)
    {
        Navigation = navigation;
    }

    internal PropertyInfo Navigation { get; }

    internal int? DiscriminatorMaxLength { get; set; }

    internal IEnumerable<Type> SubtypeTypes => _subtypes.Select(s => s.Type);

    private bool IsUnion => Navigation.PropertyType.IsValueType;

    /// <summary>
    /// Sets the discriminator column/property name. Defaults to <c>&lt;property&gt;_type</c>
    /// (e.g. <c>Discount_type</c>, snake-cased to <c>discount_type</c> when a
    /// naming-convention plugin is active).
    /// </summary>
    public PolymorphicOwnedBuilder<TValue> HasDiscriminatorColumn(string name)
    {
        _discriminatorPropertyName = name;
        _discriminatorColumnName = name;
        return this;
    }

    /// <summary>Registers a concrete subtype and the value stored in the discriminator column.</summary>
    public PolymorphicOwnedBuilder<TValue> HasDerivedType<TDerived>(string discriminatorValue)
        where TDerived : class, TValue
    {
        if (_subtypes.Any(s => s.Type == typeof(TDerived)))
        {
            throw new InvalidOperationException($"Subtype '{typeof(TDerived)}' is already registered.");
        }

        if (_subtypes.Any(s => string.Equals(s.Discriminator, discriminatorValue, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"Discriminator value '{discriminatorValue}' is already used by another subtype.");
        }

        _subtypes.Add((typeof(TDerived), discriminatorValue));
        return this;
    }

    /// <summary>
    /// Configures the column for a specific subtype member, e.g.
    /// <c>poly.Property(d =&gt; ((PercentageDiscount)d).MaxAmount).HasColumnName("max_discount_amount")</c>.
    /// </summary>
    public PolymorphicMemberBuilder Property(Expression<Func<TValue, object?>> memberSelector) =>
        ConfigureMember(memberSelector);

    internal PolymorphicMemberBuilder ConfigureMember(LambdaExpression memberSelector)
    {
        var (subtype, memberName) = ResolveMember(memberSelector);
        var memberOverride = new MemberOverride { Subtype = subtype, MemberName = memberName };
        _overrides.Add(memberOverride);
        return new PolymorphicMemberBuilder(memberOverride);
    }

    /// <summary>Marks the owner's value object as required (the default) or optional.</summary>
    public PolymorphicOwnedBuilder<TValue> IsRequired(bool required = true)
    {
        _isRequired = required;
        return this;
    }

    /// <summary>Marks the owner's value object as optional (the discriminator column becomes nullable).</summary>
    public PolymorphicOwnedBuilder<TValue> IsOptional() => IsRequired(false);

    /// <summary>
    /// Opts into collapsing members that share the same name and type across subtypes onto a single
    /// column. Without this, each subtype's members get their own (subtype-qualified when colliding)
    /// columns.
    /// </summary>
    public PolymorphicOwnedBuilder<TValue> CollapseSharedMembers()
    {
        _collapseSharedMembers = true;
        return this;
    }

    /// <summary>
    /// Registers the shadow properties (discriminator + union of subtype scalars) on the owner and
    /// records the serialized mapping onto the model. Runs after the user's configuration lambda.
    /// </summary>
    internal void Apply(EntityTypeBuilder ownerBuilder)
    {
        if (_subtypes.Count == 0)
        {
            throw new InvalidOperationException(
                $"OwnsPolymorphic on '{ownerBuilder.Metadata.ClrType.Name}.{Navigation.Name}' " +
                "requires at least one HasDerivedType<T>(...) call.");
        }

        // The CLR property holds an interface/abstract instance EF cannot map; we own it entirely.
        ownerBuilder.Ignore(Navigation.Name);

        var plan = BuildPlan();
        var descriptor = ReadDescriptor(ownerBuilder.Metadata.Model);
        RejectNameClash(ownerBuilder.Metadata, plan, descriptor);
        if (IsUnion)
        {
            RejectSilentlyIgnoredConfiguration(ownerBuilder, plan);
        }

        var discriminatorProperty = ownerBuilder.Property<string>(plan.DiscriminatorPropertyName);
        discriminatorProperty.IsRequired(_isRequired);
        if (_discriminatorColumnName is not null)
        {
            discriminatorProperty.HasColumnName(_discriminatorColumnName);
        }

        if (DiscriminatorMaxLength is { } maxLength)
        {
            discriminatorProperty.HasMaxLength(maxLength);
        }

        foreach (var shadow in plan.ShadowProperties)
        {
            // Shadow types are only known at runtime, so the non-generic overload is required here.
#pragma warning disable CA2263
            var property = ownerBuilder.Property(shadow.ClrType, shadow.Name);
#pragma warning restore CA2263
            property.IsRequired(shadow.IsRequired);
            if (shadow.Overrides.Select(o => o.ColumnName).FirstOrDefault(name => name is not null) is { } columnName)
            {
                property.HasColumnName(columnName);
            }

            if (shadow.Overrides.Select(o => o.MaxLength).FirstOrDefault(length => length is not null) is { } length)
            {
                property.HasMaxLength(length);
            }

            if (shadow.Overrides.Select(o => o.Precision).FirstOrDefault(p => p is not null) is var (precision, scale))
            {
                _ = scale is { } digits
                    ? property.HasPrecision(precision, digits)
                    : property.HasPrecision(precision);
            }
        }

        WriteDescriptor(ownerBuilder, plan, descriptor);
    }

    /// <summary>A union shares its properties with nothing else, whichever is mapped first.</summary>
    private void RejectNameClash(IMutableEntityType owner, MappingPlan plan, PolymorphicModelDescriptor descriptor)
    {
        const BindingFlags instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        var names = plan.ShadowProperties.Select(shadow => shadow.Name).Append(plan.DiscriminatorPropertyName).ToArray();
        var taken = IsUnion
            ? names.Where(name => owner.FindProperty(name) is not null
                    || owner.ClrType.GetProperty(name, instance) is not null
                    || owner.ClrType.GetField(name, instance) is not null
                    || owner.GetDerivedTypes().Any(derived => derived.FindProperty(name) is not null))
                .Concat(names.GroupBy(name => name, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key))
            : descriptor.Mappings
                .Where(mapping => mapping.IsUnionOn(owner.ClrType))
                .SelectMany(mapping => mapping.PropertyNames)
                .Intersect(names, StringComparer.Ordinal);
        if (taken.FirstOrDefault() is { } clash)
        {
            throw new InvalidOperationException(
                $"'{owner.ClrType.Name}.{Navigation.Name}' needs a property '{clash}', but the entity type already " +
                "has one. Rename the member, the discriminator or the entity property.");
        }
    }

    private void RejectSilentlyIgnoredConfiguration(EntityTypeBuilder ownerBuilder, MappingPlan plan)
    {
        var property = $"'{ownerBuilder.Metadata.ClrType.Name}.{Navigation.Name}'";
        foreach (var subtype in plan.Subtypes.Select(s => s.ToRuntime(isUnion: true)))
        {
            if (subtype.MembersLostOnRead.FirstOrDefault() is { } lost)
            {
                throw new InvalidOperationException(
                    $"'{subtype.ClrType.Name}.{lost}' on union {property} would be stored but not read back: it has " +
                    "no setter and no matching constructor parameter. Make it a method if it is computed.");
            }

            if (subtype.NeedsUnstoredValue)
            {
                throw new InvalidOperationException(
                    $"Case '{subtype.ClrType.Name}' of union {property} takes a constructor value that is not stored. " +
                    "It needs a parameterless constructor, or one whose parameters all match a member by name and type.");
            }
        }

        var unknown = _overrides.FirstOrDefault(o =>
            !plan.ShadowProperties.Any(shadow => shadow.Overrides.Contains(o)));
        if (unknown is not null)
        {
            throw new InvalidOperationException(
                $"'{unknown.Subtype.Name}.{unknown.MemberName}' is configured on union {property}, " +
                "but it is not a column of a registered case.");
        }

        foreach (var shadow in plan.ShadowProperties)
        {
            RejectConflict(shadow, "column names", o => o.ColumnName);
            RejectConflict(shadow, "maximum lengths", o => o.MaxLength);
            RejectConflict(shadow, "precisions", o => o.Precision);
        }

        void RejectConflict(ShadowProperty shadow, string setting, Func<MemberOverride, object?> read)
        {
            var values = shadow.Overrides.Select(read).OfType<object>().Distinct().ToArray();
            if (values.Length > 1)
            {
                throw new InvalidOperationException(
                    $"The column of '{shadow.Name}' on union {property} is configured with different {setting}: " +
                    $"{string.Join(" and ", values)}. The cases share this column, so configure it once.");
            }
        }
    }

    private MappingPlan BuildPlan()
    {
        var discriminatorPropertyName = _discriminatorPropertyName ?? $"{Navigation.Name}_type";

        var discovered = _subtypes
            .Select(s => (s.Type, s.Discriminator, Members: ScalarMemberDiscovery.Discover(s.Type)))
            .ToList();

        var nameOccurrences = discovered
            .SelectMany(s => s.Members)
            .GroupBy(m => m.Name, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => g.Select(m => m.PropertyType).Distinct().ToArray(),
                StringComparer.Ordinal);

        var shadowByName = new Dictionary<string, ShadowProperty>(StringComparer.Ordinal);
        var subtypeDescriptors = new List<SubtypeDescriptor>();

        foreach (var subtype in discovered)
        {
            var memberDescriptors = new List<MemberDescriptor>();

            foreach (var member in subtype.Members)
            {
                var typesForName = nameOccurrences[member.Name];
                var shared = typesForName.Length == 1 && CountSubtypesWith(discovered, member.Name) > 1;

                var shadowName = (_collapseSharedMembers && shared)
                    ? member.Name
                    : (CountSubtypesWith(discovered, member.Name) > 1
                        ? $"{subtype.Type.Name}_{member.Name}"
                        : member.Name);

                if (!shadowByName.TryGetValue(shadowName, out var shadow))
                {
                    shadow = new ShadowProperty(
                        shadowName,
                        ScalarMemberDiscovery.ToNullableShadowType(member.PropertyType),
                        IsRequired: false,
                        Members: new List<PropertyInfo>(),
                        Overrides: new List<MemberOverride>());
                    shadowByName.Add(shadowName, shadow);
                }

                shadow.Members.Add(member);
                shadow.Overrides.AddRange(_overrides.Where(o =>
                    o.Subtype == subtype.Type && string.Equals(o.MemberName, member.Name, StringComparison.Ordinal)));

                memberDescriptors.Add(new MemberDescriptor { Member = member.Name, Shadow = shadowName });
            }

            subtypeDescriptors.Add(new SubtypeDescriptor
            {
                ClrType = AssemblyQualifiedName(subtype.Type),
                Discriminator = subtype.Discriminator,
                Members = memberDescriptors,
            });
        }

        var shadowProperties = shadowByName.Values.ToArray();
        if (IsUnion && _isRequired)
        {
            shadowProperties = shadowProperties
                .Select(shadow => shadow.Members.Count(ScalarMemberDiscovery.IsNonNullable) == discovered.Count
                    ? shadow with { ClrType = shadow.Members[0].PropertyType, IsRequired = true }
                    : shadow)
                .ToArray();
        }

        return new MappingPlan(discriminatorPropertyName, shadowProperties, subtypeDescriptors);
    }

    private void WriteDescriptor(EntityTypeBuilder ownerBuilder, MappingPlan plan, PolymorphicModelDescriptor descriptor)
    {

        descriptor.Mappings.Add(new PolymorphicMappingDescriptor
        {
            OwnerType = AssemblyQualifiedName(ownerBuilder.Metadata.ClrType),
            Navigation = Navigation.Name,
            Required = _isRequired,
            DiscriminatorProperty = plan.DiscriminatorPropertyName,
            Subtypes = plan.Subtypes,
        });

        ownerBuilder.Metadata.Model.SetAnnotation(PolymorphicAnnotations.Mappings, descriptor.Serialize());
    }

    private static PolymorphicModelDescriptor ReadDescriptor(IReadOnlyModel model) =>
        model.FindAnnotation(PolymorphicAnnotations.Mappings)?.Value is string json
            ? PolymorphicModelDescriptor.Deserialize(json)
            : new PolymorphicModelDescriptor();

    private static int CountSubtypesWith(
        List<(Type Type, string Discriminator, IReadOnlyList<PropertyInfo> Members)> discovered,
        string memberName) =>
        discovered.Count(s => s.Members.Any(m => string.Equals(m.Name, memberName, StringComparison.Ordinal)));

    private static (Type Subtype, string MemberName) ResolveMember(LambdaExpression selector)
    {
        var body = selector.Body;
        while (body is UnaryExpression { NodeType: ExpressionType.Convert } unary)
        {
            body = unary.Operand;
        }

        if (body is not MemberExpression memberExpression)
        {
            throw new ArgumentException(
                "Expression must select a subtype member, e.g. d => ((PercentageDiscount)d).MaxAmount.",
                nameof(selector));
        }

        // The cast in ((Subtype)r).Member tells us which subtype the override targets.
        var subtype = memberExpression.Expression?.Type ?? memberExpression.Member.DeclaringType!;
        return (subtype, memberExpression.Member.Name);
    }

    private static string AssemblyQualifiedName(Type type) =>
        type.AssemblyQualifiedName
        ?? throw new InvalidOperationException($"Type '{type}' has no assembly-qualified name.");

    private sealed record ShadowProperty(
        string Name,
        Type ClrType,
        bool IsRequired,
        List<PropertyInfo> Members,
        List<MemberOverride> Overrides);

    private sealed record MappingPlan(
        string DiscriminatorPropertyName,
        IReadOnlyList<ShadowProperty> ShadowProperties,
        List<SubtypeDescriptor> Subtypes);
}
