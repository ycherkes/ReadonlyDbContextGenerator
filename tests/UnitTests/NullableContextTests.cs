using Microsoft.CodeAnalysis;

namespace UnitTests;

/// <summary>
/// EF Core derives requiredness of properties, navigations and complex properties from nullable
/// reference type annotations, so generated entities must keep the annotation context of the originals.
/// </summary>
public class NullableContextTests
{
    [Fact]
    public void KeepsNullableAnnotationsOfEntities()
    {
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public class Widget
                {
                    public int Id { get; set; }
                    public string Name { get; set; } = "";
                    public string? Note { get; set; }
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Widget> Widgets { get; set; } = null!;
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles([source], out var output);

        Assert.StartsWith("#nullable enable annotations", result.GeneratedSource("ReadOnlyWidget.g.cs"));
        var widget = output.GetTypeByMetadataName("Sample.Generated.ReadOnlyWidget")!;
        Assert.Equal(NullableAnnotation.NotAnnotated, Property(widget, "Name").NullableAnnotation);
        Assert.Equal(NullableAnnotation.Annotated, Property(widget, "Note").NullableAnnotation);
    }

    [Fact]
    public void DoesNotEnableAnnotationsWhereTheOriginalDisablesThem()
    {
        var source = """
            #nullable disable
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public class Widget
                {
                    public int Id { get; set; }
                    public string Name { get; set; }
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Widget> Widgets { get; set; }
                }
            }
            """;

        var result = GeneratorHarness.RunAndAssertCompiles([source], out var output);

        Assert.DoesNotContain("#nullable", result.GeneratedSource("ReadOnlyWidget.g.cs"));
        var widget = output.GetTypeByMetadataName("Sample.Generated.ReadOnlyWidget")!;
        Assert.Equal(NullableAnnotation.None, Property(widget, "Name").NullableAnnotation);
    }

    [Fact]
    public void GeneratedFilesDoNotWarnAboutAnnotatedAliases()
    {
        // The context's usings are copied into the generated context and interface files, including
        // annotated aliases; without an annotation context they produce CS8669.
        var source = """
            #nullable enable
            using Names = System.Collections.Generic.List<string?>;
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public class Widget
                {
                    public int Id { get; set; }
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Widget> Widgets { get; set; } = null!;
                    public Names Extra { get; } = new();
                }
            }
            """;

        GeneratorHarness.RunAndAssertCompiles([source], out var output);

        Assert.Empty(output.GetDiagnostics().Where(d => d.Id == "CS8669").Select(d => d.ToString()));
    }

    [Fact]
    public void AnnotatesCopiedUsingsWithoutChangingTheDeclarationContext()
    {
        // The alias is declared with annotations enabled, the types with annotations disabled.
        var source = """
            #nullable enable
            using Names = System.Collections.Generic.List<string?>;
            using Microsoft.EntityFrameworkCore;
            #nullable disable

            namespace Sample
            {
                public class Widget
                {
                    public int Id { get; set; }
                    public string Name { get; set; }
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Widget> Widgets { get; set; }
                    public Names Extra { get; } = new();
                }
            }
            """;

        GeneratorHarness.RunAndAssertCompiles([source], out var output);

        Assert.Empty(output.GetDiagnostics().Where(d => d.Id == "CS8669").Select(d => d.ToString()));
        var widget = output.GetTypeByMetadataName("Sample.Generated.ReadOnlyWidget")!;
        Assert.Equal(NullableAnnotation.None, Property(widget, "Name").NullableAnnotation);
    }

    private static IPropertySymbol Property(INamedTypeSymbol type, string name) =>
        type.GetMembers(name).OfType<IPropertySymbol>().Single();
}
