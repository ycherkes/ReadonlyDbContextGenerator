using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace UnitTests;

/// <summary>
/// Which contexts get readonly counterparts: [GenerateReadOnly] and the MSBuild property ReadonlyDbContextGenerator_Mode.
/// </summary>
public class GenerationModeTests
{
    private const string Entities = """
        using Microsoft.EntityFrameworkCore;
        using Microsoft.EntityFrameworkCore.Metadata.Builders;

        namespace Shop
        {
            public class Customer
            {
                public int Id { get; set; }
                public string Name { get; set; } = "";
            }

            public class Order
            {
                public int Id { get; set; }
                public Customer Customer { get; set; } = null!;
            }

            public class AuditLog
            {
                public int Id { get; set; }
                public string Message { get; set; } = "";
            }

            public class OrderConfiguration : IEntityTypeConfiguration<Order>
            {
                public void Configure(EntityTypeBuilder<Order> builder) => builder.HasOne(o => o.Customer).WithMany();
            }

            public class CustomerConfiguration : IEntityTypeConfiguration<Customer>
            {
                public void Configure(EntityTypeBuilder<Customer> builder) => builder.Property(c => c.Name).HasMaxLength(100);
            }

            public class AuditLogConfiguration : IEntityTypeConfiguration<AuditLog>
            {
                public void Configure(EntityTypeBuilder<AuditLog> builder) => builder.Property(a => a.Message).HasMaxLength(500);
            }
        }
        """;

    private static string Contexts(string shopAttribute = "", string auditAttribute = "") => $$"""
        using Microsoft.EntityFrameworkCore;

        namespace Shop
        {
            {{shopAttribute}}
            public class ShopContext : DbContext
            {
                public DbSet<Order> Orders { get; set; } = null!;

                protected override void OnModelCreating(ModelBuilder modelBuilder)
                {
                    modelBuilder.ApplyConfiguration(new OrderConfiguration());
                    modelBuilder.ApplyConfiguration(new CustomerConfiguration());
                }
            }

            {{auditAttribute}}
            public class AuditContext : DbContext
            {
                public DbSet<AuditLog> AuditLogs { get; set; } = null!;

                protected override void OnModelCreating(ModelBuilder modelBuilder) =>
                    modelBuilder.ApplyConfiguration(new AuditLogConfiguration());
            }
        }
        """;

    private const string Marked = "[ReadonlyDbContextGenerator.GenerateReadOnly]";

    [Fact]
    public void WithoutMarkedContextsEveryContextIsGenerated()
    {
        var result = Run(Contexts(), mode: null);

        Assert.True(Generates(HintNames(result), "ReadOnlyShopContext"), string.Join(", ", HintNames(result)));
        Assert.True(Generates(HintNames(result), "ReadOnlyAuditContext"), string.Join(", ", HintNames(result)));
        Assert.True(Generates(HintNames(result), "ReadOnlyAuditLogConfiguration"), string.Join(", ", HintNames(result)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Auto")]
    [InlineData("attribute")]
    public void OnceAContextIsMarkedOnlyMarkedContextsAndTheirConfigurationsAreGenerated(string? mode)
    {
        var result = Run(Contexts(shopAttribute: Marked), mode);

        var hintNames = HintNames(result);
        Assert.True(Generates(hintNames, "ReadOnlyShopContext"), string.Join(", ", hintNames));
        Assert.True(Generates(hintNames, "ReadOnlyOrder"), string.Join(", ", hintNames));
        Assert.True(Generates(hintNames, "ReadOnlyCustomer"), string.Join(", ", hintNames));
        Assert.True(Generates(hintNames, "ReadOnlyOrderConfiguration"), string.Join(", ", hintNames));
        Assert.True(Generates(hintNames, "ReadOnlyCustomerConfiguration"), string.Join(", ", hintNames));
        Assert.DoesNotContain(hintNames, name => name.Contains("Audit", StringComparison.Ordinal));
        Assert.DoesNotContain("GenerateReadOnly", result.GeneratedSource("ReadOnlyShopContext.g.cs"));
    }

    [Fact]
    public void ConfigurationsOfEntitiesThatAKeptConfigurationNamesAreKept()
    {
        // CustomerConfiguration is applied by nobody, but Customer is an entity of ShopContext.
        var contexts = """
            using Microsoft.EntityFrameworkCore;

            namespace Shop
            {
                [ReadonlyDbContextGenerator.GenerateReadOnly]
                public class ShopContext : DbContext
                {
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyConfiguration(new OrderConfiguration());
                }

                public class AuditContext : DbContext
                {
                    public DbSet<AuditLog> AuditLogs { get; set; } = null!;
                }
            }
            """;

        var hintNames = HintNames(Run(contexts, mode: null));

        Assert.True(Generates(hintNames, "ReadOnlyCustomerConfiguration"), string.Join(", ", hintNames));
        Assert.False(Generates(hintNames, "ReadOnlyAuditLogConfiguration"), string.Join(", ", hintNames));
    }

    [Fact]
    public async Task ConfigurationSelectionEndsWhenAConfigurationMakesItsEntityAConvertedType()
    {
        // NodeConfiguration converts a Node-typed property: with it, Node is a converted type and not an entity, so the
        // configuration is not needed; without it, Node is an entity again.
        var sources = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Graph
            {
                public class Node
                {
                    public int Id { get; set; }
                    public Node? Next { get; set; }
                }

                public class Root
                {
                    public int Id { get; set; }
                    public Node Node { get; set; } = null!;
                }

                public class NodeConfiguration : IEntityTypeConfiguration<Node>
                {
                    public void Configure(EntityTypeBuilder<Node> builder) =>
                        builder.Property(n => n.Next).HasConversion(n => n!.Id, id => null!);
                }

                [ReadonlyDbContextGenerator.GenerateReadOnly]
                public class GraphContext : DbContext
                {
                    public DbSet<Root> Roots { get; set; } = null!;
                }

                public class OtherContext : DbContext
                {
                }
            }
            """;
        var compilation = GeneratorHarness.CreateCompilation("Graph", GeneratorHarness.Parse(sources));

        var run = Task.Run(() => CreateDriver(mode: null).RunGenerators(compilation).GetRunResult());

        Assert.True(await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30))) == run, "The generator did not finish.");
        Assert.True(Generates(HintNames(run.Result.Results.Single()), "ReadOnlyGraphContext"));
    }

    [Fact]
    public void ManifestsOfLeftOutContextsAreNotReportedAsStale()
    {
        var manifest = """
            {
              "formatVersion": 1,
              "context": "Shop.AuditContext",
              "entityTypes": [ { "clrType": "Shop.AuditLog", "members": [
                { "name": "Id", "kind": "property", "field": "<Id>k__BackingField", "clrType": "System.Int32" },
                { "name": "Message", "kind": "property", "field": "<Message>k__BackingField", "clrType": "System.String" } ] } ]
            }
            """;
        var unknown = manifest.Replace("Shop.AuditContext", "Shop.GoneContext");
        var compilation = GeneratorHarness.CreateCompilation("Shop", GeneratorHarness.Parse(Entities), GeneratorHarness.Parse(Contexts(shopAttribute: Marked)));

        var result = CreateDriver(mode: null)
            .AddAdditionalTexts([new Text("C:/src/Shop.AuditContext.readonlymodel.json", manifest), new Text("C:/src/Shop.GoneContext.readonlymodel.json", unknown)])
            .RunGenerators(compilation).GetRunResult().Results.Single();

        var stale = Assert.Single(result.Diagnostics, d => d.Id == "RDCTX006");
        Assert.Contains("'Shop.GoneContext' is not a DbContext of this project", stale.GetMessage());
    }

    [Fact]
    public void AttributeModeWithoutMarkedContextsGeneratesOnlyTheAttribute()
    {
        var result = Run(Contexts(), mode: "Attribute");

        // Only the generator's own files: the attribute and the design-time services registration.
        Assert.All(HintNames(result), name => Assert.StartsWith("ReadonlyDbContextGenerator.", name));
        Assert.Contains("ReadonlyDbContextGenerator.GenerateReadOnlyAttribute.g.cs", HintNames(result));
    }

    [Fact]
    public void AllModeIgnoresTheAttribute()
    {
        var hintNames = HintNames(Run(Contexts(shopAttribute: Marked), mode: "All"));

        Assert.True(Generates(hintNames, "ReadOnlyShopContext"), string.Join(", ", hintNames));
        Assert.True(Generates(hintNames, "ReadOnlyAuditContext"), string.Join(", ", hintNames));
        Assert.True(Generates(hintNames, "ReadOnlyAuditLogConfiguration"), string.Join(", ", hintNames));
    }

    [Fact]
    public void UnknownModeIsReportedAndAutoIsUsed()
    {
        var result = Run(Contexts(shopAttribute: Marked), mode: "Atribute");

        var diagnostic = Assert.Single(result.Diagnostics, d => d.Id == "RDCTX011");
        Assert.Contains("'Atribute'", diagnostic.GetMessage());
        Assert.False(Generates(HintNames(result), "ReadOnlyAuditContext"), string.Join(", ", HintNames(result)));
    }

    [Fact]
    public void TheAttributeOfAReferencedProjectDoesNotClash()
    {
        // Both projects use the generator; the domain project lets the other one see its internals.
        var domain = GeneratorHarness.CreateCompilation("Shop.Domain", GeneratorHarness.Parse("""
            [assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Shop.Infrastructure")]
            namespace Shop.Domain { public class Note { public int Id { get; set; } } }
            """));
        CreateDriver(mode: null).RunGeneratorsAndUpdateCompilation(domain, out var domainOutput, out _);
        using var stream = new MemoryStream();
        Assert.True(domainOutput.Emit(stream).Success);

        var infrastructure = GeneratorHarness.CreateCompilation("Shop.Infrastructure", GeneratorHarness.Parse("""
                using Microsoft.EntityFrameworkCore;

                namespace Shop.Infrastructure
                {
                    [ReadonlyDbContextGenerator.GenerateReadOnly]
                    public class NotesContext : DbContext
                    {
                        public DbSet<Shop.Domain.Note> Notes { get; set; } = null!;
                    }
                }
                """))
            .AddReferences(MetadataReference.CreateFromImage(stream.ToArray()));
        var driver = CreateDriver(mode: null).RunGeneratorsAndUpdateCompilation(infrastructure, out var output, out _);

        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.Contains("ReadOnlyNotesContext.g.cs", HintNames(driver.GetRunResult().Results.Single()));
    }

    private static GeneratorRunResult Run(string contexts, string? mode)
    {
        var compilation = GeneratorHarness.CreateCompilation("Shop", GeneratorHarness.Parse(Entities), GeneratorHarness.Parse(contexts));
        var driver = CreateDriver(mode).RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
        return driver.GetRunResult().Results.Single();
    }

    /// <summary>Hint names get a namespace prefix when names clash (Shop_ReadOnlyOrderConfiguration.g.cs).</summary>
    private static bool Generates(List<string> hintNames, string type) =>
        hintNames.Any(name => name == type + ".g.cs" || name.EndsWith("_" + type + ".g.cs", StringComparison.Ordinal));

    private static List<string> HintNames(GeneratorRunResult result) =>
        result.GeneratedSources.Select(source => source.HintName).ToList();

    private static GeneratorDriver CreateDriver(string? mode) =>
        CSharpGeneratorDriver.Create(
            [new ReadonlyDbContextGenerator.ReadOnlyDbContextGenerator().AsSourceGenerator()],
            parseOptions: new CSharpParseOptions(LanguageVersion.Latest),
            optionsProvider: new OptionsProvider(mode == null ? [] : new() { ["build_property.ReadonlyDbContextGenerator_Mode"] = mode }));

    private sealed class Text(string path, string text) : AdditionalText
    {
        public override string Path { get; } = path;
        public override Microsoft.CodeAnalysis.Text.SourceText GetText(CancellationToken cancellationToken = default) =>
            Microsoft.CodeAnalysis.Text.SourceText.From(text);
    }

    internal sealed class OptionsProvider(Dictionary<string, string> values) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(values);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Options([]);
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new Options([]);
    }

    private sealed class Options(Dictionary<string, string> values) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
    }
}
