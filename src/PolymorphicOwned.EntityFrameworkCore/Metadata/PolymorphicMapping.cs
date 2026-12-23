using System.Reflection;
#if NET11_0_OR_GREATER
using System.Runtime.CompilerServices;
#endif

namespace PolymorphicOwned.EntityFrameworkCore.Metadata;

/// <summary>
/// The complete runtime picture of one <c>OwnsPolymorphic</c> mapping: which owner property holds
/// the value object, the discriminator shadow property, and the subtypes with their contributed
/// shadow columns. Interceptors read this to flatten (save) and reconstruct (materialize).
/// </summary>
internal sealed class PolymorphicMapping
{
    private readonly PropertyInfo _navigation;
    private readonly Dictionary<Type, SubtypeMapping> _byClrType;
    private readonly Dictionary<string, SubtypeMapping> _byDiscriminator;

    public PolymorphicMapping(
        Type ownerClrType,
        PropertyInfo navigation,
        bool isRequired,
        string discriminatorPropertyName,
        IReadOnlyList<SubtypeMapping> subtypes,
        Func<string, string> columnNameOf)
    {
        OwnerClrType = ownerClrType;
        _navigation = navigation;
        IsRequired = isRequired;
        DiscriminatorPropertyName = discriminatorPropertyName;
        Subtypes = subtypes;
        ColumnNameOf = columnNameOf;
        _byClrType = subtypes.ToDictionary(s => s.ClrType);
        _byDiscriminator = subtypes.ToDictionary(s => s.DiscriminatorValue, StringComparer.Ordinal);
        AllShadowPropertyNames = subtypes
            .SelectMany(s => s.ShadowToMember.Keys)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    public Type OwnerClrType { get; }

    public string NavigationName => _navigation.Name;

    public bool IsRequired { get; }

    /// <summary>
    /// Whether the property is a C# union. The only value types that can be mapped are unions.
    /// </summary>
    public bool IsUnion => IsUnionProperty(_navigation);

    public static bool IsUnionProperty(PropertyInfo navigation) => navigation.PropertyType.IsValueType;

    public string DiscriminatorPropertyName { get; }

    public Func<string, string> ColumnNameOf { get; }

    public IReadOnlyList<SubtypeMapping> Subtypes { get; }

    /// <summary>Union of every subtype's shadow property names — the columns to null when inactive.</summary>
    public IReadOnlyList<string> AllShadowPropertyNames { get; }

    /// <summary>The owner's value object; for a union, the case it holds.</summary>
    public object? ReadValue(object owner)
    {
        var value = _navigation.GetValue(owner);
#if NET11_0_OR_GREATER
        if (value is IUnion union && IsUnion)
        {
            return union.Value ?? throw new InvalidOperationException(
                $"Union property '{OwnerClrType.Name}.{NavigationName}' holds no case. Assign one of its cases.");
        }
#endif
        return value;
    }

    public void WriteValue(object owner, object? value) => _navigation.SetValue(owner, value);

    /// <summary>
    /// Rebuilds the value from its columns. A union never falls back to null or a default member value.
    /// </summary>
    public object? Reconstruct(
        string? discriminator,
        Func<string, object?> readShadow,
        Func<string>? describeKey = null)
    {
        var subtype = ResolveByDiscriminator(discriminator);
        if (!IsUnion)
        {
            return subtype?.Materialize(readShadow);
        }

        if (subtype is null)
        {
            var filled = AllShadowPropertyNames.FirstOrDefault(name => readShadow(name) is not null);
            if (discriminator is null && !IsRequired && filled is null)
            {
                return null;
            }

            var reason = discriminator is not null ? $"'{discriminator}' is not a registered case"
                : IsRequired ? "it is null, but the property is not nullable"
                : $"it is null, but column '{ColumnNameOf(filled!)}' is not";
            throw new InvalidOperationException(
                $"Cannot read {DescribeColumn(DiscriminatorPropertyName, describeKey)}: {reason}.");
        }

        var value = subtype.Materialize(shadowName =>
            RequireValue(subtype, shadowName, readShadow(shadowName), describeKey));
        return Activator.CreateInstance(
            Nullable.GetUnderlyingType(_navigation.PropertyType) ?? _navigation.PropertyType, value);
    }

    /// <summary>Returns the value to store in a column for the active subtype.</summary>
    public object? ReadMember(SubtypeMapping subtype, string shadowName, object value)
    {
        if (!subtype.ShadowToMember.TryGetValue(shadowName, out var binding))
        {
            return null;
        }

        var member = binding.Read(value);
        return IsUnion ? RequireValue(subtype, shadowName, member) : member;
    }

    private object? RequireValue(
        SubtypeMapping subtype,
        string shadowName,
        object? value,
        Func<string>? describeKey = null)
    {
        var binding = subtype.ShadowToMember[shadowName];
        return value is null && binding.IsNonNullable
            ? throw new InvalidOperationException(
                $"Null value for {DescribeColumn(shadowName, describeKey)}: member " +
                $"'{subtype.ClrType.Name}.{binding.MemberName}' is not nullable.")
            : value;
    }

    private string DescribeColumn(string shadowName, Func<string>? describeKey) =>
        $"union property '{OwnerClrType.Name}.{NavigationName}', column '{ColumnNameOf(shadowName)}'" +
        describeKey?.Invoke();

    public SubtypeMapping? FindSubtype(Type clrType) =>
        _byClrType.TryGetValue(clrType, out var subtype) ? subtype : null;

    public SubtypeMapping ResolveByInstance(object value)
    {
        var type = value.GetType();
        if (_byClrType.TryGetValue(type, out var exact))
        {
            return exact;
        }

        if (IsUnion)
        {
            throw new InvalidOperationException(
                $"Value of type '{type}' is not a case of union property '{OwnerClrType.Name}.{NavigationName}'. " +
                "A type derived from a case cannot be stored.");
        }

        // Tolerate proxies / further-derived instances by taking the most-derived registered base.
        SubtypeMapping? best = null;
        foreach (var subtype in Subtypes)
        {
            if (subtype.ClrType.IsAssignableFrom(type) &&
                (best is null || best.ClrType.IsAssignableFrom(subtype.ClrType)))
            {
                best = subtype;
            }
        }

        return best ?? throw new InvalidOperationException(
            $"Value of type '{type}' is not a registered subtype of polymorphic property " +
            $"'{OwnerClrType.Name}.{NavigationName}'. Register it with HasDerivedType<{type.Name}>(...).");
    }

    public SubtypeMapping? ResolveByDiscriminator(string? discriminator)
    {
        if (discriminator is null)
        {
            return null;
        }

        return _byDiscriminator.TryGetValue(discriminator, out var subtype) ? subtype : null;
    }
}
