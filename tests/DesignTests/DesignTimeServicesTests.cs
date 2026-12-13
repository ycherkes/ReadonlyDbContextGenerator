using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Design.Internal;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.Extensions.DependencyInjection;

namespace DesignTests;

public class Item
{
    private readonly List<Tag> tags = new();
    public int Id { get; private set; }
    public string Name { get; private set; } = "";
    public IReadOnlyCollection<Tag> Tags => tags;
}

public class Tag
{
    public int Id { get; private set; }
    public string Label { get; private set; } = "";
}

public class DesignContext : DbContext
{
    public DbSet<Item> Items { get; set; } = null!;

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder) => optionsBuilder.UseSqlite("Data Source=:memory:");

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.Entity<Item>().Navigation(i => i.Tags).HasField("tags");
}

/// <summary>
/// What <c>dotnet ef migrations add</c> does: EF Core builds its design-time services for the context's assembly, which
/// include the services that ReadonlyDbContextGenerator registers with <c>[assembly: DesignTimeServicesReference]</c>,
/// scaffolds a migration and saves it. Saving also writes the model manifest to the project directory.
/// </summary>
public class DesignTimeServicesTests
{
    [Fact]
    public void GeneratorRegistersTheDesignTimeServicesOfTheDesignPackage()
    {
        var attribute = Assert.Single(typeof(DesignContext).Assembly.GetCustomAttributes(typeof(DesignTimeServicesReferenceAttribute), false));
        Assert.Equal("ReadonlyDbContextGenerator.Design.ReadonlyModelDesignTimeServices, ReadonlyDbContextGenerator.Design",
            ((DesignTimeServicesReferenceAttribute)attribute).TypeName);
    }

    [Fact]
    public void SavingAMigrationWritesTheModelManifestToTheProjectDirectory()
    {
        var projectDir = Directory.CreateTempSubdirectory("readonlymodel").FullName;
        try
        {
            var assembly = typeof(DesignContext).Assembly;
            using var context = new DesignContext();
            var services = new DesignTimeServicesBuilder(assembly, assembly, new OperationReporter(handler: null), []).Build(context);
            using var scope = services.CreateScope();
            var scaffolder = scope.ServiceProvider.GetRequiredService<IMigrationsScaffolder>();

            var migration = scaffolder.ScaffoldMigration("Initial", "DesignTests");
            var files = scaffolder.Save(projectDir, migration, Path.Combine(projectDir, "Migrations"));

            Assert.True(File.Exists(files.MigrationFile));
            var manifest = File.ReadAllText(Path.Combine(projectDir, "DesignTests.DesignContext.readonlymodel.json"));
            Assert.Contains("\"context\": \"DesignTests.DesignContext\"", manifest);
            Assert.Contains("\"clrType\": \"DesignTests.Tag\"", manifest);
            Assert.Contains("\"field\": \"tags\"", manifest);
        }
        finally
        {
            Directory.Delete(projectDir, recursive: true);
        }
    }
}
