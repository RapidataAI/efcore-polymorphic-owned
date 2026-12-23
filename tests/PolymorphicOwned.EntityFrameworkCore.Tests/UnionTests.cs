#if NET11_0_OR_GREATER
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Migrations;
using PolymorphicOwned.EntityFrameworkCore.Configuration;
using PolymorphicOwned.EntityFrameworkCore.Interceptors;
using PolymorphicOwned.EntityFrameworkCore.Tests.Infrastructure;
using PolymorphicOwned.EntityFrameworkCore.Tests.Model;
using Shouldly;
using Xunit;

namespace PolymorphicOwned.EntityFrameworkCore.Tests;

[Collection(PostgresCollection.Name)]
public sealed class UnionTests : DatabaseTestBase
{
    private static readonly DeliveryFee.Standard StandardFee = new() { Price = 1.25m, FlagA = true, FlagB = false };
    private static readonly DeliveryFee.Express ExpressFee = new() { Price = 9.5m, FlagC = true };

    public UnionTests(PostgresFixture postgres)
        : base(postgres)
    {
    }

    [Fact]
    public async Task Reads_back_each_case()
    {
        foreach (var backend in await SeedParcels())
        {
            await using var read = backend.NewContext();
            var parcels = await read.Parcels.OrderBy(p => p.Id).ToListAsync();

            parcels.Select(p => p.Fee.Value).ShouldBe(new object[] { StandardFee, ExpressFee }, backend.Name);
            parcels[1].Fee.Price.ShouldBe(9.5m, backend.Name);
        }
    }

    [Fact]
    public async Task Saves_another_case_but_not_an_equal_value()
    {
        foreach (var backend in await SeedParcels())
        {
            await using (var ctx = backend.NewContext())
            {
                var parcel = await ctx.Parcels.OrderBy(p => p.Id).FirstAsync();
                (await ctx.SaveChangesAsync()).ShouldBe(0, backend.Name);

                parcel.Fee = StandardFee with { };
                (await ctx.SaveChangesAsync()).ShouldBe(0, backend.Name);

                parcel.Fee = ExpressFee;
                (await ctx.SaveChangesAsync()).ShouldBe(1, backend.Name);
            }

            await using var read = backend.NewContext();
            (await read.Parcels.CountAsync(p => EF.Property<bool?>(p, "FlagA") == null)).ShouldBe(2, backend.Name);
            (await read.Parcels.OrderBy(p => p.Id).FirstAsync()).Fee.Value.ShouldBe(ExpressFee, backend.Name);
        }
    }

    [Fact]
    public async Task Projects_filters_and_sorts()
    {
        foreach (var backend in await SeedParcels())
        {
            await using var read = backend.NewContext();

            var projected = await read.Parcels.OrderBy(p => p.Id).Select(p => new { p.Id, p.Fee }).ToListAsync();
            projected.Select(p => p.Fee.Value).ShouldBe(new object[] { StandardFee, ExpressFee }, backend.Name);
            (await read.Parcels.OrderBy(p => p.Id).Select(p => p.Fee.Price).ToListAsync())
                .ShouldBe(new[] { 1.25m, 9.5m }, ignoreOrder: false, backend.Name);

            (await read.Parcels.Where(p => p.Fee.Value is DeliveryFee.Express).Select(p => p.Fee).SingleAsync())
                .Value.ShouldBe(ExpressFee, backend.Name);
            (await read.Parcels.SingleAsync(p => ((DeliveryFee.Standard)p.Fee.Value!).FlagA))
                .Fee.Value.ShouldBe(StandardFee, backend.Name);

            // A collapsed column is shared, so the cast alone does not restrict the case.
            (await read.Parcels
                    .Where(p => ((DeliveryFee.Standard)p.Fee.Value!).Price > 1)
                    .OrderByDescending(p => EF.Property<decimal>(p, "Price"))
                    .Select(p => EF.Property<decimal>(p, "Price"))
                    .FirstAsync())
                .ShouldBe(9.5m, backend.Name);
        }
    }

    [Fact]
    public void Rejects_filters_that_cannot_run_in_the_database()
    {
        using var ctx = new ParcelContext(BuildSqlite<ParcelContext>());

        Should.Throw<InvalidOperationException>(() => ctx.Parcels.Where(p => p.Fee.Price > 1).ToList());
        Should.Throw<InvalidOperationException>(() => ctx.Parcels.OrderBy(p => p.Fee.Price).ToList());
        Should.Throw<InvalidOperationException>(() => ctx.Parcels.Any(p => p.Fee.Value == null));
    }

    [Fact]
    public async Task Projects_with_the_layout_of_each_context()
    {
        var collapsed = BuildSqlite<ParcelContext>();
        var separate = BuildSqlite<FragileParcelContext>();
        await Seed(collapsed);
        await using (var ctx = new FragileParcelContext(separate))
        {
            await ctx.Database.EnsureCreatedAsync();
            ctx.Add(new Parcel { Fee = ExpressFee });
            await ctx.SaveChangesAsync();
        }

        for (var i = 0; i < 2; i++)
        {
            await using var first = new ParcelContext(collapsed);
            await using var second = new FragileParcelContext(separate);
            (await first.Parcels.OrderByDescending(p => p.Id).Select(p => p.Fee).FirstAsync()).Value.ShouldBe(ExpressFee);
            (await second.Parcels.Select(p => p.Fee).SingleAsync()).Value.ShouldBe(ExpressFee);
        }
    }

    [Theory]
    [InlineData("_t = 'pigeon'", "column '_t': 'pigeon' is not a registered case")]
    [InlineData("flag_a = NULL", "column 'flag_a': member 'Standard.FlagA' is not nullable")]
    public async Task Rejects_stored_values_that_do_not_fit_the_union(string change, string expected)
    {
        foreach (var backend in await SeedParcels())
        {
            await using var ctx = backend.NewContext();
#pragma warning disable EF1002 // The fragments are constants of this test.
            await ctx.Database.ExecuteSqlRawAsync($"UPDATE parcels SET {change} WHERE _t = 'standard'");
#pragma warning restore EF1002

            var tracked = await Should.ThrowAsync<InvalidOperationException>(() => ctx.Parcels.ToListAsync());
            tracked.Message.ShouldContain("'Parcel.Fee'");
            tracked.Message.ShouldContain(expected);

            var options = (DbContextOptions<ParcelContext>)ctx.GetService<IDbContextOptions>();
            await using var sensitive = new ParcelContext(
                new DbContextOptionsBuilder<ParcelContext>(options).EnableSensitiveDataLogging().Options);
            (await Should.ThrowAsync<InvalidOperationException>(() => sensitive.Parcels.ToListAsync()))
                .Message.ShouldContain(expected.Insert(expected.IndexOf(':', StringComparison.Ordinal), " (Id = 1)"));

            var projected = await Should.ThrowAsync<InvalidOperationException>(
                () => ctx.Parcels.Select(p => p.Fee).ToListAsync());
            projected.Message.ShouldContain(expected);
        }
    }

    [Theory]
    [InlineData("_t", "_t")]
    [InlineData("price", "Price")]
    public async Task Rejects_null_in_a_column_that_must_not_be_null(string column, string property)
    {
        var options = BuildPostgres<ParcelContext>(snakeCase: true);
        await Seed(options);
        await using var ctx = new ParcelContext(
            new DbContextOptionsBuilder<ParcelContext>(options).EnableDetailedErrors().Options);
#pragma warning disable EF1002 // The fragments are constants of this test.
        await ctx.Database.ExecuteSqlRawAsync(
            $"ALTER TABLE parcels ALTER COLUMN {column} DROP NOT NULL; UPDATE parcels SET {column} = NULL");
#pragma warning restore EF1002

        (await Should.ThrowAsync<InvalidOperationException>(() => ctx.Parcels.ToListAsync()))
            .Message.ShouldContain($"'Parcel.{property}'");

        // Without detailed errors the provider reports the column.
        await using var plain = new ParcelContext(options);
        (await Should.ThrowAsync<InvalidCastException>(() => plain.Parcels.ToListAsync()))
            .Message.ShouldContain($"'{column}'");
    }

    [Fact]
    public async Task Rejects_a_null_discriminator_for_a_non_nullable_union()
    {
        foreach (var backend in await SeedParcels())
        {
            await using var ctx = backend.NewContext();
            var unmatched = ctx.Parcels.LeftJoin(ctx.Parcels, p => p.Id, q => -q.Id, (p, q) => q!.Fee);

            (await Should.ThrowAsync<InvalidOperationException>(() => unmatched.ToListAsync())).Message.ShouldBe(
                "Cannot read union property 'Parcel.Fee', column '_t': it is null, but the property is not nullable.");
        }
    }

    [Fact]
    public async Task Rejects_reads_and_saves_without_the_interceptors()
    {
        var options = BuildPostgres<ParcelContext>(snakeCase: true);
        await Seed(options);
        await using var configured = new ParcelContext(options);
        await using var ctx = new ParcelContext(new DbContextOptionsBuilder<ParcelContext>()
            .UseNpgsql(configured.Database.GetConnectionString())
            .UseSnakeCaseNamingConvention()
            .Options);

        await using var partial = new ParcelContext(new DbContextOptionsBuilder<ParcelContext>()
            .UseNpgsql(configured.Database.GetConnectionString())
            .AddInterceptors(new PolymorphicMaterializationInterceptor())
            .Options);

        await ShouldNameTheMissingCall(() => partial.Parcels.ToListAsync());
        await ShouldNameTheMissingCall(() => ctx.Parcels.ToListAsync());
        await ShouldNameTheMissingCall(() => ctx.Parcels.AsNoTracking().ToListAsync());
        await ShouldNameTheMissingCall(() => ctx.Parcels.Select(p => p.Fee).ToListAsync());
        await ShouldNameTheMissingCall(() => ctx.Parcels.FindAsync(1).AsTask());
        Should.Throw<InvalidOperationException>(() => ctx.Parcels.AsNoTracking().First())
            .Message.ShouldContain("UsePolymorphicOwned()");
        ctx.Parcels.Add(new Parcel { Fee = ExpressFee });
        await ShouldNameTheMissingCall(() => ctx.SaveChangesAsync());

        // Design-time tools only need the model.
        ctx.GetService<IMigrationsModelDiffer>()
            .HasDifferences(null, ctx.GetService<IDesignTimeModel>().Model.GetRelationalModel()).ShouldBeTrue();
        (await configured.Parcels.CountAsync()).ShouldBe(2);

        static async Task ShouldNameTheMissingCall(Func<Task> action) =>
            (await Should.ThrowAsync<InvalidOperationException>(action)).Message.ShouldBe(
                "Union property 'Parcel.Fee' cannot be read or saved, because 'ParcelContext' is missing the " +
                "interceptors. Call UsePolymorphicOwned() on its options builder.");
    }

    [Fact]
    public async Task Rejects_a_union_without_a_case()
    {
        await using var ctx = new ParcelContext(BuildSqlite<ParcelContext>());
        ctx.Parcels.Add(new Parcel { Fee = default });

        (await Should.ThrowAsync<InvalidOperationException>(() => ctx.SaveChangesAsync()))
            .Message.ShouldContain("'Parcel.Fee' holds no case");
    }

    [Fact]
    public async Task Rejects_saving_null_in_a_non_nullable_member()
    {
        await using var ctx = new CustomerContext(BuildSqlite<CustomerContext>());
        ctx.Customers.Add(new Customer { Reward = new Reward.Voucher { Label = null! } });

        (await Should.ThrowAsync<InvalidOperationException>(() => ctx.SaveChangesAsync()))
            .Message.ShouldContain("column 'label': member 'Voucher.Label' is not nullable");
    }

    [Fact]
    public async Task Nullable_union_maps_to_null_columns()
    {
        foreach (var backend in Backends<CustomerContext>())
        {
            var voucher = new Reward.Voucher { Label = "ten" };
            await using (var ctx = backend.NewContext())
            {
                await ctx.Database.EnsureCreatedAsync();
                ctx.Customers.AddRange(new Customer(), new Customer { Reward = voucher });
                await ctx.SaveChangesAsync();
            }

            await using (var ctx = backend.NewContext())
            {
                (await ctx.Customers.OrderBy(c => c.Id).Select(c => c.Reward).ToListAsync())
                    .Select(reward => reward?.Value).ShouldBe(new object?[] { null, voucher }, backend.Name);
                var match = await ctx.Customers.SingleAsync(c => c.Reward!.Value.Value is Reward.Voucher);
                match.Reward!.Value.Value.ShouldBe(voucher, backend.Name);
                match.Reward = null;
                await ctx.SaveChangesAsync();
            }

            await using var read = backend.NewContext();
            (await read.Customers.ToListAsync()).ShouldAllBe(c => c.Reward == null);
            (await read.Customers.CountAsync(c => EF.Property<string?>(c, "Label") == null)).ShouldBe(2, backend.Name);
        }
    }

    [Fact]
    public async Task Rejects_a_null_discriminator_beside_stored_values()
    {
        foreach (var backend in Backends<CustomerContext>())
        {
            await using var ctx = backend.NewContext();
            await ctx.Database.EnsureCreatedAsync();
            ctx.Customers.Add(new Customer { Reward = new Reward.Voucher { Label = "ten" } });
            await ctx.SaveChangesAsync();
            await ctx.Customers.ExecuteUpdateAsync(set => set.SetProperty(c => EF.Property<string?>(c, "Reward_type"), (string?)null));

            await using var read = backend.NewContext();
            (await Should.ThrowAsync<InvalidOperationException>(() => read.Customers.ToListAsync()))
                .Message.ShouldContain("it is null, but column 'label' is not");
        }
    }

    [Fact]
    public async Task Reads_a_case_through_the_constructor_that_fits_its_members()
    {
        var options = BuildSqlite<LabelledParcelContext>();
        Flat.Rate rate = new("ten") { Original = 12 };
        await using (var ctx = new LabelledParcelContext(options))
        {
            await ctx.Database.EnsureCreatedAsync();
            ctx.Add(new LabelledParcel { Fee = rate });
            await ctx.SaveChangesAsync();
        }

        await using var read = new LabelledParcelContext(options);
        (await read.Set<LabelledParcel>().SingleAsync()).Fee.Value.ShouldBe(rate);
    }

    [Fact]
    public async Task Rejects_a_missing_shared_value_on_a_derived_entity()
    {
        foreach (var backend in Backends<VehicleContext>())
        {
            await using (var ctx = backend.NewContext())
            {
                await ctx.Database.EnsureCreatedAsync();
                ctx.AddRange(new Vehicle(), new Truck { Fee = ExpressFee });
                await ctx.SaveChangesAsync();
            }

            await using var read = backend.NewContext();
            (await read.Set<Truck>().SingleAsync()).Fee.Value.ShouldBe(ExpressFee, backend.Name);

            // The other entity types of the table make the column nullable, so the provider does not object.
            await read.Set<Truck>().ExecuteUpdateAsync(set => set.SetProperty(t => EF.Property<decimal?>(t, "Price"), (decimal?)null));
            await using var broken = backend.NewContext();
            (await Should.ThrowAsync<InvalidOperationException>(() => broken.Set<Truck>().ToListAsync()))
                .Message.ShouldContain("member 'Express.Price' is not nullable");
            (await Should.ThrowAsync<InvalidOperationException>(() => broken.Set<Truck>().Select(t => t.Fee).ToListAsync()))
                .Message.ShouldContain("member 'Express.Price' is not nullable");
        }
    }

    [Fact]
    public async Task Reads_a_union_declared_on_a_base_entity()
    {
        var options = BuildSqlite<FragileParcelContext>();
        await using (var ctx = new FragileParcelContext(options))
        {
            await ctx.Database.EnsureCreatedAsync();
            ctx.Add(new FragileParcel { Fee = ExpressFee });
            await ctx.SaveChangesAsync();
        }

        await using var read = new FragileParcelContext(options);
        (await read.Parcels.SingleAsync()).ShouldBeOfType<FragileParcel>().Fee.Value.ShouldBe(ExpressFee);
        (await read.Set<FragileParcel>().Select(p => p.Fee).SingleAsync()).Value.ShouldBe(ExpressFee);
    }

    [Fact]
    public async Task Replaces_a_hand_written_mapping_without_a_migration()
    {
        await using var union = new ParcelContext(BuildPostgres<ParcelContext>(snakeCase: true));
        await using var handWritten =
            new HandWrittenParcelContext(BuildPostgres<HandWrittenParcelContext>(snakeCase: true));

        var differ = union.GetService<IMigrationsModelDiffer>();
        var unionModel = union.GetService<IDesignTimeModel>().Model.GetRelationalModel();
        var handWrittenModel = handWritten.GetService<IDesignTimeModel>().Model.GetRelationalModel();
        differ.GetDifferences(handWrittenModel, unionModel).ShouldBeEmpty();
        differ.GetDifferences(unionModel, handWrittenModel).ShouldBeEmpty();

        await union.Database.EnsureCreatedAsync();
        var columns = await union.Database.SqlQuery<string>(
            $"""
            SELECT a.attname || ' ' || format_type(a.atttypid, a.atttypmod)
                   || CASE WHEN a.attnotnull THEN ' not null' ELSE '' END AS "Value"
            FROM pg_attribute a
            WHERE a.attrelid = 'parcels'::regclass AND a.attnum > 0
            """).ToListAsync();
        columns.ShouldBe(
            new[]
            {
                "id integer not null",
                "_t character varying(16) not null",
                "price numeric(12,10) not null",
                "flag_a boolean",
                "flag_b boolean",
                "flag_c boolean",
            },
            ignoreOrder: true);
    }

    [Fact]
    public void Rejects_incomplete_or_wrong_configuration()
    {
        ConfigurationError(poly => poly.HasCase<DeliveryFee.Standard>("standard"))
            .ShouldContain("Add HasCase<Express>(...)");
        ConfigurationError(poly => poly.HasCase<Reward.Voucher>("voucher"))
            .ShouldContain("is not a case of union");
        ConfigurationError(poly =>
            {
                AddBothCases(poly);
                poly.Property((Reward.Voucher voucher) => voucher.Label).HasMaxLength(4);
            })
            .ShouldContain("'Voucher.Label' is configured on union 'Parcel.Fee'");
        ConfigurationError(AddBothCases, parcel => parcel.Property<bool>("FlagC"))
            .ShouldContain("already has one");
        ConfigurationError(AddBothCases, parcel => parcel.OwnsPolymorphic(p => p.Fee, AddBothCases))
            .ShouldContain("already has one");
        ConfigurationError(poly =>
            {
                AddBothCases(poly);
                poly.HasDiscriminatorColumn("FlagC");
            })
            .ShouldContain("needs a property 'FlagC'");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Rejects_a_class_hierarchy_that_shares_a_column_with_a_union(bool unionFirst)
    {
        var shipment = new ModelBuilder().Entity<LabelledParcel>();
        Action[] mappings =
        {
            () => shipment.OwnsPolymorphic(s => s.Fee, poly => poly.HasCase<Flat.Rate>("rate")),
            () => shipment.OwnsPolymorphic(s => s.Label, poly => poly.HasDerivedType<TextLabel>("text")),
        };

        Should.Throw<InvalidOperationException>(() =>
            {
                mappings[unionFirst ? 0 : 1]();
                mappings[unionFirst ? 1 : 0]();
            })
            .Message.ShouldContain("needs a property 'Text'");
    }

    [Fact]
    public void Rejects_a_union_that_shares_a_name_with_an_ignored_or_derived_property()
    {
        var ignored = new ModelBuilder().Entity<Badge>();
        ignored.Ignore(b => b.Text);
        var hierarchy = new ModelBuilder();
        hierarchy.Entity<NamedCrate>().HasBaseType<Crate>();
        hierarchy.Entity<NamedCrate>().OwnsPolymorphic(c => c.Label, poly => poly.HasDerivedType<TextLabel>("text"));

        Should.Throw<InvalidOperationException>(() =>
                ignored.OwnsPolymorphic(b => b.Fee, poly => poly.HasCase<Flat.Rate>("rate")))
            .Message.ShouldContain("needs a property 'Text'");
        Should.Throw<InvalidOperationException>(() => new ModelBuilder().Entity<Crate>()
                .OwnsPolymorphic(c => c.Fee, poly => poly.HasDiscriminatorColumn("_kind").HasCase<Flat.Rate>("rate")))
            .Message.ShouldContain("needs a property '_kind'");
        Should.Throw<InvalidOperationException>(() =>
                hierarchy.Entity<Crate>().OwnsPolymorphic(c => c.Fee, poly => poly.HasCase<Flat.Rate>("rate")))
            .Message.ShouldContain("needs a property 'Text'");
    }

    [Fact]
    public void Rejects_a_member_that_cannot_be_read_back()
    {
        Should.Throw<InvalidOperationException>(() => new ModelBuilder().Entity<Tariff>()
                .OwnsPolymorphic(t => t.Amount, poly => poly.HasCase<Money.Net>("net")))
            .Message.ShouldContain("'Net.Total' on union 'Tariff.Amount' would be stored but not read back");
        Should.Throw<InvalidOperationException>(() => new ModelBuilder().Entity<Tariff>()
                .OwnsPolymorphic(t => t.Weight, poly => poly.HasCase<Weight.Gross>("gross")))
            .Message.ShouldContain("'Gross' of union 'Tariff.Weight' takes a constructor value that is not stored");
        Should.Throw<InvalidOperationException>(() => new ModelBuilder().Entity<Tariff>()
                .OwnsPolymorphic(t => t.Source, poly => poly.HasCase<Source.Web>("web")))
            .Message.ShouldContain("'Web.Url' of the union mapped by 'Tariff.Source'");
        Should.Throw<InvalidOperationException>(() => new ModelBuilder().Entity<Tariff>()
                .OwnsPolymorphic(t => t.Limit, poly => poly.HasCase<Limit.Daily>("daily")))
            .Message.ShouldContain("'Daily.Count' of the union mapped by 'Tariff.Limit'");
        Should.Throw<InvalidOperationException>(() => new ModelBuilder().Entity<Tariff>()
                .OwnsPolymorphic(t => t.Access, poly => poly.HasCase<Access.Pin>("pin")))
            .Message.ShouldContain("'Pin.Code' of the union mapped by 'Tariff.Access'");
        Should.Throw<InvalidOperationException>(() => new ModelBuilder().Entity<Tariff>()
                .OwnsPolymorphic(t => t.Discount, poly => poly.HasCase<Rebate.Fixed>("fixed")))
            .Message.ShouldContain("'Fixed' of union 'Tariff.Discount' takes a constructor value that is not stored");
    }

    [Fact]
    public void Rejects_conflicting_settings_for_a_collapsed_column()
    {
        ConflictError(standard => standard.HasPrecision(12, 10), express => express.HasPrecision(5, 2))
            .ShouldContain("'Price' on union 'Parcel.Fee' is configured with different precisions: (12, 10) and (5, 2)");
        ConflictError(standard => standard.HasMaxLength(4), express => express.HasMaxLength(5))
            .ShouldContain("different maximum lengths: 4 and 5");
        ConflictError(standard => standard.HasColumnName("a"), express => express.HasColumnName("b"))
            .ShouldContain("different column names: a and b");

        new ModelBuilder().Entity<Parcel>().OwnsPolymorphic(p => p.Fee, poly => ConfigurePrice(
            poly,
            standard => standard.HasPrecision(12, 10).HasColumnName("a"),
            express => express.HasPrecision(12, 10).HasMaxLength(4)));

        static string ConflictError(Action<PolymorphicMemberBuilder> standard, Action<PolymorphicMemberBuilder> express) =>
            ConfigurationError(poly => ConfigurePrice(poly, standard, express));

        static void ConfigurePrice(
            PolymorphicUnionBuilder<DeliveryFee> poly,
            Action<PolymorphicMemberBuilder> standard,
            Action<PolymorphicMemberBuilder> express)
        {
            AddBothCases(poly);
            poly.CollapseSharedMembers();
            standard(poly.Property((DeliveryFee.Standard fee) => fee.Price));
            express(poly.Property((DeliveryFee.Express fee) => fee.Price));
        }
    }

    private static void AddBothCases(PolymorphicUnionBuilder<DeliveryFee> poly)
    {
        poly.HasCase<DeliveryFee.Standard>("standard");
        poly.HasCase<DeliveryFee.Express>("express");
    }

    private static string ConfigurationError(
        Action<PolymorphicUnionBuilder<DeliveryFee>> configure,
        Action<EntityTypeBuilder<Parcel>>? before = null)
    {
        var parcel = new ModelBuilder().Entity<Parcel>();
        before?.Invoke(parcel);
        return Should.Throw<InvalidOperationException>(() => parcel.OwnsPolymorphic(p => p.Fee, configure)).Message;
    }

    private async Task<IReadOnlyList<Backend<ParcelContext>>> SeedParcels()
    {
        var backends = Backends<ParcelContext>(snakeCase: true).ToList();
        foreach (var backend in backends)
        {
            await using var ctx = backend.NewContext();
            await Seed(ctx);
        }

        return backends;
    }

    private static async Task Seed(DbContextOptions<ParcelContext> options)
    {
        await using var ctx = new ParcelContext(options);
        await Seed(ctx);
    }

    private static async Task Seed(ParcelContext ctx)
    {
        await ctx.Database.EnsureCreatedAsync();
        ctx.Parcels.Add(new Parcel { Fee = StandardFee });
        await ctx.SaveChangesAsync();
        ctx.Parcels.Add(new Parcel { Fee = ExpressFee });
        await ctx.SaveChangesAsync();
    }
}
#endif
