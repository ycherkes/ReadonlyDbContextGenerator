using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Xunit.Abstractions;

namespace UnitTests;

/// <summary>
/// Runs the generator over DDD-style domain models and checks each stage end to end:
/// generation, compilation of the output, EF model building, schema parity (tables, columns,
/// types, nullability, discriminators) with the original context, and reading data that the
/// original (write-side) context wrote through domain methods.
/// <para>
/// Scenarios listed in <see cref="KnownIssues"/> are expected to fail; when one starts passing,
/// the test fails and asks for its entry to be removed. See DDD_READINESS_PLAN.md.
/// Set the DDD_PROBE_DUMP environment variable to a directory to dump the input and generated sources.
/// </para>
/// </summary>
public class DddScenarioTests(ITestOutputHelper output)
{
    private const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.EntityFrameworkCore.Metadata.Builders;
        using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

        """;

    private const string InfraPrefix = Usings + """
        namespace Shop.Infrastructure
        {
            public static class Db { public static System.Data.Common.DbConnection Connection = null!; }
        }

        """;

    private const string ProbeUsings = """
        using System;
        using System.Linq;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Shop.Infrastructure;
        using Shop.Generated;

        """;

    private const string StdProbeFactories = """
            public static DbContext Original(SqliteConnection c) { Db.Connection = c; return new ShopContext(); }
            public static DbContext ReadOnly(SqliteConnection c) { Db.Connection = c; return new ReadOnlyShopContext(); }
        """;

    public static TheoryData<string> ScenarioNames => new(Scenarios.Keys);

    [Theory]
    [MemberData(nameof(ScenarioNames))]
    public void Run(string name)
    {
        var scenario = Scenarios[name];
        var report = Execute(name, scenario);
        output.WriteLine(report.ToString());
        Assert.False(report.Stage.StartsWith("INVALID SCENARIO", StringComparison.Ordinal), report.ToString());

        if (KnownIssues.TryGetValue(name, out var knownIssue))
        {
            output.WriteLine("Known issue: " + knownIssue.Plan);
            Assert.False(report.Passed, $"Scenario '{name}' passes now: remove it from {nameof(KnownIssues)} ({knownIssue.Plan}).");
            Assert.True(report.Stage == knownIssue.Stage && report.ToString().Contains(knownIssue.Fingerprint),
                $"Scenario '{name}' fails differently than recorded in {nameof(KnownIssues)} " +
                $"(expected stage '{knownIssue.Stage}' with '{knownIssue.Fingerprint}'):{Environment.NewLine}{report}");
            return;
        }

        Assert.True(report.Passed, report.ToString());
    }

    /// <summary>
    /// Scenarios that are expected to fail, with the DDD_READINESS_PLAN.md item that fixes them, the stage at which
    /// they fail and a fragment of the error. A scenario that starts failing at another stage or with another error
    /// fails the test, so a new regression cannot hide behind a known issue.
    /// </summary>
    private sealed record KnownIssue(string Plan, string Stage, string Fingerprint);

    private static readonly Dictionary<string, KnownIssue> KnownIssues = new()
    {
        ["16_ApplyConfigurationsFromAssembly"] = new("won't fix: documented limitation (README)", "write side (original context) setup", "Cannot use table 'orders' for entity type 'ReadOnlyOrder'"),
    };

    private sealed record Scenario(string Domain, string Probe, string? SeparateDomainAssembly = null);

    private sealed class Report(string name)
    {
        public string Stage { get; set; } = "ok";
        public bool Passed => Stage == "ok";
        public List<string> Notes { get; } = [];
        public override string ToString() => $"[{name}] {(Passed ? "PASS" : "FAIL @ " + Stage)}{Environment.NewLine}{string.Join(Environment.NewLine, Notes.Select(n => "  " + n))}";
    }

    private static Report Execute(string name, Scenario scenario)
    {
        var report = new Report(name);
        var asmName = "Ddd_" + name.Replace(' ', '_') + "_" + Guid.NewGuid().ToString("N")[..6];

        var references = new List<MetadataReference>();
        Assembly? domainAssembly = null;
        if (scenario.SeparateDomainAssembly != null)
        {
            var domainCompilation = GeneratorHarness.CreateCompilation(asmName + "_Domain", GeneratorHarness.Parse(Usings + scenario.SeparateDomainAssembly));
            using var ms = new MemoryStream();
            var emit = domainCompilation.Emit(ms);
            if (!emit.Success)
            {
                report.Stage = "INVALID SCENARIO (domain assembly)";
                report.Notes.AddRange(emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(10).Select(d => d.ToString()));
                return report;
            }

            domainAssembly = Assembly.Load(ms.ToArray());
            references.Add(MetadataReference.CreateFromImage(ms.ToArray()));
        }

        var fileUsings = string.Concat(System.Text.RegularExpressions.Regex.Matches(scenario.Domain + (scenario.SeparateDomainAssembly ?? ""), @"namespace (Shop\.Domain[\w.]*)")
            .Select(m => m.Groups[1].Value).Distinct().Select(ns => $"using {ns};\n"));
        var input = GeneratorHarness.CreateCompilation(asmName, GeneratorHarness.Parse(fileUsings + InfraPrefix + scenario.Domain)).AddReferences(references);
        var inputErrors = input.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (inputErrors.Length > 0)
        {
            report.Stage = "INVALID SCENARIO (input)";
            report.Notes.AddRange(inputErrors.Take(10).Select(d => d.ToString()));
            return report;
        }

        GeneratorHarness.CreateDriver().RunGeneratorsAndUpdateCompilation(input, out var outputCompilation, out var genDiagnostics);
        if (Environment.GetEnvironmentVariable("DDD_PROBE_DUMP") is { } dumpDir)
        {
            var dir = Path.Combine(dumpDir, name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "_input.cs"), input.SyntaxTrees.Single().ToString());
            foreach (var tree in outputCompilation.SyntaxTrees.Where(t => t.FilePath.EndsWith(".g.cs", StringComparison.Ordinal)))
                File.WriteAllText(Path.Combine(dir, Path.GetFileName(tree.FilePath)), tree.ToString());
        }
        foreach (var d in genDiagnostics)
        {
            report.Notes.Add("generator diagnostic: " + d);
        }

        if (genDiagnostics.Any(d => d.Id is "CS8785" or "RDCTX002"))
        {
            report.Stage = "generator crash";
            return report;
        }

        var generatedErrors = outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        if (generatedErrors.Length > 0)
        {
            report.Stage = "generated code does not compile";
            report.Notes.AddRange(generatedErrors.Take(8).Select(d => $"{Path.GetFileName(d.Location.SourceTree?.FilePath)}: {d.Id} {d.GetMessage()} | `{d.Location.SourceTree?.GetText().ToString(d.Location.SourceSpan)}`"));
            return report;
        }

        var withProbe = outputCompilation.AddSyntaxTrees(GeneratorHarness.Parse(fileUsings + ProbeUsings + scenario.Probe));
        using var peStream = new MemoryStream();
        var emitResult = withProbe.Emit(peStream);
        if (!emitResult.Success)
        {
            report.Stage = "read-side usage does not compile";
            report.Notes.AddRange(emitResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(8).Select(d => $"{d.Id} {d.GetMessage()}"));
            DumpGenerated(outputCompilation, report);
            return report;
        }

        var assembly = Assembly.Load(peStream.ToArray());
        if (domainAssembly != null)
        {
            AppDomain.CurrentDomain.AssemblyResolve += (_, args) => args.Name == domainAssembly.FullName ? domainAssembly : null;
        }

        var probe = assembly.GetType("Probe", throwOnError: true)!;
        T Call<T>(string method, params object[] args) => (T)probe.GetMethod(method)!.Invoke(null, args)!;

        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();

        string stage = "write side (original context) setup";
        try
        {
            using (var original = Call<DbContext>("Original", connection))
            {
                original.Database.EnsureCreated();
                stage = "write side seed";
                probe.GetMethod("Seed")!.Invoke(null, [original]);
            }

            stage = "readonly EF model build";
            using (var originalForModel = Call<DbContext>("Original", connection))
            using (var ro = Call<DbContext>("ReadOnly", connection))
            {
                var roModel = ro.Model;
                stage = "schema parity";
                var originalSchema = DescribeSchema(originalForModel.Model, withNullability: true);
                var roSchema = DescribeSchema(roModel, withNullability: true);
                var missing = originalSchema.Except(roSchema).ToArray();
                var extra = roSchema.Except(originalSchema).ToArray();
                foreach (var m in missing) report.Notes.Add("schema only in original: " + m);
                foreach (var e in extra) report.Notes.Add("schema only in readonly: " + e);
                var originalTypes = originalForModel.Model.GetEntityTypes().Select(t => t.ClrType.Name).OrderBy(x => x).ToArray();
                if (originalTypes.Any(t => t.StartsWith("ReadOnly", StringComparison.Ordinal)))
                {
                    report.Notes.Add("ORIGINAL model polluted with: " + string.Join(", ", originalTypes.Where(t => t.StartsWith("ReadOnly", StringComparison.Ordinal))));
                }
                // Shared-type entities (implicit many-to-many join entities) are Dictionary<string, object> in both models.
                var roForeign = roModel.GetEntityTypes().Where(t => !t.HasSharedClrType).Select(t => t.ClrType.Name).Where(t => !t.StartsWith("ReadOnly", StringComparison.Ordinal)).ToArray();
                if (roForeign.Length > 0)
                {
                    report.Notes.Add("READONLY model contains mutable types: " + string.Join(", ", roForeign));
                }

                stage = "read side query";
                var actual = probe.GetMethod("Read")!.Invoke(null, [ro]) as string;
                var expected = (string)probe.GetField("Expected")!.GetValue(null)!;
                report.Notes.Add($"read result: {actual}");
                if (actual != expected)
                {
                    report.Stage = "read side returns wrong data";
                    report.Notes.Add($"expected:    {expected}");
                    return report;
                }

                if (missing.Length > 0 || extra.Length > 0 || roForeign.Length > 0 || originalTypes.Any(t => t.StartsWith("ReadOnly", StringComparison.Ordinal)))
                {
                    report.Stage = "schema/model parity";
                }
            }
        }
        catch (Exception ex)
        {
            var inner = ex is TargetInvocationException { InnerException: { } innerException } ? innerException : ex;
            report.Stage = stage;
            report.Notes.Add($"{inner.GetType().Name}: {FirstLines(inner.Message, 3)}");
        }

        return report;
    }

    private static void DumpGenerated(Compilation compilation, Report report)
    {
        foreach (var tree in compilation.SyntaxTrees.Where(t => t.FilePath.EndsWith(".g.cs", StringComparison.Ordinal)))
        {
            report.Notes.Add("generated file: " + Path.GetFileName(tree.FilePath));
        }
    }

    private static string FirstLines(string s, int n) => string.Join(" ", s.Split('\n').Take(n).Select(l => l.Trim()));

    private static HashSet<string> DescribeSchema(IModel model, bool withNullability = false)
    {
        var result = new HashSet<string>();
        foreach (var entityType in model.GetEntityTypes())
        {
            var table = entityType.GetTableName();
            if (table == null) continue;
            var store = StoreObjectIdentifier.Table(table, entityType.GetSchema());
            foreach (var property in entityType.GetProperties())
            {
                result.Add($"{table}.{property.GetColumnName(store)}:{property.GetColumnType()}" + (withNullability ? (property.IsColumnNullable(store) ? " NULL" : " NOT NULL") : ""));
            }

            foreach (var complex in entityType.GetComplexProperties())
            {
                foreach (var p in complex.ComplexType.GetProperties())
                {
                    result.Add($"{table}.{p.GetColumnName(store)}:{p.GetColumnType()}" + (withNullability ? (p.IsColumnNullable(store) ? " NULL" : " NOT NULL") : ""));
                }
            }

            if (entityType.FindDiscriminatorProperty() != null && entityType.BaseType == null)
            {
                foreach (var t in entityType.GetDerivedTypesInclusive())
                {
                    result.Add($"{table} discriminator={t.GetDiscriminatorValue()}");
                }
            }
        }

        return result;
    }

    // ---------------------------------------------------------------------------------------------
    // Scenarios
    // ---------------------------------------------------------------------------------------------

    private static readonly Dictionary<string, Scenario> Scenarios = new()
    {
        ["00_Control_AnemicModel"] = new(
            """
            namespace Shop.Domain
            {
                public class Order { public int Id { get; set; } public string Number { get; set; } = ""; }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection); public DbSet<Order> Orders { get; set; } = null!; }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new Order { Number = "A-1" }); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Select(o => o.Number));
                public const string Expected = "A-1";
            }
            """),

        ["01_PrivateSetters_PrivateCtor_FactoryMethod_Behavior"] = new(
            """
            namespace Shop.Domain
            {
                public enum OrderStatus { Draft, Submitted }
                public class Order
                {
                    private Order() { }
                    private Order(string number) { Number = number; Status = OrderStatus.Draft; }
                    public int Id { get; private set; }
                    public string Number { get; private set; } = "";
                    public OrderStatus Status { get; private set; }
                    public static Order Create(string number) => new(number);
                    public void Submit()
                    {
                        if (Status != OrderStatus.Draft) throw new InvalidOperationException();
                        Status = OrderStatus.Submitted;
                    }
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection); public DbSet<Order> Orders { get; set; } = null!; }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { var o = Order.Create("A-1"); o.Submit(); db.Add(o); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.AsEnumerable().Select(o => o.Number + ":" + o.Status));
                public const string Expected = "A-1:Submitted";
            }
            """),

        ["02_GetOnlyProperties_ConstructorBinding"] = new(
            """
            namespace Shop.Domain
            {
                public class Order
                {
                    public Order(int id, string number, DateTime placedAt) { Id = id; Number = number; PlacedAt = placedAt; }
                    public int Id { get; }
                    public string Number { get; }
                    public DateTime PlacedAt { get; }
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>(e => { e.HasKey(o => o.Id); e.Property(o => o.Number); e.Property(o => o.PlacedAt); });
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new Order(1, "A-1", new DateTime(2026, 1, 2))); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Select(o => o.Number + "@" + o.PlacedAt.Day));
                public const string Expected = "A-1@2";
            }
            """),

        ["03_ConstructorCallsDomainMethod"] = new(
            """
            namespace Shop.Domain
            {
                public class Order
                {
                    private Order() { }
                    public Order(string number) { SetNumber(number); }
                    public int Id { get; private set; }
                    public string Number { get; private set; } = "";
                    private void SetNumber(string number)
                    {
                        if (string.IsNullOrWhiteSpace(number)) throw new ArgumentException("required", nameof(number));
                        Number = number;
                    }
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection); public DbSet<Order> Orders { get; set; } = null!; }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new Order("A-1")); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Select(o => o.Number));
                public const string Expected = "A-1";
            }
            """),

        ["04_ComputedPropertyUsesDomainMethod"] = new(
            """
            namespace Shop.Domain
            {
                public class Order
                {
                    public int Id { get; private set; }
                    public decimal Net { get; private set; }
                    public decimal Gross => ApplyTax(Net);
                    private static decimal ApplyTax(decimal value) => value * 1.2m;
                    public static Order Create(decimal net) => new() { Net = net };
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().Ignore(o => o.Gross);
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(Order.Create(10m)); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.AsEnumerable().Select(o => ((int)o.Gross).ToString()));
                public const string Expected = "12";
            }
            """),

        ["05_EncapsulatedCollection_BackingField_NoDbSetForChild"] = new(
            """
            namespace Shop.Domain
            {
                public class Order
                {
                    private readonly List<OrderLine> _lines = new();
                    public int Id { get; private set; }
                    public IReadOnlyCollection<OrderLine> Lines => _lines.AsReadOnly();
                    public void AddLine(string sku, int qty) => _lines.Add(new OrderLine(sku, qty));
                }
                public class OrderLine
                {
                    private OrderLine() { }
                    internal OrderLine(string sku, int quantity) { Sku = sku; Quantity = quantity; }
                    public int Id { get; private set; }
                    public string Sku { get; private set; } = "";
                    public int Quantity { get; private set; }
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b)
                    {
                        b.Entity<Order>().HasMany(o => o.Lines).WithOne().HasForeignKey("OrderId");
                        b.Entity<Order>().Navigation(o => o.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
                    }
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { var o = new Order(); o.AddLine("X", 2); o.AddLine("Y", 3); db.Add(o); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Include(o => o.Lines).AsEnumerable().SelectMany(o => o.Lines).OrderBy(l => l.Sku).Select(l => l.Sku + "x" + l.Quantity));
                public const string Expected = "Xx2,Yx3";
            }
            """),

        ["06_EncapsulatedCollection_ExplicitTableName"] = new(
            """
            namespace Shop.Domain
            {
                public class Order
                {
                    private readonly List<OrderLine> _lines = new();
                    public int Id { get; private set; }
                    public IReadOnlyCollection<OrderLine> Lines => _lines.AsReadOnly();
                    public void AddLine(string sku, int qty) => _lines.Add(new OrderLine(sku, qty));
                }
                public class OrderLine
                {
                    private OrderLine() { }
                    internal OrderLine(string sku, int quantity) { Sku = sku; Quantity = quantity; }
                    public int Id { get; private set; }
                    public string Sku { get; private set; } = "";
                    public int Quantity { get; private set; }
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b)
                    {
                        b.Entity<Order>().HasMany(o => o.Lines).WithOne().HasForeignKey("OrderId");
                        b.Entity<Order>().Navigation(o => o.Lines).HasField("_lines").UsePropertyAccessMode(PropertyAccessMode.Field);
                        b.Entity<OrderLine>().ToTable("OrderLines");
                    }
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { var o = new Order(); o.AddLine("X", 2); o.AddLine("Y", 3); db.Add(o); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Include(o => o.Lines).AsEnumerable().SelectMany(o => o.Lines).OrderBy(l => l.Sku).Select(l => l.Sku + "x" + l.Quantity));
                public const string Expected = "Xx2,Yx3";
            }
            """),

        ["07_StronglyTypedId_RecordStruct_InlineConversion"] = new(
            """
            namespace Shop.Domain
            {
                public readonly record struct OrderId(Guid Value) { public static OrderId New() => new(Guid.NewGuid()); }
                public class Order
                {
                    private Order() { }
                    public Order(OrderId id, string number) { Id = id; Number = number; }
                    public OrderId Id { get; private set; }
                    public string Number { get; private set; } = "";
                }
            }
            namespace Shop.Infrastructure
            {
                public class OrderConfiguration : IEntityTypeConfiguration<Order>
                {
                    public void Configure(EntityTypeBuilder<Order> b)
                    {
                        b.HasKey(o => o.Id);
                        b.Property(o => o.Id).HasConversion(id => id.Value, v => new OrderId(v));
                    }
                }
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.ApplyConfiguration(new OrderConfiguration());
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static readonly OrderId Id = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));
                public static void Seed(DbContext db) { db.Add(new Order(Id, "A-1")); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Where(o => o.Id == Id).Select(o => o.Number));
                public const string Expected = "A-1";
            }
            """),

        ["08_StronglyTypedId_RecordClass_ValueConverterClass"] = new(
            """
            namespace Shop.Domain
            {
                public sealed record CustomerId(Guid Value);
                public class Customer
                {
                    private Customer() { }
                    public Customer(CustomerId id, string name) { Id = id; Name = name; }
                    public CustomerId Id { get; private set; } = null!;
                    public string Name { get; private set; } = "";
                }
            }
            namespace Shop.Infrastructure
            {
                public sealed class CustomerIdConverter : ValueConverter<CustomerId, Guid> { public CustomerIdConverter() : base(id => id.Value, v => new CustomerId(v)) { } }
                public class CustomerConfiguration : IEntityTypeConfiguration<Customer>
                {
                    public void Configure(EntityTypeBuilder<Customer> b)
                    {
                        b.HasKey(c => c.Id);
                        b.Property(c => c.Id).HasConversion(new CustomerIdConverter());
                    }
                }
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Customer> Customers { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.ApplyConfiguration(new CustomerConfiguration());
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new Customer(new CustomerId(Guid.Parse("22222222-2222-2222-2222-222222222222")), "Ann")); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Customers.AsEnumerable().Select(c => c.Name + ":" + c.Id.Value.ToString()[..4]));
                public const string Expected = "Ann:2222";
            }
            """),

        ["09_ValueObject_OwnsOne_PrivateCtor_Equality"] = new(
            """
            namespace Shop.Domain
            {
                public sealed class Address
                {
                    private Address() { }
                    public Address(string street, string city) { Street = street; City = city; }
                    public string Street { get; private set; } = "";
                    public string City { get; private set; } = "";
                    public override bool Equals(object? obj) => obj is Address a && a.Street == Street && a.City == City;
                    public override int GetHashCode() => HashCode.Combine(Street, City);
                }
                public class Customer
                {
                    private Customer() { }
                    public Customer(string name, Address address) { Name = name; Address = address; }
                    public int Id { get; private set; }
                    public string Name { get; private set; } = "";
                    public Address Address { get; private set; } = null!;
                }
            }
            namespace Shop.Infrastructure
            {
                public class CustomerConfiguration : IEntityTypeConfiguration<Customer>
                {
                    public void Configure(EntityTypeBuilder<Customer> b) => b.OwnsOne(c => c.Address, a => { a.Property(x => x.City).HasColumnName("City"); });
                }
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Customer> Customers { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.ApplyConfiguration(new CustomerConfiguration());
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new Customer("Ann", new Address("Main 1", "Kyiv"))); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Customers.Select(c => c.Name + "@" + c.Address.City));
                public const string Expected = "Ann@Kyiv";
            }
            """),

        ["10_ValueObject_BaseClass_WithOperators"] = new(
            """
            namespace Shop.Domain
            {
                public abstract class ValueObject
                {
                    protected static bool EqualOperator(ValueObject? left, ValueObject? right)
                        => ReferenceEquals(left, null) ? ReferenceEquals(right, null) : left.Equals(right);
                    protected abstract IEnumerable<object> GetEqualityComponents();
                    public override bool Equals(object? obj) => obj is ValueObject other && GetType() == other.GetType() && GetEqualityComponents().SequenceEqual(other.GetEqualityComponents());
                    public override int GetHashCode() => GetEqualityComponents().Aggregate(17, (h, c) => h * 31 + c.GetHashCode());
                    public static bool operator ==(ValueObject? a, ValueObject? b) => EqualOperator(a, b);
                    public static bool operator !=(ValueObject? a, ValueObject? b) => !EqualOperator(a, b);
                }
                public sealed class Money : ValueObject
                {
                    private Money() { }
                    public Money(decimal amount, string currency) { Amount = amount; Currency = currency; }
                    public decimal Amount { get; private set; }
                    public string Currency { get; private set; } = "";
                    protected override IEnumerable<object> GetEqualityComponents() { yield return Amount; yield return Currency; }
                }
                public class Order
                {
                    private Order() { }
                    public Order(Money total) { Total = total; }
                    public int Id { get; private set; }
                    public Money Total { get; private set; } = null!;
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().OwnsOne(o => o.Total);
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new Order(new Money(5m, "UAH"))); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Select(o => o.Total.Currency));
                public const string Expected = "UAH";
            }
            """),

        ["11_ComplexProperty_RecordValueObject"] = new(
            """
            namespace Shop.Domain
            {
                public record Address(string Street, string City);
                public class Customer
                {
                    private Customer() { }
                    public Customer(string name, Address address) { Name = name; Address = address; }
                    public int Id { get; private set; }
                    public string Name { get; private set; } = "";
                    public Address Address { get; private set; } = null!;
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Customer> Customers { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Customer>().ComplexProperty(c => c.Address);
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new Customer("Ann", new Address("Main 1", "Kyiv"))); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Customers.Select(c => c.Name + "@" + c.Address.City));
                public const string Expected = "Ann@Kyiv";
            }
            """),

        ["12_GenericEntityBase_DomainEvents_AggregateRootMarker"] = new(
            """
            namespace Shop.Domain.SeedWork
            {
                public interface IDomainEvent { }
                public interface IAggregateRoot { }
                public abstract class Entity<TId> where TId : notnull
                {
                    private readonly List<IDomainEvent> _domainEvents = new();
                    public TId Id { get; protected set; } = default!;
                    public IReadOnlyCollection<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();
                    protected void AddDomainEvent(IDomainEvent e) => _domainEvents.Add(e);
                    public void ClearDomainEvents() => _domainEvents.Clear();
                }
            }
            namespace Shop.Domain
            {
                public sealed record OrderPlaced(string Number) : IDomainEvent;
                public class Order : Entity<int>, IAggregateRoot
                {
                    private Order() { }
                    public string Number { get; private set; } = "";
                    public static Order Place(string number) { var o = new Order { Number = number }; o.AddDomainEvent(new OrderPlaced(number)); return o; }
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().Ignore(o => o.DomainEvents);
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(Order.Place("A-1")); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Select(o => o.Id + ":" + o.Number));
                public const string Expected = "1:A-1";
            }
            """),

        ["13_ReferenceOtherAggregateById"] = new(
            """
            namespace Shop.Domain
            {
                public class Customer { private Customer() { } public Customer(string name) { Name = name; } public int Id { get; private set; } public string Name { get; private set; } = ""; }
                public class Order { private Order() { } public Order(int customerId) { CustomerId = customerId; } public int Id { get; private set; } public int CustomerId { get; private set; } }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Customer> Customers { get; set; } = null!;
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().HasOne<Customer>().WithMany().HasForeignKey(o => o.CustomerId);
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { var c = new Customer("Ann"); db.Add(c); db.SaveChanges(); db.Add(new Order(c.Id)); db.SaveChanges(); }
                public static string Read(DbContext db)
                {
                    var ctx = (ReadOnlyShopContext)db;
                    return string.Join(",", from o in ctx.Orders join c in ctx.Customers on o.CustomerId equals c.Id select c.Name);
                }
                public const string Expected = "Ann";
            }
            """),

        ["14_TphInheritance_DerivedTypesWithoutDbSet"] = new(
            """
            namespace Shop.Domain
            {
                public abstract class Payment { public int Id { get; private set; } public decimal Amount { get; protected set; } }
                public sealed class CardPayment : Payment { private CardPayment() { } public CardPayment(decimal amount, string last4) { Amount = amount; Last4 = last4; } public string Last4 { get; private set; } = ""; }
                public sealed class CashPayment : Payment { private CashPayment() { } public CashPayment(decimal amount) { Amount = amount; } }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Payment> Payments { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) =>
                        b.Entity<Payment>().HasDiscriminator<string>("Kind").HasValue<CardPayment>("card").HasValue<CashPayment>("cash");
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new CardPayment(10m, "4242")); db.Add(new CashPayment(5m)); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Payments.AsEnumerable().OrderBy(p => p.Amount).Select(p => p.GetType().Name));
                public const string Expected = "ReadOnlyCashPayment,ReadOnlyCardPayment";
            }
            """),

        ["15_SmartEnum_EnumerationClass_Conversion"] = new(
            """
            namespace Shop.Domain
            {
                public sealed class OrderStatus
                {
                    public static readonly OrderStatus Draft = new(1, nameof(Draft));
                    public static readonly OrderStatus Paid = new(2, nameof(Paid));
                    private OrderStatus(int value, string name) { Value = value; Name = name; }
                    public int Value { get; }
                    public string Name { get; }
                    public static OrderStatus FromValue(int value) => new[] { Draft, Paid }.Single(s => s.Value == value);
                }
                public class Order
                {
                    private Order() { }
                    public Order(OrderStatus status) { Status = status; }
                    public int Id { get; private set; }
                    public OrderStatus Status { get; private set; } = null!;
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) =>
                        b.Entity<Order>().Property(o => o.Status).HasConversion(s => s.Value, v => OrderStatus.FromValue(v));
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new Order(OrderStatus.Paid)); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.AsEnumerable().Select(o => o.Status.Name));
                public const string Expected = "Paid";
            }
            """),

        ["16_ApplyConfigurationsFromAssembly"] = new(
            """
            namespace Shop.Domain
            {
                public class Order { private Order() { } public Order(string n) { Number = n; } public int Id { get; private set; } public string Number { get; private set; } = ""; }
            }
            namespace Shop.Infrastructure
            {
                public class OrderConfiguration : IEntityTypeConfiguration<Order>
                {
                    public void Configure(EntityTypeBuilder<Order> b) { b.ToTable("orders"); b.Property(o => o.Number).HasColumnName("order_number").HasMaxLength(20); }
                }
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.ApplyConfigurationsFromAssembly(typeof(ShopContext).Assembly);
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new Order("A-1")); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Select(o => o.Number));
                public const string Expected = "A-1";
            }
            """),

        ["17_DomainInSeparateAssembly_CleanArchitecture"] = new(
            """
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection); public DbSet<Order> Orders { get; set; } = null!; }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new Order("A-1")); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Select(o => o.Number));
                public const string Expected = "A-1";
            }
            """,
            SeparateDomainAssembly: """
            namespace Shop.Domain
            {
                public class Order { private Order() { } public Order(string n) { Number = n; } public int Id { get; private set; } public string Number { get; private set; } = ""; }
            }
            """),

        ["18_ChildEntity_InternalSetters_ParentBackReference"] = new(
            """
            namespace Shop.Domain
            {
                public class Order
                {
                    private readonly List<OrderLine> _lines = new();
                    public int Id { get; private set; }
                    public IReadOnlyCollection<OrderLine> Lines => _lines;
                    public OrderLine AddLine(string sku) { var l = new OrderLine(this, sku); _lines.Add(l); return l; }
                }
                public class OrderLine
                {
                    private OrderLine() { }
                    internal OrderLine(Order order, string sku) { Order = order; Sku = sku; }
                    public int Id { get; private set; }
                    public Order Order { get; private set; } = null!;
                    public string Sku { get; internal set; } = "";
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    public DbSet<OrderLine> OrderLines { get; set; } = null!;
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { var o = new Order(); o.AddLine("X"); db.Add(o); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).OrderLines.Include(l => l.Order).AsEnumerable().Select(l => l.Sku + "->" + l.Order.Id));
                public const string Expected = "X->1";
            }
            """),

        ["20_DbContext_ClassicConstructorWithOptions"] = new(
            """
            namespace Shop.Domain
            {
                public class Order { public int Id { get; set; } public string Number { get; set; } = ""; }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    public ShopContext(DbContextOptions<ShopContext> options) : base(options) { }
                    public DbSet<Order> Orders { get; set; } = null!;
                }
            }
            """,
            """
            public static class Probe
            {
                public static DbContext Original(SqliteConnection c) => new ShopContext(new DbContextOptionsBuilder<ShopContext>().UseSqlite(c).Options);
                public static DbContext ReadOnly(SqliteConnection c) => new ReadOnlyShopContext(new DbContextOptionsBuilder<ReadOnlyShopContext>().UseSqlite(c).Options);
                public static void Seed(DbContext db) { db.Add(new Order { Number = "A-1" }); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Select(o => o.Number));
                public const string Expected = "A-1";
            }
            """),

        ["21_NamespaceScopedUsings_InConfiguration"] = new(
            """
            namespace Shop.Model
            {
                public readonly record struct OrderId(Guid Value);
                public class Order { public OrderId Id { get; set; } public string Number { get; set; } = ""; }
            }
            namespace Shop.Infrastructure.Configurations
            {
                using Shop.Model;
                public class OrderConfiguration : IEntityTypeConfiguration<Order>
                {
                    public void Configure(EntityTypeBuilder<Order> b) => b.Property(o => o.Id).HasConversion(id => id.Value, v => new OrderId(v));
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Shop.Model.Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.ApplyConfiguration(new Shop.Infrastructure.Configurations.OrderConfiguration());
                }
            }
            """,
            $$"""
            namespace ProbeNs { }
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new Shop.Model.Order { Id = new Shop.Model.OrderId(Guid.NewGuid()), Number = "A-1" }); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Select(o => o.Number));
                public const string Expected = "A-1";
            }
            """),

        ["22_EncapsulatedCollection_IReadOnlyList_ConventionTableName"] = new(
            """
            namespace Shop.Domain
            {
                public class Order
                {
                    private readonly List<OrderLine> _lines = new();
                    public int Id { get; private set; }
                    public IReadOnlyList<OrderLine> Lines => _lines.AsReadOnly();
                    public void AddLine(string sku, int qty) => _lines.Add(new OrderLine { Sku = sku, Quantity = qty });
                }
                public class OrderLine
                {
                    public int Id { get; private set; }
                    public string Sku { get; internal set; } = "";
                    public int Quantity { get; internal set; }
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b)
                    {
                        b.Entity<Order>().HasMany(o => o.Lines).WithOne().HasForeignKey("OrderId");
                        b.Entity<Order>().Navigation(o => o.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
                    }
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { var o = new Order(); o.AddLine("X", 2); o.AddLine("Y", 3); db.Add(o); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Include(o => o.Lines).AsEnumerable().SelectMany(o => o.Lines).OrderBy(l => l.Sku).Select(l => l.Sku + "x" + l.Quantity));
                public const string Expected = "Xx2,Yx3";
            }
            """),

        ["23_EncapsulatedCollection_IReadOnlyList_ExplicitTableName"] = new(
            """
            namespace Shop.Domain
            {
                public class Order
                {
                    private readonly List<OrderLine> _lines = new();
                    public int Id { get; private set; }
                    public IReadOnlyList<OrderLine> Lines => _lines.AsReadOnly();
                    public void AddLine(string sku, int qty) => _lines.Add(new OrderLine { Sku = sku, Quantity = qty });
                }
                public class OrderLine
                {
                    public int Id { get; private set; }
                    public string Sku { get; internal set; } = "";
                    public int Quantity { get; internal set; }
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b)
                    {
                        b.Entity<Order>().HasMany(o => o.Lines).WithOne().HasForeignKey("OrderId");
                        b.Entity<Order>().Navigation(o => o.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
                        b.Entity<OrderLine>().ToTable("OrderLines");
                    }
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { var o = new Order(); o.AddLine("X", 2); o.AddLine("Y", 3); db.Add(o); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Include(o => o.Lines).AsEnumerable().SelectMany(o => o.Lines).OrderBy(l => l.Sku).Select(l => l.Sku + "x" + l.Quantity));
                public const string Expected = "Xx2,Yx3";
            }
            """),

        ["24_ValueObject_OwnsOne_NoEntityCtor"] = new(
            """
            namespace Shop.Domain
            {
                public sealed class Address
                {
                    private Address() { }
                    public Address(string street, string city) { Street = street; City = city; }
                    public string Street { get; private set; } = "";
                    public string City { get; private set; } = "";
                }
                public class Customer
                {
                    public int Id { get; private set; }
                    public string Name { get; private set; } = "";
                    public Address Address { get; private set; } = null!;
                    public static Customer Create(string name, Address address) => new() { Name = name, Address = address };
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Customer> Customers { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Customer>().OwnsOne(c => c.Address);
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(Customer.Create("Ann", new Address("Main 1", "Kyiv"))); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Customers.Select(c => c.Name + "@" + c.Address.City));
                public const string Expected = "Ann@Kyiv";
            }
            """),

        ["25_ComplexProperty_NoEntityCtor"] = new(
            """
            namespace Shop.Domain
            {
                public record Address(string Street, string City);
                public class Customer
                {
                    public int Id { get; private set; }
                    public string Name { get; private set; } = "";
                    public Address Address { get; private set; } = null!;
                    public static Customer Create(string name, Address address) => new() { Name = name, Address = address };
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Customer> Customers { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Customer>().ComplexProperty(c => c.Address);
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(Customer.Create("Ann", new Address("Main 1", "Kyiv"))); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Customers.Select(c => c.Name + "@" + c.Address.City));
                public const string Expected = "Ann@Kyiv";
            }
            """),

        ["26_StronglyTypedId_RecordClass_NoEntityCtor_ConverterClass"] = new(
            """
            namespace Shop.Domain
            {
                public sealed record CustomerId(Guid Value);
                public class Customer
                {
                    public CustomerId Id { get; private set; } = null!;
                    public string Name { get; private set; } = "";
                    public static Customer Create(CustomerId id, string name) => new() { Id = id, Name = name };
                }
            }
            namespace Shop.Infrastructure
            {
                public sealed class CustomerIdConverter : ValueConverter<CustomerId, Guid> { public CustomerIdConverter() : base(id => id.Value, v => new CustomerId(v)) { } }
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Customer> Customers { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Customer>(e => { e.HasKey(c => c.Id); e.Property(c => c.Id).HasConversion(new CustomerIdConverter()); });
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(Customer.Create(new CustomerId(Guid.Parse("22222222-2222-2222-2222-222222222222")), "Ann")); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Customers.AsEnumerable().Select(c => c.Name + ":" + c.Id.Value.ToString()[..4]));
                public const string Expected = "Ann:2222";
            }
            """),

        ["27_TwoConfigurationsForOneEntity"] = new(
            """
            namespace Shop.Domain
            {
                public class Order { private Order() { } public Order(string n) { Number = n; } public int Id { get; private set; } public string Number { get; private set; } = ""; }
            }
            namespace Shop.Infrastructure
            {
                public class OrderTableConfiguration : IEntityTypeConfiguration<Order>
                {
                    public void Configure(EntityTypeBuilder<Order> b) => b.ToTable("orders");
                }
                public class OrderColumnsConfiguration : IEntityTypeConfiguration<Order>
                {
                    public void Configure(EntityTypeBuilder<Order> b) => b.Property(o => o.Number).HasColumnName("order_number").HasMaxLength(20);
                }
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b)
                    {
                        b.ApplyConfiguration(new OrderTableConfiguration());
                        b.ApplyConfiguration(new OrderColumnsConfiguration());
                    }
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new Order("A-1")); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.Select(o => o.Number));
                public const string Expected = "A-1";
            }
            """),

        ["28_ExternalDomain_AggregateWithLinesAndValueObject"] = new(
            """
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b)
                    {
                        b.Entity<Order>(e =>
                        {
                            e.OwnsOne(o => o.ShipTo);
                            e.Ignore(o => o.Gross);
                            e.HasMany(o => o.Lines).WithOne().HasForeignKey("OrderId");
                            e.Navigation(o => o.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);
                        });
                        b.Entity<OrderLine>().ToTable("OrderLines");
                    }
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db)
                {
                    var o = new Order("A-1", new Address("Main 1", "Kyiv"));
                    o.AddLine("X", 2, 10m); o.AddLine("Y", 1, 5m);
                    db.Add(o); db.SaveChanges();
                }
                public static string Read(DbContext db)
                {
                    var o = ((ReadOnlyShopContext)db).Orders.Include(x => x.Lines).Single();
                    return $"{o.Number}|{o.ShipTo.City}|{o.Net:0}|" + string.Join(",", o.Lines.OrderBy(l => l.Sku).Select(l => l.Sku + "x" + l.Quantity));
                }
                public const string Expected = "A-1|Kyiv|25|Xx2,Yx1";
            }
            """,
            SeparateDomainAssembly: """
            namespace Shop.Domain
            {
                public sealed class Address
                {
                    private Address() { }
                    public Address(string street, string city) { Street = street; City = city; }
                    public string Street { get; private set; } = "";
                    public string City { get; private set; } = "";
                }
                public class OrderLine
                {
                    private OrderLine() { }
                    internal OrderLine(string sku, int quantity, decimal price) { Sku = sku; Quantity = quantity; Price = price; }
                    public int Id { get; private set; }
                    public string Sku { get; private set; } = "";
                    public int Quantity { get; private set; }
                    public decimal Price { get; private set; }
                }
                public class Order
                {
                    private readonly List<OrderLine> _lines = new();
                    private Order() { }
                    public Order(string number, Address shipTo) { Number = number; ShipTo = shipTo; }
                    public int Id { get; private set; }
                    public string Number { get; private set; } = "";
                    public Address ShipTo { get; private set; } = null!;
                    public decimal Net { get; private set; }
                    public decimal Gross => Net * 1.2m;
                    public IReadOnlyCollection<OrderLine> Lines => _lines.AsReadOnly();
                    public void AddLine(string sku, int quantity, decimal price) { _lines.Add(new OrderLine(sku, quantity, price)); Net += quantity * price; }
                }
            }
            """),

        ["29_ExternalDomain_ConvertedIdAndSmartEnum"] = new(
            """
            namespace Shop.Infrastructure
            {
                public sealed class CustomerIdConverter : ValueConverter<CustomerId, Guid> { public CustomerIdConverter() : base(id => id.Value, v => new CustomerId(v)) { } }
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Customer> Customers { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Customer>(e =>
                    {
                        e.HasKey(c => c.Id);
                        e.Property(c => c.Id).HasConversion(new CustomerIdConverter());
                        e.Property(c => c.Status).HasConversion(s => s.Value, v => CustomerStatus.FromValue(v));
                    });
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new Customer(new CustomerId(Guid.Parse("33333333-3333-3333-3333-333333333333")), "Ann", CustomerStatus.Gold)); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Customers.AsEnumerable().Select(c => c.Name + ":" + c.Id.Value.ToString()[..4] + ":" + c.Status.Name));
                public const string Expected = "Ann:3333:Gold";
            }
            """,
            SeparateDomainAssembly: """
            namespace Shop.Domain
            {
                public sealed record CustomerId(Guid Value);
                public sealed class CustomerStatus
                {
                    public static readonly CustomerStatus Regular = new(1, nameof(Regular));
                    public static readonly CustomerStatus Gold = new(2, nameof(Gold));
                    private CustomerStatus(int value, string name) { Value = value; Name = name; }
                    public int Value { get; }
                    public string Name { get; }
                    public static CustomerStatus FromValue(int value) => new[] { Regular, Gold }.Single(s => s.Value == value);
                }
                public class Customer
                {
                    private Customer() { }
                    public Customer(CustomerId id, string name, CustomerStatus status) { Id = id; Name = name; Status = status; }
                    public CustomerId Id { get; private set; } = null!;
                    public string Name { get; private set; } = "";
                    public CustomerStatus Status { get; private set; } = null!;
                }
            }
            """),

        ["30_ExternalDomain_GenericEntityBase"] = new(
            """
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().Ignore(o => o.DomainEvents);
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(Order.Place("A-1")); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.AsEnumerable().Select(o => o.Id + ":" + o.Number));
                public const string Expected = "1:A-1";
            }
            """,
            SeparateDomainAssembly: """
            namespace Shop.Domain
            {
                public interface IDomainEvent { }
                public abstract class Entity<TId> where TId : notnull
                {
                    private readonly List<IDomainEvent> _domainEvents = new();
                    public TId Id { get; protected set; } = default!;
                    public IReadOnlyCollection<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();
                    protected void AddDomainEvent(IDomainEvent e) => _domainEvents.Add(e);
                }
                public sealed record OrderPlaced(string Number) : IDomainEvent;
                public class Order : Entity<int>
                {
                    private Order() { }
                    public string Number { get; private set; } = "";
                    public static Order Place(string number) { var o = new Order { Number = number }; o.AddDomainEvent(new OrderPlaced(number)); return o; }
                }
            }
            """),

        ["31_Tph_ConventionDiscriminators_EntityOnlyInFluentApi"] = new(
            """
            namespace Shop.Domain
            {
                public abstract class Payment { public int Id { get; private set; } public decimal Amount { get; protected set; } }
                public sealed class CardPayment : Payment { private CardPayment() { } public CardPayment(decimal amount, string last4) { Amount = amount; Last4 = last4; } public string Last4 { get; private set; } = ""; }
                public sealed class CashPayment : Payment { private CashPayment() { } public CashPayment(decimal amount) { Amount = amount; } }
            }
            namespace Shop.Infrastructure
            {
                public sealed class CashPaymentConfiguration : IEntityTypeConfiguration<CashPayment>
                {
                    public void Configure(EntityTypeBuilder<CashPayment> builder) => builder.HasBaseType<Payment>();
                }
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Payment> Payments { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b)
                    {
                        b.Entity<CardPayment>();
                        b.ApplyConfiguration(new CashPaymentConfiguration());
                    }
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new CardPayment(10m, "4242")); db.Add(new CashPayment(5m)); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Payments.AsEnumerable().OrderBy(p => p.Amount).Select(p => p.GetType().Name));
                public const string Expected = "ReadOnlyCashPayment,ReadOnlyCardPayment";
            }
            """),

        ["32_ShadowForeignKey_ReferenceWithoutNavigation"] = new(
            """
            namespace Shop.Domain
            {
                public class Customer { private Customer() { } public Customer(string name) { Name = name; } public int Id { get; private set; } public string Name { get; private set; } = ""; }
                public class Order { private Order() { } public Order(string number) { Number = number; } public int Id { get; private set; } public string Number { get; private set; } = ""; }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Customer> Customers { get; set; } = null!;
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().HasOne<Customer>().WithMany().IsRequired();
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db)
                {
                    var c = new Customer("Ann"); db.Add(c); db.SaveChanges();
                    var o = new Order("A-1"); db.Add(o); db.Entry(o).Property("CustomerId").CurrentValue = c.Id; db.SaveChanges();
                }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.AsEnumerable().Select(o => o.Number));
                public const string Expected = "A-1";
            }
            """),

        ["33_ManyToMany_ImplicitJoinTable"] = new(
            """
            namespace Shop.Domain
            {
                public class Post
                {
                    private readonly List<Tag> _tags = new();
                    private Post() { }
                    public Post(string title) { Title = title; }
                    public int Id { get; private set; }
                    public string Title { get; private set; } = "";
                    public IReadOnlyCollection<Tag> Tags => _tags;
                    public void Tag(Tag tag) => _tags.Add(tag);
                }
                public class Tag
                {
                    private Tag() { }
                    public Tag(string name) { Name = name; }
                    public int Id { get; private set; }
                    public string Name { get; private set; } = "";
                    public List<Post> Posts { get; private set; } = new();
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Post> Posts { get; set; } = null!;
                    public DbSet<Tag> Tags { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Post>().HasMany(p => p.Tags).WithMany(t => t.Posts);
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { var p = new Post("Hello"); p.Tag(new Tag("ddd")); p.Tag(new Tag("ef")); db.Add(p); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Posts.Include(p => p.Tags).AsEnumerable().SelectMany(p => p.Tags.Select(t => p.Title + ":" + t.Name)).OrderBy(x => x));
                public const string Expected = "Hello:ddd,Hello:ef";
            }
            """),

        ["34_OwnsMany_ConventionTable_UserConfigureConventions"] = new(
            """
            namespace Shop.Domain
            {
                public sealed class OrderLine
                {
                    private OrderLine() { }
                    public OrderLine(string sku, decimal price) { Sku = sku; Price = price; }
                    public string Sku { get; private set; } = "";
                    public decimal Price { get; private set; }
                }
                public class Order
                {
                    private readonly List<OrderLine> _lines = new();
                    private Order() { }
                    public Order(string number) { Number = number; }
                    public int Id { get; private set; }
                    public string Number { get; private set; } = "";
                    public IReadOnlyCollection<OrderLine> Lines => _lines;
                    public void AddLine(string sku, decimal price) => _lines.Add(new OrderLine(sku, price));
                }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
                        configurationBuilder.Properties<decimal>().HavePrecision(18, 2);
                    protected override void OnModelCreating(ModelBuilder b) => b.Entity<Order>().OwnsMany(o => o.Lines, l => { l.Property<int>("Id"); l.HasKey("Id"); });
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { var o = new Order("A-1"); o.AddLine("X", 1.5m); o.AddLine("Y", 2m); db.Add(o); db.SaveChanges(); }
                public static string Read(DbContext db) => string.Join(",", ((ReadOnlyShopContext)db).Orders.AsEnumerable().SelectMany(o => o.Lines).OrderBy(l => l.Sku).Select(l => l.Sku + "=" + l.Price));
                public const string Expected = "X=1.5,Y=2.0";
            }
            """),

        ["35_Tph_SiblingColumnClash_ChildWithoutDbSet"] = new(
            """
            namespace Shop.Domain
            {
                public abstract class Document { public int Id { get; private set; } public string Title { get; protected set; } = ""; }
                public sealed class Invoice : Document { private Invoice() { } public Invoice(string title, decimal code) { Title = title; Code = code; } public decimal Code { get; private set; } }
                public sealed class Receipt : Document { private Receipt() { } public Receipt(string title, string code) { Title = title; Code = code; } public string Code { get; private set; } = ""; }
                public class Attachment { private Attachment() { } public Attachment(string name) { Name = name; } public int Id { get; private set; } public string Name { get; private set; } = ""; }
            }
            namespace Shop.Infrastructure
            {
                public class ShopContext : DbContext
                {
                    protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Document> Documents { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b)
                    {
                        b.Entity<Invoice>().Property(i => i.Code).HasColumnType("TEXT");
                        b.Entity<Receipt>().Property(r => r.Code).HasMaxLength(10);
                        b.Entity<Document>().HasMany<Attachment>().WithOne();
                    }
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db) { db.Add(new Invoice("I", 1.5m)); db.Add(new Receipt("R", "r-1")); db.Add(new Attachment("a.pdf")); db.SaveChanges(); }
                public static string Read(DbContext db)
                {
                    var ro = (ReadOnlyShopContext)db;
                    var docs = ro.Documents.AsEnumerable().OrderBy(d => d.Title).Select(d => d switch { ReadOnlyInvoice i => "I" + i.Code, ReadOnlyReceipt r => "R" + r.Code, _ => "?" });
                    return string.Join(",", docs) + "|" + string.Join(",", ro.Set<ReadOnlyAttachment>().Select(a => a.Name));
                }
                public const string Expected = "I1.5,Rr-1|a.pdf";
            }
            """),

        ["19_RealisticAggregate_eShopStyle"] = new(
            """
            namespace Shop.Domain.SeedWork
            {
                public interface IDomainEvent { }
                public interface IAggregateRoot { }
                public abstract class Entity
                {
                    private readonly List<IDomainEvent> _domainEvents = new();
                    public int Id { get; protected set; }
                    public IReadOnlyCollection<IDomainEvent> DomainEvents => _domainEvents.AsReadOnly();
                    public void AddDomainEvent(IDomainEvent e) => _domainEvents.Add(e);
                    public bool IsTransient() => Id == default;
                }
                public abstract class ValueObject
                {
                    protected abstract IEnumerable<object> GetEqualityComponents();
                    public override bool Equals(object? obj) => obj is ValueObject o && GetType() == o.GetType() && GetEqualityComponents().SequenceEqual(o.GetEqualityComponents());
                    public override int GetHashCode() => GetEqualityComponents().Aggregate(17, (h, c) => h * 31 + c.GetHashCode());
                }
            }
            namespace Shop.Domain.Orders
            {
                public enum OrderStatus { Submitted, Paid, Shipped }
                public sealed record OrderStarted(int BuyerId) : IDomainEvent;
                public sealed class Address : ValueObject
                {
                    private Address() { }
                    public Address(string street, string city, string zip) { Street = street; City = city; ZipCode = zip; }
                    public string Street { get; private set; } = "";
                    public string City { get; private set; } = "";
                    public string ZipCode { get; private set; } = "";
                    protected override IEnumerable<object> GetEqualityComponents() { yield return Street; yield return City; yield return ZipCode; }
                }
                public class OrderItem : Entity
                {
                    private OrderItem() { }
                    public OrderItem(int productId, string productName, decimal unitPrice, int units)
                    {
                        if (units <= 0) throw new ArgumentOutOfRangeException(nameof(units));
                        ProductId = productId; ProductName = productName; UnitPrice = unitPrice; Units = units;
                    }
                    public int ProductId { get; private set; }
                    public string ProductName { get; private set; } = "";
                    public decimal UnitPrice { get; private set; }
                    public int Units { get; private set; }
                    public void AddUnits(int units) => Units += units;
                }
                public class Order : Entity, IAggregateRoot
                {
                    private readonly List<OrderItem> _orderItems = new();
                    private Order() { }
                    public Order(int buyerId, Address address)
                    {
                        BuyerId = buyerId; Address = address; Status = OrderStatus.Submitted; OrderDate = new DateTime(2026, 1, 1);
                        AddDomainEvent(new OrderStarted(buyerId));
                    }
                    public DateTime OrderDate { get; private set; }
                    public int BuyerId { get; private set; }
                    public OrderStatus Status { get; private set; }
                    public Address Address { get; private set; } = null!;
                    public IReadOnlyCollection<OrderItem> OrderItems => _orderItems.AsReadOnly();
                    public void AddOrderItem(int productId, string name, decimal price, int units)
                    {
                        var existing = _orderItems.SingleOrDefault(i => i.ProductId == productId);
                        if (existing != null) existing.AddUnits(units); else _orderItems.Add(new OrderItem(productId, name, price, units));
                    }
                    public decimal GetTotal() => _orderItems.Sum(i => i.Units * i.UnitPrice);
                }
                public class Buyer : Entity, IAggregateRoot
                {
                    private Buyer() { }
                    public Buyer(string identity, string name) { IdentityGuid = identity; Name = name; }
                    public string IdentityGuid { get; private set; } = "";
                    public string Name { get; private set; } = "";
                }
            }
            namespace Shop.Infrastructure
            {
                public class OrderEntityTypeConfiguration : IEntityTypeConfiguration<Order>
                {
                    public void Configure(EntityTypeBuilder<Order> b)
                    {
                        b.ToTable("orders");
                        b.Ignore(o => o.DomainEvents);
                        b.OwnsOne(o => o.Address);
                        b.Property(o => o.Status).HasConversion<string>().HasMaxLength(30);
                        b.HasOne<Buyer>().WithMany().HasForeignKey(o => o.BuyerId);
                        b.HasMany(o => o.OrderItems).WithOne().HasForeignKey("OrderId");
                        b.Navigation(o => o.OrderItems).UsePropertyAccessMode(PropertyAccessMode.Field);
                    }
                }
                public class OrderItemEntityTypeConfiguration : IEntityTypeConfiguration<OrderItem>
                {
                    public void Configure(EntityTypeBuilder<OrderItem> b) { b.ToTable("orderItems"); b.Ignore(i => i.DomainEvents); }
                }
                public class BuyerEntityTypeConfiguration : IEntityTypeConfiguration<Buyer>
                {
                    public void Configure(EntityTypeBuilder<Buyer> b) { b.ToTable("buyers"); b.Ignore(x => x.DomainEvents); b.HasIndex(x => x.IdentityGuid).IsUnique(); }
                }
                public class ShopContext : DbContext
                { protected override void OnConfiguring(DbContextOptionsBuilder ob) => ob.UseSqlite(Db.Connection);
                    public DbSet<Order> Orders { get; set; } = null!;
                    public DbSet<Buyer> Buyers { get; set; } = null!;
                    protected override void OnModelCreating(ModelBuilder b)
                    {
                        b.ApplyConfiguration(new OrderEntityTypeConfiguration());
                        b.ApplyConfiguration(new OrderItemEntityTypeConfiguration());
                        b.ApplyConfiguration(new BuyerEntityTypeConfiguration());
                    }
                }
            }
            """,
            $$"""
            public static class Probe
            {
            {{StdProbeFactories}}
                public static void Seed(DbContext db)
                {
                    var buyer = new Buyer("b-1", "Ann"); db.Add(buyer); db.SaveChanges();
                    var o = new Order(buyer.Id, new Address("Main 1", "Kyiv", "01001"));
                    o.AddOrderItem(1, "Mug", 10m, 1); o.AddOrderItem(1, "Mug", 10m, 2); o.AddOrderItem(2, "Tee", 20m, 1);
                    db.Add(o); db.SaveChanges();
                }
                public static string Read(DbContext db)
                {
                    var ctx = (ReadOnlyShopContext)db;
                    var o = ctx.Orders.Include(x => x.OrderItems).Single();
                    var buyer = ctx.Buyers.Single(b => b.Id == o.BuyerId);
                    return $"{buyer.Name}|{o.Status}|{o.Address.City}|{o.OrderItems.Count}|{(int)o.OrderItems.Sum(i => i.Units * i.UnitPrice)}";
                }
                public const string Expected = "Ann|Submitted|Kyiv|2|50";
            }
            """),
    };
}
