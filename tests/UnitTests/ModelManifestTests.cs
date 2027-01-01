using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using ReadonlyDbContextGenerator.Design;

namespace UnitTests;

/// <summary>
/// The EF model manifest (<c>{Namespace}.{Context}.readonlymodel.json</c>) written by ReadonlyDbContextGenerator.Design
/// from the real model, and read by the generator as an additional file. The domain is in another assembly, where the
/// generator reads <c>HasField("items")</c> with a constant name and otherwise infers from names: a field named by a value
/// it cannot evaluate (here a static readonly string, as in configuration it does not see) is invisible without the manifest.
/// </summary>
public class ModelManifestTests
{
    private const string Domain = """
        using System;
        using System.Collections.Generic;

        namespace Shop.Domain
        {
            public abstract class Entity
            {
                public int Id { get; protected set; }
            }

            public sealed class CustomerId
            {
                public CustomerId(Guid value) { Value = value; }
                public Guid Value { get; }
            }

            public class OrderLine : Entity
            {
                private OrderLine() { }
                public OrderLine(string sku) { Sku = sku; }
                public string Sku { get; private set; } = "";
            }

            public class Order : Entity
            {
                private readonly List<OrderLine> items = new();
                private Order() { }
                public Order(string number) { Number = number; }
                public string Number { get; private set; } = "";
                public IReadOnlyCollection<OrderLine> Lines => items;
                public void Add(string sku) => items.Add(new OrderLine(sku));
            }

            public abstract class LineOwner : Entity
            {
                protected readonly List<OrderLine> lineItems = new();
                public void Add(string sku) => lineItems.Add(new OrderLine(sku));
            }

            public class Basket : LineOwner
            {
                private Basket() { }
                public Basket(string owner) { Owner = owner; }
                public string Owner { get; private set; } = "";
                public IReadOnlyCollection<OrderLine> Lines => lineItems;
            }

            public class Address
            {
                private string streetValue = "";
                private Address() { }
                public Address(string street) { streetValue = street; }
                public string Street => streetValue;
            }

            public class Profile : Entity
            {
                private Profile() { }
                public Profile(string billing, string shipping) { Billing = new Address(billing); Shipping = new Address(shipping); }
                public Address Billing { get; private set; } = null!;
                public Address Shipping { get; private set; } = null!;
            }

            public class Location
            {
                private string cityValue = "";
                private Location() { }
                public Location(string city) { cityValue = city; }
                public string City => cityValue;
            }

            public class Warehouse : Entity
            {
                private Warehouse() { }
                public Warehouse(string city) { Site = new Location(city); }
                public Location Site { get; private set; } = null!;
            }

            public class AuditEntry : Entity
            {
                private string actionValue = "";
                public string Action => actionValue;
            }

            public class Settings : Entity
            {
                private readonly Dictionary<string, object?> values = new();
                public object? this[string key] { get => values.TryGetValue(key, out var value) ? value : null; set => values[key] = value; }
            }

            public class Customer
            {
                private Customer() { }
                public CustomerId Id { get; private set; } = null!;
            }

            public class Shipment : Entity
            {
                public string Carrier { get; private set; } = "";
            }
        }
        """;

    private const string Infrastructure = """
        using Microsoft.EntityFrameworkCore;
        using Shop.Domain;

        namespace Shop.Infrastructure
        {
            public class ShopContext : DbContext
            {
                public static System.Data.Common.DbConnection Connection = null!;
                protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Connection);
                public DbSet<Order> Orders { get; set; } = null!;
                public DbSet<Basket> Baskets { get; set; } = null!;
                public DbSet<Profile> Profiles { get; set; } = null!;
                public DbSet<Warehouse> Warehouses { get; set; } = null!;
                protected override void OnModelCreating(ModelBuilder b)
                {
                    b.Entity<Profile>().OwnsOne(p => p.Billing, a => a.Property(x => x.Street).HasField(Fields.Street));
                    b.Entity<Profile>().OwnsOne(p => p.Shipping, a => a.Property(x => x.Street).HasField(Fields.Street));
                    b.Entity<Warehouse>().ComplexProperty(w => w.Site, l => l.Property(x => x.City).HasField(Fields.City));
                    b.Entity<Order>().HasMany(o => o.Lines).WithOne().HasForeignKey("OrderId");
                    b.Entity<Order>().Navigation(o => o.Lines).HasField(Fields.Items);
                    b.Entity<Basket>().HasMany(o => o.Lines).WithOne().HasForeignKey("BasketId");
                    b.Entity<Basket>().Navigation(o => o.Lines).HasField(Fields.LineItems);
                }
            }

            public static class Fields
            {
                public static readonly string Items = "items";
                public static readonly string LineItems = "lineItems";
                public static readonly string Street = "streetValue";
                public static readonly string City = "cityValue";
            }

            public static class Seed
            {
                public static void Run(ShopContext context)
                {
                    context.Database.EnsureCreated();
                    var order = new Order("A-1");
                    order.Add("X");
                    order.Add("Y");
                    context.Add(order);
                    var basket = new Basket("ann");
                    basket.Add("Z");
                    context.Add(basket);
                    context.Add(new Profile("Bill St", "Ship St"));
                    context.Add(new Warehouse("Kyiv"));
                    context.SaveChanges();
                }
            }
        }
        """;

    private static readonly Lazy<byte[]> DomainImage = new(() => Emit(GeneratorHarness.CreateCompilation("ManifestShopDomain", GeneratorHarness.Parse(Domain))));

    [Fact]
    public void ManifestFromTheRealModelLetsTheGeneratorMapANavigationOverAFieldConfiguredWithHasField()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var domain = LoadDomain();

        // Write side: the original context, without the generator, builds the real model and writes data.
        var original = Assembly.Load(Emit(InfrastructureCompilation("ManifestShopModel")));
        var contextType = original.GetType("Shop.Infrastructure.ShopContext", throwOnError: true)!;
        contextType.GetField("Connection")!.SetValue(null, connection);
        string manifest;
        using (var context = (DbContext)Activator.CreateInstance(contextType)!)
        {
            original.GetType("Shop.Infrastructure.Seed", throwOnError: true)!.GetMethod("Run")!.Invoke(null, [context]);
            manifest = ReadonlyModelManifest.ToJson(ReadonlyModelManifest.GetDesignTimeModel(context), contextType);
        }

        Assert.Contains("\"clrType\": \"Shop.Domain.Order\"", manifest);
        Assert.Contains("\"field\": \"items\"", manifest);
        Assert.Contains("\"declaringType\": \"Shop.Domain.Entity\"", manifest);
        Assert.Contains("\"field\": \"<Id>k__BackingField\"", manifest);
        Assert.Contains("\"complexTypes\": [", manifest);
        Assert.Contains("\"field\": \"cityValue\"", manifest);

        // Read side: the generator reads the manifest.
        var (result, output) = Generate(Infrastructure, "ManifestShopInfrastructure", ("ShopContext.readonlymodel.json", manifest));
        Assert.DoesNotContain(result.Diagnostics, d => d.Id is "RDCTX006" or "RDCTX007");
        Assert.Contains("Lines => items;", result.GeneratedSource("ReadOnlyOrder.g.cs"));
        Assert.Contains("Lines => lineItems;", result.GeneratedSource("ReadOnlyBasket.g.cs"));
        Assert.Contains("Street => streetValue;", result.GeneratedSource("ReadOnlyAddress.g.cs"));
        Assert.Contains("City => cityValue;", result.GeneratedSource("ReadOnlyLocation.g.cs"));
        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "RDCTX004");

        var probe = GeneratorHarness.Parse("""
            using System.Linq;
            using Microsoft.EntityFrameworkCore;
            using Shop.Infrastructure;
            using Shop.Generated;

            public static class Probe
            {
                public static string Read(System.Data.Common.DbConnection connection)
                {
                    ReadOnlyShopContext.Connection = connection;
                    using var context = new ReadOnlyShopContext();
                    return string.Join(",", context.Orders.Include(o => o.Lines).AsEnumerable().SelectMany(o => o.Lines.Select(l => o.Number + ":" + l.Sku))
                        .Concat(context.Baskets.Include(b => b.Lines).AsEnumerable().SelectMany(b => b.Lines.Select(l => b.Owner + ":" + l.Sku)))
                        .Concat(context.Profiles.AsEnumerable().Select(p => p.Billing.Street + "/" + p.Shipping.Street))
                        .Concat(context.Warehouses.AsEnumerable().Select(w => "W:" + w.Site.City)).OrderBy(x => x));
                }
            }
            """);
        var readSide = Assembly.Load(Emit(output.AddSyntaxTrees(probe)));
        var read = readSide.GetType("Probe", throwOnError: true)!.GetMethod("Read")!.Invoke(null, [connection]);

        Assert.Equal("A-1:X,A-1:Y,ann:Z,Bill St/Ship St,W:Kyiv", read);
        GC.KeepAlive(domain);
    }

    [Fact]
    public void HasFieldWithAConstantNameIsUsedWithoutAManifest()
    {
        var infrastructure = Infrastructure.Replace("HasField(Fields.Items)", "HasField(\"items\")").Replace("HasField(Fields.LineItems)", "HasField(\"lineItems\")")
            .Replace("HasField(Fields.Street)", "HasField(\"streetValue\")").Replace("HasField(Fields.City)", "HasField(\"cityValue\")");

        var (result, _) = Generate(infrastructure, "ConstantHasField");

        Assert.Contains("Lines => items;", result.GeneratedSource("ReadOnlyOrder.g.cs"));
        Assert.Contains("Lines => lineItems;", result.GeneratedSource("ReadOnlyBasket.g.cs"));
        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "RDCTX004");
    }

    [Fact]
    public void WithoutAManifestANavigationOverAnUnconventionalFieldLooksComputed()
    {
        var (result, _) = Generate(Infrastructure, "NoManifest");

        // The context references Lines, so it is kept with a throwing getter (RDCTX004) instead of the field.
        Assert.Contains("Lines => throw new global::System.NotSupportedException(", result.GeneratedSource("ReadOnlyOrder.g.cs"));
        Assert.Contains(result.Diagnostics, d => d.Id == "RDCTX004");
    }

    [Fact]
    public void StaleManifestIsReportedAndNotUsed()
    {
        var manifest = Manifest("""{ "name": "Lines", "kind": "navigation", "field": "lines", "clrType": "System.Collections.Generic.IReadOnlyCollection`1" }""");

        var (result, _) = Generate(Infrastructure, "StaleManifest", ("ShopContext.readonlymodel.json", manifest));

        var warning = Assert.Single(result.Diagnostics, d => d.Id == "RDCTX006");
        Assert.Contains("field 'Shop.Domain.Order.lines' does not exist", warning.GetMessage());
        Assert.EndsWith("ShopContext.readonlymodel.json", warning.Location.GetLineSpan().Path);
        Assert.Contains("Lines => throw new global::System.NotSupportedException(", result.GeneratedSource("ReadOnlyOrder.g.cs"));
    }

    [Fact]
    public void AManifestMemberOfAnUnknownKindMakesTheManifestUnreadable()
    {
        var manifest = Manifest("""{ "name": "Lines", "kind": "navigations", "field": "items" }""");

        var (result, _) = Generate(Infrastructure, "UnknownMemberKind", ("Shop.Infrastructure.ShopContext.readonlymodel.json", manifest));

        var error = Assert.Single(result.Diagnostics, d => d.Id == "RDCTX007");
        Assert.Contains("member 'Shop.Domain.Order.Lines' has an unknown kind 'navigations'", error.GetMessage());
    }

    [Fact]
    public void ManifestsThatMapAMemberToDifferentFieldsAreReportedAndNotUsedForIt()
    {
        var infrastructure = """
            using Microsoft.EntityFrameworkCore;
            using Shop.Domain;

            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext { public DbSet<Order> Orders { get; set; } = null!; }
                public class AuditContext : DbContext { public DbSet<Order> Orders { get; set; } = null!; }
            }
            """;
        var shop = Manifest("""{ "name": "Lines", "kind": "navigation", "field": "items", "clrType": "System.Collections.Generic.IReadOnlyCollection`1" }""");
        var audit = Manifest("""{ "name": "Lines", "kind": "navigation", "clrType": "System.Collections.Generic.IReadOnlyCollection`1" }""",
            context: "Shop.Infrastructure.AuditContext");

        var (result, _) = Generate(infrastructure, "ConflictingManifests",
            ("Shop.Infrastructure.ShopContext.readonlymodel.json", shop), ("Shop.Infrastructure.AuditContext.readonlymodel.json", audit));

        var warning = Assert.Single(result.Diagnostics, d => d.Id == "RDCTX009");
        Assert.Contains("'Shop.Domain.Order.Lines' to different fields", warning.GetMessage());
        Assert.DoesNotContain(result.Diagnostics, d => d.Id is "RDCTX006" or "RDCTX007");
        Assert.DoesNotContain("Lines => items", result.GeneratedSource("ReadOnlyOrder.g.cs"));
    }

    [Fact]
    public void OwnershipsThatMapAMemberToDifferentFieldsAreReported()
    {
        // One owned CLR type, two ownerships (Billing, Shipping) with different fields for Street.
        var manifest = """
            {
              "formatVersion": 1,
              "context": "Shop.Infrastructure.ShopContext",
              "entityTypes": [
                { "clrType": "Shop.Domain.Address", "owned": true, "members": [
                  { "name": "Street", "kind": "property", "field": "streetValue", "clrType": "System.String" },
                  { "name": "Street", "kind": "property", "clrType": "System.String" } ] }
              ]
            }
            """;

        var (result, _) = Generate(Infrastructure, "ConflictingOwnerships", ("Shop.Infrastructure.ShopContext.readonlymodel.json", manifest));

        Assert.Contains("'Shop.Domain.Address.Street' to different fields", Assert.Single(result.Diagnostics, d => d.Id == "RDCTX009").GetMessage());
        Assert.DoesNotContain("Street => streetValue;", result.GeneratedSource("ReadOnlyAddress.g.cs"));
    }

    [Fact]
    public void ManifestFileNamesIncludeTheNamespaceOfTheContext()
    {
        // Sales.AppDbContext and Billing.AppDbContext of one project get their own files.
        Assert.Equal("UnitTests.ModelManifestTests+Sales+AppDbContext.readonlymodel.json", ReadonlyModelManifest.GetFileName(typeof(Sales.AppDbContext)));
        Assert.Equal("UnitTests.ModelManifestTests+Billing+AppDbContext.readonlymodel.json", ReadonlyModelManifest.GetFileName(typeof(Billing.AppDbContext)));
    }

    [Fact]
    public void ManifestOfAnotherContextIsReported()
    {
        var manifest = Manifest("", context: "Shop.Infrastructure.OtherContext");

        var (result, _) = Generate(Infrastructure, "OtherContextManifest", ("OtherContext.readonlymodel.json", manifest));

        Assert.Contains("'Shop.Infrastructure.OtherContext' is not a DbContext of this project",
            Assert.Single(result.Diagnostics, d => d.Id == "RDCTX006").GetMessage());
    }

    [Theory]
    [InlineData("{ \"formatVersion\": 1, \"context\": ", "invalid JSON at line 1")]
    [InlineData("{ \"formatVersion\": 2, \"context\": \"Shop.Infrastructure.ShopContext\", \"entityTypes\": [] }", "format version 2 is not supported")]
    public void UnreadableManifestIsReported(string manifest, string expected)
    {
        var (result, _) = Generate(Infrastructure, "UnreadableManifest", ("ShopContext.readonlymodel.json", manifest));

        Assert.Contains(expected, Assert.Single(result.Diagnostics, d => d.Id == "RDCTX007").GetMessage());
    }

    [Fact]
    public void ManifestKnowsConvertedTypesAndEntityTypesTheCodeDoesNotShow()
    {
        // Customer.Id is converted and Shipment is an entity type by configuration this project does not contain
        // (a base context or a convention in another assembly).
        var infrastructure = """
            using Microsoft.EntityFrameworkCore;
            using Shop.Domain;

            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    public DbSet<Order> Orders { get; set; } = null!;
                    public DbSet<Customer> Customers { get; set; } = null!;
                }
            }
            """;
        var manifest = """
            {
              "formatVersion": 1,
              "context": "Shop.Infrastructure.ShopContext",
              "entityTypes": [
                { "clrType": "Shop.Domain.Customer", "members": [ { "name": "Id", "kind": "property", "field": "<Id>k__BackingField", "clrType": "Shop.Domain.CustomerId", "converted": true } ] },
                { "clrType": "Shop.Domain.Shipment", "members": [ { "name": "Carrier", "kind": "property", "field": "<Carrier>k__BackingField", "clrType": "System.String" } ] }
              ]
            }
            """;

        var (withoutManifest, _) = Generate(infrastructure, "ConvertedWithoutManifest");
        var (withManifest, _) = Generate(infrastructure, "ConvertedWithManifest", ("ShopContext.readonlymodel.json", manifest));

        Assert.Contains(withoutManifest.GeneratedSources, s => s.HintName == "ReadOnlyCustomerId.g.cs");
        Assert.DoesNotContain(withManifest.GeneratedSources, s => s.HintName == "ReadOnlyCustomerId.g.cs");
        Assert.Contains("public global::Shop.Domain.CustomerId Id { get; private init; }", withManifest.GeneratedSource("ReadOnlyCustomer.g.cs"));
        Assert.DoesNotContain(withoutManifest.GeneratedSources, s => s.HintName == "ReadOnlyShipment.g.cs");
        Assert.Contains(withManifest.GeneratedSources, s => s.HintName == "ReadOnlyShipment.g.cs");
    }

    [Fact]
    public void ComplexTypesOfTheManifestFromAnotherAssemblyGetReadonlyCounterparts()
    {
        // GeoPoint lives in its own assembly and is a complex type by configuration this project does not contain.
        var geo = Emit(GeneratorHarness.CreateCompilation("Shop.Geo", GeneratorHarness.Parse("""
            namespace Shop.Geo
            {
                public class GeoPoint
                {
                    private GeoPoint() { }
                    public GeoPoint(double x) { X = x; }
                    public double X { get; private set; }
                }
            }
            """)));
        var places = GeneratorHarness.CreateCompilation("Shop.Places", GeneratorHarness.Parse("""
            namespace Shop.Places
            {
                public class Place
                {
                    private Place() { }
                    public int Id { get; private set; }
                    public Shop.Geo.GeoPoint Point { get; private set; } = null!;
                }
            }
            """)).AddReferences(MetadataReference.CreateFromImage(geo));
        var infrastructure = GeneratorHarness.CreateCompilation("PlacesInfrastructure", GeneratorHarness.Parse("""
            using Microsoft.EntityFrameworkCore;

            namespace Shop.Infrastructure
            {
                public class PlacesContext : DbContext
                {
                    public DbSet<Shop.Places.Place> Places { get; set; } = null!;
                }
            }
            """)).AddReferences(MetadataReference.CreateFromImage(geo), MetadataReference.CreateFromImage(Emit(places)));
        var manifest = """
            {
              "formatVersion": 1,
              "context": "Shop.Infrastructure.PlacesContext",
              "entityTypes": [
                { "clrType": "Shop.Places.Place", "members": [
                  { "name": "Id", "kind": "property", "field": "<Id>k__BackingField", "clrType": "System.Int32" },
                  { "name": "Point", "kind": "complex", "field": "<Point>k__BackingField", "clrType": "Shop.Geo.GeoPoint" } ] }
              ],
              "complexTypes": [
                { "clrType": "Shop.Geo.GeoPoint", "members": [ { "name": "X", "kind": "property", "field": "<X>k__BackingField", "clrType": "System.Double" } ] }
              ]
            }
            """;

        var driver = GeneratorHarness.CreateDriver()
            .AddAdditionalTexts([new InMemoryAdditionalText(Path.Combine("C:", "src", "PlacesContext.readonlymodel.json"), manifest)])
            .RunGeneratorsAndUpdateCompilation(infrastructure, out var output, out _);
        var result = driver.GetRunResult().Results.Single();

        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Empty(result.Diagnostics);
        Assert.Contains(result.GeneratedSources, s => s.HintName == "ReadOnlyGeoPoint.g.cs");
        var place = result.GeneratedSource("ReadOnlyPlace.g.cs");
        Assert.True(place.Contains("ReadOnlyGeoPoint Point"), place);
    }

    [Fact]
    public void ConflictingFieldsDoNotDropTheConversionOfAMember()
    {
        var infrastructure = """
            using Microsoft.EntityFrameworkCore;
            using Shop.Domain;

            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext { public DbSet<Customer> Customers { get; set; } = null!; }
                public class AuditContext : DbContext { public DbSet<Customer> Customers { get; set; } = null!; }
            }
            """;
        string Converted(string context, string field) => $$"""
            {
              "formatVersion": 1,
              "context": "Shop.Infrastructure.{{context}}",
              "entityTypes": [
                { "clrType": "Shop.Domain.Customer", "members": [ { "name": "Id", "kind": "property"{{field}}, "clrType": "Shop.Domain.CustomerId", "converted": true } ] }
              ]
            }
            """;

        var (result, _) = Generate(infrastructure, "ConflictingConvertedMember",
            ("Shop.Infrastructure.ShopContext.readonlymodel.json", Converted("ShopContext", ", \"field\": \"<Id>k__BackingField\"")),
            ("Shop.Infrastructure.AuditContext.readonlymodel.json", Converted("AuditContext", "")));

        Assert.Single(result.Diagnostics, d => d.Id == "RDCTX009");
        Assert.DoesNotContain(result.GeneratedSources, s => s.HintName == "ReadOnlyCustomerId.g.cs");
        Assert.Contains("public global::Shop.Domain.CustomerId Id { get; private init; }", result.GeneratedSource("ReadOnlyCustomer.g.cs"));
    }

    [Fact]
    public void IndexerPropertiesAreWrittenAsIndexersAndDoNotMakeTheManifestStale()
    {
        var domain = LoadDomain();
        var modelBuilder = Microsoft.EntityFrameworkCore.Metadata.Conventions.SqliteConventionSetBuilder.CreateModelBuilder();
        modelBuilder.Entity(domain.GetType("Shop.Domain.Settings", throwOnError: true)!, e => e.IndexerProperty(typeof(string), "Extra"));
        using var context = new DbContext(new DbContextOptionsBuilder().UseSqlite("Data Source=:memory:").Options);
        var model = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IModelRuntimeInitializer>(context)
            .Initialize(modelBuilder.FinalizeModel(), designTime: true);
        var manifest = ReadonlyModelManifest.ToJson(model, typeof(ModelManifestTests))
            .Replace("\"context\": \"UnitTests.ModelManifestTests\"", "\"context\": \"Shop.Infrastructure.ShopContext\"");

        Assert.True(manifest.Contains("\"kind\": \"indexer\"") && manifest.Contains("\"name\": \"Extra\""), manifest);
        var (result, _) = Generate(Infrastructure, "IndexerManifest", ("ShopContext.readonlymodel.json", manifest));
        Assert.DoesNotContain(result.Diagnostics, d => d.Id is "RDCTX006" or "RDCTX007");
    }

    [Fact]
    public void SharedTypeEntitiesWithAClrTypeAreWrittenAndPropertyBagsAreNot()
    {
        var domain = LoadDomain();
        var modelBuilder = Microsoft.EntityFrameworkCore.Metadata.Conventions.SqliteConventionSetBuilder.CreateModelBuilder();
        modelBuilder.SharedTypeEntity("Audit", domain.GetType("Shop.Domain.AuditEntry", throwOnError: true)!, audit => audit.Property("Action").HasField("actionValue"));
        modelBuilder.SharedTypeEntity<Dictionary<string, object>>("Bag", bag => bag.Property<int>("Id"));
        using var context = new DbContext(new DbContextOptionsBuilder().UseSqlite("Data Source=:memory:").Options);
        var model = Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Infrastructure.IModelRuntimeInitializer>(context)
            .Initialize(modelBuilder.FinalizeModel(), designTime: true);

        var manifest = ReadonlyModelManifest.ToJson(model, typeof(ModelManifestTests));

        Assert.True(manifest.Contains("\"clrType\": \"Shop.Domain.AuditEntry\"") && manifest.Contains("\"field\": \"actionValue\""), manifest);
        Assert.DoesNotContain("System.Collections.Generic.Dictionary", manifest);
    }

    [Fact]
    public void IndexerOfATypeWithoutIndexerMakesTheManifestStale()
    {
        var manifest = Manifest("""{ "name": "Extra", "kind": "indexer", "clrType": "System.String" }""");

        var (result, _) = Generate(Infrastructure, "StaleIndexer", ("ShopContext.readonlymodel.json", manifest));

        Assert.Contains("indexer of 'Shop.Domain.Order' does not exist", Assert.Single(result.Diagnostics, d => d.Id == "RDCTX006").GetMessage());
    }

    [Fact]
    public void DesignTimeServicesAreRegisteredWhenTheDesignPackageIsReferenced()
    {
        var source = "namespace App { public class AppContext : Microsoft.EntityFrameworkCore.DbContext { } }";
        // The harness references every assembly of the test host, ReadonlyDbContextGenerator.Design included.
        var withDesign = GeneratorHarness.CreateCompilation("WithDesign", GeneratorHarness.Parse(source));
        var designReference = Assert.Single(withDesign.References, r => r.Display?.EndsWith("ReadonlyDbContextGenerator.Design.dll", StringComparison.OrdinalIgnoreCase) == true);

        var result = GeneratorHarness.CreateDriver().RunGeneratorsAndUpdateCompilation(withDesign, out var output, out _).GetRunResult().Results.Single();
        var withoutDesign = GeneratorHarness.CreateDriver()
            .RunGenerators(withDesign.RemoveReferences(designReference)).GetRunResult().Results.Single();

        Assert.Contains("DesignTimeServicesReference(\"ReadonlyDbContextGenerator.Design.ReadonlyModelDesignTimeServices, ReadonlyDbContextGenerator.Design\")",
            result.GeneratedSource("ReadonlyDbContextGenerator.DesignTimeServices.g.cs"));
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.DoesNotContain(withoutDesign.GeneratedSources, s => s.HintName == "ReadonlyDbContextGenerator.DesignTimeServices.g.cs");

        // This test project references the Design project, so its own assembly carries the attribute.
        var attribute = Assert.Single(typeof(ModelManifestTests).Assembly.GetCustomAttributes<DesignTimeServicesReferenceAttribute>());
        Assert.Equal(typeof(ReadonlyModelDesignTimeServices).AssemblyQualifiedName!.Split(',')[0] + ", ReadonlyDbContextGenerator.Design", attribute.TypeName);
    }

    [Fact]
    public void MembersOfInternalTypesWithReadonlyCounterpartsAreKept()
    {
        // The project cannot name Address and Line, but it can name ReadOnlyAddress and ReadOnlyLine. Secret has no counterpart.
        var domain = Emit(GeneratorHarness.CreateCompilation("InternalShopDomain", GeneratorHarness.Parse("""
            using System.Collections.Generic;
            namespace Shop.Domain
            {
                internal class Address { public int Id { get; set; } public string City { get; set; } = ""; }
                internal class Line { public int Id { get; set; } public string Sku { get; set; } = ""; }
                internal class Secret { }
                public class Order
                {
                    private readonly List<Line> _lines = new();
                    private Address[] _previous = new Address[0];
                    private Secret _secret = new();
                    private List<Secret> _secrets = new();
                    public int Id { get; set; }
                    internal Address Address { get; set; } = null!;
                    internal IReadOnlyCollection<Line> Lines => _lines;
                    internal Secret Secret { get; set; } = null!;
                }
            }
            """)));
        var compilation = GeneratorHarness.CreateCompilation("InternalShopInfrastructure", GeneratorHarness.Parse("""
            using Microsoft.EntityFrameworkCore;
            using Shop.Domain;
            namespace Shop.Infrastructure { public class ShopContext : DbContext { public DbSet<Order> Orders { get; set; } = null!; } }
            """)).AddReferences(MetadataReference.CreateFromImage(domain));
        const string manifest = """
            { "formatVersion": 1, "context": "Shop.Infrastructure.ShopContext", "entityTypes": [
              { "clrType": "Shop.Domain.Order", "members": [] },
              { "clrType": "Shop.Domain.Address", "members": [] },
              { "clrType": "Shop.Domain.Line", "members": [] } ] }
            """;

        var driver = GeneratorHarness.CreateDriver()
            .AddAdditionalTexts([new InMemoryAdditionalText(Path.Combine("C:", "src", "ShopContext.readonlymodel.json"), manifest)])
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        var result = driver.GetRunResult().Results.Single();

        Assert.Empty(result.Diagnostics);
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.Contains("internal ReadOnlyAddress Address { get; init; }", order);
        Assert.Contains("List<ReadOnlyLine> _lines", order);
        Assert.Contains("ReadOnlyAddress[] _previous", order);
        Assert.Contains("IReadOnlyCollection<ReadOnlyLine> Lines => _lines;", order);
        Assert.DoesNotContain("Secret", order);
    }

    private static string Manifest(string orderMembers, string context = "Shop.Infrastructure.ShopContext") => $$"""
        {
          "formatVersion": 1,
          "context": "{{context}}",
          "entityTypes": [ { "clrType": "Shop.Domain.Order", "members": [ {{orderMembers}} ] } ]
        }
        """;

    private static Assembly LoadDomain()
    {
        var domain = Assembly.Load(DomainImage.Value);
        AppDomain.CurrentDomain.AssemblyResolve += (_, args) => args.Name == domain.FullName ? domain : null;
        return domain;
    }

    private static Compilation InfrastructureCompilation(string assemblyName, string source = Infrastructure) =>
        GeneratorHarness.CreateCompilation(assemblyName, GeneratorHarness.Parse(source))
            .AddReferences(MetadataReference.CreateFromImage(DomainImage.Value));

    private static (GeneratorRunResult Result, Compilation Output) Generate(string infrastructure, string assemblyName, params (string Path, string Text)[] manifests)
    {
        var driver = GeneratorHarness.CreateDriver()
            .AddAdditionalTexts(manifests.Select(m => (AdditionalText)new InMemoryAdditionalText(Path.Combine("C:", "src", m.Path), m.Text)).ToImmutableArray())
            .RunGeneratorsAndUpdateCompilation(InfrastructureCompilation(assemblyName, infrastructure), out var output, out _);
        var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
        return (driver.GetRunResult().Results.Single(), output);
    }

    private static byte[] Emit(Compilation compilation)
    {
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return stream.ToArray();
    }

    private static class Sales { public sealed class AppDbContext; }

    private static class Billing { public sealed class AppDbContext; }

    private sealed class InMemoryAdditionalText(string path, string text) : AdditionalText
    {
        public override string Path { get; } = path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }
}
