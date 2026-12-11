using Microsoft.CodeAnalysis;

namespace UnitTests;

/// <summary>
/// Entities declared in another assembly (a domain project) have no source: their readonly counterparts are
/// built from metadata. Data is reproduced, behaviour is not; computed members referenced by readonly code get a
/// throwing getter (RDCTX004) unless the user declares them in a partial readonly type.
/// </summary>
public class ExternalEntityTests
{
    private const string Domain = """
        using System.Collections.Generic;
        using System.ComponentModel.DataAnnotations;

        namespace Shop.Domain
        {
            public class OrderLine
            {
                private OrderLine() { }
                public int Id { get; private set; }
                public string Sku { get; private set; } = "";
            }

            public class Order
            {
                public const int NumberLength = 20;
                private readonly List<OrderLine> _lines = new();
                private Order() { }
                public int Id { get; private set; }
                [MaxLength(NumberLength)]
                public string Number { get; private set; } = "";
                public string? Note { get; set; }
                public decimal Net { get; private set; }
                public decimal Gross => Net * 1.2m;
                public IReadOnlyCollection<OrderLine> Lines => _lines.AsReadOnly();
                public void AddLine() => _lines.Add(null!);
            }
        }
        """;

    private static (GeneratorRunResult Result, Compilation Output) Generate(string infrastructure, bool referenceAssembly = false)
    {
        var domain = GeneratorHarness.CreateCompilation("ShopDomain", GeneratorHarness.Parse(Domain));
        using var image = new MemoryStream();
        var emit = domain.Emit(image, options: referenceAssembly ? new Microsoft.CodeAnalysis.Emit.EmitOptions(metadataOnly: true, includePrivateMembers: false) : null);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));

        var compilation = GeneratorHarness.CreateCompilation("ShopInfrastructure", GeneratorHarness.Parse(infrastructure))
            .AddReferences(MetadataReference.CreateFromImage(image.ToArray()));
        var driver = GeneratorHarness.CreateDriver().RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        var errors = output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors)
            + Environment.NewLine + string.Join(Environment.NewLine, output.SyntaxTrees.Where(t => t.FilePath.EndsWith(".g.cs")).Select(t => t.ToString())));
        return (driver.GetRunResult().Results.Single(), output);
    }

    private static string Context(string onModelCreating = "", string extra = "") => $$"""
        using Microsoft.EntityFrameworkCore;
        using Shop.Domain;

        namespace Shop.Infrastructure
        {
            public class ShopContext : DbContext
            {
                public DbSet<Order> Orders { get; set; } = null!;
                protected override void OnModelCreating(ModelBuilder b)
                {
                    {{onModelCreating}}
                }
            }
        }
        {{extra}}
        """;

    [Fact]
    public void EntitiesFromAReferenceAssemblyAreReported()
    {
        // A project reference gives the compiler the reference assembly by default: private setters, backing fields
        // and private fields are not in it, so stored members cannot be told from computed ones.
        var (result, _) = Generate(Context(), referenceAssembly: true);
        var (implementation, _) = Generate(Context());

        var warning = Assert.Single(result.Diagnostics, d => d.Id == "RDCTX008");
        Assert.Contains("'ShopDomain'", warning.GetMessage());
        Assert.DoesNotContain(implementation.Diagnostics, d => d.Id == "RDCTX008");
    }

    [Fact]
    public void BuildsTheReadonlyCopyFromMetadata()
    {
        var (result, output) = Generate(Context());

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "RDCTX001");
        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.Contains("public partial class ReadOnlyOrder", order);
        Assert.Contains("private ReadOnlyOrder() { }", order);
        Assert.Contains("public int Id { get; private init; }", order);
        Assert.Contains("[global::System.ComponentModel.DataAnnotations.MaxLengthAttribute(20)]", order);
        Assert.Contains("public string? Note { get; init; }", order);
        Assert.Contains("private readonly global::System.Collections.Generic.List<ReadOnlyOrderLine> _lines = new();", order);
        Assert.Contains("public global::System.Collections.Generic.IReadOnlyCollection<ReadOnlyOrderLine> Lines => _lines;", order);
        Assert.DoesNotContain("Gross", order);
        Assert.DoesNotContain("AddLine", order);

        var number = output.GetTypeByMetadataName("Shop.Generated.ReadOnlyOrder")!.GetMembers("Note").OfType<IPropertySymbol>().Single();
        Assert.Equal(NullableAnnotation.Annotated, number.NullableAnnotation);
    }

    [Fact]
    public void ComputedPropertyReferencedByReadonlyCodeThrowsAndIsReported()
    {
        var (result, _) = Generate(Context("b.Entity<Order>().Ignore(o => o.Gross);"));

        var warning = Assert.Single(result.Diagnostics, d => d.Id == "RDCTX004");
        Assert.Contains("Shop.Domain.Order.Gross", warning.GetMessage());
        Assert.True(warning.Location.IsInSource);
        Assert.Contains("public decimal Gross => throw new global::System.NotSupportedException(", result.GeneratedSource("ReadOnlyOrder.g.cs"));
    }

    [Fact]
    public void MembersTheUserDeclaresInAPartialReadonlyTypeAreNotGenerated()
    {
        var userPart = """
            namespace Shop.Generated
            {
                public partial class ReadOnlyOrder
                {
                    public decimal Gross => Net * 1.2m;
                }
            }
            """;

        var (result, output) = Generate(Context("b.Entity<Order>().Ignore(o => o.Gross);", userPart));

        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "RDCTX004");
        Assert.DoesNotContain("Gross", result.GeneratedSource("ReadOnlyOrder.g.cs"));
        Assert.Single(output.GetTypeByMetadataName("Shop.Generated.ReadOnlyOrder")!.GetMembers("Gross"));
    }

    [Fact]
    public void StaticMembersOfEntitiesFromOtherAssembliesKeepTheirType()
    {
        var (result, _) = Generate(Context("b.Entity<Order>().Property(o => o.Number).HasMaxLength(Order.NumberLength);"));

        Assert.Contains("HasMaxLength(Order.NumberLength)", result.GeneratedSource("ReadOnlyShopContext.g.cs"));
    }
}
