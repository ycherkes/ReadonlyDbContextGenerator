using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace UnitTests;

/// <summary>
/// ReadonlyDbContextGenerator_Setters and ReadonlyDbContextGenerator_Collections: readonly entities that can be put
/// together in memory from the results of several queries.
/// </summary>
public class EntityShapeTests
{
    private const string Domain = """
        using System.Collections.Generic;

        namespace Shop.Domain
        {
            public interface IHasNote { string Note { get; set; } }

            public class Line
            {
                public int Id { get; set; }
                public int OrderId { get; set; }
                public string Sku { get; set; } = "";
            }

            public class Customer { public int Id { get; set; } public string Name { get; set; } = ""; }

            public class Order
            {
                private readonly List<Line> _hidden = new();
                public int Id { get; set; }
                public int CustomerId { get; set; }
                public Customer Customer { get; set; } = null!;
                public string Number { get; private set; } = "";
                public string Code { get; init; } = "";
                public List<Line> Lines { get; set; } = new();
                public ICollection<Line> Extra { get; set; } = new HashSet<Line>();
                public IReadOnlyCollection<Line> Hidden => _hidden;
            }
        }
        """;

    private const string Context = """
        using Microsoft.EntityFrameworkCore;
        using Shop.Domain;

        namespace Shop.Data
        {
            public class ShopContext : DbContext
            {
                public ShopContext(DbContextOptions<ShopContext> options) : base(options) { }
                public DbSet<Order> Orders { get; set; } = null!;
                public DbSet<Line> Lines { get; set; } = null!;
                public DbSet<Customer> Customers { get; set; } = null!;
                protected override void OnModelCreating(ModelBuilder b)
                {
                    b.Entity<Order>().Ignore(o => o.Extra).Ignore(o => o.Hidden);
                }
            }
        }
        """;

    private static (Compilation Output, GeneratorRunResult Result) Generate(string? setters, string? collections, bool external = false,
        string domain = Domain, string context = Context, string? mode = null)
    {
        var compilation = GeneratorHarness.CreateCompilation("ShopData" + Guid.NewGuid().ToString("N"), GeneratorHarness.Parse(context));
        if (external)
        {
            using var image = new MemoryStream();
            Assert.True(GeneratorHarness.CreateCompilation("ShopDomain", GeneratorHarness.Parse(domain)).Emit(image).Success);
            compilation = compilation.AddReferences(MetadataReference.CreateFromImage(image.ToArray()));
        }
        else
        {
            compilation = compilation.AddSyntaxTrees(GeneratorHarness.Parse(domain));
        }

        var options = new Dictionary<string, string>();
        if (mode != null) options["build_property.ReadonlyDbContextGenerator_Mode"] = mode;
        if (setters != null) options["build_property.ReadonlyDbContextGenerator_Setters"] = setters;
        if (collections != null) options["build_property.ReadonlyDbContextGenerator_Collections"] = collections;
        var driver = CSharpGeneratorDriver.Create(
                [new ReadonlyDbContextGenerator.ReadOnlyDbContextGenerator().AsSourceGenerator()],
                parseOptions: new CSharpParseOptions(LanguageVersion.Latest),
                optionsProvider: new GenerationModeTests.OptionsProvider(options))
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        AssertCompiles(output);
        return (output, driver.GetRunResult().Results.Single());
    }

    private static void AssertCompiles(Compilation compilation) =>
        Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

    private static IPropertySymbol Property(Compilation output, string name) =>
        (IPropertySymbol)((INamedTypeSymbol)output.GetSymbolsWithName("ReadOnlyOrder", SymbolFilter.Type).Single()).GetMembers(name).Single();

    private static string Type(IPropertySymbol property) => property.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DefaultIsInitAndReadOnlyCollections(bool external)
    {
        var (output, _) = Generate(null, null, external);

        Assert.True(Property(output, "CustomerId").SetMethod!.IsInitOnly);
        Assert.Equal("IReadOnlyCollection<ReadOnlyLine>", Type(Property(output, "Lines")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OriginalSettersKeepTheirAccessorsAndCollectionsStayReadOnly(bool external)
    {
        var (output, _) = Generate("original", null, external);

        Assert.False(Property(output, "Customer").SetMethod!.IsInitOnly);
        Assert.False(Property(output, "Number").SetMethod!.IsInitOnly);
        Assert.Equal(Accessibility.Private, Property(output, "Number").SetMethod!.DeclaredAccessibility);
        Assert.True(Property(output, "Code").SetMethod!.IsInitOnly);
        Assert.False(Property(output, "Lines").SetMethod!.IsInitOnly);
        Assert.Equal("IReadOnlyCollection<ReadOnlyLine>", Type(Property(output, "Lines")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OriginalCollectionsKeepTheirTypeAndSettersStayInit(bool external)
    {
        var (output, _) = Generate(null, "Original", external);

        Assert.Equal("List<ReadOnlyLine>", Type(Property(output, "Lines")));
        Assert.Equal("ICollection<ReadOnlyLine>", Type(Property(output, "Extra")));
        Assert.Equal("IReadOnlyCollection<ReadOnlyLine>", Type(Property(output, "Hidden")));
        Assert.True(Property(output, "Lines").SetMethod!.IsInitOnly);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EntityIsPutTogetherFromSeveralQueries(bool external)
    {
        var (output, _) = Generate("Original", "Original", external);
        var probe = output.AddSyntaxTrees(GeneratorHarness.Parse("""
            using System.Linq;
            using Microsoft.Data.Sqlite;
            using Microsoft.EntityFrameworkCore;
            using Shop.Domain;
            using Shop.Data;

            public static class Probe
            {
                public static string Run()
                {
                    using var connection = new SqliteConnection("Data Source=:memory:");
                    connection.Open();
                    using (var write = new ShopContext(new DbContextOptionsBuilder<ShopContext>().UseSqlite(connection).Options))
                    {
                        write.Database.EnsureCreated();
                        write.Add(new Order { Customer = new Customer { Name = "Ann" }, Lines = { new Line { Sku = "a" }, new Line { Sku = "b" } } });
                        write.SaveChanges();
                    }

                    using var read = new NAMESPACE.ReadOnlyShopContext(new DbContextOptionsBuilder<NAMESPACE.ReadOnlyShopContext>().UseSqlite(connection).Options);
                    var order = read.Orders.AsNoTracking().Single();
                    order.Customer = read.Customers.AsNoTracking().Single(c => c.Id == order.CustomerId);
                    order.Lines.AddRange(read.Lines.AsNoTracking().Where(l => l.OrderId == order.Id).OrderBy(l => l.Sku));
                    return order.Customer.Name + ":" + string.Join(",", order.Lines.Select(l => l.Sku));
                }
            }
            """.Replace("NAMESPACE", output.GetSymbolsWithName("ReadOnlyShopContext", SymbolFilter.Type).Single().ContainingNamespace.ToDisplayString())));
        AssertCompiles(probe);
        if (external)
        {
            return; // The domain image is not loadable here; the source variant runs.
        }

        using var stream = new MemoryStream();
        Assert.True(probe.Emit(stream).Success);
        Assert.Equal("Ann:a,b", Assembly.Load(stream.ToArray()).GetType("Probe")!.GetMethod("Run")!.Invoke(null, null));
    }

    private const string FieldBackedDomain = """
        using System.Collections.Generic;
        using System.Linq;

        namespace Shop.Domain
        {
            public class Line { public int Id { get; set; } }

            public class Order
            {
                private IReadOnlyCollection<Line> _lines = new List<Line>();
                private List<Line> _list = new();
                private ICollection<Line> _items = new List<Line>();
                private List<Line> _mixed = new();
                private List<Line> _guarded = new();
                private readonly List<Line> _filled = new();
                public int Id { get; set; }
                public List<Line> Filled { get => _filled; set { var items = value.ToArray(); _filled.Clear(); _filled.AddRange(items); } }
                public IReadOnlyCollection<Line> Lines { get => _lines; set => _lines = value; }
                public List<Line> List { get => _list; set => _list = value; }
                public ICollection<Line> Items { get => _items; set => _items = value; }
                public ICollection<Line> Mixed { get => _mixed; set => _mixed = new List<Line>(value); }
                public IReadOnlyCollection<Line> Guarded { get => _guarded; private set => _guarded = new List<Line>(value); }
            }
        }
        """;

    private static readonly string FieldBackedContext = TouchContext.Replace("public class ShopContext : DbContext {",
        "public class ShopContext : DbContext { public DbSet<Line> Lines { get; set; } = null!;");

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "Original")]
    [InlineData(true, "Original")]
    public void OriginalSettersOfCollectionsOverFieldsAreKept(bool external, string? collections)
    {
        var (output, _) = Generate("Original", collections, external, FieldBackedDomain, FieldBackedContext);

        string[] names = ["Lines", "List", "Items", "Mixed", "Guarded", "Filled"];
        Assert.All(names, name => Assert.False(Property(output, name).SetMethod!.IsInitOnly));
        Assert.Equal(Accessibility.Private, Property(output, "Guarded").SetMethod!.DeclaredAccessibility);
        if (external && collections == null)
        {
            Assert.Equal("IReadOnlyCollection<ReadOnlyLine>", Type(Property(output, "Lines")));
            Assert.Equal("IReadOnlyCollection<ReadOnlyLine>", Type(Property(output, "List")));
        }

        using var stream = new MemoryStream();
        Assert.True(output.Emit(stream).Success);
        var assembly = Assembly.Load(stream.ToArray());
        var orderType = assembly.GetType(Property(output, "Lines").ContainingType.ToDisplayString())!;
        var lineType = assembly.GetType(orderType.Namespace + ".ReadOnlyLine")!;
        var order = Activator.CreateInstance(orderType, nonPublic: true)!;
        foreach (var name in names)
        {
            var value = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(lineType))!;
            var line = Activator.CreateInstance(lineType, nonPublic: true)!;
            value.Add(line);
            var property = orderType.GetProperty(name)!;

            property.GetSetMethod(nonPublic: true)!.Invoke(order, [value]);
            Assert.Same(line, Assert.Single(((System.Collections.IEnumerable)property.GetValue(order)!).Cast<object>()));

            // Assigning the property to itself keeps the items, also when the field is readonly.
            property.GetSetMethod(nonPublic: true)!.Invoke(order, [property.GetValue(order)]);
            Assert.Single(((System.Collections.IEnumerable)property.GetValue(order)!).Cast<object>());
        }
    }

    private const string TouchDomain = """
        namespace Shop.Domain
        {
            public class Order
            {
                public int Id { get; set; }
                public string Number { get; set; } = "";
                public string Key => Normalized();
                private string Normalized() { Number = Number.Trim(); return Number; }
            }
        }
        """;

    private const string TouchContext = """
        using Microsoft.EntityFrameworkCore;
        using Shop.Domain;
        namespace Shop.Data { public class ShopContext : DbContext { public DbSet<Order> Orders { get; set; } = null!; } }
        """;

    [Fact]
    public void MethodsThatAssignPropertiesAreCopiedWithOriginalSetters()
    {
        var (_, init) = Generate(null, null, domain: TouchDomain, context: TouchContext);
        var (_, original) = Generate("Original", null, domain: TouchDomain, context: TouchContext);

        Assert.Contains(init.Diagnostics, d => d.Id == "RDCTX003");
        Assert.DoesNotContain(original.Diagnostics, d => d.Id == "RDCTX003");
        Assert.Contains("Number = Number.Trim()", original.GeneratedSource("ReadOnlyOrder.g.cs"));
    }

    [Fact]
    public void UnknownValuesAreReportedAndDefaultsAreUsed()
    {
        var (output, result) = Generate("Set", "Lists");

        Assert.Equal(
            ["ReadonlyDbContextGenerator_Setters is 'Set', which is not Init or Original; Init is used",
             "ReadonlyDbContextGenerator_Collections is 'Lists', which is not ReadOnly or Original; ReadOnly is used"],
            result.Diagnostics.Where(d => d.Id == "RDCTX012").Select(d => d.GetMessage()).OrderByDescending(m => m));
        Assert.True(Property(output, "CustomerId").SetMethod!.IsInitOnly);
    }

    private const string TwoContextsDomain = """
        using System.Collections.Generic;

        namespace Shop.Domain
        {
            public interface ITagged { string Tag { get; set; } }
            public abstract class Entity { public int Id { get; set; } public virtual string Title { get; set; } = ""; }
            public class Country { public int Id { get; set; } public string Name { get; set; } = ""; }

            public class Order
            {
                public int Id { get; set; }
                public List<Line> Lines { get; set; } = new();
                public Country Country { get; set; } = null!;
            }

            public class Line { public int Id { get; set; } public string Sku { get; set; } = ""; }

            public class Invoice
            {
                public int Id { get; set; }
                public List<Payment> Payments { get; set; } = new();
                public Country Country { get; set; } = null!;
            }

            public class Payment { public int Id { get; set; } public decimal Amount { get; set; } }
            public class Audit { public int Id { get; set; } public string Text { get; set; } = ""; }
        }
        """;

    private static string TwoContexts(string orders, string invoices, string extraInvoices = "") => $$"""
        using Microsoft.EntityFrameworkCore;
        using Microsoft.EntityFrameworkCore.Metadata.Builders;
        using ReadonlyDbContextGenerator;
        using Shop.Domain;

        namespace Shop.Data
        {
            [GenerateReadOnly{{orders}}]
            public class OrdersContext : DbContext { public DbSet<Order> Orders { get; set; } = null!; }

            [GenerateReadOnly{{invoices}}]
            public class InvoicesContext : DbContext { public DbSet<Invoice> Invoices { get; set; } = null!; {{extraInvoices}} }

            public class OrderConfiguration : IEntityTypeConfiguration<Order>
            {
                public void Configure(EntityTypeBuilder<Order> builder) => builder.HasOne<Audit>().WithMany();
            }
        }
        """;

    private static bool Settable(Compilation output, string type, string property) =>
        !GeneratedProperty(output, type, property).SetMethod!.IsInitOnly;

    private static IPropertySymbol GeneratedProperty(Compilation output, string type, string property) =>
        (IPropertySymbol)((INamedTypeSymbol)output.GetSymbolsWithName(type, SymbolFilter.Type).Single()).GetMembers(property).Single();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EachContextHasItsOwnSettings(bool external)
    {
        var (output, result) = Generate(null, null, external, TwoContextsDomain,
            TwoContexts("(Setters = ReadOnlyEntitySetters.Original)", "(Collections = ReadOnlyEntityCollections.Original)"));

        Assert.True(Settable(output, "ReadOnlyOrder", "Id"));
        Assert.Equal("IReadOnlyCollection<ReadOnlyLine>", Type(GeneratedProperty(output, "ReadOnlyOrder", "Lines")));
        // Reached by a navigation, and named only by the configuration of an entity of the context.
        Assert.True(Settable(output, "ReadOnlyLine", "Sku"));
        Assert.True(Settable(output, "ReadOnlyAudit", "Text"));

        Assert.False(Settable(output, "ReadOnlyInvoice", "Id"));
        Assert.False(Settable(output, "ReadOnlyPayment", "Amount"));
        Assert.Equal("List<ReadOnlyPayment>", Type(GeneratedProperty(output, "ReadOnlyInvoice", "Payments")));

        // Shared by both: the original setters win. No context asked for init, so there is no warning.
        Assert.True(Settable(output, "ReadOnlyCountry", "Name"));
        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "RDCTX013");
        Assert.DoesNotContain(result.GeneratedSources, s => s.HintName.Contains("Context") && s.SourceText.ToString().Contains("[GenerateReadOnly"));
    }

    [Fact]
    public void ContextOverridesTheProjectAndSharedEntitiesAreReported()
    {
        var (output, result) = Generate("Original", null, domain: TwoContextsDomain,
            context: TwoContexts("", "(Setters = ReadOnlyEntitySetters.Init)"));

        Assert.True(Settable(output, "ReadOnlyOrder", "Id"));
        Assert.False(Settable(output, "ReadOnlyInvoice", "Id"));
        Assert.True(Settable(output, "ReadOnlyCountry", "Name"));
        var warning = Assert.Single(result.Diagnostics, d => d.Id == "RDCTX013");
        Assert.Contains("'InvoicesContext' sets Setters = Init, but it shares Country with", warning.GetMessage());
    }

    [Fact]
    public void ContextsWithoutCommonEntitiesDoNotAffectEachOther()
    {
        var (output, result) = Generate(null, null, domain: TwoContextsDomain.Replace("public Country Country { get; set; } = null!;", ""),
            context: TwoContexts("(Setters = ReadOnlyEntitySetters.Original)", "(Setters = ReadOnlyEntitySetters.Init)"));

        Assert.True(Settable(output, "ReadOnlyOrder", "Id"));
        Assert.False(Settable(output, "ReadOnlyInvoice", "Id"));
        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "RDCTX013");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OverridesAndInterfacesHaveTheSameAccessorsAcrossContexts(bool external)
    {
        // ReadOnlyEntity.Title and ReadOnlyITagged.Tag are shared; a mix of set and init would not compile.
        var domain = TwoContextsDomain.ReplaceLineEndings("\n")
            .Replace("public class Order\n", "public class Order : Entity, ITagged\n").Replace("public class Invoice\n", "public class Invoice : Entity, ITagged\n")
            .Replace("public int Id { get; set; }\n        public List", "public override string Title { get; set; } = \"\"; public string Tag { get; set; } = \"\";\n        public List");
        Assert.Contains("class Invoice : Entity", domain);
        Assert.Equal(2, domain.Split("override string Title").Length - 1);

        var (output, _) = Generate(null, null, external, domain,
            TwoContexts("(Setters = ReadOnlyEntitySetters.Original)", ""));

        Assert.True(Settable(output, "ReadOnlyOrder", "Title"));
        Assert.True(Settable(output, "ReadOnlyInvoice", "Title"));
        Assert.False(Settable(output, "ReadOnlyPayment", "Amount"));
    }

    [Fact]
    public void WithModeAllOnlyTheContextWithOtherSettingsNeedsTheAttribute()
    {
        var context = TwoContexts("(Setters = ReadOnlyEntitySetters.Original)", "").Replace("[GenerateReadOnly]", "");
        var (all, _) = Generate(null, null, domain: TwoContextsDomain, context: context, mode: "All");
        var (auto, _) = Generate(null, null, domain: TwoContextsDomain, context: context);

        Assert.True(Settable(all, "ReadOnlyOrder", "Id"));
        Assert.False(Settable(all, "ReadOnlyInvoice", "Id"));
        Assert.Empty(auto.GetSymbolsWithName("ReadOnlyInvoice", SymbolFilter.Type));
    }

    [Fact]
    public void MethodsAreBlockedPerEntity()
    {
        // Both getters call a method that assigns a property; only the one of the context with original setters is copied.
        const string key = "public string Key => Touch(); private string Touch() { Id = 1; return \"k\"; } public int Id";
        var (_, result) = Generate(null, null,
            domain: TwoContextsDomain.ReplaceLineEndings("\n").Replace("public class Order\n    {\n        public int Id", "public class Order\n    {\n        " + key)
                .Replace("public class Invoice\n    {\n        public int Id", "public class Invoice\n    {\n        " + key),
            context: TwoContexts("(Setters = ReadOnlyEntitySetters.Original)", ""));

        var blocked = Assert.Single(result.Diagnostics, d => d.Id == "RDCTX003");
        Assert.Contains("Invoice.Key", blocked.GetMessage());
    }
}
