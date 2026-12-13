using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using ReadonlyDbContextGenerator.Diagnostics;
using ReadonlyDbContextGenerator.Extensions;
using ReadonlyDbContextGenerator.Helpers;
using ReadonlyDbContextGenerator.Model;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace ReadonlyDbContextGenerator;

[Generator]
public class ReadOnlyDbContextGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var classesWithBaseList = context.SyntaxProvider.CreateSyntaxProvider(
            predicate: static (s, _) => SyntaxHelper.IsClassWithBaseList(s),
            transform: static (generatorSyntaxContext, _) => (ClassDeclarationSyntax)generatorSyntaxContext.Node
        ).WithTrackingName("ClassCandidates");

        var classesWithCompilation = classesWithBaseList.Combine(context.CompilationProvider);

        var dbContextProviders = classesWithCompilation
            .Select((pair, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (classDeclaration, compilation) = pair;
                var compilationInfo = CompilationHelper.LoadEfCoreContext(compilation);
                if (compilationInfo.DbContextSymbol == null)
                {
                    return null;
                }

                return ExtractDbContext(classDeclaration, compilation.GetSemanticModel(classDeclaration.SyntaxTree), compilationInfo);
            })
            .Where(dbContextInfo => dbContextInfo != null)
            .WithTrackingName("DbContextDiscovery");

        var entityConfigs = classesWithCompilation
            .Select((pair, cancellationToken) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (classDeclaration, compilation) = pair;
                var compilationInfo = CompilationHelper.LoadEfCoreContext(compilation);

                return compilationInfo.DbContextSymbol == null
                    ? null
                    : ExtractEntityConfigInfo(classDeclaration, compilation.GetSemanticModel(classDeclaration.SyntaxTree), compilationInfo);
            })
            .Where(eci => eci != null)
            .WithTrackingName("EntityConfigurationDiscovery");

        var aggregatedInfo = dbContextProviders.Collect()
            .Combine(entityConfigs.Collect())
            .Combine(context.CompilationProvider)
            .Select(static (combined, _) =>
            {
                var dbContexts = combined.Left.Left
                    .GroupBy(dbContext => dbContext.TypeSymbol, SymbolEqualityComparer.Default)
                    .Select(group => group.First())
                    .ToImmutableArray();

                // One entry per configuration class: an entity can have several configurations (applied
                // together, or in different contexts), and each needs its readonly counterpart.
                var configs = combined.Left.Right.GroupBy(x => x.ConfigType, SymbolEqualityComparer.Default)
                    .Select(g => g.First())
                    .ToImmutableArray();

                var aggregatedEntities = dbContexts.SelectMany(db => db.Entities).ToImmutableArray();

                return new AggregatedInfo(dbContexts!, configs, aggregatedEntities, combined.Right);
            })
            .WithTrackingName("GenerationModel");

        context.RegisterSourceOutput(aggregatedInfo, static (spc, aggregated) =>
        {
            if (aggregated.DbContexts.IsDefaultOrEmpty)
            {
                return;
            }

            // Failures of single entities, configurations and contexts are isolated inside GenerateReadOnlyCode;
            // this catches failures of the shared steps (naming, namespace) that every item depends on.
            // The diagnostic carries the stack trace, so the exception is not rethrown in Debug builds either.
            try
            {
                CodeGenerator.GenerateReadOnlyCode(spc, aggregated);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                spc.ReportDiagnostic(CrashDiagnosticsReporter.Create(e, "the readonly DbContext code", Location.None));
            }
        });
    }

    private static EntityConfigInfo ExtractEntityConfigInfo(ClassDeclarationSyntax classDecl, SemanticModel semanticModel, CompilationContext compilationInfo)
    {
        if (semanticModel.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol typeSymbol ||
            !typeSymbol.AllInterfaces.Any(interfaceSymbol => SymbolEqualityComparer.Default.Equals(interfaceSymbol.ConstructedFrom, compilationInfo.EntityConfigurationSymbol)))
        {
            return null;
        }

        var entityType = typeSymbol.AllInterfaces
            .First(interfaceSymbol => SymbolEqualityComparer.Default.Equals(interfaceSymbol.ConstructedFrom, compilationInfo.EntityConfigurationSymbol))
            .TypeArguments[0];

        return new EntityConfigInfo
        {
            EntityType = entityType,
            ConfigType = typeSymbol.OriginalDefinition,
            SyntaxNode = classDecl
        };
    }

    private static DbContextInfo ExtractDbContext(ClassDeclarationSyntax classDecl, SemanticModel semanticModel, CompilationContext compilationInfo)
    {
        if (semanticModel.GetDeclaredSymbol(classDecl) is not INamedTypeSymbol typeSymbol ||
            !typeSymbol.InheritsFromType(compilationInfo.DbContextSymbol))
        {
            return null;
        }

        var externalEntities = new List<ExternalEntityInfo>();

        var entities = typeSymbol.GetMembers()
            .OfType<IPropertySymbol>()
            .Where(prop => prop.Type is INamedTypeSymbol { IsGenericType: true } gns && SymbolEqualityComparer.Default.Equals(gns.ConstructedFrom, compilationInfo.DbSetSymbol))
            .Select(prop =>
            {
                var entityTypeSymbol = ((INamedTypeSymbol)prop.Type).TypeArguments[0] as INamedTypeSymbol;
                if (entityTypeSymbol == null)
                {
                    externalEntities.Add(new ExternalEntityInfo
                    {
                        DbSetProperty = prop.Name,
                        Location = prop.Locations.FirstOrDefault()
                    });

                    return null;
                }

                var entitySyntax = SyntaxHelper.FindEntityClassOrInterface(entityTypeSymbol);

                // A class from another assembly (a domain project) has no source: its readonly counterpart is
                // built from metadata. Anything else without source is skipped with RDCTX001.
                if (entitySyntax == null && EntityClassifier.IsExternalClass(entityTypeSymbol))
                {
                    var external = ExtractEntityInfo(entityTypeSymbol);
                    external.DbSetProperty = prop.Name;
                    return external;
                }

                if (entitySyntax == null)
                {
                    externalEntities.Add(new ExternalEntityInfo
                    {
                        DbSetProperty = prop.Name,
                        TypeSymbol = entityTypeSymbol,
                        Location = prop.Locations.FirstOrDefault()
                    });

                    return null;
                }

                var ei = ExtractEntityInfo(entityTypeSymbol, entitySyntax);
                ei.DbSetProperty = prop.Name;

                return ei;
            })
            .Where(ei => ei != null)
            .ToList();

        var ownedEntities = ExtractOwnedEntityInfos(classDecl, semanticModel, entities);
        entities.AddRange(ownedEntities);

        var entityTypes = entities.Select(e => e.Type).ToImmutableHashSet(SymbolEqualityComparer.Default);

        return new DbContextInfo
        {
            Identifier = classDecl.Identifier,
            TypeSymbol = typeSymbol,
            Namespace = typeSymbol.ContainingNamespace,
            Entities = entities,
            ExternalEntities = externalEntities,
            EntityTypes = entityTypes,
            SyntaxNode = classDecl
        };
    }

    private static List<EntityInfo> ExtractOwnedEntityInfos(ClassDeclarationSyntax dbContextClass,
        SemanticModel semanticModel,
        IReadOnlyCollection<EntityInfo> existingEntities)
    {
        var knownEntityTypes = existingEntities
            .Select(e => e.Type)
            .Where(t => t != null)
            .ToImmutableHashSet(SymbolEqualityComparer.Default);

        var ownedEntityTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);

        foreach (var invocation in dbContextClass.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var symbol = semanticModel.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
            symbol ??= semanticModel.GetSymbolInfo(invocation).CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();

            if (symbol == null || !symbol.IsGenericMethod)
            {
                continue;
            }

            if (symbol.Name is not ("OwnsOne" or "OwnsMany" or "Owned"))
            {
                continue;
            }

            if (symbol.ContainingNamespace?.ToDisplayString() is not string symbolNamespace ||
                !symbolNamespace.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var typeArgument in symbol.TypeArguments.OfType<INamedTypeSymbol>())
            {
                if (knownEntityTypes.Contains(typeArgument))
                {
                    continue;
                }

                ownedEntityTypes.Add(typeArgument);
            }
        }

        var ownedEntities = new List<EntityInfo>();

        foreach (var ownedEntityType in ownedEntityTypes)
        {
            var ownedEntitySyntax = SyntaxHelper.FindEntityClassOrInterface(ownedEntityType);
            if (ownedEntitySyntax == null && !EntityClassifier.IsExternalClass(ownedEntityType))
            {
                continue;
            }

            var ownedEntityInfo = ExtractEntityInfo(ownedEntityType, ownedEntitySyntax);
            if (ownedEntityInfo != null)
            {
                ownedEntities.Add(ownedEntityInfo);
            }
        }

        return ownedEntities;
    }

    private static EntityInfo ExtractEntityInfo(ITypeSymbol entityType, TypeDeclarationSyntax entitySyntax = null)
    {
        if (entityType == null)
            return null;

        var navigationProperties = entityType.GetMembers()
            .OfType<IPropertySymbol>()
            .Where(SymbolHelper.IsNavigationProperty)
            .ToList();

        var classDecl = entitySyntax ?? SyntaxHelper.FindEntityClassOrInterface(entityType);

        return new EntityInfo
        {
            Type = entityType,
            NavigationProperties = navigationProperties,
            SyntaxNode = classDecl
        };
    }
}
