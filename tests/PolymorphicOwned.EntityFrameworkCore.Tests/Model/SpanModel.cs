using Microsoft.EntityFrameworkCore;
using PolymorphicOwned.EntityFrameworkCore;

namespace PolymorphicOwned.EntityFrameworkCore.Tests.Model;

public interface ISpan;

/// <summary>Only the longer constructor restores <c>Lower</c>, although it does not take <c>Upper</c> as nullable.</summary>
public sealed class BoundedSpan : ISpan
{
    private readonly int _lower;

    public BoundedSpan(int lower, int upper)
    {
        _lower = lower;
        Upper = upper;
    }

    public BoundedSpan(int? upper)
    {
        Upper = upper;
    }

    public int Lower => _lower;

    public int? Upper { get; private set; }
}

public sealed class OpenSpan : ISpan
{
    public OpenSpan()
    {
        ConstructorRan = true;
    }

    public int Start { get; set; }

    internal bool ConstructorRan { get; }
}

public sealed class SpanOwner
{
    public int Id { get; set; }

    public ISpan Span { get; set; } = default!;
}

public sealed class SpanContext(DbContextOptions<SpanContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<SpanOwner>()
            .OwnsPolymorphic(o => o.Span, poly =>
            {
                poly.HasDerivedType<BoundedSpan>("bounded");
                poly.HasDerivedType<OpenSpan>("open");
            });
}
