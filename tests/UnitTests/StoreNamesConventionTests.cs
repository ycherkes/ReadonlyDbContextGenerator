using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace UnitTests
{
    public abstract class StoreShape
    {
        public int Id { get; set; }
    }

    public sealed class StoreCircle : StoreShape
    {
        public double Radius { get; set; }
    }

    public sealed class StoreSquare : StoreShape
    {
        public double Side { get; set; }
    }

    public sealed class StoreLabel
    {
        public int Id { get; set; }
        public string Text { get; set; } = "";
    }

    public sealed class StoreNote
    {
        public int Id { get; set; }
        public string Text { get; set; } = "";
    }

    public sealed class StoreAddress
    {
        public string Street { get; set; } = "";
    }

    /// <summary>Navigations whose names look like readonly type names: names derived from them are the same in both models.</summary>
    public sealed class StoreCustomer
    {
        public int Id { get; set; }
        public StoreAddress ReadOnlyStoreAddress { get; set; } = new();
        public StoreLabel? ReadOnlyStoreLabel { get; set; }
    }

    public sealed class StoreSeat
    {
        public int Row { get; set; }
    }

    /// <summary>An owner on an explicitly named table that looks like a readonly type name, with a type in its table.</summary>
    public sealed class StoreTicket
    {
        public int Id { get; set; }
        public StoreSeat Seat { get; set; } = new();
    }

    public sealed class StoreSize
    {
        public int Width { get; set; }
    }

    /// <summary>An owner whose key column is named explicitly like a readonly type name; its owned type shares that column.</summary>
    public sealed class StoreParcel
    {
        public int Id { get; set; }
        public StoreSize Size { get; set; } = new();
    }

    /// <summary>A many-to-many join named explicitly after the readonly types: the name is kept.</summary>
    public sealed class StoreArticle
    {
        public int Id { get; set; }
        public List<StoreTopic> Topics { get; set; } = new();
    }

    public sealed class StoreTopic
    {
        public int Id { get; set; }
        public List<StoreArticle> Articles { get; set; } = new();
    }

    public sealed class StoreBook
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
    }

    /// <summary>A key whose name looks like a readonly type name, and one that starts with the type name.</summary>
    public sealed class StoreAccount
    {
        public int ReadOnlyStoreAccountId { get; set; }
    }

    public sealed class StoreVendor
    {
        public int StoreVendorId { get; set; }
    }

    /// <summary>A CLR property of another type takes the foreign key's name, so EF Core numbers the shadow key.</summary>
    public sealed class StoreRefund
    {
        public int Id { get; set; }
        public StoreAccount? Account { get; set; }
        public string AccountReadOnlyStoreAccountId { get; set; } = "";
    }

    /// <summary>A CLR property takes the name of the original shadow foreign key only, so only the original key is numbered.</summary>
    public sealed class StoreGift
    {
        public int Id { get; set; }
        public string StoreBookId { get; set; } = "";
    }

    /// <summary>A method named like the shadow foreign key does not take its name: EF Core checks properties and fields only.</summary>
    public sealed class StoreReview
    {
        public int Id { get; set; }
        public int Score => StoreBookId();
        public int StoreBookId() => 5;
    }

    /// <summary>Principals named X and ReadOnlyX: the readonly shadow key of X has the original name of the key of ReadOnlyX.</summary>
    public sealed class StoreClerk
    {
        public int Id { get; set; }
    }

    public sealed class ReadOnlyStoreClerk
    {
        public int Id { get; set; }
    }

    public sealed class StoreShift
    {
        public int Id { get; set; }
    }

    /// <summary>TPT siblings with a navigation of one name: each table has its own ClientId.</summary>
    public sealed class StoreClient
    {
        public int Id { get; set; }
    }

    public abstract class StoreIssue
    {
        public int Id { get; set; }
    }

    public sealed class StoreBugIssue : StoreIssue
    {
        public StoreClient? Client { get; set; }
    }

    public sealed class StoreFeatureIssue : StoreIssue
    {
        public StoreClient? Client { get; set; }
    }

    /// <summary>A unidirectional many-to-many: the implicit join's key to the course is an indexer property named after the type.</summary>
    public sealed class StoreBadge
    {
        public int Id { get; set; }
    }

    public sealed class StoreCourse
    {
        public int Id { get; set; }
        public List<StoreBadge> Badges { get; set; } = new();
    }

    /// <summary>A property mapped to the column the shadow key would get: EF Core numbers the key's column.</summary>
    public sealed class StoreBill
    {
        public int Id { get; set; }
        public int? LegacyBookId { get; set; }
    }

    /// <summary>A dependent of the shared entity named "ReadOnlyStoreBook": its key keeps the shared entity's name.</summary>
    public sealed class StoreLoan
    {
        public int Id { get; set; }
    }

    /// <summary>Two relationships to one principal without navigations on the dependent: two numbered shadow keys.</summary>
    public sealed class StoreLetter
    {
        public int Id { get; set; }
    }

    public sealed class StoreAuthor
    {
        public int Id { get; set; }
        public List<StoreLetter> Sent { get; set; } = new();
        public List<StoreLetter> Received { get; set; } = new();
    }

    /// <summary>Eleven such relationships: the keys numbered 2 to 10 keep their relationships (Id10 sorts before Id2).</summary>
    public sealed class StoreMemoNote
    {
        public int Id { get; set; }
    }

    public sealed class StoreEditor
    {
        public int Id { get; set; }
        public List<StoreMemoNote> Box0 { get; set; } = new();
        public List<StoreMemoNote> Box1 { get; set; } = new();
        public List<StoreMemoNote> Box2 { get; set; } = new();
        public List<StoreMemoNote> Box3 { get; set; } = new();
        public List<StoreMemoNote> Box4 { get; set; } = new();
        public List<StoreMemoNote> Box5 { get; set; } = new();
        public List<StoreMemoNote> Box6 { get; set; } = new();
        public List<StoreMemoNote> Box7 { get; set; } = new();
        public List<StoreMemoNote> Box8 { get; set; } = new();
        public List<StoreMemoNote> Box9 { get; set; } = new();
        public List<StoreMemoNote> Box10 { get; set; } = new();
    }

    /// <summary>A TPH hierarchy without a DbSet whose siblings have incompatible columns of one name.</summary>
    public abstract class StoreDocument
    {
        public int Id { get; set; }
    }

    public sealed class StoreMemo : StoreDocument
    {
        public int Code { get; set; }
    }

    public sealed class StoreReceipt : StoreDocument
    {
        public string Code { get; set; } = "";
    }

    /// <summary>A DbSet of one entity named like the readonly name of another entity, which has no DbSet.</summary>
    public sealed class StoreAudit
    {
        public int Id { get; set; }
    }

    public sealed class StorePage
    {
        public int Id { get; set; }
    }

    public sealed class StoreInvoice
    {
        public int Id { get; set; }
        public StoreAccount? Account { get; set; }
    }

    /// <summary>
    /// Store names that EF Core derives from type names (no DbSet for <see cref="StoreLabel"/>, default
    /// discriminators, a shadow foreign key without navigation) next to names configured explicitly with values that
    /// look like readonly type names, which must be kept.
    /// </summary>
    public sealed class StoreNamesDbContext(DbContextOptions<StoreNamesDbContext> options) : DbContext(options)
    {
        public DbSet<StoreShape> Shapes { get; set; } = null!;
        public DbSet<StoreAudit> ReadOnlyStorePage { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<StoreCircle>();
            modelBuilder.Entity<StoreSquare>();
            modelBuilder.Entity<StoreLabel>().HasOne<StoreShape>().WithMany();
            modelBuilder.Entity<StoreCustomer>().OwnsOne(c => c.ReadOnlyStoreAddress);
            modelBuilder.Entity<StoreBook>().ToTable("Books", t => t.Property(b => b.Title).HasColumnName("ReadOnlyStoreBookTitle"));
            modelBuilder.Entity<StoreAccount>().HasKey(a => a.ReadOnlyStoreAccountId);
            modelBuilder.Entity<StoreTicket>().ToTable("ReadOnlyStoreTicket").OwnsOne(t => t.Seat);
            modelBuilder.Entity<StoreArticle>().HasMany(a => a.Topics).WithMany(t => t.Articles).UsingEntity("ReadOnlyStoreArticleReadOnlyStoreTopic");
            modelBuilder.Entity<StoreRefund>();
            modelBuilder.Entity<StorePage>();
            modelBuilder.Entity<StoreDocument>();
            modelBuilder.Entity<StoreMemo>();
            modelBuilder.Entity<StoreReceipt>();
            modelBuilder.Entity<StoreAuthor>(author =>
            {
                author.HasMany(a => a.Sent).WithOne();
                author.HasMany(a => a.Received).WithOne();
            });
            modelBuilder.Entity<StoreEditor>(editor =>
            {
                editor.HasMany(e => e.Box0).WithOne();
                editor.HasMany(e => e.Box1).WithOne();
                editor.HasMany(e => e.Box2).WithOne();
                editor.HasMany(e => e.Box3).WithOne();
                editor.HasMany(e => e.Box4).WithOne();
                editor.HasMany(e => e.Box5).WithOne();
                editor.HasMany(e => e.Box6).WithOne();
                editor.HasMany(e => e.Box7).WithOne();
                editor.HasMany(e => e.Box8).WithOne();
                editor.HasMany(e => e.Box9).WithOne();
                editor.HasMany(e => e.Box10).WithOne();
            });
            modelBuilder.Entity<StoreGift>().HasOne<StoreBook>().WithMany();
            modelBuilder.Entity<StoreReview>().HasOne<StoreBook>().WithMany();
            modelBuilder.Entity<StoreShift>().HasOne<StoreClerk>().WithMany();
            modelBuilder.Entity<StoreShift>().HasOne<ReadOnlyStoreClerk>().WithMany();
            modelBuilder.Entity<StoreLoan>().HasOne("ReadOnlyStoreBook", null).WithMany();
            modelBuilder.Entity<StoreBill>(bill =>
            {
                bill.Property(b => b.LegacyBookId).HasColumnName("StoreBookId");
                bill.HasOne<StoreBook>().WithMany();
            });
            modelBuilder.Entity<StoreCourse>().HasMany(c => c.Badges).WithMany();
            modelBuilder.Entity<StoreIssue>().UseTptMappingStrategy();
            modelBuilder.Entity<StoreBugIssue>();
            modelBuilder.Entity<StoreFeatureIssue>();
            modelBuilder.Entity<StoreParcel>(parcel =>
            {
                parcel.Property(p => p.Id).HasColumnName("ReadOnlyStoreParcelId");
                parcel.OwnsOne(p => p.Size);
            });
            modelBuilder.SharedTypeEntity<Dictionary<string, object>>("ReadOnlyStoreBook", b =>
            {
                b.Property<int>("Id");
                b.Property<string>("Name");
                b.HasDiscriminator<string>("Kind");
            });
            modelBuilder.Entity<StoreVendor>().HasKey(v => v.StoreVendorId);
            modelBuilder.Entity<StoreInvoice>().HasOne<StoreVendor>().WithMany();
            modelBuilder.Entity<StoreNote>(note =>
            {
                note.ToTable("ReadOnlyStoreNote");
                note.Property(n => n.Text).HasColumnName("ReadOnlyStoreLabelText");
                note.HasOne<StoreLabel>().WithMany().HasForeignKey("ReadOnlyStoreLabelId");
            });
        }
    }

    public class StoreNamesConventionTests
    {
        [Fact]
        public void DocumentationCommentsOfTheConventionAreWellFormed()
        {
            var result = GeneratorHarness.RunAndAssertCompiles("""
                using Microsoft.EntityFrameworkCore;
                namespace Sample
                {
                    public class Order { public int Id { get; set; } }
                    public class AppDbContext : DbContext { public DbSet<Order> Orders { get; set; } = null!; }
                }
                """);

            var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(result.GeneratedSource("ReadOnlyAppDbContext.StoreNames.g.cs"),
                new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(documentationMode: Microsoft.CodeAnalysis.DocumentationMode.Diagnose));
            Assert.Empty(tree.GetDiagnostics());
        }

        [Fact]
        public void ReadonlyModelHasTheStoreNamesOfTheOriginalModel()
        {
            using var connection = new SqliteConnection("Data Source=:memory:");
            using var original = new StoreNamesDbContext(new DbContextOptionsBuilder<StoreNamesDbContext>().UseSqlite(connection).Options);
            using var readOnly = new Generated.ReadOnlyStoreNamesDbContext(new DbContextOptionsBuilder<Generated.ReadOnlyStoreNamesDbContext>().UseSqlite(connection).Options);

            var expected = Describe(original.Model);
            Assert.Contains("StoreLabel.StoreShapeId", expected);
            Assert.Contains("Shapes discriminator=StoreCircle", expected);
            Assert.Contains("ReadOnlyStoreNote.ReadOnlyStoreLabelText", expected);
            Assert.Contains("ReadOnlyStoreNote.ReadOnlyStoreLabelId", expected);
            Assert.Contains("StoreCustomer.ReadOnlyStoreAddress_Street", expected);
            Assert.Contains("StoreCustomer.ReadOnlyStoreLabelId", expected);
            Assert.Contains("Books.ReadOnlyStoreBookTitle", expected);
            Assert.Contains("ReadOnlyStoreTicket.Seat_Row", expected);
            Assert.Equal(2, expected.Count(column => column == "StoreParcel.ReadOnlyStoreParcelId"));
            Assert.Contains("ReadOnlyStoreBook.Name", expected);
            Assert.Contains("ReadOnlyStoreBook discriminator=ReadOnlyStoreBook", expected);
            Assert.Contains("ReadOnlyStoreArticleReadOnlyStoreTopic.ArticlesId", expected);
            Assert.Contains("StoreInvoice.AccountReadOnlyStoreAccountId", expected);
            Assert.Contains("StoreRefund.AccountReadOnlyStoreAccountId1", expected);
            Assert.Contains("StoreGift.StoreBookId1", expected);
            Assert.Contains("StoreReview.StoreBookId", expected);
            Assert.Contains("StoreShift.StoreClerkId", expected);
            Assert.Contains("StoreShift.ReadOnlyStoreClerkId", expected);
            Assert.Contains("StoreLoan.ReadOnlyStoreBookId", expected);
            // EF Core gives the shadow key its own column (StoreBookId1) next to the explicit StoreBookId: the same in both models.
            Assert.Contains("StoreBill.StoreBookId1", expected);
            Assert.Contains("StoreBadgeStoreCourse.StoreCourseId", expected);
            Assert.Contains("StoreBugIssue.ClientId", expected);
            Assert.Contains("StoreFeatureIssue.ClientId", expected);
            Assert.Contains("ReadOnlyStorePage.Id", expected);
            Assert.Contains("StorePage.Id", expected);
            Assert.Equal(2, expected.Count(column => column.StartsWith("StoreDocument.", StringComparison.Ordinal) && column.EndsWith("Code", StringComparison.Ordinal)));
            Assert.Equal(3, expected.Count(column => column.StartsWith("StoreLetter.", StringComparison.Ordinal)));
            foreach (var navigation in new[] { "Sent", "Received" })
            {
                Assert.Equal(ForeignKeyColumn(original.Model, "StoreAuthor", navigation), ForeignKeyColumn(readOnly.Model, "StoreAuthor", navigation));
            }
            Assert.Contains("StoreMemoNote.StoreEditorId10", expected);
            for (var box = 0; box < 11; box++)
            {
                Assert.Equal(ForeignKeyColumn(original.Model, "StoreEditor", "Box" + box), ForeignKeyColumn(readOnly.Model, "StoreEditor", "Box" + box));
            }
            Assert.Contains("StoreInvoice.StoreVendorId", expected);
            Assert.Equal(expected, Describe(readOnly.Model));
        }

        [Fact]
        public void ReadonlyContextReadsRowsOfEntitiesWithoutDbSet()
        {
            using var connection = new SqliteConnection("Data Source=:memory:");
            connection.Open();
            using (var original = new StoreNamesDbContext(new DbContextOptionsBuilder<StoreNamesDbContext>().UseSqlite(connection).Options))
            {
                original.Database.EnsureCreated();
                var circle = new StoreCircle { Radius = 2 };
                original.Add(circle);
                original.SaveChanges();
                var label = new StoreLabel { Text = "round" };
                original.Add(label);
                original.Entry(label).Property("StoreShapeId").CurrentValue = circle.Id;
                original.Add(new StoreNote { Text = "note" });
                original.Add(new StoreCustomer { ReadOnlyStoreAddress = new StoreAddress { Street = "Main" }, ReadOnlyStoreLabel = label });
                original.Add(new StoreBook { Title = "Dune" });
                original.Add(new StoreTicket { Seat = new StoreSeat { Row = 7 } });
                var vendor = new StoreVendor();
                original.Add(vendor);
                var invoice = new StoreInvoice { Account = new StoreAccount() };
                original.Add(invoice);
                original.SaveChanges();
                original.Entry(invoice).Property("StoreVendorId").CurrentValue = vendor.StoreVendorId;
                original.SaveChanges();
            }

            using var readOnly = new Generated.ReadOnlyStoreNamesDbContext(new DbContextOptionsBuilder<Generated.ReadOnlyStoreNamesDbContext>().UseSqlite(connection).Options);

            Assert.Equal(2, Assert.IsType<Generated.ReadOnlyStoreCircle>(Assert.Single(readOnly.Shapes)).Radius);
            Assert.Equal("round", Assert.Single(readOnly.Set<Generated.ReadOnlyStoreLabel>()).Text);
            Assert.Equal("note", Assert.Single(readOnly.Set<Generated.ReadOnlyStoreNote>()).Text);
            var customer = Assert.Single(readOnly.Set<Generated.ReadOnlyStoreCustomer>().Include(c => c.ReadOnlyStoreLabel));
            Assert.Equal("Main", customer.ReadOnlyStoreAddress.Street);
            Assert.Equal("round", customer.ReadOnlyStoreLabel?.Text);
            Assert.Equal("Dune", Assert.Single(readOnly.Set<Generated.ReadOnlyStoreBook>()).Title);
            Assert.Equal(7, Assert.Single(readOnly.Set<Generated.ReadOnlyStoreTicket>()).Seat.Row);
            var readInvoice = Assert.Single(readOnly.Set<Generated.ReadOnlyStoreInvoice>().Include(i => i.Account));
            Assert.NotNull(readInvoice.Account);
            var vendorKey = readOnly.Model.FindEntityType(typeof(Generated.ReadOnlyStoreInvoice))!.GetForeignKeys()
                .Single(fk => fk.PrincipalEntityType.ClrType == typeof(Generated.ReadOnlyStoreVendor)).Properties.Single().Name;
            Assert.Equal(1, readOnly.Set<Generated.ReadOnlyStoreInvoice>().Count(i => EF.Property<int?>(i, vendorKey) != null));
        }

        [Fact]
        public void ConventionIsRegisteredInTheCopiedConfigureConventionsOverride()
        {
            var source = """
                using Microsoft.EntityFrameworkCore;

                namespace App
                {
                    public class Item { public int Id { get; set; } public decimal Price { get; set; } }

                    public class AppContext : DbContext
                    {
                        public DbSet<Item> Items { get; set; } = null!;

                        protected override void ConfigureConventions(ModelConfigurationBuilder builder)
                        {
                            builder.Properties<decimal>().HavePrecision(18, 2);
                        }
                    }
                }
                """;

            var result = GeneratorHarness.RunAndAssertCompiles(source);

            var context = result.GeneratedSource("ReadOnlyAppContext.g.cs");
            Assert.Contains("builder.Properties<decimal>().HavePrecision(18, 2);", context);
            Assert.Contains("builder.Conventions.Add(_ => new ReadOnlyStoreNamesConvention());", context);
            var storeNames = result.GeneratedSource("ReadOnlyAppContext.StoreNames.g.cs");
            Assert.DoesNotContain("ConfigureConventions", storeNames);
            Assert.Contains("private sealed class ReadOnlyStoreNamesConvention", storeNames);
        }

        [Fact]
        public void ConventionIsRegisteredBeforeAnEarlyReturnOfTheCopiedOverride()
        {
            var source = """
                using Microsoft.EntityFrameworkCore;

                namespace App
                {
                    public class Item { public int Id { get; set; } public decimal Price { get; set; } }

                    public class AppContext : DbContext
                    {
                        public static bool Precise;
                        public DbSet<Item> Items { get; set; } = null!;

                        protected override void ConfigureConventions(ModelConfigurationBuilder builder)
                        {
                            if (!Precise)
                            {
                                return;
                            }

                            builder.Properties<decimal>().HavePrecision(18, 2);
                        }
                    }
                }
                """;

            var result = GeneratorHarness.RunAndAssertCompiles(source);

            var context = result.GeneratedSource("ReadOnlyAppContext.g.cs");
            var registration = context.IndexOf("builder.Conventions.Add(_ => new ReadOnlyStoreNamesConvention());", StringComparison.Ordinal);
            Assert.True(registration >= 0 && registration < context.IndexOf("if (!Precise)", StringComparison.Ordinal), context);
        }

        [Fact]
        public void EntityTypesNamedOnlyByTypeOfInFluentApiCallsAreGenerated()
        {
            var source = """
                using Microsoft.EntityFrameworkCore;
                using Microsoft.EntityFrameworkCore.Metadata.Builders;

                namespace App
                {
                    public abstract class Payment { public int Id { get; set; } }
                    public sealed class CardPayment : Payment { public string Last4 { get; set; } = ""; }

                    public sealed class PaymentConfiguration : IEntityTypeConfiguration<Payment>
                    {
                        public void Configure(EntityTypeBuilder<Payment> builder) =>
                            builder.HasDiscriminator<string>("Kind").HasValue(typeof(CardPayment), "card");
                    }

                    public class AppContext : DbContext
                    {
                        public DbSet<Payment> Payments { get; set; } = null!;
                        protected override void OnModelCreating(ModelBuilder b) => b.ApplyConfiguration(new PaymentConfiguration());
                    }
                }
                """;

            var result = GeneratorHarness.RunAndAssertCompiles(source);

            Assert.Contains("public sealed partial class ReadOnlyCardPayment : ReadOnlyPayment", result.GeneratedSource("ReadOnlyCardPayment.g.cs"));
            Assert.Contains("HasValue(typeof(ReadOnlyCardPayment), \"card\")", result.GeneratedSource("App_ReadOnlyPaymentConfiguration.g.cs"));
        }

        private static string? ForeignKeyColumn(IModel model, string principal, string navigation) =>
            model.GetEntityTypes().Single(entityType => entityType.ClrType.Name.EndsWith(principal, StringComparison.Ordinal))
                .FindNavigation(navigation)!.ForeignKey.Properties[0].GetColumnName();

        private static List<string> Describe(IModel model)
        {
            var result = new List<string>();
            foreach (var entityType in model.GetEntityTypes())
            {
                var table = entityType.GetTableName();
                var store = StoreObjectIdentifier.Table(table!, entityType.GetSchema());
                result.AddRange(entityType.GetDeclaredProperties().Select(property => $"{table}.{property.GetColumnName(store)}"));
                if (entityType.GetDiscriminatorValue() is { } discriminator)
                {
                    result.Add($"{table} discriminator={discriminator}");
                }
            }

            result.Sort(StringComparer.Ordinal);
            return result;
        }
    }
}
