using Microsoft.CodeAnalysis;

namespace UnitTests;

/// <summary>
/// Generated types live in a different namespace than the originals, so usings declared inside
/// namespace blocks must be carried over (fully qualified) for every kind of generated file.
/// </summary>
public class NamespaceScopedUsingTests
{
    private const string Domain = """
        namespace Sample.Domain
        {
            public readonly record struct WidgetId(System.Guid Value);

            public class Widget
            {
                public WidgetId Id { get; set; }
            }
        }
        """;

    [Fact]
    public void KeepsNamespaceScopedUsingsOfEntityConfigurations()
    {
        var source = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Sample.Data.Configurations
            {
                using Sample.Domain;

                public class WidgetConfiguration : IEntityTypeConfiguration<Widget>
                {
                    public void Configure(EntityTypeBuilder<Widget> builder) =>
                        builder.Property(w => w.Id).HasConversion(id => id.Value, v => new WidgetId(v));
                }
            }

            namespace Sample.Data
            {
                public class ApplicationContext : DbContext
                {
                    public DbSet<Sample.Domain.Widget> Widgets { get; set; } = null!;

                    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
                        modelBuilder.ApplyConfiguration(new Sample.Data.Configurations.WidgetConfiguration());
                }
            }
            """;

        GeneratorHarness.RunAndAssertCompiles([Domain, source]);
    }

    [Fact]
    public void KeepsNamespaceScopedUsingsOfTheContext()
    {
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace Sample.Data
            {
                using Sample.Domain;

                public class ApplicationContext : DbContext
                {
                    public DbSet<Widget> Widgets { get; set; } = null!;

                    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
                        modelBuilder.Entity<Widget>().Property(w => w.Id).HasConversion(id => id.Value, v => new WidgetId(v));
                }
            }
            """;

        GeneratorHarness.RunAndAssertCompiles([Domain, source]);
    }

    [Fact]
    public void KeepsNamespaceScopedAliasesOfEntities()
    {
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace Sample.Domain
            {
                using Amount = System.Decimal;

                public class Product
                {
                    public int Id { get; set; }
                    public Amount Price { get; set; }
                }
            }

            namespace Sample.Data
            {
                public class ApplicationContext : DbContext
                {
                    public DbSet<Sample.Domain.Product> Products { get; set; } = null!;
                }
            }
            """;

        GeneratorHarness.RunAndAssertCompiles([source], out var output);

        var price = output.GetTypeByMetadataName("Sample.Generated.ReadOnlyProduct")!.GetMembers("Price").OfType<IPropertySymbol>().Single();
        Assert.Equal(SpecialType.System_Decimal, price.Type.SpecialType);
    }

    [Fact]
    public void InnerNamespaceImportsTakePrecedenceOverOuterOnes()
    {
        var libraries = """
            namespace OuterLib { public struct Token { public int Value; } }
            namespace InnerLib { public struct Token { public long Value; } }
            """;
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                using OuterLib;

                namespace Domain
                {
                    using InnerLib;

                    public class Product
                    {
                        public int Id { get; set; }
                        public Token Token { get; set; }
                    }
                }

                namespace Data
                {
                    public class ApplicationContext : DbContext
                    {
                        public DbSet<Sample.Domain.Product> Products { get; set; } = null!;
                    }
                }
            }
            """;

        GeneratorHarness.RunAndAssertCompiles([libraries, source], out var output);

        var token = output.GetTypeByMetadataName("Sample.Generated.ReadOnlyProduct")!.GetMembers("Token").OfType<IPropertySymbol>().Single();
        Assert.Equal("InnerLib.Token", token.Type.ToDisplayString());
    }

    [Fact]
    public void KeepsNullableTypeArgumentsOfQualifiedAliases()
    {
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                using Names = System.Collections.Generic.List<string?>;

                public class Widget
                {
                    public int Id { get; set; }
                    public Names Tags { get; set; } = new();
                }

                public class ApplicationContext : DbContext
                {
                    public DbSet<Widget> Widgets { get; set; } = null!;
                }
            }
            """;

        GeneratorHarness.RunAndAssertCompiles([source], out var output);

        var tags = (INamedTypeSymbol)output.GetTypeByMetadataName("Sample.Generated.ReadOnlyWidget")!.GetMembers("Tags").OfType<IPropertySymbol>().Single().Type;
        Assert.Equal(NullableAnnotation.Annotated, tags.TypeArgumentNullableAnnotations[0]);
    }

    [Fact]
    public void TypesOfTheEntityNamespaceTakePrecedenceOverNamespaceScopedImports()
    {
        var types = """
            namespace Lib { public struct Token { public int Value; } }
            namespace Sample.Domain { public struct Token { public long Value; } }
            """;
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace Sample.Domain
            {
                using Lib;

                public class Product
                {
                    public int Id { get; set; }
                    public Token Token { get; set; }
                }
            }

            namespace Sample.Data
            {
                public class ApplicationContext : DbContext
                {
                    public DbSet<Sample.Domain.Product> Products { get; set; } = null!;
                }
            }
            """;

        GeneratorHarness.RunAndAssertCompiles([types, source], out var output);

        var token = output.GetTypeByMetadataName("Sample.Generated.ReadOnlyProduct")!.GetMembers("Token").OfType<IPropertySymbol>().Single();
        Assert.Equal("Sample.Domain.Token", token.Type.ToDisplayString());
    }

    [Fact]
    public void DoesNotAliasTypesTheGeneratedFileCannotSee()
    {
        // Sample.Domain.Token is file-local to another file, and the entity does not use the name Token.
        GeneratorHarness.RunAndAssertCompiles([
            "namespace Lib { public struct Token { public int Value; } }",
            "namespace Sample.Domain { file struct Token { } }",
            """
            using Microsoft.EntityFrameworkCore;

            namespace Sample.Domain
            {
                using Lib;

                public class Product
                {
                    public int Id { get; set; }
                    public int Count { get; set; }
                }
            }

            namespace Sample.Data
            {
                public class ApplicationContext : DbContext
                {
                    public DbSet<Sample.Domain.Product> Products { get; set; } = null!;
                }
            }
            """]);
    }

    [Fact]
    public void ResolvesNestedNamespaceBlocksWithInnermostAliasWinning()
    {
        var source = """
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                using Counter = System.Int32;

                namespace Domain
                {
                    using Counter = System.Int64;

                    public class Product
                    {
                        public int Id { get; set; }
                        public Counter Views { get; set; }
                    }
                }

                namespace Data
                {
                    public class ApplicationContext : DbContext
                    {
                        public DbSet<Sample.Domain.Product> Products { get; set; } = null!;
                    }
                }
            }
            """;

        GeneratorHarness.RunAndAssertCompiles([source], out var output);

        var views = output.GetTypeByMetadataName("Sample.Generated.ReadOnlyProduct")!.GetMembers("Views").OfType<IPropertySymbol>().Single();
        Assert.Equal(SpecialType.System_Int64, views.Type.SpecialType);
    }
}
