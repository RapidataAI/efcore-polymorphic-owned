using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace PolymorphicOwned.EntityFrameworkCore.Configuration;

/// <summary>
/// Configures the column a single subtype member flattens to. Returned by
/// <see cref="PolymorphicOwnedBuilder{TValue}.Property"/>.
/// </summary>
public sealed class PolymorphicMemberBuilder
{
    private readonly MemberOverride _override;

    internal PolymorphicMemberBuilder(MemberOverride memberOverride)
    {
        _override = memberOverride;
    }

    /// <summary>Sets an explicit column name, overriding convention (and naming-convention plugins).</summary>
    public PolymorphicMemberBuilder HasColumnName(string columnName)
    {
        _override.ColumnName = columnName;
        return this;
    }

    /// <summary>Sets the maximum length of the column.</summary>
    public PolymorphicMemberBuilder HasMaxLength(int maxLength)
    {
        _override.Facets.Add(property => property.HasMaxLength(maxLength));
        return this;
    }

    /// <summary>Sets the precision and scale of the column.</summary>
    public PolymorphicMemberBuilder HasPrecision(int precision, int? scale = null)
    {
        _override.Facets.Add(property => _ = scale is { } digits
            ? property.HasPrecision(precision, digits)
            : property.HasPrecision(precision));
        return this;
    }
}

/// <summary>Mutable record of a per-member column override, keyed by (subtype, member name).</summary>
internal sealed class MemberOverride
{
    public required Type Subtype { get; init; }

    public required string MemberName { get; init; }

    public string? ColumnName { get; set; }

    public List<Action<PropertyBuilder>> Facets { get; } = new();
}
