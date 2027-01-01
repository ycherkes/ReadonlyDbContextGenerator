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

    private static (GeneratorRunResult Result, Compilation Output) Generate(string infrastructure, bool referenceAssembly = false, string domainSource = Domain)
    {
        var domain = GeneratorHarness.CreateCompilation("ShopDomain", GeneratorHarness.Parse(domainSource));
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
        Assert.Contains("protected ReadOnlyOrder() { }", order);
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

    [Theory]
    [InlineData("b.Entity<Order>().Ignore(\"Gross\");")]
    [InlineData("b.Entity<Order>().Property(\"Gross\");")]
    [InlineData("b.Entity<Order>(o => o.Property(\"Gross\"));")]
    public void ComputedPropertyConfiguredByNameThrowsAndIsReported(string configuration)
    {
        var (result, _) = Generate(Context(configuration));

        var warning = Assert.Single(result.Diagnostics, d => d.Id == "RDCTX004");
        Assert.Contains("Shop.Domain.Order.Gross", warning.GetMessage());
        Assert.Equal("\"Gross\"", warning.Location.SourceTree!.GetText().ToString(warning.Location.SourceSpan));
        Assert.Contains("public decimal Gross => throw new global::System.NotSupportedException(", result.GeneratedSource("ReadOnlyOrder.g.cs"));
    }

    [Fact]
    public void MappingAttributesOfFieldsAreKept()
    {
        var domain = """
            using System.ComponentModel.DataAnnotations.Schema;

            namespace Shop.Domain
            {
                public class Order
                {
                    [Column("order_number")]
                    private string _number = "";
                    private Order() { }
                    public int Id { get; private set; }
                }
            }
            """;

        var (result, _) = Generate(Context("b.Entity<Order>().Property<string>(\"_number\");"), domainSource: domain);

        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.True(order.Contains("[global::System.ComponentModel.DataAnnotations.Schema.ColumnAttribute(\"order_number\")]\n        private string _number;"), order);
    }

    [Theory]
    [InlineData("b.Entity<Customer>().Property(\"Id\").HasConversion(new CustomerIdConverter());")]
    [InlineData("b.Entity<Customer>().Property(\"Id\").HasConversion<CustomerIdConverter>();")]
    [InlineData("b.Entity<Customer>().Property(\"Id\").HasConversion(typeof(CustomerIdConverter));")]
    public void ConversionsConfiguredThroughANonGenericPropertyBuilderKeepTheType(string configuration)
    {
        var domain = """
            using System;
            using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

            namespace Shop.Domain
            {
                public sealed class CustomerId
                {
                    public CustomerId(Guid value) { Value = value; }
                    public Guid Value { get; }
                }

                public sealed class CustomerIdConverter : ValueConverter<CustomerId, Guid>
                {
                    public CustomerIdConverter() : base(id => id.Value, value => new CustomerId(value)) { }
                }

                public class Customer
                {
                    private Customer() { }
                    public CustomerId Id { get; private set; } = null!;
                }
            }
            """;
        var infrastructure = Context(configuration).Replace("DbSet<Order> Orders", "DbSet<Customer> Customers");

        var (result, _) = Generate(infrastructure, domainSource: domain);

        var customer = result.GeneratedSource("ReadOnlyCustomer.g.cs");
        Assert.True(customer.Contains("public global::Shop.Domain.CustomerId Id { get; private init; }"), customer);
        Assert.DoesNotContain(result.GeneratedSources, source => source.HintName.StartsWith("ReadOnlyCustomerId", StringComparison.Ordinal));
    }

    [Fact]
    public void BackingFieldsConfiguredExplicitlyAreFoundInBaseTypes()
    {
        var domain = """
            namespace Shop.Domain
            {
                public abstract class Document
                {
                    protected string _number = "";
                    public int Id { get; private set; }
                }

                public class Order : Document
                {
                    private Order() { }
                    public string Number => _number;
                }
            }
            """;

        var (result, _) = Generate(Context("b.Entity<Order>().Property(o => o.Number).HasField(\"_number\");"), domainSource: domain);

        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.True(order.Contains("public string Number => _number;"), order);
        Assert.DoesNotContain("string _number", order);
        Assert.Contains("protected string _number;", result.GeneratedSource("ReadOnlyDocument.g.cs"));
        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "RDCTX004");
    }

    [Fact]
    public void BackingFieldsFoundByConventionAreFoundInBaseTypes()
    {
        var domain = """
            using System.Collections.Generic;

            namespace Shop.Domain
            {
                public class OrderLine
                {
                    private OrderLine() { }
                    public int Id { get; private set; }
                }

                public abstract class Document
                {
                    protected List<OrderLine> _lines = new();
                    public int Id { get; private set; }
                }

                public class Order : Document
                {
                    private Order() { }
                    public IReadOnlyCollection<OrderLine> Lines => _lines;
                }
            }
            """;

        var (result, _) = Generate(Context("b.Entity<Order>().HasMany(o => o.Lines);"), domainSource: domain);

        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.True(order.Contains("public global::System.Collections.Generic.IReadOnlyCollection<ReadOnlyOrderLine> Lines => _lines;"), order);
        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "RDCTX004");
    }

    [Fact]
    public void BackingFieldsConfiguredExplicitlyAreFoundInGenericBaseTypes()
    {
        var domain = """
            namespace Shop.Domain
            {
                public abstract class Document<T>
                {
                    protected T _number = default!;
                    public int Id { get; private set; }
                }

                public class Order : Document<string>
                {
                    private Order() { }
                    public string Number => _number;
                }
            }
            """;

        var (result, _) = Generate(Context("b.Entity<Order>().Property(o => o.Number).HasField(\"_number\");"), domainSource: domain);

        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.True(order.Contains("public string Number => _number;"), order);
        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "RDCTX004");
    }

    [Fact]
    public void ConversionsConfiguredForANonGenericPropertiesTypeKeepTheType()
    {
        var domain = """
            using System;
            using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

            namespace Shop.Domain
            {
                public sealed class CustomerId
                {
                    public CustomerId(Guid value) { Value = value; }
                    public Guid Value { get; }
                }

                public sealed class CustomerIdConverter : ValueConverter<CustomerId, Guid>
                {
                    public CustomerIdConverter() : base(id => id.Value, value => new CustomerId(value)) { }
                }

                public class Customer
                {
                    private Customer() { }
                    public CustomerId Id { get; private set; } = null!;
                }
            }
            """;
        var infrastructure = Context().Replace("DbSet<Order> Orders", "DbSet<Customer> Customers").Replace(
            "protected override void OnModelCreating(ModelBuilder b)",
            "protected override void ConfigureConventions(ModelConfigurationBuilder c) => c.Properties(typeof(CustomerId)).HaveConversion(typeof(CustomerIdConverter));\n                protected override void OnModelCreating(ModelBuilder b)");

        var (result, _) = Generate(infrastructure, domainSource: domain);

        var customer = result.GeneratedSource("ReadOnlyCustomer.g.cs");
        Assert.True(customer.Contains("public global::Shop.Domain.CustomerId Id { get; private init; }"), customer);
        Assert.DoesNotContain(result.GeneratedSources, source => source.HintName.StartsWith("ReadOnlyCustomerId", StringComparison.Ordinal));
    }

    [Fact]
    public void SettablePropertiesOverAFieldKeepTheirSetterAsInit()
    {
        var domain = """
            namespace Shop.Domain
            {
                public class Order
                {
                    private string _name = "";
                    private readonly int _rank;
                    private Order() { }
                    public int Id { get; private set; }
                    public string Name { get => _name; private set => _name = value; }
                    public int Rank { get => _rank; init => _rank = value; }
                }
            }
            """;

        var (result, _) = Generate(Context(), domainSource: domain);

        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.True(order.Contains("public string Name { get => _name; private init => _name = value; }"), order);
        Assert.True(order.Contains("public int Rank { get => _rank; init => _rank = value; }"), order);
    }

    [Fact]
    public void MembersOfADomainWithoutNullableAnnotationsStayOblivious()
    {
        var domain = """
            #nullable disable
            using System.Collections.Generic;

            namespace Shop.Domain
            {
                public class OrderLine
                {
                    private OrderLine() { }
                    public int Id { get; private set; }
                }

                public class Order
                {
                    private readonly List<OrderLine> _lines = new();
                    private string _code;
                    private Order() { }
                    public int Id { get; private set; }
                    public string Note { get; private set; }
                    public IReadOnlyCollection<OrderLine> Lines => _lines;
                }
            }
            """;

        var (_, output) = Generate(Context("b.Entity<Order>().Property<string>(\"_code\");"), domainSource: domain);

        var order = output.GetTypeByMetadataName("Shop.Generated.ReadOnlyOrder")!;
        Assert.Equal(NullableAnnotation.None, order.GetMembers("Note").OfType<IPropertySymbol>().Single().NullableAnnotation);
        Assert.Equal(NullableAnnotation.None, order.GetMembers("_code").OfType<IFieldSymbol>().Single().NullableAnnotation);
        Assert.Equal(NullableAnnotation.NotAnnotated, order.GetMembers("Id").OfType<IPropertySymbol>().Single().NullableAnnotation);
    }

    [Fact]
    public void VirtualPropertiesStayVirtualAndOverridesOverride()
    {
        var domain = """
            using System.Collections.Generic;

            namespace Shop.Domain
            {
                public class OrderLine
                {
                    protected OrderLine() { }
                    public int Id { get; private set; }
                    public virtual Order Order { get; private set; } = null!;
                }

                public class Order
                {
                    private readonly List<OrderLine> _lines = new();
                    protected Order() { }
                    public int Id { get; private set; }
                    public virtual string Number { get; protected set; } = "";
                    public virtual IReadOnlyCollection<OrderLine> Lines => _lines;
                }

                public class RushOrder : Order
                {
                    protected RushOrder() { }
                    public override string Number { get; protected set; } = "";
                }
            }
            """;

        var infrastructure = Context().Replace("public DbSet<Order> Orders { get; set; } = null!;",
            "public DbSet<Order> Orders { get; set; } = null!; public DbSet<RushOrder> RushOrders { get; set; } = null!;");
        var (result, _) = Generate(infrastructure, domainSource: domain);

        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.True(order.Contains("public virtual string Number { get; protected init; }"), order);
        Assert.True(order.Contains("public virtual global::System.Collections.Generic.IReadOnlyCollection<ReadOnlyOrderLine> Lines => _lines;"), order);
        Assert.Contains("public virtual ReadOnlyOrder Order { get; private init; }", result.GeneratedSource("ReadOnlyOrderLine.g.cs"));
        var rush = result.GeneratedSource("ReadOnlyRushOrder.g.cs");
        Assert.True(rush.Contains("public override string Number { get; protected init; }"), rush);
    }

    [Fact]
    public void NullableAnnotationsOfUnconstrainedTypeParametersAreKept()
    {
        var domain = """
            namespace Shop.Domain
            {
                public abstract class Document<T>
                {
                    public int Id { get; private set; }
                    public T? Note { get; private set; }
                }

                public class Order : Document<string>
                {
                    private Order() { }
                }
            }
            """;

        var (result, output) = Generate(Context(), domainSource: domain);

        Assert.Contains("public T? Note { get; private init; }", result.GeneratedSource("ReadOnlyDocument.g.cs"));
        var note = output.GetTypeByMetadataName("Shop.Generated.ReadOnlyOrder")!.BaseType!.GetMembers("Note").OfType<IPropertySymbol>().Single();
        Assert.Equal(NullableAnnotation.Annotated, note.NullableAnnotation);
    }

    [Fact]
    public void CollectionFieldsAreInitializedUnlessNullable()
    {
        var domain = """
            using System.Collections.Generic;

            namespace Shop.Domain
            {
                public class OrderLine
                {
                    private OrderLine() { }
                    public int Id { get; private set; }
                }

                public class Order
                {
                    private List<OrderLine> _lines = new();
                    private List<OrderLine>? _archived;
                    private readonly ICollection<OrderLine> _returns = new List<OrderLine>();
                    private ISet<OrderLine> _tags = new HashSet<OrderLine>();
                    private readonly List<OrderLine>? _pending;
                    private Order() { }
                    public int Id { get; private set; }
                    public IReadOnlyCollection<OrderLine> Lines => _lines;
                    public IReadOnlyCollection<OrderLine>? Archived => _archived;
                    public IReadOnlyCollection<OrderLine> Returns => (IReadOnlyCollection<OrderLine>)_returns;
                    public IReadOnlyCollection<OrderLine>? Pending => _pending;
                    public ICollection<OrderLine> History { get; private set; } = new List<OrderLine>();
                    public ICollection<OrderLine>? Drafts { get; private set; }
                }
            }
            """;

        var (result, _) = Generate(Context(), domainSource: domain);

        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.True(order.Contains("private global::System.Collections.Generic.List<ReadOnlyOrderLine> _lines = new();"), order);
        Assert.True(order.Contains("private global::System.Collections.Generic.List<ReadOnlyOrderLine>? _archived;"), order);
        Assert.True(order.Contains("private readonly global::System.Collections.Generic.ICollection<ReadOnlyOrderLine> _returns = new global::System.Collections.Generic.List<ReadOnlyOrderLine>();"), order);
        Assert.True(order.Contains("private global::System.Collections.Generic.ISet<ReadOnlyOrderLine> _tags = new global::System.Collections.Generic.HashSet<ReadOnlyOrderLine>();"), order);
        Assert.True(order.Contains("private readonly global::System.Collections.Generic.List<ReadOnlyOrderLine>? _pending;"), order);
        Assert.True(order.Contains("public global::System.Collections.Generic.IReadOnlyCollection<ReadOnlyOrderLine> History { get; private init; } = new global::System.Collections.Generic.List<ReadOnlyOrderLine>();"), order);
        Assert.True(order.Contains("public global::System.Collections.Generic.IReadOnlyCollection<ReadOnlyOrderLine>? Drafts { get; private init; }" + "\n"), order);
    }

    [Fact]
    public void CustomCollectionFieldsKeepACompatiblePropertyType()
    {
        var domain = """
            using System.Collections;
            using System.Collections.Generic;

            namespace Shop.Domain
            {
                public class Bag<T> : ICollection<T>
                {
                    private readonly List<T> items = new();
                    public int Count => items.Count;
                    public bool IsReadOnly => false;
                    public void Add(T item) => items.Add(item);
                    public void Clear() => items.Clear();
                    public bool Contains(T item) => items.Contains(item);
                    public void CopyTo(T[] array, int index) => items.CopyTo(array, index);
                    public bool Remove(T item) => items.Remove(item);
                    public IEnumerator<T> GetEnumerator() => items.GetEnumerator();
                    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
                }

                public class OrderLine
                {
                    private OrderLine() { }
                    public int Id { get; private set; }
                }

                public class Order
                {
                    private readonly Bag<OrderLine> _lines = new();
                    private Order() { }
                    public int Id { get; private set; }
                    public ICollection<OrderLine> Lines => _lines;
                }
            }
            """;

        var (result, _) = Generate(Context(), domainSource: domain);

        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.True(order.Contains("public global::System.Collections.Generic.ICollection<ReadOnlyOrderLine> Lines => _lines;"), order);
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
    public void DerivedEntitiesCanCallTheConstructorOfANonAbstractBaseEntity()
    {
        var domain = """
            namespace Shop.Domain
            {
                public class Entity
                {
                    public int Id { get; protected set; }
                }

                public class Order : Entity
                {
                    public string Number { get; private set; } = "";
                }

                public sealed class Refund : Entity
                {
                    public decimal Amount { get; private set; }
                }
            }
            """;
        var context = """
            using Microsoft.EntityFrameworkCore;
            using Shop.Domain;

            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    public DbSet<Order> Orders { get; set; } = null!;
                    public DbSet<Refund> Refunds { get; set; } = null!;
                }
            }
            """;

        var (result, _) = Generate(context, domainSource: domain);

        Assert.Contains("public ReadOnlyEntity() { }", result.GeneratedSource("ReadOnlyEntity.g.cs"));
        Assert.Contains("public ReadOnlyOrder() { }", result.GeneratedSource("ReadOnlyOrder.g.cs"));
        Assert.Contains("public ReadOnlyRefund() { }", result.GeneratedSource("ReadOnlyRefund.g.cs"));
    }

    [Fact]
    public void BackingFieldsConfiguredExplicitlyAreUsed()
    {
        var domain = """
            using System.Collections.Generic;
            using Microsoft.EntityFrameworkCore;

            namespace Shop.Domain
            {
                public class OrderLine
                {
                    private OrderLine() { }
                    public int Id { get; private set; }
                }

                public class Order
                {
                    private readonly List<OrderLine> _items = new();
                    private readonly List<OrderLine> _history = new();
                    private string numberValue = "";
                    private Order() { }
                    public int Id { get; private set; }
                    public IReadOnlyCollection<OrderLine> Lines => _items;
                    [BackingField(nameof(_history))]
                    public IReadOnlyCollection<OrderLine> History => _history;
                    public string Number => numberValue;
                }
            }
            """;

        var (result, _) = Generate(Context("""
            b.Entity<Order>().Navigation(o => o.Lines).HasField("_items");
            b.Entity<Order>().HasMany(o => o.History).WithOne().HasForeignKey("HistoryOrderId");
            b.Entity<Order>().Property(o => o.Number).HasField("numberValue");
            """), domainSource: domain);

        var order = result.GeneratedSource("ReadOnlyOrder.g.cs");
        Assert.Contains("IReadOnlyCollection<ReadOnlyOrderLine> Lines => _items;", order);
        Assert.Contains("IReadOnlyCollection<ReadOnlyOrderLine> History => _history;", order);
        Assert.Contains("public string Number => numberValue;", order);
        Assert.DoesNotContain(result.Diagnostics, d => d.Id == "RDCTX004");
    }

    [Fact]
    public void EntityTypeConfigurationAttributesOfEntitiesFromOtherAssembliesAreReportedNotCopied()
    {
        // The configuration configures Order; EF Core rejects it on ReadOnlyOrder when it builds the model.
        var domain = """
            using Microsoft.EntityFrameworkCore;
            using Microsoft.EntityFrameworkCore.Metadata.Builders;

            namespace Shop.Domain
            {
                [EntityTypeConfiguration(typeof(OrderConfiguration))]
                public class Order
                {
                    public int Id { get; private set; }
                    public string Number { get; private set; } = "";
                }

                public sealed class OrderConfiguration : IEntityTypeConfiguration<Order>
                {
                    public void Configure(EntityTypeBuilder<Order> builder) => builder.Property(o => o.Number).HasMaxLength(20);
                }
            }
            """;

        var (result, _) = Generate(Context(), domainSource: domain);

        Assert.DoesNotContain("EntityTypeConfiguration", result.GeneratedSource("ReadOnlyOrder.g.cs"));
        var warning = Assert.Single(result.Diagnostics, d => d.Id == "RDCTX010");
        Assert.Contains("'Shop.Domain.OrderConfiguration'", warning.GetMessage());
        Assert.Contains("'ReadOnlyOrder'", warning.GetMessage());
    }

    [Fact]
    public void StaticMembersOfEntitiesFromOtherAssembliesKeepTheirType()
    {
        var (result, _) = Generate(Context("b.Entity<Order>().Property(o => o.Number).HasMaxLength(Order.NumberLength);"));

        Assert.Contains("HasMaxLength(Order.NumberLength)", result.GeneratedSource("ReadOnlyShopContext.g.cs"));
    }

    [Fact]
    public void CopiedCodeCreatesTypesFromOtherAssemblies()
    {
        var domain = """
            namespace Shop.Domain
            {
                public class Settings { public string Theme { get; set; } = ""; }
                public class Order { public int Id { get; set; } public Settings Settings { get; set; } = new(); }
            }
            """;

        Generate(Context("b.Entity<Order>().OwnsOne(o => o.Settings); var defaults = new Settings();"), domainSource: domain);
    }

    [Fact]
    public void ArrayArgumentsOfAttributesAreWrittenAsExpressions()
    {
        // Index(string, params string[]): the compiler passes an array, also an empty one.
        var domain = """
            using Microsoft.EntityFrameworkCore;

            namespace Shop.Domain
            {
                [Index(nameof(Key), IsUnique = true)]
                [Index(nameof(Key), nameof(Id), nameof(Name), IsDescending = new[] { true, false, true })]
                public class Order
                {
                    public int Id { get; set; }
                    public string Key { get; set; } = "";
                    public string Name { get; set; } = "";
                }
            }
            """;

        var (_, output) = Generate(Context(), domainSource: domain);

        var indexes = Generated(output, "ReadOnlyOrder").GetAttributes()
            .Where(a => a.AttributeClass!.Name == "IndexAttribute").ToList();
        Assert.Equal(2, indexes.Count);
        Assert.Empty(indexes[0].ConstructorArguments[1].Values);
        Assert.Equal(true, Assert.Single(indexes[0].NamedArguments).Value.Value);
        Assert.Equal(["Id", "Name"], indexes[1].ConstructorArguments[1].Values.Select(v => v.Value));
        Assert.Equal([true, false, true], Assert.Single(indexes[1].NamedArguments).Value.Values.Select(v => v.Value));
    }

    private const string SharedKernel = """
        namespace Shop.Kernel
        {
            public abstract class Validatable { public bool Validate() => true; }
            public abstract class Entity<TId> : Validatable
            {
                private int? _hash;
                protected Entity() { }
                protected Entity(TId id) { Id = id; }
                public TId Id { get; protected set; } = default!;
                public override int GetHashCode() => _hash ??= 1;
            }
            public class Order : Entity<int> { public string Number { get; set; } = ""; }
            public class Sealed : Validatable
            {
                public Sealed(int code) { Code = code; }
                public int Code { get; private set; }
            }
        }
        """;

    private static (GeneratorRunResult Result, Compilation Output) GenerateWithKernel(string members, string extra = "") => Generate($$"""
        using Microsoft.EntityFrameworkCore;
        using Shop.Kernel;

        namespace Shop.Infrastructure
        {
            {{members}}
            public class ShopContext : DbContext
            {
                public DbSet<Item> Items { get; set; } = null!;
                {{extra}}
            }
        }
        """, domainSource: SharedKernel);

    private static INamedTypeSymbol Generated(Compilation output, string name) =>
        Assert.IsAssignableFrom<INamedTypeSymbol>(Assert.Single(output.GetSymbolsWithName(name, SymbolFilter.Type)));

    [Fact]
    public void EntityWithSourceKeepsItsBaseClassFromAnotherAssembly()
    {
        var (result, output) = GenerateWithKernel("public class Item : Entity<int> { public string Name { get; set; } = \"\"; }");

        var baseType = Generated(output, "ReadOnlyItem").BaseType!;
        Assert.Equal("ReadOnlyEntity", baseType.Name);
        Assert.Equal(SpecialType.System_Int32, baseType.TypeArguments.Single().SpecialType);
        var id = Assert.Single(baseType.GetMembers("Id").OfType<IPropertySymbol>());
        Assert.True(id.SetMethod!.IsInitOnly);
        // The private field is not used here, which must not fail a build with warnings as errors.
        Assert.DoesNotContain(output.GetDiagnostics(), d => d.Id is "CS0169" or "CS0649" or "CS0414");
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public void BaseClassWithoutDataKeepsItsOriginalType()
    {
        var (_, output) = GenerateWithKernel("public class Item : Entity<int> { }",
            "public bool IsValid(object entity) => entity is Validatable v && v.Validate();");

        Assert.NotNull(Generated(output, "ReadOnlyEntity"));
        Assert.Empty(output.GetSymbolsWithName("ReadOnlyValidatable", SymbolFilter.Type));
    }

    [Fact]
    public void EntityNamedLikeItsBaseClassKeepsThePlainName()
    {
        var (_, output) = GenerateWithKernel("public class Order : Shop.Kernel.Order { public Item? Item { get; set; } } public class Item { public int Id { get; set; } public Order? Order { get; set; } }");

        var order = Generated(output, "ReadOnlyOrder");
        Assert.Single(order.GetMembers("Item"));
        Assert.Equal("ReadOnlyOrder_Shop_Kernel", order.BaseType!.Name);
        Assert.Single(order.BaseType.GetMembers("Number"));
        Assert.Equal("ReadOnlyEntity", order.BaseType.BaseType!.Name);
    }

    [Fact]
    public void ConstructorThatPassesTheKeyToTheBaseClassAssignsItItself()
    {
        var (result, _) = GenerateWithKernel("public class Item : Entity<int> { public Item(int id, string name) : base(id) { Name = name; } public string Name { get; set; } }");

        var item = result.GeneratedSource("ReadOnlyItem.g.cs");
        Assert.DoesNotContain("base(", item);
        Assert.Contains("this.Id = id;", item);
    }

    [Fact]
    public void ConstructorThatOnlyTheBaseClassCanHonorIsReplaced()
    {
        // Code has a private setter: with the constructor kept, EF Core would bind code and the value would be lost.
        var (result, output) = GenerateWithKernel("public class Item : Sealed { public Item(int code) : base(code) { } public int Id { get; set; } }");

        var constructor = Assert.Single(Generated(output, "ReadOnlyItem").InstanceConstructors);
        Assert.Empty(constructor.Parameters);
        Assert.Contains("protected ReadOnlyItem()", result.GeneratedSource("ReadOnlyItem.g.cs"));
    }

    [Fact]
    public void FrameworkBaseClassIsKept()
    {
        // ASP.NET Core Identity: IdentityUser holds mapped columns and the type constraints of IdentityDbContext require it.
        var identity = GeneratorHarness.CreateCompilation("Microsoft.Extensions.Identity.Stores", GeneratorHarness.Parse("""
            namespace Microsoft.AspNetCore.Identity
            {
                public class IdentityUser
                {
                    public virtual string Id { get; set; } = "";
                    public virtual string? UserName { get; set; }
                }
            }
            """));
        using var image = new MemoryStream();
        Assert.True(identity.Emit(image).Success);
        var compilation = GeneratorHarness.CreateCompilation("IdentityApp", GeneratorHarness.Parse("""
            using Microsoft.AspNetCore.Identity;
            using Microsoft.EntityFrameworkCore;

            namespace Sample
            {
                public class AppUser : IdentityUser
                {
                    public AppUser() { UserName = "new"; }
                    public override string Id { get; set; } = "";
                    public string City { get; set; } = "";
                }

                public class AppContext : DbContext
                {
                    public DbSet<AppUser> Users { get; set; } = null!;
                }
            }
            """)).AddReferences(MetadataReference.CreateFromImage(image.ToArray()));

        GeneratorHarness.CreateDriver().RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

        Assert.DoesNotContain(output.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        var user = output.GetTypeByMetadataName("Sample.Generated.ReadOnlyAppUser")!;
        Assert.Equal("IdentityUser", user.BaseType!.Name);
        Assert.True(((IPropertySymbol)user.GetMembers("City").Single()).SetMethod!.IsInitOnly);
    }
}
