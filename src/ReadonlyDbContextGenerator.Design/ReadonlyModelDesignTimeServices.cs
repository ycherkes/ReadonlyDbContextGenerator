using System.Reflection;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations.Design;
using Microsoft.Extensions.DependencyInjection;

namespace ReadonlyDbContextGenerator.Design;

/// <summary>
/// Writes the model manifest (<see cref="ReadonlyModelManifest"/>) to the project directory whenever
/// <c>dotnet ef migrations add</c> saves a migration or <c>dotnet ef migrations remove</c> removes one, so the manifest
/// follows the model as migrations do. ReadonlyDbContextGenerator registers this class in the project that references
/// this package with <c>[assembly: DesignTimeServicesReference(...)]</c>.
/// </summary>
public sealed class ReadonlyModelDesignTimeServices : IDesignTimeServices
{
    public void ConfigureDesignTimeServices(IServiceCollection services)
    {
        // EF Core configures referenced design-time services before its own and adds its scaffolder only when none is
        // registered. A scaffolder already registered (another plugin's, or EF Core's in versions that register it
        // first) is decorated.
        var registration = services.LastOrDefault(descriptor => descriptor.ServiceType == typeof(IMigrationsScaffolder));
        if (registration != null)
        {
            services.Remove(registration);
        }

        services.Add(ServiceDescriptor.Describe(typeof(IMigrationsScaffolder), provider =>
        {
            var inner = (IMigrationsScaffolder)(registration?.ImplementationInstance
                ?? registration?.ImplementationFactory?.Invoke(provider)
                ?? ActivatorUtilities.CreateInstance(provider, registration?.ImplementationType ?? typeof(MigrationsScaffolder)));
            return ManifestWritingScaffolder.Create(inner, provider.GetRequiredService<ICurrentDbContext>());
        }, registration?.Lifetime ?? ServiceLifetime.Scoped));
    }
}

/// <summary>
/// A proxy of <see cref="IMigrationsScaffolder"/> that writes the manifest after <c>Save</c> and <c>RemoveMigration</c>.
/// A proxy rather than an implementation, because the interface gains members between EF Core versions.
/// </summary>
public class ManifestWritingScaffolder : DispatchProxy
{
    private IMigrationsScaffolder _inner = null!;
    private ICurrentDbContext _currentContext = null!;

    internal static IMigrationsScaffolder Create(IMigrationsScaffolder inner, ICurrentDbContext currentContext)
    {
        var proxy = Create<IMigrationsScaffolder, ManifestWritingScaffolder>();
        var scaffolder = (ManifestWritingScaffolder)(object)proxy;
        scaffolder._inner = inner;
        scaffolder._currentContext = currentContext;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        object? result;
        try
        {
            result = targetMethod!.Invoke(_inner, args);
        }
        catch (TargetInvocationException exception) when (exception.InnerException != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }

        // Save(projectDir, migration, outputDir) and RemoveMigration(projectDir, ...) both start with the project directory.
        if (targetMethod.Name is "Save" or "RemoveMigration" && args is [string projectDir, ..])
        {
            ReadonlyModelManifest.Write(_currentContext.Context, projectDir);
        }

        return result;
    }
}
