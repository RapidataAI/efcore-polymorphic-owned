#if NET11_0_OR_GREATER
using Microsoft.EntityFrameworkCore;

namespace PolymorphicOwned.EntityFrameworkCore.Tests.Model;

public union DeliveryFee(DeliveryFee.Standard, DeliveryFee.Express)
{
    // Computed on the union, so it must not become a column.
    public decimal Price => this switch
    {
        Standard standard => standard.Price,
        Express express => express.Price,
    };

    public sealed record Standard
    {
        public required decimal Price { get; init; }

        public required bool FlagA { get; init; }

        public required bool FlagB { get; init; }
    }

    public sealed record Express
    {
        public required decimal Price { get; init; }

        public required bool FlagC { get; init; }

        public static Uri? HelpPage { get; set; }
    }
}

public class Parcel
{
    public int Id { get; set; }

    public required DeliveryFee Fee { get; set; }
}

public sealed class FragileParcel : Parcel
{
    public string? Note { get; set; }
}

public sealed class ParcelContext : DbContext
{
    public ParcelContext(DbContextOptions<ParcelContext> options)
        : base(options)
    {
    }

    public DbSet<Parcel> Parcels => Set<Parcel>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Parcel>(parcel =>
        {
            parcel.ToTable("parcels");
            parcel.OwnsPolymorphic(p => p.Fee, poly =>
            {
                poly.HasDiscriminatorColumn("_t", maxLength: 16);
                poly.HasCase<DeliveryFee.Standard>("standard");
                poly.HasCase<DeliveryFee.Express>("express");
                poly.CollapseSharedMembers();
                poly.Property((DeliveryFee.Standard fee) => fee.Price).HasPrecision(12, 10);
            });
        });
    }
}

public sealed class FragileParcelContext : DbContext
{
    public FragileParcelContext(DbContextOptions<FragileParcelContext> options)
        : base(options)
    {
    }

    public DbSet<Parcel> Parcels => Set<Parcel>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Parcel>().OwnsPolymorphic(p => p.Fee, poly =>
        {
            poly.HasCase<DeliveryFee.Standard>("standard");
            poly.HasCase<DeliveryFee.Express>("express");
        });
        modelBuilder.Entity<FragileParcel>();
    }
}

/// <summary>The same table as <see cref="ParcelContext"/>, mapped by hand through private fields.</summary>
public sealed class HandWrittenParcelContext : DbContext
{
    public HandWrittenParcelContext(DbContextOptions<HandWrittenParcelContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<HandWrittenParcel>(parcel =>
        {
            parcel.ToTable("parcels");
            parcel.Property<string>("_type").HasColumnName("_t").HasMaxLength(16);
            parcel.Property<decimal>("_price").HasColumnName("price").HasPrecision(12, 10);
            parcel.Property<bool?>("_flagA").HasColumnName("flag_a");
            parcel.Property<bool?>("_flagB").HasColumnName("flag_b");
            parcel.Property<bool?>("_flagC").HasColumnName("flag_c");
        });
    }

    private sealed class HandWrittenParcel
    {
#pragma warning disable CS0169, CS0414
        private readonly string _type = "standard";
        private readonly decimal _price;
        private readonly bool? _flagA;
        private readonly bool? _flagB;
        private readonly bool? _flagC;
#pragma warning restore CS0169, CS0414

        public int Id { get; set; }
    }
}

public union Reward(Reward.Voucher, Reward.Points)
{
    public sealed record Voucher
    {
        public required string Label { get; init; }

        public string? Remark { get; init; }
    }

    public sealed record Points
    {
        public required string Label { get; init; }

        public string? Remark { get; init; }

        public required int Amount { get; init; }
    }
}

public sealed class Customer
{
    public int Id { get; set; }

    public Reward? Reward { get; set; }
}

public sealed class CustomerContext : DbContext
{
    public CustomerContext(DbContextOptions<CustomerContext> options)
        : base(options)
    {
    }

    public DbSet<Customer> Customers => Set<Customer>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Customer>().OwnsPolymorphic(c => c.Reward, poly =>
        {
            poly.HasCase<Reward.Voucher>("voucher");
            poly.HasCase<Reward.Points>("points");
            poly.CollapseSharedMembers();
            poly.Property((Reward.Voucher voucher) => voucher.Label).HasColumnName("label").HasMaxLength(40);
        });
    }
}

public union Flat(Flat.Rate)
{
    public sealed record Rate(string Text)
    {
        public Rate(int text, int original)
            : this($"{text}/{original}")
        {
        }

        public int? Original { get; init; }
    }
}

public interface ILabel;

public sealed class TextLabel : ILabel
{
    public string Text { get; set; } = string.Empty;
}

public sealed class LabelledParcel
{
    public int Id { get; set; }

    public required Flat Fee { get; set; }

    public ILabel Label { get; set; } = new TextLabel();
}

public union Money(Money.Net)
{
    public sealed record Net
    {
        private readonly int _amount;

        public Net(int amount)
        {
            _amount = amount;
        }

        public int Total => _amount;
    }
}

public union Weight(Weight.Gross)
{
    public sealed record Gross
    {
        private readonly int _grams;

        public Gross(int grams)
        {
            _grams = grams;
        }

        public int InGrams() => _grams;
    }
}

public union Source(Source.Web)
{
    public sealed record Web
    {
        private readonly Uri _url = new("https://example.com");

        public Uri Url => _url;
    }
}

public union Limit(Limit.Daily)
{
    public sealed record Daily
    {
        public required int Count;
    }
}

public union Access(Access.Pin)
{
    public sealed record Pin
    {
        private string _code = string.Empty;

        public required string Code
        {
            init => _code = value;
        }

        public string Masked() => new('*', _code.Length);
    }
}

public union Rebate(Rebate.Fixed)
{
    public sealed record Fixed
    {
        public Fixed(int cents)
        {
            Cents = cents;
        }

        public int? Cents { get; init; }
    }
}

public sealed class Badge
{
    public int Id { get; set; }

    public string? Text { get; set; }

    public required Flat Fee { get; set; }
}

public class Crate
{
#pragma warning disable CS0169
    private readonly string? _kind;
#pragma warning restore CS0169

    public int Id { get; set; }

    public required Flat Fee { get; set; }
}

public sealed class NamedCrate : Crate
{
    public ILabel Label { get; set; } = new TextLabel();
}

public sealed class Tariff
{
    public int Id { get; set; }

    public required Money Amount { get; set; }

    public required Weight Weight { get; set; }

    public required Source Source { get; set; }

    public required Limit Limit { get; set; }

    public required Access Access { get; set; }

    public required Rebate Discount { get; set; }
}

public sealed class LabelledParcelContext : DbContext
{
    public LabelledParcelContext(DbContextOptions<LabelledParcelContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<LabelledParcel>()
            .Ignore(p => p.Label)
            .OwnsPolymorphic(p => p.Fee, poly => poly.HasCase<Flat.Rate>("rate"));
}

public class Vehicle
{
    public int Id { get; set; }
}

public sealed class Truck : Vehicle
{
    public required DeliveryFee Fee { get; set; }
}

public sealed class VehicleContext : DbContext
{
    public VehicleContext(DbContextOptions<VehicleContext> options)
        : base(options)
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Vehicle>();
        modelBuilder.Entity<Truck>().OwnsPolymorphic(t => t.Fee, poly =>
        {
            poly.HasCase<DeliveryFee.Standard>("standard");
            poly.HasCase<DeliveryFee.Express>("express");
            poly.CollapseSharedMembers();
        });
    }
}
#endif
