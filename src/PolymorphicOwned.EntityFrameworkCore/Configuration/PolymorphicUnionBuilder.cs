#if NET11_0_OR_GREATER
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using PolymorphicOwned.EntityFrameworkCore.Internal;

namespace PolymorphicOwned.EntityFrameworkCore.Configuration;

/// <summary>Fluent configuration for a C# union mapped inline onto the owner's table.</summary>
/// <typeparam name="TUnion">The union type.</typeparam>
public sealed class PolymorphicUnionBuilder<TUnion>
    where TUnion : struct, IUnion
{
    private readonly PolymorphicOwnedBuilder<object> _inner;

    internal PolymorphicUnionBuilder(PropertyInfo navigation)
    {
        _inner = new PolymorphicOwnedBuilder<object>(navigation);
        _inner.IsRequired(Nullable.GetUnderlyingType(navigation.PropertyType) is null);
    }

    /// <summary>Sets the discriminator column name (default: <c>&lt;property&gt;_type</c>) and its maximum length.</summary>
    public PolymorphicUnionBuilder<TUnion> HasDiscriminatorColumn(string name, int? maxLength = null)
    {
        _inner.HasDiscriminatorColumn(name);
        _inner.DiscriminatorMaxLength = maxLength;
        return this;
    }

    /// <summary>Registers a case and the value stored in the discriminator column. Every case is required.</summary>
    public PolymorphicUnionBuilder<TUnion> HasCase<TCase>(string discriminatorValue)
        where TCase : class
    {
        _inner.HasDerivedType<TCase>(discriminatorValue);
        return this;
    }

    /// <summary>
    /// Configures the column of a case member, e.g. <c>poly.Property((Card c) =&gt; c.Fee).HasPrecision(12, 10)</c>.
    /// For a collapsed member, configuring it through one case is enough.
    /// </summary>
    public PolymorphicMemberBuilder Property<TCase>(Expression<Func<TCase, object?>> memberSelector)
        where TCase : class =>
        _inner.ConfigureMember(memberSelector);

    /// <summary>
    /// Stores members that share a name and type in a single column. The column is <c>NOT NULL</c> when
    /// every case has the member, it is non-nullable, and the union property is not nullable.
    /// </summary>
    public PolymorphicUnionBuilder<TUnion> CollapseSharedMembers()
    {
        _inner.CollapseSharedMembers();
        return this;
    }

    internal void Apply(EntityTypeBuilder ownerBuilder)
    {
        var property = $"'{ownerBuilder.Metadata.ClrType.Name}.{_inner.Navigation.Name}'";
        var cases = typeof(TUnion).GetConstructors()
            .Where(constructor => constructor.GetParameters().Length == 1)
            .Select(constructor => constructor.GetParameters()[0].ParameterType)
            .ToArray();

        foreach (var type in _inner.SubtypeTypes)
        {
            if (!cases.Contains(type))
            {
                throw new InvalidOperationException(
                    $"'{type}' is not a case of union '{typeof(TUnion)}' mapped by {property}.");
            }
        }

        foreach (var type in cases)
        {
            if (!type.IsClass || type.IsAbstract || ScalarMemberDiscovery.IsScalar(type))
            {
                throw new InvalidOperationException(
                    $"Case '{type}' of the union mapped by {property} is not supported: a case must be a concrete class.");
            }

            if (!_inner.SubtypeTypes.Contains(type))
            {
                throw new InvalidOperationException(
                    $"Case '{type}' of the union mapped by {property} is not registered. " +
                    $"Add HasCase<{type.Name}>(...).");
            }

            var unmapped = type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(member => member.GetIndexParameters().Length == 0
                    && (!member.CanRead || !ScalarMemberDiscovery.IsScalar(member.PropertyType)))
                .Concat<MemberInfo>(type.GetFields(BindingFlags.Public | BindingFlags.Instance))
                .FirstOrDefault();
            if (unmapped is not null)
            {
                throw new InvalidOperationException(
                    $"Member '{type.Name}.{unmapped.Name}' of the union mapped by {property} cannot be stored in a " +
                    "column: only readable properties of a simple type can.");
            }
        }

        _inner.Apply(ownerBuilder);
    }
}
#endif
