using Microsoft.CodeAnalysis;
using System.Collections.Immutable;

namespace ReadonlyDbContextGenerator.Model;

internal sealed class AggregatedInfo(
    ImmutableArray<DbContextInfo> dbContexts,
    ImmutableArray<EntityConfigInfo> configurations,
    ImmutableArray<EntityInfo> entities,
    Compilation compilation,
    ImmutableArray<ModelManifest> manifests = default,
    bool excludesContexts = false,
    EntityShape shape = default)
{
    public ImmutableArray<DbContextInfo> DbContexts { get; } = dbContexts;
    public ImmutableArray<EntityInfo> Entities { get; } = entities;
    public ImmutableArray<EntityConfigInfo> Configurations { get; } = configurations;
    public Compilation Compilation { get; } = compilation;

    /// <summary>EF model manifests (<c>*.readonlymodel.json</c> additional files), not validated yet.</summary>
    public ImmutableArray<ModelManifest> Manifests { get; } = manifests.IsDefault ? ImmutableArray<ModelManifest>.Empty : manifests;

    /// <summary>
    /// Whether contexts of the compilation are left out (see <see cref="GenerationMode"/>). Configurations are then
    /// generated only for entities of the generated contexts.
    /// </summary>
    public bool ExcludesContexts { get; } = excludesContexts;

    /// <summary>Whether readonly entities keep the original setters and collection types, for contexts that do not set it.</summary>
    public EntityShape Shape { get; } = shape;

    /// <summary>The same input with one context only.</summary>
    public AggregatedInfo ForContext(DbContextInfo dbContext) =>
        new(ImmutableArray.Create(dbContext), Configurations, dbContext.Entities.ToImmutableArray(), Compilation, Manifests, excludesContexts: true, Shape);

    public AggregatedInfo WithConfigurations(ImmutableArray<EntityConfigInfo> configurations) =>
        new(DbContexts, configurations, Entities, Compilation, Manifests, ExcludesContexts, Shape);

    public AggregatedInfo WithEntities(ImmutableArray<EntityInfo> entities) =>
        new(DbContexts, Configurations, entities, Compilation, Manifests, ExcludesContexts, Shape);
}
