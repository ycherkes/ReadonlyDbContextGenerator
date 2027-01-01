using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using ReadonlyDbContextGenerator.Helpers;
using ReadonlyDbContextGenerator.Model;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using ReadonlyDbContextGenerator.Diagnostics;

namespace ReadonlyDbContextGenerator;

internal static class CodeGenerator
{
    // Syntax nodes are immutable, so the parsed save-guard members can be shared safely across runs.
    private static readonly MemberDeclarationSyntax[] ReadonlyDbContextMethods = CreateReadonlyDbContextMethods();

    internal static void GenerateReadOnlyCode(SourceProductionContext context, AggregatedInfo info)
    {
        var analysis = new GenerationAnalysis(info.Compilation);
        var manifests = ModelManifestSet.Create(info.Manifests, analysis,
            info.DbContexts.Select(dbContext => dbContext.TypeSymbol).ToList(), context.ReportDiagnostic);

        // Configurations of contexts that are left out (see GenerationMode) are not generated: their entities may
        // have no readonly counterparts.
        if (info.ExcludesContexts)
        {
            info = WithConfigurationsOfGeneratedContexts(info, analysis, manifests);
        }

        var inputInfo = info;
        var discovery = DiscoverEntityTypes(info, analysis, manifests);
        info = discovery.Info;
        var (contextAndConfigurationSyntax, classifier, entityTypes) = (discovery.ContextAndConfigurationSyntax, discovery.Classifier, discovery.EntityTypes);
        var commonNamespace = GetCommonRootNamespace(info);

        // Entities, contexts and configurations all end up in the same generated namespace, so they get
        // their names from one map: types with the same short name in different namespaces get distinct
        // names (ReadOnlyX_Ns_Sub) instead of colliding. Registering configuration classes also makes
        // references to them (such as `new FooConfig()` inside OnModelCreating) point at the generated
        // readonly configuration classes instead of the originals.
        var generatedTypeNames = CreateGeneratedTypeNames(entityTypes
            .Concat(info.DbContexts.Select(dbContext => (ITypeSymbol)dbContext.TypeSymbol))
            .Concat(info.Configurations.Where(config => config.ConfigType != null).Select(config => (ITypeSymbol)config.ConfigType)),
            discovery.BaseOnlyTypes);

        foreach (var dbContext in info.DbContexts)
        {
            foreach (var external in dbContext.ExternalEntities)
            {
                var diagnostic = Diagnostic.Create(
                    DiagnosticDescriptors.SkippedExternalDbSet,
                    external.Location,
                    dbContext.Identifier.Text,
                    external.DbSetProperty,
                    external.TypeSymbol?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));

                context.ReportDiagnostic(diagnostic);
            }
        }

        var shapes = EntityShapes.Create(info.Shape, info.DbContexts.Select(dbContext => dbContext.TypeSymbol).ToList(), entityTypes,
            dbContext => EntityTypesOfContext(inputInfo, dbContext, analysis, manifests), context.ReportDiagnostic);

        // Which methods are copied to the readonly entities: those that copied code needs (see MemberTransferPlan).
        // Contexts and configurations are starting points too, e.g. `OrderStatus.FromValue` in HasConversion.
        var transferPlan = MemberTransferPlan.Create(entityTypes, contextAndConfigurationSyntax, info.Compilation, type => shapes.Of(type).KeepsSetters);
        var collectionsKeepingTheirType = shapes.AllKeepCollections
            ? ImmutableHashSet<ISymbol>.Empty
            : FindCollectionsKeepingTheirType(entityTypes, contextAndConfigurationSyntax, transferPlan, info.Compilation);
        foreach (var blocked in transferPlan.Blocked)
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.MemberNotTransferred,
                blocked.Location,
                blocked.Member?.ToDisplayString() ?? "Readonly context or configuration code",
                blocked.BlockingMethod.ToDisplayString(),
                blocked.Member switch
                {
                    IPropertySymbol => "Its getter throws NotSupportedException in the readonly entity, and setter statements that call it are removed.",
                    IMethodSymbol { MethodKind: MethodKind.StaticConstructor } => "Statements that call it are removed from the static constructor of the readonly entity.",
                    null => "The readonly context or configuration that calls it does not compile.",
                    _ => "It is not copied to the readonly entity."
                }));
        }

        // Each entity, configuration and context is generated in isolation: a failure is reported for
        // that item and the others are still generated.
        var output = new IsolatedSourceOutput(context);

        GenerateReadOnlyEntities(output, info, commonNamespace, generatedTypeNames, transferPlan, collectionsKeepingTheirType, classifier, shapes);

        // Entities from other assemblies have no source: their readonly counterparts are built from metadata.
        var externalEmitter = new ExternalEntityEmitter(analysis, generatedTypeNames, classifier, commonNamespace, contextAndConfigurationSyntax, manifests, shapes);
        foreach (var externalType in entityTypes.OfType<INamedTypeSymbol>().Where(ExternalEntityEmitter.IsExternal))
        {
            output.TryAdd(EntityItem(externalType), Location.None, () =>
            {
                var readonlyName = GetReadonlyTypeName(externalType, generatedTypeNames);
                return [externalEmitter.Emit(externalType, readonlyName, $"{GetSourceHintName(externalType, readonlyName)}.g.cs", context.ReportDiagnostic)];
            });
        }

        foreach (var config in info.Configurations)
        {
            output.TryAdd($"configuration '{config.ConfigType?.ToDisplayString()}'", config.SyntaxNode.Identifier.GetLocation(), () =>
            {
                var readonlyEntityConfigTypeName = GetReadonlyTypeName(config.ConfigType, generatedTypeNames);
                var configSyntax = ModifyEntityConfigSyntax(generatedTypeNames, config.SyntaxNode!, info.Compilation, commonNamespace, readonlyEntityConfigTypeName, shapes.Of(config.EntityType));
                return [($"{GetSourceHintName(config.EntityType, readonlyEntityConfigTypeName)}.g.cs", configSyntax)];
            });
        }

        // Store names that EF Core derives from type names are restored by a convention in every readonly context.
        var nonEntityTypes = new HashSet<ITypeSymbol>(
            info.DbContexts.Select(dbContext => (ITypeSymbol)dbContext.TypeSymbol.OriginalDefinition)
                .Concat(info.Configurations.Where(config => config.ConfigType != null).Select(config => (ITypeSymbol)config.ConfigType.OriginalDefinition)),
            SymbolEqualityComparer.Default);
        var generatedEntityTypes = generatedTypeNames.Keys.Where(type => !nonEntityTypes.Contains(type)).ToList();
        var storeNames = StoreNamesConventionEmitter.Create(info.Compilation, generatedEntityTypes, generatedTypeNames);
        if (!StoreNamesConventionEmitter.IsSupported(info.Compilation))
        {
            var dbSetTypes = new HashSet<ITypeSymbol>(
                info.Entities.Where(entity => !string.IsNullOrEmpty(entity.DbSetProperty)).Select(entity => entity.Type.OriginalDefinition),
                SymbolEqualityComparer.Default);
            if (generatedEntityTypes.Any(type => !dbSetTypes.Contains(type)))
            {
                foreach (var dbContext in info.DbContexts)
                {
                    context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.StoreNamesNotRestored, dbContext.SyntaxNode.Identifier.GetLocation(),
                        dbContext.TypeSymbol.Name, "ToTable, HasValue, HasForeignKey"));
                }
            }
        }

        foreach (var dbContext in info.DbContexts)
        {
            output.TryAdd($"context '{dbContext.TypeSymbol.ToDisplayString()}'", dbContext.SyntaxNode.Identifier.GetLocation(),
                () => GenerateDbContextSources(dbContext, info, commonNamespace, generatedTypeNames, storeNames, shapes.OfContext(dbContext.TypeSymbol)));
        }
    }

    private static IEnumerable<(string HintName, string Source)> GenerateDbContextSources(DbContextInfo dbContext, AggregatedInfo info,
        string commonNamespace, Dictionary<ITypeSymbol, string> generatedTypeNames, StoreNamesConventionEmitter storeNames, EntityShape shape)
    {
        var readonlyDbContextName = GetReadonlyTypeName(dbContext.TypeSymbol, generatedTypeNames);
        var queryableSets = GetQueryableSets(dbContext, generatedTypeNames);
        var registerConvention = storeNames != null;

        var readOnlyDbContextCode = ModifyDbContextSyntax(dbContext, dbContext.SyntaxNode!, info.Compilation, commonNamespace, generatedTypeNames, queryableSets, registerConvention, shape);
        var sources = new List<(string, string)>
        {
            ($"{readonlyDbContextName}.g.cs", readOnlyDbContextCode.NormalizeWhitespace(eol: Environment.NewLine).ToFullString())
        };

        // Other partial declarations get their own files: usings (and aliases) are scoped to a file,
        // so merging them into one compilation unit could change or break their meaning.
        var otherDeclarations = GetOtherPartialDeclarations(dbContext.TypeSymbol, dbContext.SyntaxNode!);
        for (var i = 0; i < otherDeclarations.Count; i++)
        {
            var partCode = GenerateDbContextPartSyntax(dbContext, otherDeclarations[i], info.Compilation, commonNamespace, generatedTypeNames, registerConvention, shape);
            sources.Add(($"{readonlyDbContextName}.{i + 1}.g.cs", partCode.NormalizeWhitespace(eol: Environment.NewLine).ToFullString()));
        }


        var readOnlyInterfaceCode = GenerateReadOnlyDbContextInterface(readonlyDbContextName, dbContext, info.Compilation, commonNamespace, queryableSets);
        sources.Add(($"I{readonlyDbContextName}.g.cs", readOnlyInterfaceCode));

        if (storeNames != null)
        {
            var dbSetNames = dbContext.Entities.Where(entity => !string.IsNullOrEmpty(entity.DbSetProperty)).Select(entity => entity.DbSetProperty);
            sources.Add(($"{readonlyDbContextName}.StoreNames.g.cs", storeNames.Emit(commonNamespace, readonlyDbContextName, dbContext.TypeSymbol, dbSetNames)));
        }

        return sources;
    }

    /// <summary>
    /// The single source of truth for the queryable members exposed by the generated interface.
    /// Both the interface declaration and its explicit implementation are built from this list,
    /// so they cannot drift apart regardless of how the original DbSet property was written
    /// (nullable, fully qualified, expression-bodied, with an initializer, ...).
    /// </summary>
    private static IReadOnlyList<QueryableSet> GetQueryableSets(DbContextInfo dbContext, IReadOnlyDictionary<ITypeSymbol, string> generatedTypeNames)
    {
        return dbContext.Entities
            .Where(entity => !string.IsNullOrEmpty(entity.DbSetProperty))
            .Select(entity => new QueryableSet(EscapeIdentifier(entity.DbSetProperty), GetReadonlyTypeName(entity.Type, generatedTypeNames)))
            .ToList();
    }

    /// <summary>
    /// Symbol names come without the verbatim prefix, so a property declared as <c>@event</c>
    /// is reported as <c>event</c>. Restore the prefix before interpolating it into source text.
    /// </summary>
    private static string EscapeIdentifier(string name)
    {
        return SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
    }

    private readonly struct QueryableSet(string propertyName, string elementTypeName)
    {
        public string PropertyName { get; } = propertyName;
        public string ElementTypeName { get; } = elementTypeName;
    }

    /// <summary>
    /// The entity types of the readonly model: entities of the contexts (DbSets, owned types), types that the Fluent API
    /// or a model manifest names, and the types their navigations reach.
    /// </summary>
    private static EntityDiscovery DiscoverEntityTypes(AggregatedInfo info, GenerationAnalysis analysis, ModelManifestSet manifests)
    {
        var contextAndConfigurationSyntax = info.DbContexts
            .SelectMany(dbContext => dbContext.TypeSymbol.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax()))
            .Concat(info.Configurations.Select(config => (SyntaxNode)config.SyntaxNode))
            .ToList();
        var classifier = EntityClassifier.Create(info.Entities, contextAndConfigurationSyntax, analysis, manifests);

        // Entity types that only the Fluent API names (derived TPH types in HasValue<T>, HasOne<T>().WithMany()
        // targets, ...) are entities too, even without a DbSet or a navigation pointing at them.
        // A model manifest lists every entity type and complex type of the model.
        var manifestEntityTypes = manifests.MappedTypeNames
            .Select(name => info.Compilation.GetTypeByMetadataName(name))
            .Where(type => type is { TypeKind: TypeKind.Class } && (SyntaxHelper.FindEntityClassOrInterface(type) != null || EntityClassifier.IsExternalClass(type)) && !classifier.IsConverted(type));
        var configuredEntities = classifier.FindConfiguredEntityTypes(contextAndConfigurationSyntax, analysis)
            .Concat(manifestEntityTypes)
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
            .Where(type => !info.Entities.Any(entity => SymbolEqualityComparer.Default.Equals(entity.Type.OriginalDefinition, type)))
            .Select(type => new EntityInfo
            {
                Type = type,
                NavigationProperties = type.GetMembers().OfType<IPropertySymbol>().Where(SymbolHelper.IsNavigationProperty).ToList(),
                SyntaxNode = SyntaxHelper.FindEntityClassOrInterface(type)
            })
            .ToList();
        if (configuredEntities.Count > 0)
        {
            info = info.WithEntities(info.Entities.AddRange(configuredEntities));
            classifier = classifier.WithEntities(info.Entities);
        }

        var entityTypes = GetEntityTypes(info.Entities, classifier, out var baseOnlyTypes);
        return new EntityDiscovery(info, contextAndConfigurationSyntax, classifier, entityTypes, baseOnlyTypes);
    }

    /// <summary>The types that the readonly model of one context uses.</summary>
    private static IEnumerable<ITypeSymbol> EntityTypesOfContext(AggregatedInfo info, INamedTypeSymbol context, GenerationAnalysis analysis, ModelManifestSet manifests)
    {
        var contextManifests = manifests.ForContext(context);
        var contextInfo = WithConfigurationsOfGeneratedContexts(
            info.ForContext(info.DbContexts.First(dbContext => SymbolEqualityComparer.Default.Equals(dbContext.TypeSymbol, context))), analysis, contextManifests);
        return DiscoverEntityTypes(contextInfo, analysis, contextManifests).EntityTypes;
    }

    private sealed class EntityDiscovery(AggregatedInfo info, List<SyntaxNode> contextAndConfigurationSyntax, EntityClassifier classifier, List<ITypeSymbol> entityTypes,
        ISet<ITypeSymbol> baseOnlyTypes)
    {
        /// <summary>Classes from other assemblies that are generated only as base classes of entities.</summary>
        public ISet<ITypeSymbol> BaseOnlyTypes { get; } = baseOnlyTypes;

        /// <summary>The input with the entity types that only the Fluent API or a model manifest names.</summary>
        public AggregatedInfo Info { get; } = info;
        public List<SyntaxNode> ContextAndConfigurationSyntax { get; } = contextAndConfigurationSyntax;
        public EntityClassifier Classifier { get; } = classifier;
        public List<ITypeSymbol> EntityTypes { get; } = entityTypes;
    }

    /// <summary>
    /// The configurations of entities of the generated contexts. A kept configuration can name more entity types
    /// (HasOne&lt;T&gt;()), whose configurations are then kept too. A configuration is never dropped once kept, so this
    /// ends even when a configuration changes which types are entities (a HasConversion of an entity-typed property).
    /// </summary>
    private static AggregatedInfo WithConfigurationsOfGeneratedContexts(AggregatedInfo info, GenerationAnalysis analysis, ModelManifestSet manifests)
    {
        var kept = new List<EntityConfigInfo>();
        while (true)
        {
            var candidate = info.WithConfigurations(kept.ToImmutableArray());
            var entityTypes = new HashSet<ITypeSymbol>(
                DiscoverEntityTypes(candidate, analysis, manifests).EntityTypes.Select(type => type.OriginalDefinition),
                SymbolEqualityComparer.Default);
            var added = info.Configurations
                .Where(config => !kept.Contains(config) && config.EntityType != null && entityTypes.Contains(config.EntityType.OriginalDefinition))
                .ToList();
            if (added.Count == 0)
            {
                return candidate;
            }

            kept.AddRange(added);
        }
    }

    private static List<ITypeSymbol> GetEntityTypes(IReadOnlyList<EntityInfo> entities, EntityClassifier classifier, out ISet<ITypeSymbol> baseOnlyTypes)
    {
        var result = new List<ITypeSymbol>();
        var discovered = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var entityTypes = new HashSet<ITypeSymbol>(entities.Select(entity => entity.Type.OriginalDefinition), SymbolEqualityComparer.Default);
        var pending = new Queue<ITypeSymbol>(entities.Select(entity => entity.Type));
        while (pending.Count > 0)
        {
            var type = pending.Dequeue().OriginalDefinition;
            if (!discovered.Add(type))
                continue;

            result.Add(type);
            foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
            {
                var (target, _) = GetNavigationTargetType(property.Type);
                if (target != null && classifier.IsEntityType(target))
                {
                    entityTypes.Add(target.OriginalDefinition);
                    pending.Enqueue(target);
                }
            }

            if (type is INamedTypeSymbol namedType)
            {
                // Base classes from other assemblies (AggregateRoot<TId> of a shared kernel) hold stored members such as
                // the key: they are built from metadata.
                if (classifier.IsGeneratedBaseType(namedType.BaseType)
                    && (!ExternalEntityEmitter.IsExternal(namedType.BaseType)
                        || (ExternalEntityEmitter.IsExternal(namedType) && entityTypes.Contains(namedType))
                        || HasInstanceData(namedType.BaseType)))
                    pending.Enqueue(namedType.BaseType);
                foreach (var interfaceType in namedType.Interfaces)
                    if (SyntaxHelper.FindEntityClassOrInterface(interfaceType) != null)
                        pending.Enqueue(interfaceType);
            }
        }

        baseOnlyTypes = new HashSet<ITypeSymbol>(
            result.Where(type => ExternalEntityEmitter.IsExternal(type) && !entityTypes.Contains(type)), SymbolEqualityComparer.Default);
        return result;
    }

    /// <summary>
    /// Whether the class or one of its base classes has properties or fields. A base class with behaviour only
    /// (<c>ValidatableObject.Validate()</c>) has nothing to read, and code that uses it keeps working with the original.
    /// </summary>
    private static bool HasInstanceData(ITypeSymbol type)
    {
        for (; type != null && type.SpecialType != SpecialType.System_Object; type = type.BaseType)
        {
            if (type.GetMembers().Any(member => member is IPropertySymbol { IsStatic: false } or IFieldSymbol { IsStatic: false }))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<ITypeSymbol, string> CreateGeneratedTypeNames(IEnumerable<ITypeSymbol> types, ISet<ITypeSymbol> baseOnlyTypes)
    {
        var distinctTypes = types
            .Where(type => type != null)
            .Select(type => type.OriginalDefinition)
            .Distinct(SymbolEqualityComparer.Default)
            .Cast<ITypeSymbol>()
            .ToArray();

        var duplicateNames = distinctTypes
            .GroupBy(type => type.Name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToImmutableHashSet(StringComparer.Ordinal);

        // An entity often has the name of its base class in another assembly (Infrastructure.Order : Core.Order). Only the
        // base class then gets the suffix, so the entity keeps its plain name.
        var namesOfOneEntity = distinctTypes
            .Where(type => !baseOnlyTypes.Contains(type))
            .GroupBy(type => type.Name, StringComparer.Ordinal)
            .Where(group => group.Count() == 1)
            .Select(group => group.Key)
            .ToImmutableHashSet(StringComparer.Ordinal);

        var result = new Dictionary<ITypeSymbol, string>(SymbolEqualityComparer.Default);
        foreach (var type in distinctTypes)
        {
            // The suffix names where the type is declared: its namespace and, for nested types, the types
            // that contain it (Sample.Sales.Item -> ReadOnlyItem_Sample_Sales), so that nested types with the
            // same name in one namespace do not collide.
            var suffix = duplicateNames.Contains(type.Name) && (baseOnlyTypes.Contains(type) || !namesOfOneEntity.Contains(type.Name))
                ? $"_{GetNamespaceIdentifier(type.ContainingNamespace)}{GetContainingTypesIdentifier(type)}"
                : string.Empty;
            result[type] = $"ReadOnly{type.Name}{suffix}";
        }

        // Different declaration paths can still flatten to the same suffix (type C in namespace A.B and
        // nested type B.C in namespace A, or Item and Item<T>). Number the remaining collisions in a
        // stable order so that every generated type, and its source file, has a distinct name.
        // A number is only used when no other type already has (or was given) that name: with A.B.C, A_B.C
        // and A_B_2.C, the second ReadOnlyC_A_B becomes ReadOnlyC_A_B_3, because ReadOnlyC_A_B_2 is taken.
        var takenNames = new HashSet<string>(result.Values, StringComparer.Ordinal);
        var collisions = result
            .GroupBy(pair => pair.Value, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .OrderBy(group => group.Key, StringComparer.Ordinal)
            .ToList();
        foreach (var collision in collisions)
        {
            var ordered = collision
                .OrderBy(pair => pair.Key.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), StringComparer.Ordinal)
                .ThenBy(pair => (pair.Key as INamedTypeSymbol)?.Arity ?? 0)
                .ToList();
            var number = 2;
            for (var i = 1; i < ordered.Count; i++)
            {
                while (takenNames.Contains($"{collision.Key}_{number}"))
                {
                    number++;
                }

                var name = $"{collision.Key}_{number}";
                takenNames.Add(name);
                result[ordered[i].Key] = name;
            }
        }

        return result;
    }

    private static string GetContainingTypesIdentifier(ITypeSymbol type)
    {
        var containingTypes = new List<string>();
        for (var containing = type.ContainingType; containing != null; containing = containing.ContainingType)
        {
            containingTypes.Insert(0, containing.Name);
        }

        return containingTypes.Count == 0 ? string.Empty : "_" + string.Join("_", containingTypes);
    }

    private static string GetSourceHintName(ITypeSymbol type, string generatedName)
    {
        if (generatedName == GetReadonlyTypeName(type?.Name ?? string.Empty))
        {
            return generatedName;
        }

        var namespacePart = type?.ContainingNamespace == null ? null : GetNamespaceIdentifier(type.ContainingNamespace);
        return string.IsNullOrWhiteSpace(namespacePart) ? generatedName : $"{namespacePart}_{generatedName}";
    }

    /// <summary>
    /// A namespace as a fragment of an identifier or hint name. The global namespace displays as
    /// "&lt;global namespace&gt;", which is valid in neither.
    /// </summary>
    private static string GetNamespaceIdentifier(INamespaceSymbol namespaceSymbol)
    {
        return namespaceSymbol.IsGlobalNamespace ? "global" : namespaceSymbol.ToDisplayString().Replace('.', '_');
    }

    private static string GetCommonRootNamespace(AggregatedInfo info)
    {
        // The global namespace's ToString() is "<global namespace>", which is not a valid identifier.
        var allNamespaces = info.DbContexts
            .Select(x => x.Namespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null)
            .Distinct()
            .ToList();

        // Entities from other assemblies count with the namespace of their type, so the generated namespace does not
        // depend on which project the domain lives in.
        allNamespaces.AddRange(info.Entities.Select(e => e.SyntaxNode != null
            ? GetFullNamespaceName(e.SyntaxNode)
            : e.Type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null));
        allNamespaces.AddRange(info.Configurations.Select(c => GetFullNamespaceName(c.SyntaxNode)));
        var distinctNamespaces = allNamespaces.Where(n => n != null).Distinct().ToArray();

        if (!distinctNamespaces.Any())
            return "Generated";

        var splitNamespaces = distinctNamespaces
            .Select(ns => ns.Split('.'))
            .ToArray();

        var minLength = splitNamespaces.Min(parts => parts.Length);
        var commonRoot = new List<string>();

        for (var i = 0; i < minLength; i++)
        {
            var part = splitNamespaces[0][i];
            if (splitNamespaces.All(parts => parts[i] == part))
                commonRoot.Add(part);
            else
                break;
        }

        var prefix = string.Join(".", commonRoot);

        if (string.IsNullOrWhiteSpace(prefix))
        {
            return "Generated";
        }

        return prefix + ".Generated";
    }

    private static void GenerateReadOnlyEntities(IsolatedSourceOutput output, AggregatedInfo info, string commonNamespace,
        Dictionary<ITypeSymbol, string> generatedTypeNames, MemberTransferPlan transferPlan, ISet<ISymbol> collectionsKeepingTheirType,
        EntityClassifier classifier, EntityShapes shapes)
    {
        var processedEntities = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var additionalEntitiesToProcess = new List<EntityInfo>();

        foreach (var entity in info.Entities)
        {
            if (processedEntities.Contains(entity.Type.OriginalDefinition))
            {
                continue;
            }

            var declarations = entity.Type.DeclaringSyntaxReferences
                .Select(reference => reference.GetSyntax())
                .OfType<TypeDeclarationSyntax>()
                .ToArray();

            // All partial declarations of an entity are one item: a missing part would break the others.
            output.TryAdd(EntityItem(entity.Type), GetIdentifierLocation(declarations.FirstOrDefault()), () =>
            {
                var sources = new List<(string, string)>();
                foreach (var declaration in declarations)
                {
                    var declarationInfo = new EntityInfo
                    {
                        Type = entity.Type,
                        NavigationProperties = entity.NavigationProperties,
                        DbSetProperty = entity.DbSetProperty,
                        SyntaxNode = declaration
                    };
                    var readonlyFileName = GetReadonlyTypeName(entity.Type, generatedTypeNames);
                    var readOnlyEntityCode = ModifyEntitySyntax(declarationInfo, declaration, processedEntities, info.Entities, additionalEntitiesToProcess, info.Compilation, commonNamespace, generatedTypeNames, transferPlan, collectionsKeepingTheirType, classifier, shapes.Of(entity.Type));
                    var sourceHint = GetSourceHintName(entity.Type, readonlyFileName);
                    if (declarations.Length > 1)
                    {
                        sourceHint = $"{sourceHint}_{Array.IndexOf(declarations, declaration)}";
                    }

                    sources.Add(($"{sourceHint}.g.cs", readOnlyEntityCode));
                }

                return sources;
            });
        }

        while (additionalEntitiesToProcess.Any())
        {
            var toProcess = additionalEntitiesToProcess.ToList();
            additionalEntitiesToProcess.Clear();

            foreach (var entity in toProcess)
            {
                if (!processedEntities.Contains(entity.Type.OriginalDefinition))
                {
                    if (!generatedTypeNames.ContainsKey(entity.Type.OriginalDefinition))
                    {
                        generatedTypeNames[entity.Type.OriginalDefinition] = GetReadonlyTypeName(entity.Type.Name);
                    }
                    output.TryAdd(EntityItem(entity.Type), GetIdentifierLocation(entity.SyntaxNode), () =>
                    {
                        var readonlyFileName = GetReadonlyTypeName(entity.Type, generatedTypeNames);
                        var readOnlyEntityCode = ModifyEntitySyntax(entity, entity.SyntaxNode!, processedEntities, info.Entities, additionalEntitiesToProcess, info.Compilation, commonNamespace, generatedTypeNames, transferPlan, collectionsKeepingTheirType, classifier, shapes.Of(entity.Type));
                        return [($"{GetSourceHintName(entity.Type, readonlyFileName)}.g.cs", readOnlyEntityCode)];
                    });
                }
            }
        }
    }

    /// <summary>
    /// Whether a collection property can be re-typed as <c>IReadOnlyCollection&lt;T&gt;</c>: every value it produces
    /// (initializer, getter results) must be a read-only collection, and it must not have a setter body that stores
    /// <c>value</c> somewhere typed after the original collection type. Auto-properties without an initializer qualify.
    /// </summary>
    private static bool CanExposeAsReadOnlyCollection(PropertyDeclarationSyntax property, SemanticModel semanticModel)
    {
        var accessors = property.AccessorList?.Accessors ?? default;
        if (accessors.Any(accessor => !accessor.IsKind(SyntaxKind.GetAccessorDeclaration) && (accessor.Body != null || accessor.ExpressionBody != null)))
        {
            return false;
        }

        var values = new List<ExpressionSyntax>();
        if (property.Initializer != null)
        {
            values.Add(property.Initializer.Value);
        }

        if (property.ExpressionBody != null)
        {
            values.Add(property.ExpressionBody.Expression);
        }

        var getter = accessors.FirstOrDefault(accessor => accessor.IsKind(SyntaxKind.GetAccessorDeclaration));
        if (getter?.ExpressionBody != null)
        {
            values.Add(getter.ExpressionBody.Expression);
        }

        if (getter?.Body != null)
        {
            // Returns of the getter itself, not of lambdas or local functions inside it.
            values.AddRange(getter.Body
                .DescendantNodes(node => node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                .OfType<ReturnStatementSyntax>()
                .Where(returnStatement => returnStatement.Expression != null)
                .Select(returnStatement => returnStatement.Expression));
        }

        return values.All(value => IsReadOnlyCollection(semanticModel.GetTypeInfo(value).Type));
    }

    private static bool IsReadOnlyCollection(ITypeSymbol type)
    {
        return type is IArrayTypeSymbol
               || type is INamedTypeSymbol namedType
               && (namedType.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IReadOnlyCollection_T
                   || namedType.AllInterfaces.Any(interfaceType =>
                       interfaceType.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IReadOnlyCollection_T));
    }

    /// <summary>
    /// Collection navigations are exposed as <c>IReadOnlyCollection&lt;ReadOnlyX&gt;</c>, unless code that is copied
    /// uses the value where only the original collection type fits: passes it to an <c>ICollection&lt;T&gt;</c> or
    /// <c>List&lt;T&gt;</c> parameter, returns or stores it as such, assigns it a collection that is not read-only, or
    /// calls members a read-only collection does not have (<c>Add</c>, the indexer). Such a property keeps its type
    /// with readonly elements. Only copied code counts: domain methods calling <c>Lines.Add</c> are not copied.
    /// </summary>
    private static ISet<ISymbol> FindCollectionsKeepingTheirType(IReadOnlyList<ITypeSymbol> entityTypes, IReadOnlyList<SyntaxNode> contextAndConfigurationSyntax,
        MemberTransferPlan transferPlan, Compilation compilation)
    {
        var types = new HashSet<ITypeSymbol>(entityTypes.Select(type => type.OriginalDefinition), SymbolEqualityComparer.Default);
        var regions = new List<SyntaxNode>(contextAndConfigurationSyntax);
        foreach (var type in types.OfType<INamedTypeSymbol>())
        {
            foreach (var member in type.GetMembers().Where(member => !member.IsImplicitlyDeclared))
            {
                var syntaxes = member.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax()).ToList();
                switch (member)
                {
                    case IPropertySymbol or IFieldSymbol:
                        regions.AddRange(syntaxes);
                        break;
                    case IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor }:
                        foreach (var constructor in syntaxes.OfType<ConstructorDeclarationSyntax>())
                        {
                            var semanticModel = compilation.GetSemanticModel(constructor.SyntaxTree);
                            IReadOnlyList<SyntaxNode> statements = constructor.Body != null
                                ? constructor.Body.Statements
                                : constructor.ExpressionBody != null ? [constructor.ExpressionBody.Expression] : [];
                            regions.AddRange(PruneStatements(statements, semanticModel, transferPlan));
                            if (constructor.Initializer != null)
                            {
                                regions.Add(constructor.Initializer);
                            }
                        }

                        break;
                    case IMethodSymbol method when transferPlan.IsTransferred(method):
                        regions.AddRange(syntaxes);
                        if (method.PartialImplementationPart != null)
                        {
                            regions.AddRange(method.PartialImplementationPart.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax()));
                        }

                        break;
                }
            }
        }

        var result = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var region in regions)
        {
            var semanticModel = compilation.GetSemanticModel(region.SyntaxTree);
            foreach (var operation in MemberTransferPlan.Operations(region, semanticModel).SelectMany(o => o.DescendantsAndSelf()))
            {
                if (operation is IPropertyReferenceOperation use
                    && IsReadOnlyCollectionNavigation(use.Property, types)
                    && !UseAcceptsReadOnlyCollection(use))
                {
                    result.Add(use.Property.OriginalDefinition);
                }
            }
        }

        return result;
    }

    private static bool IsReadOnlyCollectionNavigation(IPropertySymbol property, HashSet<ITypeSymbol> types) =>
        property.Type is INamedTypeSymbol { IsGenericType: true } collection
        && SymbolHelper.IsCollection(collection.OriginalDefinition)
        && types.Contains(collection.TypeArguments[0].OriginalDefinition)
        && types.Contains(property.ContainingType.OriginalDefinition);

    /// <summary>Whether this use of a collection navigation still compiles once it is IReadOnlyCollection&lt;T&gt;.</summary>
    private static bool UseAcceptsReadOnlyCollection(IPropertyReferenceOperation use)
    {
        switch (use.Parent)
        {
            case IConversionOperation conversion when conversion.Operand == use:
                return !conversion.IsImplicit || AcceptsReadOnlyCollection(conversion.Type);
            case IArgumentOperation argument:
                return AcceptsReadOnlyCollection(argument.Parameter?.Type);
            case IInvocationOperation invocation when invocation.Instance == use:
                return invocation.TargetMethod.Name is "GetEnumerator" or "Equals" or "GetHashCode" or "ToString" or "GetType";
            case IPropertyReferenceOperation property when property.Instance == use:
                return property.Property is { Name: "Count", IsIndexer: false };
            case IAssignmentOperation assignment when assignment.Target == use:
                return ValueIsReadOnlyCollection(assignment.Value);
            case IAssignmentOperation assignment when assignment.Value == use:
                return AcceptsReadOnlyCollection(assignment.Target.Type);
            case IVariableInitializerOperation { Parent: IVariableDeclaratorOperation declarator }:
                return declarator.Syntax is VariableDeclaratorSyntax { Parent: VariableDeclarationSyntax { Type.IsVar: true } }
                       || AcceptsReadOnlyCollection(declarator.Symbol.Type);
            case IReturnOperation:
                return AcceptsReadOnlyCollection(use.Type);
            default:
                return true;
        }
    }

    private static bool AcceptsReadOnlyCollection(ITypeSymbol type) =>
        type == null
        || type.SpecialType is SpecialType.System_Object or SpecialType.System_Collections_IEnumerable
        || type.TypeKind == TypeKind.Dynamic
        || type.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_IEnumerable_T
            or SpecialType.System_Collections_Generic_IReadOnlyCollection_T;

    private static bool ValueIsReadOnlyCollection(IOperation value)
    {
        while (value is IConversionOperation { IsImplicit: true } conversion)
        {
            value = conversion.Operand;
        }

        return value.Type == null || IsReadOnlyCollection(value.Type);
    }

    private static MethodDeclarationSyntax TransferMethod(MethodDeclarationSyntax method, PropertyInitializerRewriter rewriter,
        IReadOnlyDictionary<ITypeSymbol, string> generatedTypeNames, SemanticModel semanticModel)
    {
        var typeRewriter = new TypeReferenceRewriter(generatedTypeNames, semanticModel);
        var rewritten = ((MethodDeclarationSyntax)rewriter.Visit(method))
            .WithReturnType((TypeSyntax)typeRewriter.Visit(method.ReturnType));
        if (method.ExplicitInterfaceSpecifier != null)
        {
            rewritten = rewritten.WithExplicitInterfaceSpecifier(
                method.ExplicitInterfaceSpecifier.WithName((NameSyntax)typeRewriter.Visit(method.ExplicitInterfaceSpecifier.Name)));
        }

        return rewritten;
    }

    /// <summary>
    /// A constructor of a readonly entity. Parameter types and the body are rewritten. Statements that call a
    /// method which is not copied are removed, together with statements that depend on locals they declare or
    /// write, so domain logic such as raising events does not run. A removed statement may have been what
    /// assigned a parameter to its property (<c>SetNumber(number)</c>), and EF Core materializes the entity through
    /// a constructor whose parameters it binds to properties by name. So for each parameter a removed statement
    /// used, the property EF Core binds it to is assigned when no remaining statement assigns it and the
    /// constructor initializer (<c>base(...)</c>, <c>this(...)</c>) does not receive it.
    /// </summary>
    private static ConstructorDeclarationSyntax TransferConstructor(ConstructorDeclarationSyntax constructor, INamedTypeSymbol entityType,
        PropertyInitializerRewriter rewriter, SemanticModel semanticModel, MemberTransferPlan transferPlan, string readonlyClassName,
        IReadOnlyDictionary<ITypeSymbol, string> generatedTypeNames)
    {
        var rewritten = ((ConstructorDeclarationSyntax)rewriter.Visit(constructor))
            .WithIdentifier(SyntaxFactory.Identifier(readonlyClassName).WithTriviaFrom(constructor.Identifier));
        var constructorSymbol = semanticModel.GetDeclaredSymbol(constructor);

        // The readonly counterpart of a base class from another assembly has only a parameterless constructor: properties
        // that base(id) sets are assigned first instead (see IsTransferableConstructor).
        var baseAssignments = new List<StatementSyntax>();
        if (constructorSymbol != null && CallsMissingBaseConstructor(constructorSymbol, generatedTypeNames, out var baseArguments))
        {
            rewritten = rewritten.WithInitializer(null);
            foreach (var parameter in constructorSymbol.Parameters.Where(ReferencedParameters(baseArguments, semanticModel).Contains))
            {
                if (FindBindableProperty(entityType, parameter) is { } property && IsAssignableInConstructor(property, entityType))
                {
                    baseAssignments.Add(SyntaxFactory.ParseStatement($"this.{EscapeIdentifier(property.Name)} = {EscapeIdentifier(parameter.Name)};"));
                }
            }
        }

        IReadOnlyList<SyntaxNode> originalStatements = constructor.Body != null
            ? constructor.Body.Statements
            : constructor.ExpressionBody != null ? [constructor.ExpressionBody.Expression] : [];
        var keptStatements = PruneStatements(originalStatements, semanticModel, transferPlan);
        var removedStatements = originalStatements.Except(keptStatements).ToList();

        // Only writes to the instance under construction, made by the constructor itself (not by a lambda or
        // local function it declares), count as assigning the property.
        var assignedMembers = new HashSet<ISymbol>(keptStatements
            .SelectMany(statement => MemberTransferPlan.Operations(statement, semanticModel))
            .SelectMany(operation => operation.DescendantsAndSelf())
            .SelectMany(MemberTransferPlan.AssignmentTargets)
            .Where(target => !IsInsideLambdaOrLocalFunction(target))
            .Select(target => target switch
            {
                IPropertyReferenceOperation { Instance: IInstanceReferenceOperation } property => property.Property.OriginalDefinition,
                IFieldReferenceOperation { Instance: IInstanceReferenceOperation } field => (ISymbol)field.Field.OriginalDefinition,
                _ => null
            })
            .Where(symbol => symbol != null), SymbolEqualityComparer.Default);

        var statements = keptStatements
            .Select(statement => statement is ExpressionSyntax expression
                ? SyntaxFactory.ExpressionStatement((ExpressionSyntax)rewriter.Visit(expression))
                : (StatementSyntax)rewriter.Visit(statement))
            .ToList();

        if (constructorSymbol != null && removedStatements.Count > 0)
        {
            var passedToInitializer = ReferencedParameters(constructor.Initializer, semanticModel);
            var usedByRemovedStatements = new HashSet<IParameterSymbol>(
                removedStatements.SelectMany(statement => ReferencedParameters(statement, semanticModel)), SymbolEqualityComparer.Default);
            foreach (var parameter in constructorSymbol.Parameters.Where(p => usedByRemovedStatements.Contains(p) && !passedToInitializer.Contains(p)))
            {
                var property = FindBindableProperty(entityType, parameter);
                if (property != null && !assignedMembers.Contains(property.OriginalDefinition) && IsAssignableInConstructor(property, entityType))
                {
                    statements.Add(SyntaxFactory.ParseStatement($"this.{EscapeIdentifier(property.Name)} = {EscapeIdentifier(parameter.Name)};"));
                }
            }
        }

        return rewritten
            .WithExpressionBody(null)
            .WithSemicolonToken(default)
            .WithBody(SyntaxFactory.Block(baseAssignments.Concat(statements)));
    }

    /// <summary>
    /// Whether the constructor passes arguments to a constructor of a base class from another assembly, which its readonly
    /// counterpart (built from metadata) does not have.
    /// </summary>
    private static bool CallsMissingBaseConstructor(IMethodSymbol constructor, IReadOnlyDictionary<ITypeSymbol, string> generatedTypeNames,
        out ConstructorInitializerSyntax baseArguments)
    {
        baseArguments = (constructor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() as ConstructorDeclarationSyntax)?.Initializer;
        return baseArguments != null
               && baseArguments.IsKind(SyntaxKind.BaseConstructorInitializer)
               && baseArguments.ArgumentList.Arguments.Count > 0
               && constructor.ContainingType.BaseType is { } baseType
               && ExternalEntityEmitter.IsExternal(baseType)
               && generatedTypeNames.ContainsKey(baseType.OriginalDefinition);
    }

    /// <summary>
    /// Whether the readonly entity can have this constructor. EF Core binds constructor parameters to properties and does
    /// not set these properties again, so when <c>base(id)</c> sets a property that only the base class can set, keeping
    /// the constructor without the call would silently lose the value: EF Core must use another constructor.
    /// </summary>
    private static bool IsTransferableConstructor(IMethodSymbol constructor, Compilation compilation, IReadOnlyDictionary<ITypeSymbol, string> generatedTypeNames)
    {
        if (constructor.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not ConstructorDeclarationSyntax { Initializer: { } initializer })
        {
            return true;
        }

        var semanticModel = compilation.GetSemanticModel(initializer.SyntaxTree);
        if (initializer.IsKind(SyntaxKind.ThisConstructorInitializer))
        {
            return semanticModel.GetSymbolInfo(initializer).Symbol is not IMethodSymbol target
                   || SymbolEqualityComparer.Default.Equals(target, constructor)
                   || IsTransferableConstructor(target, compilation, generatedTypeNames);
        }

        return !CallsMissingBaseConstructor(constructor, generatedTypeNames, out _)
               || constructor.Parameters
                   .Where(ReferencedParameters(initializer, semanticModel).Contains)
                   .Select(parameter => FindBindableProperty(constructor.ContainingType, parameter))
                   .All(property => property == null || IsAssignableInConstructor(property, constructor.ContainingType));
    }

    /// <summary>
    /// Whether a parameterless constructor takes the place of this constructor, which is not copied: EF Core needs one
    /// when the entity does not declare it. Only the first constructor that is not copied is replaced.
    /// </summary>
    private static bool NeedsParameterlessConstructor(IMethodSymbol removed, Compilation compilation, IReadOnlyDictionary<ITypeSymbol, string> generatedTypeNames)
    {
        var constructors = removed.ContainingType.InstanceConstructors.Where(constructor => !constructor.IsImplicitlyDeclared).ToList();
        return constructors.All(constructor => constructor.Parameters.Length > 0)
               && SymbolEqualityComparer.Default.Equals(removed, constructors.First(constructor => !IsTransferableConstructor(constructor, compilation, generatedTypeNames)));
    }

    private static bool IsInsideLambdaOrLocalFunction(IOperation operation)
    {
        for (var current = operation.Parent; current != null; current = current.Parent)
        {
            if (current is IAnonymousFunctionOperation or ILocalFunctionOperation)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the statement writes a property whose setter becomes <c>init</c> in a way an init accessor does
    /// not allow: on another instance (<c>other.Number = ...</c>), or from a lambda or local function.
    /// </summary>
    private static bool WritesInitOnlyPropertyIllegally(SyntaxNode statement, SemanticModel semanticModel, MemberTransferPlan transferPlan) =>
        MemberTransferPlan.Operations(statement, semanticModel)
            .SelectMany(operation => operation.DescendantsAndSelf())
            .SelectMany(MemberTransferPlan.AssignmentTargets)
            .Any(target => target is IPropertyReferenceOperation reference
                           && transferPlan.BecomesInitOnly(reference.Property)
                           && (reference.Instance is not IInstanceReferenceOperation || IsInsideLambdaOrLocalFunction(target)));

    private static HashSet<IParameterSymbol> ReferencedParameters(SyntaxNode node, SemanticModel semanticModel) =>
        new(node == null
                ? []
                : node.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
                    .Select(name => semanticModel.GetSymbolInfo(name).Symbol)
                    .OfType<IParameterSymbol>(),
            SymbolEqualityComparer.Default);

    /// <summary>
    /// The property EF Core binds a constructor parameter to: the same type, and the first of the names EF Core
    /// tries, matched exactly: <c>name</c>, <c>Name</c>, <c>_name</c>, <c>_Name</c>, <c>m_name</c>, <c>m_Name</c>.
    /// </summary>
    private static IPropertySymbol FindBindableProperty(INamedTypeSymbol entityType, IParameterSymbol parameter)
    {
        var name = parameter.Name;
        var pascal = char.ToUpperInvariant(name[0]) + name.Substring(1);
        var candidateNames = new[] { name, pascal, "_" + name, "_" + pascal, "m_" + name, "m_" + pascal }.Distinct(StringComparer.Ordinal);

        foreach (var candidateName in candidateNames)
        {
            for (var type = entityType; type != null; type = type.BaseType)
            {
                var property = type.GetMembers(candidateName).OfType<IPropertySymbol>().FirstOrDefault(candidate =>
                    !candidate.IsStatic && SymbolEqualityComparer.Default.Equals(candidate.Type, parameter.Type));
                if (property != null)
                {
                    return property;
                }
            }
        }

        return null;
    }

    private static bool IsAssignableInConstructor(IPropertySymbol property, INamedTypeSymbol entityType)
    {
        if (SymbolEqualityComparer.Default.Equals(property.ContainingType.OriginalDefinition, entityType))
        {
            // A setter (which becomes init), or a get-only auto-property.
            return property.SetMethod != null
                   || property.ContainingType.GetMembers().OfType<IFieldSymbol>()
                       .Any(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property));
        }

        return property.SetMethod is { DeclaredAccessibility: not Accessibility.Private };
    }

    /// <summary>
    /// Copies of a property accessor must not call methods that are not copied: such a getter throws
    /// NotSupportedException (RDCTX003 explains why), such setter statements and initializers are removed.
    /// </summary>
    private static PropertyDeclarationSyntax RemoveCallsToRemovedMethods(PropertyDeclarationSyntax original, PropertyDeclarationSyntax rewritten,
        SemanticModel semanticModel, MemberTransferPlan transferPlan)
    {
        const string notSupported = "throw new global::System.NotSupportedException(\"This member depends on a method that is not part of the readonly entity (see warning RDCTX003).\")";

        if (original.ExpressionBody != null && ReferencesRemovedMethod(original.ExpressionBody, semanticModel, transferPlan))
        {
            rewritten = rewritten.WithExpressionBody(SyntaxFactory.ArrowExpressionClause(SyntaxFactory.ParseExpression(notSupported)));
        }

        if (original.Initializer != null && ReferencesRemovedMethod(original.Initializer, semanticModel, transferPlan))
        {
            rewritten = rewritten.WithInitializer(null).WithSemicolonToken(default);
        }

        if (original.AccessorList == null)
        {
            return rewritten;
        }

        var accessors = rewritten.AccessorList.Accessors.Select((accessor, index) =>
        {
            var originalAccessor = original.AccessorList.Accessors[index];
            if (!ReferencesRemovedMethod(originalAccessor, semanticModel, transferPlan))
            {
                return accessor;
            }

            if (originalAccessor.IsKind(SyntaxKind.GetAccessorDeclaration))
            {
                return accessor.WithBody(null)
                    .WithExpressionBody(SyntaxFactory.ArrowExpressionClause(SyntaxFactory.ParseExpression(notSupported)))
                    .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));
            }

            // The setter (init accessor) keeps the statements that do not call a removed method. The analysis runs
            // on the original statements; the kept ones are taken from the rewritten accessor at the same position.
            if (originalAccessor.Body == null)
            {
                return accessor.WithExpressionBody(null).WithSemicolonToken(default).WithBody(SyntaxFactory.Block());
            }

            var kept = PruneStatements(originalAccessor.Body.Statements, semanticModel, transferPlan)
                .Select(statement => accessor.Body.Statements[originalAccessor.Body.Statements.IndexOf((StatementSyntax)statement)]);
            return accessor.WithBody(SyntaxFactory.Block(kept));
        });

        return rewritten.WithAccessorList(rewritten.AccessorList.WithAccessors(SyntaxFactory.List(accessors)));
    }

    /// <summary>
    /// The statements (or expression bodies) that do not call a method which is not copied, nor depend on a
    /// local that a removed statement declares or writes (assignments, <c>out</c>/<c>ref</c> arguments, local
    /// functions). Repeated until nothing more is removed, so a local function used before its declaration and
    /// chains of dependent statements are handled regardless of order.
    /// </summary>
    private static IReadOnlyList<SyntaxNode> PruneStatements(IEnumerable<SyntaxNode> statements, SemanticModel semanticModel, MemberTransferPlan transferPlan)
    {
        var all = statements.ToList();
        var removed = new bool[all.Count];
        var removedLocals = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        bool changed;
        do
        {
            changed = false;
            for (var i = 0; i < all.Count; i++)
            {
                if (removed[i])
                {
                    continue;
                }

                var statement = all[i];
                var remove = transferPlan.ReferencesRemovedMethod(statement, semanticModel)
                             || WritesInitOnlyPropertyIllegally(statement, semanticModel, transferPlan)
                             || statement.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()
                                 .Any(name => semanticModel.GetSymbolInfo(name).Symbol is { } symbol && removedLocals.Contains(symbol));
                if (!remove)
                {
                    continue;
                }

                removed[i] = true;
                changed = true;
                foreach (var local in DeclaredOrWrittenLocals(statement, semanticModel))
                {
                    removedLocals.Add(local);
                }
            }
        }
        while (changed);

        return all.Where((_, index) => !removed[index]).ToList();
    }

    private static IEnumerable<ISymbol> DeclaredOrWrittenLocals(SyntaxNode statement, SemanticModel semanticModel)
    {
        foreach (var node in statement.DescendantNodesAndSelf())
        {
            var declared = node switch
            {
                VariableDeclaratorSyntax or SingleVariableDesignationSyntax or LocalFunctionStatementSyntax => semanticModel.GetDeclaredSymbol(node),
                _ => null
            };
            if (declared != null)
            {
                yield return declared;
            }
        }

        foreach (var operation in MemberTransferPlan.Operations(statement, semanticModel).SelectMany(o => o.DescendantsAndSelf()))
        {
            var written = MemberTransferPlan.AssignmentTargets(operation).ToList();
            if (operation is IArgumentOperation { Parameter.RefKind: RefKind.Out or RefKind.Ref } argument)
            {
                written.Add(argument.Value);
            }

            foreach (var target in written)
            {
                if (target is ILocalReferenceOperation local)
                {
                    yield return local.Local;
                }
            }
        }
    }

    private static bool ReferencesRemovedMethod(SyntaxNode node, SemanticModel semanticModel, MemberTransferPlan transferPlan) =>
        transferPlan.ReferencesRemovedMethod(node, semanticModel);

    private static string EntityItem(ITypeSymbol type) => $"entity '{type?.ToDisplayString()}'";

    private static Location GetIdentifierLocation(TypeDeclarationSyntax declaration) =>
        declaration?.Identifier.GetLocation() ?? Location.None;

    private static string ModifyEntitySyntax(EntityInfo entity,
        TypeDeclarationSyntax entitySyntax,
        HashSet<ITypeSymbol> processedEntities,
        IReadOnlyList<EntityInfo> allEntities,
        List<EntityInfo> additionalEntitiesToProcess,
        Compilation compilation,
        string commonNamespace,
        Dictionary<ITypeSymbol, string> generatedTypeNames,
        MemberTransferPlan transferPlan,
        ISet<ISymbol> collectionsKeepingTheirType,
        EntityClassifier classifier,
        EntityShape shape)
    {

        processedEntities.Add(entity.Type.OriginalDefinition);
        var sm = compilation.GetSemanticModel(entitySyntax.SyntaxTree);
        var rewriter = new PropertyInitializerRewriter(generatedTypeNames, sm, transferPlan);
        var readonlyClassName = GetReadonlyTypeName(entity.Type, generatedTypeNames);

        // Convert properties to init-only and navigation properties to IReadOnlyCollection<ReadOnlyEntity>, unless the
        // project keeps the original setters or collections (EntityShape).
        var modifiedMembers = entitySyntax.Members
            .Select(member =>
            {
                if (member is FieldDeclarationSyntax field)
                {
                    var fieldType = (TypeSyntax)new TypeReferenceRewriter(generatedTypeNames, sm).Visit(field.Declaration.Type);
                    var rewritten = (FieldDeclarationSyntax)rewriter.Visit(field);
                    rewritten = rewritten.WithDeclaration(rewritten.Declaration.WithType(fieldType));

                    // An initializer that calls a method which is not copied is dropped.
                    var variables = rewritten.Declaration.Variables
                        .Select((variable, index) => ReferencesRemovedMethod(field.Declaration.Variables[index].Initializer, sm, transferPlan)
                            ? variable.WithInitializer(null)
                            : variable);
                    return rewritten.WithDeclaration(rewritten.Declaration.WithVariables(SyntaxFactory.SeparatedList(variables)));
                }

                if (member is MethodDeclarationSyntax method)
                {
                    return transferPlan.IsTransferred(sm.GetDeclaredSymbol(method)) ? TransferMethod(method, rewriter, generatedTypeNames, sm) : null;
                }

                if (member is OperatorDeclarationSyntax operatorDeclaration)
                {
                    return transferPlan.IsTransferred(sm.GetDeclaredSymbol(operatorDeclaration))
                        ? ((OperatorDeclarationSyntax)rewriter.Visit(operatorDeclaration))
                            .WithReturnType((TypeSyntax)new TypeReferenceRewriter(generatedTypeNames, sm).Visit(operatorDeclaration.ReturnType))
                        : null;
                }

                if (member is ConversionOperatorDeclarationSyntax conversion)
                {
                    return transferPlan.IsTransferred(sm.GetDeclaredSymbol(conversion))
                        ? ((ConversionOperatorDeclarationSyntax)rewriter.Visit(conversion))
                            .WithType((TypeSyntax)new TypeReferenceRewriter(generatedTypeNames, sm).Visit(conversion.Type))
                        : null;
                }

                if (member is ConstructorDeclarationSyntax constructor)
                {
                    if (sm.GetDeclaredSymbol(constructor) is { } constructorSymbol && !IsTransferableConstructor(constructorSymbol, compilation, generatedTypeNames))
                    {
                        return NeedsParameterlessConstructor(constructorSymbol, compilation, generatedTypeNames)
                            ? SyntaxFactory.ParseMemberDeclaration($"{(entity.Type.IsSealed ? "private" : "protected")} {readonlyClassName}() {{ }}")
                            : null;
                    }

                    return TransferConstructor(constructor, (INamedTypeSymbol)entity.Type.OriginalDefinition, rewriter, sm, transferPlan, readonlyClassName, generatedTypeNames);
                }

                if (member is PropertyDeclarationSyntax prop)
                {
                    var declaredSymbol = sm.GetDeclaredSymbol(prop);
                    var propTypeSymbol = declaredSymbol?.Type ?? sm.GetTypeInfo(prop.Type).Type;
                    prop = RemoveCallsToRemovedMethods(prop, (PropertyDeclarationSyntax)rewriter.Visit(prop), sm, transferPlan);

                    // Handle navigation properties/entities (including collections and nullable refs)
                    var (navigationTargetSymbol, isCollection) = GetNavigationTargetType(propTypeSymbol);
                    navigationTargetSymbol ??= entity.NavigationProperties?.FirstOrDefault(p => p.Name == prop.Identifier.Text)?.Type;

                    if (navigationTargetSymbol != null && classifier.IsEntityType(navigationTargetSymbol))
                    {
                        var isNullableReference =
                            (propTypeSymbol?.NullableAnnotation == NullableAnnotation.Annotated && propTypeSymbol.IsReferenceType)
                            || (navigationTargetSymbol.NullableAnnotation == NullableAnnotation.Annotated && navigationTargetSymbol.IsReferenceType);

                        // If the navigation target is another entity, ensure it's added to the additional processing list
                        AddAdditionalEntity(navigationTargetSymbol, processedEntities, allEntities, additionalEntitiesToProcess, compilation);

                        var newNavigationType = navigationTargetSymbol.IsReferenceType
                            ? GetReadonlyTypeName(navigationTargetSymbol, generatedTypeNames)
                            : navigationTargetSymbol.Name;

                        TypeSyntax newTypeSyntax = isCollection
                            ? SyntaxFactory.ParseTypeName($"IReadOnlyCollection<{newNavigationType}>")
                            : SyntaxFactory.ParseTypeName(newNavigationType);

                        if (isNullableReference)
                        {
                            newTypeSyntax = SyntaxFactory.NullableType(newTypeSyntax);
                        }

                        // `List<Post> Posts { get; set; } = new();` would become `IReadOnlyCollection<ReadOnlyPost> Posts
                        // { get; init; } = new();`, which cannot create an interface. Spell out the concrete type of
                        // the original declaration instead; its type arguments are already rewritten at this point.
                        if (isCollection && prop.Initializer?.Value is ImplicitObjectCreationExpressionSyntax implicitCreation)
                        {
                            var concreteType = prop.Type is NullableTypeSyntax nullableType ? nullableType.ElementType : prop.Type;
                            var explicitCreation = SyntaxFactory.ObjectCreationExpression(concreteType.WithoutTrivia())
                                .WithArgumentList(implicitCreation.ArgumentList)
                                .WithInitializer(implicitCreation.Initializer)
                                .WithTriviaFrom(implicitCreation);
                            prop = prop.WithInitializer(prop.Initializer.WithValue(explicitCreation));
                        }

                        // A collection is exposed as IReadOnlyCollection<ReadOnlyX> only when every value the property
                        // produces converts to it. `ISet<Line> Lines => _set` would otherwise not compile (CS0266);
                        // such properties keep their original collection type with the element type rewritten.
                        if (!isCollection
                            || !shape.KeepsCollections
                            && CanExposeAsReadOnlyCollection((PropertyDeclarationSyntax)member, sm)
                            && (declaredSymbol == null || !collectionsKeepingTheirType.Contains(declaredSymbol.OriginalDefinition)))
                        {
                            prop = prop.WithType(newTypeSyntax);
                        }
                        else
                        {
                            // Built from the symbol rather than copied: the original syntax may be an alias
                            // (`using Lines = ICollection<Line>;`) that still names the mutable element type.
                            var collectionTypeName = ((INamedTypeSymbol)propTypeSymbol).OriginalDefinition.ToDisplayString(
                                SymbolDisplayFormat.FullyQualifiedFormat.WithGenericsOptions(SymbolDisplayGenericsOptions.None));
                            TypeSyntax keptTypeSyntax = SyntaxFactory.ParseTypeName($"{collectionTypeName}<{newNavigationType}>");
                            prop = prop.WithType(isNullableReference ? SyntaxFactory.NullableType(keptTypeSyntax) : keptTypeSyntax);
                        }
                    }

                    // Handle scalar properties and make them init-only
                    var setAccessor = prop.AccessorList?.Accessors.FirstOrDefault(a => a.Kind() == SyntaxKind.SetAccessorDeclaration);

                    if (setAccessor != null && !shape.KeepsSetters && !EntityClassifier.OverridesPropertyOfKeptBase(declaredSymbol))
                    {
                        var initAccessor = SyntaxFactory.AccessorDeclaration(SyntaxKind.InitAccessorDeclaration)
                            .WithModifiers(setAccessor.Modifiers)
                            .WithBody(setAccessor.Body)
                            .WithExpressionBody(setAccessor.ExpressionBody)
                            .WithSemicolonToken(setAccessor.SemicolonToken);

                        var accessorsWithoutSet = prop.AccessorList.Accessors
                            .Where(a => a.Kind() != SyntaxKind.SetAccessorDeclaration)
                            .Concat([initAccessor]);

                        return prop.WithAccessorList(
                            SyntaxFactory.AccessorList(
                                SyntaxFactory.List(accessorsWithoutSet)));
                    }

                    return prop;
                }

                return member;
            })
            .Where(member => member != null);

        // Update the class name to append "ReadOnly"
        var newIdentifier = SyntaxFactory.Identifier(readonlyClassName);

        modifiedMembers = modifiedMembers.Select(member =>
        {
            if (member is not ConstructorDeclarationSyntax constructor)
            {
                return member;
            }

            var ctorIdentifier = SyntaxFactory.Identifier(readonlyClassName)
                .WithTriviaFrom(constructor.Identifier);
            return constructor.WithIdentifier(ctorIdentifier);
        });

        // Create a new class declaration with the updated name and members. Readonly types are partial, so that
        // members can be added by hand in the project that owns the readonly context.
        var newEntitySyntax = entitySyntax
            .WithIdentifier(newIdentifier)
            .WithMembers(SyntaxFactory.List(modifiedMembers));
        if (!newEntitySyntax.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            newEntitySyntax = newEntitySyntax.AddModifiers(SyntaxFactory.Token(SyntaxKind.PartialKeyword));
        }

        // Positional record parameters declare properties: their types are rewritten like property types.
        if (entitySyntax is RecordDeclarationSyntax { ParameterList: not null } record)
        {
            newEntitySyntax = ((RecordDeclarationSyntax)newEntitySyntax).WithParameterList((ParameterListSyntax)rewriter.Visit(record.ParameterList));
        }

        var baseClassList = new List<BaseTypeSyntax>();
        var baseInterfaceList = new List<BaseTypeSyntax>();

        if (entitySyntax.BaseList?.Types.Count > 0)
        {
            foreach (var type in entitySyntax.BaseList.Types.ToArray())
            {
                var typeInfo = sm.GetTypeInfo(type.Type);

                // We can only create a readonly base type if we can find its syntax (i.e. it's part of the
                // source being generated). Skip interfaces/classes from external assemblies so we don't
                // emit invalid ReadOnly* inheritances.
                var referencedEntityClassOrInterface = SyntaxHelper.FindEntityClassOrInterface(type, compilation);
                if (referencedEntityClassOrInterface == null
                    && typeInfo.Type is INamedTypeSymbol { TypeKind: TypeKind.Class } externalBase
                    && generatedTypeNames.ContainsKey(externalBase.OriginalDefinition))
                {
                    // A base class from another assembly (a shared kernel's Entity<TId>), built from metadata.
                    baseClassList.Add(SyntaxFactory.SimpleBaseType(
                        ((TypeSyntax)new TypeReferenceRewriter(generatedTypeNames, sm).Visit(type.Type)).WithoutTrivia()));
                    continue;
                }

                // A framework base class (IdentityUser) stays as it is: its properties are mapped columns.
                if (referencedEntityClassOrInterface == null && EntityClassifier.IsKeptBaseType(typeInfo.Type))
                {
                    baseClassList.Add(SyntaxFactory.SimpleBaseType(
                        ((TypeSyntax)new TypeReferenceRewriter(generatedTypeNames, sm).Visit(type.Type)).WithoutTrivia()));
                    continue;
                }

                if (referencedEntityClassOrInterface == null)
                {
                    // An external interface (IEquatable<Order>) stays, with readonly type arguments, when the readonly
                    // type implements all of it; code such as ((IEquatable<Order>)this).Equals(other) needs it.
                    if (typeInfo.Type is INamedTypeSymbol { TypeKind: TypeKind.Interface } contract
                        && transferPlan.KeepsExternalInterface((INamedTypeSymbol)entity.Type.OriginalDefinition, contract))
                    {
                        baseInterfaceList.Add(SyntaxFactory.SimpleBaseType(
                            ((TypeSyntax)new TypeReferenceRewriter(generatedTypeNames, sm).Visit(type.Type)).WithoutTrivia()));
                    }

                    continue;
                }

                var existingAdditionalEntity = additionalEntitiesToProcess.FirstOrDefault(ae => SymbolEqualityComparer.Default.Equals(ae.Type, typeInfo.Type));

                if (existingAdditionalEntity == null)
                {
                    existingAdditionalEntity = CreateEntityInfoFromSyntaxTree(referencedEntityClassOrInterface, compilation);
                    additionalEntitiesToProcess.Add(existingAdditionalEntity);
                }

                if (!generatedTypeNames.ContainsKey(typeInfo.Type.OriginalDefinition))
                {
                    generatedTypeNames[typeInfo.Type.OriginalDefinition] = GetReadonlyTypeName(typeInfo.Type.Name);
                }
                // Rewritten from the syntax, so that a generic base keeps its (rewritten) type arguments:
                // Entity<OrderId> becomes ReadOnlyEntity<OrderId>.
                var readonlyType = SyntaxFactory.SimpleBaseType(
                    ((TypeSyntax)new TypeReferenceRewriter(generatedTypeNames, sm).Visit(type.Type)).WithoutTrivia());

                if (existingAdditionalEntity.SyntaxNode is InterfaceDeclarationSyntax)
                {
                    baseInterfaceList.Add(readonlyType);
                }
                else
                {
                    baseClassList.Add(readonlyType);
                }
            }

            var readonlyBaseTypes = baseClassList.Concat(baseInterfaceList).ToArray();
            if (readonlyBaseTypes.Length > 0)
            {
                newEntitySyntax = newEntitySyntax.WithBaseList(SyntaxFactory.BaseList().AddTypes(readonlyBaseTypes));
            }
            else
            {
                newEntitySyntax = newEntitySyntax.WithBaseList(null);
            }
        }

        // Each partial declaration is emitted to its own file, so it takes the usings of its own file.
        string[] requiredUsings = ["System", "System.Collections.Generic"];
        var combinedUsings = CombineUsings(entitySyntax, requiredUsings);

        var namespaceDeclaration = CreateGeneratedNamespace(commonNamespace, GetNamespaceScopedUsingLevels(entitySyntax, sm), newEntitySyntax);

        var compilationUnit = SyntaxFactory.CompilationUnit()
            .AddUsings(combinedUsings.ToArray())
            .AddMembers(namespaceDeclaration);

        // Return the modified entity code
        return WithNullableContext(compilationUnit, entitySyntax, sm).NormalizeWhitespace(eol: Environment.NewLine).ToFullString();
    }

    private static List<UsingDirectiveSyntax> CombineUsings(SyntaxNode entitySyntax, string[] requiredUsings)
    {
        var oldUsings = GetCompilationUnit(entitySyntax).Usings;
        var entityNameSpace = GetFullNamespaceName(entitySyntax);

        var usings = entityNameSpace == null
            ? requiredUsings
            : requiredUsings.Concat([entityNameSpace]);

        var missingUsings = usings
            .Where(u => oldUsings.All(existing => existing.Name != null && existing.Name.ToString() != u))
            .Select(u => SyntaxFactory.UsingDirective(SyntaxFactory.ParseName(u)))
            .ToList();

        missingUsings.AddRange(oldUsings.Select(WithoutNullableDirectives));
        missingUsings.Sort((a, b) => string.Compare(a.Name?.ToString(), b.Name?.ToString(), StringComparison.Ordinal));

        return missingUsings;
    }

    private static (ITypeSymbol navigationTarget, bool isCollection) GetNavigationTargetType(ITypeSymbol typeSymbol)
    {
        if (typeSymbol is INamedTypeSymbol { IsGenericType: true } namedType &&
            SymbolHelper.IsCollection(namedType.OriginalDefinition))
        {
            return (namedType.TypeArguments[0], true);
        }

        return (typeSymbol, false);
    }

    private static void AddAdditionalEntity(ITypeSymbol navigationTargetSymbol,
        ISet<ITypeSymbol> processedEntities,
        IReadOnlyList<EntityInfo> allEntities,
        List<EntityInfo> additionalEntitiesToProcess,
        Compilation compilation)
    {
        if (navigationTargetSymbol == null)
        {
            return;
        }

        if (processedEntities.Contains(navigationTargetSymbol.OriginalDefinition))
        {
            return;
        }

        if (allEntities.Any(x => SymbolEqualityComparer.Default.Equals(x.Type, navigationTargetSymbol)))
        {
            return;
        }

        if (additionalEntitiesToProcess.Any(ae => SymbolEqualityComparer.Default.Equals(ae.Type, navigationTargetSymbol)))
        {
            return;
        }

        var referencedEntityClass = SyntaxHelper.FindEntityClassOrInterface(navigationTargetSymbol);
        if (referencedEntityClass == null)
        {
            return;
        }

        var referencedEntityInfo = CreateEntityInfoFromSyntaxTree(referencedEntityClass, compilation);
        if (referencedEntityInfo != null)
        {
            additionalEntitiesToProcess.Add(referencedEntityInfo);
        }
    }

    /// <summary>
    /// The full name of the namespace a declaration is in, including enclosing namespace blocks
    /// (<c>namespace A { namespace B { ... } }</c> gives <c>A.B</c>), or null for the global namespace.
    /// </summary>
    private static string GetFullNamespaceName(SyntaxNode node)
    {
        if (node == null)
        {
            // An entity from another assembly has no declaration; the generated namespace follows the others.
            return null;
        }

        var names = node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
            .Select(namespaceDeclaration => namespaceDeclaration.Name.ToString())
            .Reverse()
            .ToArray();

        return names.Length == 0 ? null : string.Join(".", names);
    }

    private static CompilationUnitSyntax GetCompilationUnit(SyntaxNode node)
    {
        SyntaxNode currentNode = node;

        while (currentNode != null)
        {
            if (currentNode is CompilationUnitSyntax compilationUnit)
            {
                return compilationUnit;
            }

            currentNode = currentNode.Parent;
        }

        return null;
    }

    private sealed class PropertyInitializerRewriter(
        IReadOnlyDictionary<ITypeSymbol, string> typeNames, SemanticModel model, MemberTransferPlan transferPlan = null) : CSharpSyntaxRewriter
    {
        public override SyntaxNode VisitTypeArgumentList(TypeArgumentListSyntax node)
        {
            return new TypeReferenceRewriter(typeNames, model).Visit(node);
        }

        public override SyntaxNode VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
        {
            var rewritten = (MemberAccessExpressionSyntax)base.VisitMemberAccessExpression(node);
            var symbol = model.GetSymbolInfo(node).Symbol;
            var copiedMember = symbol is IPropertySymbol { IsStatic: true } property
                    && typeNames.ContainsKey(property.ContainingType.OriginalDefinition)
                    && !ExternalEntityEmitter.IsExternal(property.ContainingType)
                || symbol is IFieldSymbol { IsStatic: true } staticField
                    && typeNames.ContainsKey(staticField.ContainingType.OriginalDefinition)
                    && !ExternalEntityEmitter.IsExternal(staticField.ContainingType)
                || symbol is INamedTypeSymbol { ContainingType: not null } nestedType
                    && typeNames.ContainsKey(nestedType.ContainingType.OriginalDefinition)
                || symbol is IMethodSymbol { IsStatic: true } staticMethod
                    && transferPlan != null && transferPlan.IsTransferred(staticMethod);
            if (copiedMember
                && model.GetSymbolInfo(node.Expression).Symbol is ITypeSymbol receiverType
                && typeNames.TryGetValue(receiverType.OriginalDefinition, out var readonlyName))
            {
                return rewritten.WithExpression(RewriteTypeReceiver(node.Expression, readonlyName, typeNames, model));
            }

            return rewritten;
        }

        public override SyntaxNode VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var rewritten = (InvocationExpressionSyntax)base.VisitInvocationExpression(node);
            if (model.GetOperation(node) is INameOfOperation
                && node.ArgumentList.Arguments.Count == 1
                && model.GetSymbolInfo(node.ArgumentList.Arguments[0].Expression).Symbol is ITypeSymbol type
                && typeNames.TryGetValue(type.OriginalDefinition, out var readonlyName))
            {
                var argument = rewritten.ArgumentList.Arguments[0];
                return rewritten.WithArgumentList(rewritten.ArgumentList.WithArguments(
                    SyntaxFactory.SingletonSeparatedList(argument.WithExpression(
                        SyntaxFactory.IdentifierName(readonlyName).WithTriviaFrom(argument.Expression)))));
            }

            return rewritten;
        }

        public override SyntaxNode VisitParameter(ParameterSyntax node)
        {
            var rewritten = (ParameterSyntax)base.VisitParameter(node);
            return node.Type == null
                ? rewritten
                : rewritten.WithType((TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type));
        }

        public override SyntaxNode VisitLocalFunctionStatement(LocalFunctionStatementSyntax node)
        {
            var rewrittenReturnType = (TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.ReturnType);
            var rewritten = (LocalFunctionStatementSyntax)base.VisitLocalFunctionStatement(node);
            return rewritten.WithReturnType(rewrittenReturnType);
        }

        public override SyntaxNode VisitParenthesizedLambdaExpression(ParenthesizedLambdaExpressionSyntax node)
        {
            var rewritten = (ParenthesizedLambdaExpressionSyntax)base.VisitParenthesizedLambdaExpression(node);
            return node.ReturnType == null
                ? rewritten
                : rewritten.WithReturnType((TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.ReturnType));
        }

        public override SyntaxNode VisitDeclarationExpression(DeclarationExpressionSyntax node)
        {
            var rewrittenType = (TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type);
            var rewritten = (DeclarationExpressionSyntax)base.VisitDeclarationExpression(node);
            return rewritten.WithType(rewrittenType);
        }

        public override SyntaxNode VisitTypeConstraint(TypeConstraintSyntax node)
        {
            return node.WithType((TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type));
        }

        public override SyntaxNode VisitTypeOfExpression(TypeOfExpressionSyntax node)
        {
            return node.WithType((TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type));
        }

        public override SyntaxNode VisitVariableDeclaration(VariableDeclarationSyntax node)
        {
            var rewrittenType = (TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type);
            var rewritten = (VariableDeclarationSyntax)base.VisitVariableDeclaration(node);
            return rewritten.WithType(rewrittenType);
        }

        public override SyntaxNode VisitForEachStatement(ForEachStatementSyntax node)
        {
            var rewrittenType = (TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type);
            var rewritten = (ForEachStatementSyntax)base.VisitForEachStatement(node);
            return rewritten.WithType(rewrittenType);
        }

        public override SyntaxNode VisitFromClause(FromClauseSyntax node)
        {
            var rewritten = (FromClauseSyntax)base.VisitFromClause(node);
            return node.Type == null
                ? rewritten
                : rewritten.WithType((TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type));
        }

        public override SyntaxNode VisitJoinClause(JoinClauseSyntax node)
        {
            var rewritten = (JoinClauseSyntax)base.VisitJoinClause(node);
            return node.Type == null
                ? rewritten
                : rewritten.WithType((TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type));
        }

        public override SyntaxNode VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
        {
            var rewrittenType = (TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type);
            var rewritten = (ObjectCreationExpressionSyntax)base.VisitObjectCreationExpression(node);
            return rewritten.WithType(rewrittenType);
        }

        public override SyntaxNode VisitArrayCreationExpression(ArrayCreationExpressionSyntax node)
        {
            var rewrittenElementType = (TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type.ElementType);
            var rewritten = (ArrayCreationExpressionSyntax)base.VisitArrayCreationExpression(node);
            return rewritten.WithType(rewritten.Type.WithElementType(rewrittenElementType));
        }

        public override SyntaxNode VisitDefaultExpression(DefaultExpressionSyntax node)
        {
            return node.WithType((TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type));
        }

        public override SyntaxNode VisitDeclarationPattern(DeclarationPatternSyntax node)
        {
            var rewrittenType = (TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type);
            var rewritten = (DeclarationPatternSyntax)base.VisitDeclarationPattern(node);
            return rewritten.WithType(rewrittenType);
        }

        public override SyntaxNode VisitTypePattern(TypePatternSyntax node)
        {
            return node.WithType((TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type));
        }

        public override SyntaxNode VisitConstantPattern(ConstantPatternSyntax node)
        {
            return model.GetSymbolInfo(node.Expression).Symbol is ITypeSymbol
                ? node.WithExpression((ExpressionSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Expression))
                : base.VisitConstantPattern(node);
        }

        public override SyntaxNode VisitRecursivePattern(RecursivePatternSyntax node)
        {
            var rewritten = (RecursivePatternSyntax)base.VisitRecursivePattern(node);
            return node.Type == null
                ? rewritten
                : rewritten.WithType((TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type));
        }

        public override SyntaxNode VisitCastExpression(CastExpressionSyntax node)
        {
            var rewrittenType = (TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Type);
            var rewritten = (CastExpressionSyntax)base.VisitCastExpression(node);
            return rewritten.WithType(rewrittenType);
        }

        public override SyntaxNode VisitBinaryExpression(BinaryExpressionSyntax node)
        {
            var rewritten = (BinaryExpressionSyntax)base.VisitBinaryExpression(node);
            if (node.IsKind(SyntaxKind.AsExpression) || node.IsKind(SyntaxKind.IsExpression))
            {
                return rewritten.WithRight((TypeSyntax)new TypeReferenceRewriter(typeNames, model).Visit(node.Right));
            }

            return rewritten;
        }
    }

    /// <summary>
    /// The readonly type as the receiver of a static member access. A generic receiver keeps its (rewritten)
    /// type arguments: <c>Entity&lt;Guid&gt;.Create()</c> becomes <c>ReadOnlyEntity&lt;Guid&gt;.Create()</c>.
    /// </summary>
    private static ExpressionSyntax RewriteTypeReceiver(ExpressionSyntax receiver, string readonlyName,
        IReadOnlyDictionary<ITypeSymbol, string> typeNames, SemanticModel model)
    {
        var genericName = receiver switch
        {
            GenericNameSyntax generic => generic,
            QualifiedNameSyntax { Right: GenericNameSyntax generic } => generic,
            MemberAccessExpressionSyntax { Name: GenericNameSyntax generic } => generic,
            AliasQualifiedNameSyntax { Name: GenericNameSyntax generic } => generic,
            _ => null
        };

        return genericName != null
            ? ((ExpressionSyntax)new TypeReferenceRewriter(typeNames, model).Visit(genericName)).WithTriviaFrom(receiver)
            : SyntaxFactory.IdentifierName(readonlyName).WithTriviaFrom(receiver);
    }

    private sealed class TypeReferenceRewriter(IReadOnlyDictionary<ITypeSymbol, string> typeNames, SemanticModel model,
        bool keepsCollections = false) : CSharpSyntaxRewriter
    {
        public override SyntaxNode VisitIdentifierName(IdentifierNameSyntax node)
        {
            if (TryGetReadonlyName(model.GetSymbolInfo(node).Symbol as ITypeSymbol, out var readonlyName))
            {
                return SyntaxFactory.IdentifierName(readonlyName)
                    .WithTriviaFrom(node);
            }

            return base.VisitIdentifierName(node);
        }

        public override SyntaxNode VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
        {
            // Static members of entities from other assemblies are not rebuilt from metadata: keep the original type.
            if (model.GetSymbolInfo(node).Symbol is { IsStatic: true } staticMember
                && staticMember.ContainingType != null
                && ExternalEntityEmitter.IsExternal(staticMember.ContainingType)
                && TryGetReadonlyName(staticMember.ContainingType, out _))
            {
                return node;
            }

            if (TryGetReadonlyName(model.GetSymbolInfo(node.Expression).Symbol as ITypeSymbol, out var readonlyName))
            {
                return node.WithExpression(RewriteTypeReceiver(node.Expression, readonlyName, typeNames, model));
            }

            return base.VisitMemberAccessExpression(node);
        }

        public override SyntaxNode VisitQualifiedName(QualifiedNameSyntax node)
        {
            var typeSymbol = model.GetTypeInfo(node).Type ?? model.GetSymbolInfo(node).Symbol as ITypeSymbol;

            if (TryGetReadonlyName(typeSymbol, out var readonlyName))
            {
                return SyntaxFactory.IdentifierName(readonlyName).WithTriviaFrom(node);
            }

            return base.VisitQualifiedName(node);
        }

        private bool TryGetReadonlyName(ITypeSymbol type, out string readonlyName)
        {
            if (type != null && typeNames.TryGetValue(type.OriginalDefinition, out readonlyName))
            {
                return true;
            }

            readonlyName = string.Empty;
            return false;
        }

        public override SyntaxNode VisitConstructorDeclaration(ConstructorDeclarationSyntax node)
        {
            // Visit the original node first: its descendants must still belong to the semantic model's
            // syntax tree. Renaming first and visiting afterwards makes every GetSymbolInfo call in the
            // constructor (parameters, base(...) arguments, body) throw "Syntax node is not within syntax tree".
            var rewritten = (ConstructorDeclarationSyntax)base.VisitConstructorDeclaration(node);

            if (!typeNames.TryGetValue(model.GetDeclaredSymbol(node)?.ContainingType.OriginalDefinition, out var readonlyName))
            {
                return rewritten;
            }

            return rewritten.WithIdentifier(SyntaxFactory.Identifier(readonlyName)
                .WithTriviaFrom(node.Identifier));
        }

        public override SyntaxNode VisitGenericName(GenericNameSyntax node)
        {

            var updatedArguments = node.TypeArgumentList.Arguments
                .Select(arg => (TypeSyntax)Visit(arg) ?? arg)
                .ToArray();

            // A generated generic type (Entity<TId> -> ReadOnlyEntity<TId>) is renamed, keeping its type arguments.
            if (TryGetReadonlyName(model.GetSymbolInfo(node).Symbol as INamedTypeSymbol, out var readonlyGenericName))
            {
                return SyntaxFactory.GenericName(SyntaxFactory.Identifier(readonlyGenericName))
                    .WithTypeArgumentList(SyntaxFactory.TypeArgumentList(SyntaxFactory.SeparatedList(updatedArguments)))
                    .WithTriviaFrom(node);
            }

            // Special handling: ValueComparer<List<ReadOnlyX>> should align with generated IReadOnlyCollection properties.
            if (!keepsCollections && node.Identifier.Text == "ValueComparer" && node.TypeArgumentList.Arguments.Count == 1)
            {
                if (node.TypeArgumentList.Arguments[0] is GenericNameSyntax { Identifier.Text: "List" or "IList" or "ICollection" or "IEnumerable" } listArg
                    && listArg.TypeArgumentList.Arguments.Count == 1)
                {
                    // Rewrite the element type (so Translation -> ReadOnlyTranslation)
                    var elementType = listArg.TypeArgumentList.Arguments[0];
                    var rewrittenElementType = (TypeSyntax)Visit(elementType) ?? elementType;

                    var readOnlyCollection = SyntaxFactory.GenericName("IReadOnlyCollection")
                        .WithTypeArgumentList(SyntaxFactory.TypeArgumentList(
                            SyntaxFactory.SingletonSeparatedList(rewrittenElementType.WithTriviaFrom(elementType))));

                    return node.WithTypeArgumentList(SyntaxFactory.TypeArgumentList(SyntaxFactory.SingletonSeparatedList<TypeSyntax>(readOnlyCollection)))
                        .WithTriviaFrom(node);
                }
            }

            // Return the updated generic name
            if (!updatedArguments.SequenceEqual(node.TypeArgumentList.Arguments))
            {
                return node.WithTypeArgumentList(SyntaxFactory.TypeArgumentList(SyntaxFactory.SeparatedList(updatedArguments)))
                    .WithTriviaFrom(node);
            }

            return base.VisitGenericName(node);
        }
    }

    private static string GetReadonlyTypeName(ITypeSymbol type, IReadOnlyDictionary<ITypeSymbol, string> generatedTypeNames)
    {
        return type != null && generatedTypeNames.TryGetValue(type.OriginalDefinition, out var name)
            ? name
            : GetReadonlyTypeName(type?.Name ?? string.Empty);
    }

    private static string GetReadonlyTypeName(string typeName)
    {
        return $"ReadOnly{typeName}";
    }

    private static EntityInfo CreateEntityInfoFromSyntaxTree(TypeDeclarationSyntax entityTypeSyntax, Compilation compilation)
    {
        var model = compilation.GetSemanticModel(entityTypeSyntax.SyntaxTree);
        var type = model.GetDeclaredSymbol(entityTypeSyntax)?.OriginalDefinition;
        var navigationProperties = type?.GetMembers()
            .OfType<IPropertySymbol>()
            .Where(SymbolHelper.IsNavigationProperty)
            .ToList();

        return new EntityInfo
        {
            Type = type,
            NavigationProperties = navigationProperties,
            SyntaxNode = entityTypeSyntax
        };
    }

    private static CompilationUnitSyntax ModifyDbContextSyntax(DbContextInfo dbContext,
        ClassDeclarationSyntax dbContextSyntax, Compilation compilation, string commonNamespace,
        IReadOnlyDictionary<ITypeSymbol, string> types,
        IReadOnlyList<QueryableSet> queryableSets, bool registerConvention, EntityShape shape)
    {
        // Add the IReadOnlyDbContext interface to the BaseList
        var sm = compilation.GetSemanticModel(dbContextSyntax.SyntaxTree);
        var baseList = GetContextBaseList(dbContext, dbContextSyntax, sm, types) ?? SyntaxFactory.BaseList();
        var readonlyDbContextIdentifier = GetReadonlyTypeName(dbContext.TypeSymbol, types);
        var readonlyDbContextInterfaceName = $"I{readonlyDbContextIdentifier}";
        var newBaseList = baseList.AddTypes(SyntaxFactory.SimpleBaseType(SyntaxFactory.ParseTypeName($"I{readonlyDbContextIdentifier}")));

        var typeReferenceRewriter = new TypeReferenceRewriter(types, sm, shape.KeepsCollections);

        var newDbContextSyntax = WithoutGenerateReadOnlyAttribute(dbContextSyntax, (ClassDeclarationSyntax)typeReferenceRewriter.Visit(dbContextSyntax), sm);

        var withoutSaveMethods = GetCopiedContextMembers(dbContext, dbContextSyntax, newDbContextSyntax, sm, types, registerConvention);

        var newMethods = ReadonlyDbContextMethods;

        var allMembers = withoutSaveMethods.Concat(newMethods).ToList();

        var newIdentifier = SyntaxFactory.Identifier(readonlyDbContextIdentifier);

        var interfaceMembers = queryableSets
            .Select(set => SyntaxFactory.ParseMemberDeclaration(
                $"IQueryable<{set.ElementTypeName}> {readonlyDbContextInterfaceName}.{set.PropertyName} => {set.PropertyName};")!)
            .ToList();

        var setMethodText = $"IQueryable<TEntity> {readonlyDbContextInterfaceName}.Set<TEntity>() where TEntity : class => Set<TEntity>();";
        var setMethod = SyntaxFactory.ParseMemberDeclaration(setMethodText)!.NormalizeWhitespace();
        interfaceMembers.Add(setMethod);

        allMembers.AddRange(interfaceMembers);

        newDbContextSyntax = AddPartialKeyword(newDbContextSyntax)
            .WithIdentifier(newIdentifier)
            .WithMembers(SyntaxFactory.List(allMembers))
            .WithBaseList(newBaseList);

        string[] requiredUsings = ["Microsoft.EntityFrameworkCore", "System.Threading", "System.Threading.Tasks", "System", "System.Linq"];
        var combinedUsings = CombineUsings(dbContextSyntax, requiredUsings).ToArray();

        var namespaceDeclaration = CreateGeneratedNamespace(commonNamespace, GetNamespaceScopedUsingLevels(dbContextSyntax, sm), newDbContextSyntax)
            .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed)
            .NormalizeWhitespace();

        var compilationUnit = SyntaxFactory.CompilationUnit()
            .AddUsings(combinedUsings)
            .AddMembers(namespaceDeclaration);

        return WithNullableContext(compilationUnit, dbContextSyntax, sm);
    }

    /// <summary>
    /// The base types of the original context that its readonly counterpart keeps; null when none is left. Interfaces it
    /// cannot implement are left out: with <c>DbSet&lt;Order&gt; Orders { get; }</c>, <c>IApplicationDbContext</c> is a
    /// contract about the original entities, and <c>IReadOnlyXDbContext</c> takes its place. The type arguments of an
    /// ASP.NET Core Identity context are the readonly entities, otherwise the model would map both to the same table.
    /// </summary>
    private static BaseListSyntax GetContextBaseList(DbContextInfo dbContext, ClassDeclarationSyntax declaration, SemanticModel semanticModel,
        IReadOnlyDictionary<ITypeSymbol, string> types)
    {
        if (declaration.BaseList == null)
        {
            return null;
        }

        var kept = new List<BaseTypeSyntax>();
        foreach (var baseType in declaration.BaseList.Types)
        {
            var symbol = semanticModel.GetTypeInfo(baseType.Type).Type as INamedTypeSymbol;
            if (symbol is { TypeKind: TypeKind.Interface }
                && symbol.AllInterfaces.Add(symbol).Any(contract => !CanReadonlyContextImplement(dbContext, contract, types)))
            {
                continue;
            }

            kept.Add(IsIdentityContextOfReadonlyEntities(symbol, types)
                ? baseType.WithType((TypeSyntax)new TypeReferenceRewriter(types, semanticModel).Visit(baseType.Type))
                : baseType);
        }

        return kept.Count == 0 ? null : declaration.BaseList.WithTypes(SyntaxFactory.SeparatedList(kept));
    }

    /// <summary>
    /// <c>IdentityDbContext&lt;AppUser&gt;</c> where the readonly <c>AppUser</c> keeps the <c>IdentityUser</c> base class that
    /// the constraint of the type parameter asks for.
    /// </summary>
    private static bool IsIdentityContextOfReadonlyEntities(INamedTypeSymbol type, IReadOnlyDictionary<ITypeSymbol, string> types) =>
        type is { TypeKind: TypeKind.Class, IsGenericType: true }
        && type.ContainingNamespace?.ToDisplayString() == "Microsoft.AspNetCore.Identity.EntityFrameworkCore"
        && type.TypeArguments.Where(argument => types.ContainsKey(argument.OriginalDefinition)).All(HasKeptBaseType);

    private static bool HasKeptBaseType(ITypeSymbol type)
    {
        for (var baseType = type.BaseType; baseType != null; baseType = baseType.BaseType)
        {
            if (EntityClassifier.IsKeptBaseType(baseType))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<INamedTypeSymbol> ExplicitlyImplementedInterfaces(ISymbol member) => member switch
    {
        IPropertySymbol property => property.ExplicitInterfaceImplementations.Select(implemented => implemented.ContainingType),
        IMethodSymbol method => method.ExplicitInterfaceImplementations.Select(implemented => implemented.ContainingType),
        IEventSymbol @event => @event.ExplicitInterfaceImplementations.Select(implemented => implemented.ContainingType),
        _ => []
    };

    /// <summary>Whether a base type that the readonly context keeps brings in the interface.</summary>
    private static bool IsImplementedByReadonlyContext(DbContextInfo dbContext, INamedTypeSymbol contract, IReadOnlyDictionary<ITypeSymbol, string> types)
    {
        var type = dbContext.TypeSymbol;
        return type.BaseType?.AllInterfaces.Contains(contract, SymbolEqualityComparer.Default) == true
               || type.Interfaces
                   .Select(declared => declared.AllInterfaces.Add(declared))
                   .Where(contracts => contracts.All(candidate => CanReadonlyContextImplement(dbContext, candidate, types)))
                   .Any(contracts => contracts.Contains(contract, SymbolEqualityComparer.Default));
    }

    /// <summary>
    /// Whether the members of the original context that implement the interface still do in the readonly context: their
    /// signatures name no type that is replaced by a readonly one, and they are copied.
    /// </summary>
    private static bool CanReadonlyContextImplement(DbContextInfo dbContext, INamedTypeSymbol contract, IReadOnlyDictionary<ITypeSymbol, string> types)
    {
        foreach (var member in contract.GetMembers().Where(member => member is not IMethodSymbol { AssociatedSymbol: not null }))
        {
            var mentionsReplacedType = member switch
            {
                IPropertySymbol property => Mentions(property.Type) || property.Parameters.Any(parameter => Mentions(parameter.Type)),
                IMethodSymbol method => Mentions(method.ReturnType)
                                        || method.Parameters.Any(parameter => Mentions(parameter.Type))
                                        || method.TypeParameters.Any(parameter => parameter.ConstraintTypes.Any(Mentions)),
                IEventSymbol @event => Mentions(@event.Type),
                _ => false
            };
            if (mentionsReplacedType)
            {
                return false;
            }

            var isCopied = dbContext.TypeSymbol.FindImplementationForInterfaceMember(member) switch
            {
                // DbSets of entities without a readonly counterpart (RDCTX001).
                IPropertySymbol property => dbContext.ExternalEntities.All(external => external.DbSetProperty != property.Name),
                // The overloads of DbContext are overridden in the readonly context, others are left out.
                IMethodSymbol { Name: "SaveChanges" or "SaveChangesAsync" } method =>
                    method.IsOverride || !SymbolEqualityComparer.Default.Equals(method.ContainingType, dbContext.TypeSymbol),
                _ => true
            };
            if (!isCopied)
            {
                return false;
            }
        }

        return true;

        bool Mentions(ITypeSymbol type) => type switch
        {
            IArrayTypeSymbol array => Mentions(array.ElementType),
            INamedTypeSymbol named => types.ContainsKey(named.OriginalDefinition) || named.TypeArguments.Any(Mentions),
            _ => false
        };
    }

    /// <summary>
    /// The readonly context is not a context to generate a counterpart of: [GenerateReadOnly] of the original is not
    /// copied. The attributes are found in the original declaration, which the semantic model knows.
    /// </summary>
    private static ClassDeclarationSyntax WithoutGenerateReadOnlyAttribute(ClassDeclarationSyntax original, ClassDeclarationSyntax rewritten, SemanticModel semanticModel)
    {
        var names = new HashSet<string>(
            original.AttributeLists.SelectMany(list => list.Attributes)
                .Where(attribute => semanticModel.GetSymbolInfo(attribute).Symbol?.ContainingType?.ToDisplayString() == GenerationModeOptions.AttributeMetadataName)
                .Select(attribute => attribute.Name.ToString()),
            StringComparer.Ordinal);
        if (names.Count == 0)
        {
            return rewritten;
        }

        var lists = new List<AttributeListSyntax>();
        foreach (var list in rewritten.AttributeLists)
        {
            var kept = list.Attributes.Where(attribute => !names.Contains(attribute.Name.ToString())).ToList();
            if (kept.Count > 0)
            {
                lists.Add(list.WithAttributes(SyntaxFactory.SeparatedList(kept)));
            }
        }

        // The leading trivia (comments, #nullable) of the class belongs to its first attribute list.
        var trivia = rewritten.GetLeadingTrivia();
        return rewritten.WithAttributeLists(SyntaxFactory.List(lists)).WithLeadingTrivia(trivia);
    }

    /// <summary>
    /// Generates a partial declaration of the readonly context from another partial declaration
    /// of the original context (one that is not the discovered declaration with the base list).
    /// </summary>
    private static CompilationUnitSyntax GenerateDbContextPartSyntax(DbContextInfo dbContext,
        ClassDeclarationSyntax declaration, Compilation compilation, string commonNamespace,
        IReadOnlyDictionary<ITypeSymbol, string> types, bool registerConvention, EntityShape shape)
    {
        var semanticModel = compilation.GetSemanticModel(declaration.SyntaxTree);
        var rewriter = new TypeReferenceRewriter(types, semanticModel, shape.KeepsCollections);
        var rewritten = WithoutGenerateReadOnlyAttribute(declaration, (ClassDeclarationSyntax)rewriter.Visit(declaration), semanticModel);

        var part = AddPartialKeyword(rewritten)
            .WithIdentifier(SyntaxFactory.Identifier(GetReadonlyTypeName(dbContext.TypeSymbol, types)))
            .WithBaseList(GetContextBaseList(dbContext, declaration, semanticModel, types))
            .WithMembers(SyntaxFactory.List(GetCopiedContextMembers(dbContext, declaration, rewritten, semanticModel, types, registerConvention)));

        var namespaceDeclaration = CreateGeneratedNamespace(commonNamespace, GetNamespaceScopedUsingLevels(declaration, semanticModel), part);

        var compilationUnit = SyntaxFactory.CompilationUnit()
            .AddUsings(CombineUsings(declaration, ["Microsoft.EntityFrameworkCore"]).ToArray())
            .AddMembers(namespaceDeclaration);

        return WithNullableContext(compilationUnit, declaration, semanticModel);
    }

    /// <summary>
    /// Using directives declared inside the namespaces that enclose <paramref name="declaration"/>, one list per
    /// namespace block that has any, from the outermost to the innermost. Targets are fully qualified because the
    /// generated code lives in a different namespace, where a relative target could resolve differently.
    /// </summary>
    private static IReadOnlyList<IReadOnlyList<UsingDirectiveSyntax>> GetNamespaceScopedUsingLevels(SyntaxNode declaration, SemanticModel semanticModel)
    {
        var namespaceDeclarations = declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().ToList();
        var innermostNamespace = namespaceDeclarations.Count == 0 ? null : semanticModel.GetDeclaredSymbol(namespaceDeclarations[0]) as INamespaceSymbol;

        return namespaceDeclarations
            .AsEnumerable()
            .Reverse()
            .Where(namespaceDeclaration => namespaceDeclaration.Usings.Count > 0)
            .Select(namespaceDeclaration => (IReadOnlyList<UsingDirectiveSyntax>)WithNamespaceMemberAliases(
                namespaceDeclaration,
                declaration,
                namespaceDeclaration.Usings.Select(directive => WithoutNullableDirectives(QualifyUsingDirective(directive, semanticModel))).ToList(),
                innermostNamespace,
                semanticModel))
            .ToList();
    }

    /// <summary>
    /// In the original code, a simple type name is looked up in the declaration's namespace (and each enclosing
    /// one) before the usings of that namespace block: with <c>namespace Shop.Domain { using Lib; ... }</c>,
    /// <c>Token</c> is <c>Shop.Domain.Token</c> even if <c>Lib</c> has a <c>Token</c>. The generated code lives in
    /// another namespace and imports <c>Shop.Domain</c> at file level, below the copied block usings, so
    /// <c>Lib.Token</c> would win silently. For every type of an imported namespace whose name the original lookup
    /// finds earlier, an alias to that earlier type is added to the block (an alias wins over imports).
    /// Generic types cannot be aliased; such a conflict remains.
    /// </summary>
    private static List<UsingDirectiveSyntax> WithNamespaceMemberAliases(BaseNamespaceDeclarationSyntax namespaceDeclaration,
        SyntaxNode declaration, List<UsingDirectiveSyntax> usings, INamespaceSymbol innermostNamespace, SemanticModel semanticModel)
    {
        // Only names the copied declaration uses can need an alias.
        var usedNames = new HashSet<string>(
            declaration.DescendantNodes().OfType<IdentifierNameSyntax>().Select(name => name.Identifier.ValueText), StringComparer.Ordinal);

        if (innermostNamespace == null || semanticModel.GetDeclaredSymbol(namespaceDeclaration) is not INamespaceSymbol blockNamespace)
        {
            return usings;
        }

        // Namespaces whose members the original lookup checks before the usings of this block.
        var precedingNamespaces = new List<INamespaceSymbol>();
        for (var current = innermostNamespace; current is { IsGlobalNamespace: false }; current = current.ContainingNamespace)
        {
            precedingNamespaces.Add(current);
            if (SymbolEqualityComparer.Default.Equals(current, blockNamespace))
            {
                break;
            }
        }

        var aliases = new Dictionary<string, UsingDirectiveSyntax>(StringComparer.Ordinal);
        foreach (var directive in namespaceDeclaration.Usings.Where(d => d.Alias == null && !d.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)))
        {
            if (semanticModel.GetSymbolInfo(directive.Name).Symbol is not INamespaceSymbol importedNamespace)
            {
                continue;
            }

            foreach (var importedType in importedNamespace.GetTypeMembers().Where(type => type.Arity == 0))
            {
                if (aliases.ContainsKey(importedType.Name)
                    || !usedNames.Contains(importedType.Name)
                    || !semanticModel.Compilation.IsSymbolAccessibleWithin(importedType, semanticModel.Compilation.Assembly))
                {
                    continue;
                }

                var earlierType = precedingNamespaces
                    .Select(ns => ns.GetTypeMembers(importedType.Name, 0).FirstOrDefault())
                    .FirstOrDefault(type => type != null);
                // A file-local type cannot be referenced from the generated file: no alias for it.
                if (earlierType != null
                    && !earlierType.IsFileLocal
                    && semanticModel.Compilation.IsSymbolAccessibleWithin(earlierType, semanticModel.Compilation.Assembly)
                    && !SymbolEqualityComparer.Default.Equals(earlierType, importedType))
                {
                    aliases[importedType.Name] = SyntaxFactory.UsingDirective(
                        SyntaxFactory.NameEquals(EscapeIdentifier(importedType.Name)),
                        SyntaxFactory.ParseName(earlierType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
                }
            }
        }

        if (aliases.Count == 0)
        {
            return usings;
        }

        // A user alias with the same name is shadowed by the namespace member in the original lookup too.
        return usings
            .Where(directive => directive.Alias == null || !aliases.ContainsKey(directive.Alias.Name.Identifier.ValueText))
            .Concat(aliases.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value))
            .ToList();
    }

    /// <summary>
    /// The generated namespace containing <paramref name="members"/>, with the original namespace-scoped usings.
    /// Usings of inner namespace blocks take precedence over those of outer blocks (an inner import or alias wins
    /// over an outer one with the same name instead of making it ambiguous), so each level keeps its own block:
    /// <c>namespace Shop { using Outer; namespace Generated { using Inner; ... } }</c>. Nested blocks declare the
    /// same namespace as <c>namespace Shop.Generated</c>. With a single level the output is a single block.
    /// When the generated namespace has fewer segments than there are levels, the outermost levels share the
    /// first block, where an inner alias or import still replaces an outer one with the same alias or target.
    /// </summary>
    private static NamespaceDeclarationSyntax CreateGeneratedNamespace(string commonNamespace,
        IReadOnlyList<IReadOnlyList<UsingDirectiveSyntax>> usingLevels, MemberDeclarationSyntax member)
    {
        var segments = commonNamespace.Split('.');
        var levels = usingLevels.ToList();
        while (levels.Count > segments.Length)
        {
            levels[1] = MergeUsingLevels(levels[0], levels[1]);
            levels.RemoveAt(0);
        }

        if (levels.Count <= 1)
        {
            return SyntaxFactory.NamespaceDeclaration(SyntaxFactory.ParseName(commonNamespace))
                .WithUsings(SyntaxFactory.List(levels.FirstOrDefault() ?? []))
                .AddMembers(member);
        }

        // The first block takes the leading segments, every other block one segment: A.B.C with two levels
        // gives `namespace A.B { <outer> namespace C { <inner> } }`.
        var blockNames = new List<string> { string.Join(".", segments.Take(segments.Length - levels.Count + 1)) };
        blockNames.AddRange(segments.Skip(segments.Length - levels.Count + 1));

        NamespaceDeclarationSyntax block = null;
        for (var i = levels.Count - 1; i >= 0; i--)
        {
            var namespaceDeclaration = SyntaxFactory.NamespaceDeclaration(SyntaxFactory.ParseName(blockNames[i]))
                .WithUsings(SyntaxFactory.List(levels[i]));
            block = namespaceDeclaration.AddMembers(block == null ? member : block);
        }

        return block;
    }

    private static IReadOnlyList<UsingDirectiveSyntax> MergeUsingLevels(IReadOnlyList<UsingDirectiveSyntax> outer, IReadOnlyList<UsingDirectiveSyntax> inner)
    {
        var innerKeys = new HashSet<string>(inner.Select(GetUsingKey), StringComparer.Ordinal);
        return outer.Where(directive => !innerKeys.Contains(GetUsingKey(directive))).Concat(inner).ToList();
    }

    private static string GetUsingKey(UsingDirectiveSyntax directive)
    {
        return directive.Alias != null
            ? "alias " + directive.Alias.Name.Identifier.ValueText
            : (directive.StaticKeyword.IsKind(SyntaxKind.StaticKeyword) ? "static " : "") + directive.Name;
    }

    /// <summary>
    /// A <c>#nullable</c> directive at the top of the original file is leading trivia of its first using.
    /// Copying it along with the (re-sorted) usings would place it at an arbitrary point of the generated
    /// file; the nullable context is set explicitly by <see cref="WithNullableContext"/> instead.
    /// </summary>
    /// <summary>
    /// Removes <c>#region</c> and <c>#if</c> directives with their counterparts. They are trivia of the members around them,
    /// so a member that is not copied takes one half of the pair with it. The code of the active branch is kept.
    /// </summary>
    private sealed class PairedDirectiveRemover : CSharpSyntaxRewriter
    {
        public override SyntaxTrivia VisitTrivia(SyntaxTrivia trivia) => trivia.Kind() switch
        {
            SyntaxKind.RegionDirectiveTrivia or SyntaxKind.EndRegionDirectiveTrivia
                or SyntaxKind.IfDirectiveTrivia or SyntaxKind.ElifDirectiveTrivia or SyntaxKind.ElseDirectiveTrivia
                or SyntaxKind.EndIfDirectiveTrivia or SyntaxKind.DisabledTextTrivia => default,
            _ => base.VisitTrivia(trivia)
        };
    }

    private static UsingDirectiveSyntax WithoutNullableDirectives(UsingDirectiveSyntax directive)
    {
        var trivia = directive.GetLeadingTrivia();
        var filtered = trivia.Where(t => !t.IsKind(SyntaxKind.NullableDirectiveTrivia)).ToArray();
        return filtered.Length == trivia.Count ? directive : directive.WithLeadingTrivia(filtered);
    }

    /// <summary>
    /// Generated sources are compiled with nullable annotations disabled unless they say otherwise.
    /// EF Core reads nullable reference type metadata to decide whether properties, navigations and
    /// complex properties are required, so the generated types must keep the annotation context of
    /// the code they were copied from. Only annotations are enabled: warnings in generated code
    /// would not be actionable for the user.
    /// </summary>
    private static CompilationUnitSyntax WithNullableContext(CompilationUnitSyntax compilationUnit, SyntaxNode originalDeclaration, SemanticModel semanticModel)
    {
        compilationUnit = (CompilationUnitSyntax)new PairedDirectiveRemover().Visit(compilationUnit);

        static bool AnnotationsEnabled(SemanticModel model, int position) =>
            (model.GetNullableContext(position) & NullableContext.AnnotationsEnabled) != 0;

        // The copied usings come from the original file and from the namespaces around the declaration; each
        // keeps the annotation context it had there, which can differ from the declaration's own context.
        var copiedUsings = GetCompilationUnit(originalDeclaration).Usings
            .Concat(originalDeclaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().SelectMany(ns => ns.Usings));
        var usingsAnnotated = copiedUsings.Any(directive => AnnotationsEnabled(semanticModel, directive.SpanStart));
        var declarationAnnotated = AnnotationsEnabled(semanticModel, originalDeclaration.SpanStart);

        if (!usingsAnnotated && !declarationAnnotated)
        {
            return compilationUnit;
        }

        var enable = SyntaxFactory.ParseLeadingTrivia("#nullable enable annotations" + Environment.NewLine);
        compilationUnit = compilationUnit.WithLeadingTrivia(enable.AddRange(compilationUnit.GetLeadingTrivia()));

        if (declarationAnnotated)
        {
            return compilationUnit;
        }

        // Annotations are needed for the usings only: switch them off again before the generated type.
        var typeDeclaration = compilationUnit.DescendantNodes().OfType<BaseTypeDeclarationSyntax>().First();
        var disable = SyntaxFactory.ParseLeadingTrivia("#nullable disable" + Environment.NewLine);
        return compilationUnit.ReplaceNode(typeDeclaration,
            typeDeclaration.WithLeadingTrivia(disable.AddRange(typeDeclaration.GetLeadingTrivia())));
    }

    private static UsingDirectiveSyntax QualifyUsingDirective(UsingDirectiveSyntax directive, SemanticModel semanticModel)
    {
        if (directive.Name == null || semanticModel.GetSymbolInfo(directive.Name).Symbol is not INamespaceOrTypeSymbol target)
        {
            return directive;
        }

        // Alias targets must use System.String/System.Int32 rather than predefined type keywords.
        // Nullable annotations of type arguments are kept: `using Names = List<string?>;` must not lose the `?`.
        var format = SymbolDisplayFormat.FullyQualifiedFormat
            .WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
                                      | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
        var qualifiedName = SyntaxFactory.ParseName(target.ToDisplayString(format)).WithTriviaFrom(directive.Name);
        return directive.WithName(qualifiedName);
    }

    /// <summary>
    /// Members of an original context declaration that are copied to the readonly context:
    /// everything except the SaveChanges overloads (replaced by throwing ones) and DbSets of external entities.
    /// A copied <c>ConfigureConventions</c> override registers the store names convention (<see cref="StoreNamesConventionEmitter"/>).
    /// </summary>
    private static IEnumerable<MemberDeclarationSyntax> GetCopiedContextMembers(DbContextInfo dbContext, ClassDeclarationSyntax original,
        ClassDeclarationSyntax declaration, SemanticModel semanticModel, IReadOnlyDictionary<ITypeSymbol, string> types, bool registerConvention)
    {
        // Explicit implementations of interfaces that the readonly context does not implement go with the interface.
        var members = declaration.Members
            .Where((_, index) => index >= original.Members.Count
                || !ExplicitlyImplementedInterfaces(semanticModel.GetDeclaredSymbol(original.Members[index]))
                    .Any(contract => !IsImplementedByReadonlyContext(dbContext, contract, types)));
        var externalDbSetNames = new HashSet<string>(dbContext.ExternalEntities.Select(e => e.DbSetProperty), StringComparer.Ordinal);

        return members
            .Where(member => member is not MethodDeclarationSyntax { Identifier.Text: "SaveChanges" or "SaveChangesAsync" })
            .Where(member => member is not PropertyDeclarationSyntax prop || !externalDbSetNames.Contains(prop.Identifier.ValueText))
            .Select(member => registerConvention ? StoreNamesConventionEmitter.WithRegistration(member) : member);
    }

    private static IReadOnlyList<ClassDeclarationSyntax> GetOtherPartialDeclarations(INamedTypeSymbol typeSymbol, ClassDeclarationSyntax primaryDeclaration)
    {
        return typeSymbol.DeclaringSyntaxReferences
            .Select(reference => reference.GetSyntax())
            .OfType<ClassDeclarationSyntax>()
            .Where(declaration => declaration.SyntaxTree != primaryDeclaration.SyntaxTree || declaration.Span != primaryDeclaration.Span)
            .ToList();
    }

    private static ClassDeclarationSyntax AddPartialKeyword(ClassDeclarationSyntax classDeclaration)
    {
        if (!classDeclaration.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            // Add the partial modifier
            classDeclaration = classDeclaration
                .AddModifiers(SyntaxFactory.Token(SyntaxKind.PartialKeyword));
        }

        return classDeclaration;
    }

    private static MemberDeclarationSyntax[] CreateReadonlyDbContextMethods()
    {
        var methods = new[]
        {
            """
            public sealed override int SaveChanges()
            {
                throw new NotSupportedException("Saving changes is not supported by a readonly db context.");
            }
            """,
            """
            public sealed override int SaveChanges(bool acceptAllChangesOnSuccess)
            {
                throw new NotSupportedException("Saving changes is not supported by a readonly db context.");
            }
            """,
            """
            public sealed override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException("Saving changes is not supported by a readonly db context.");
            }
            """,
            """
            public sealed override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
            {
                throw new NotSupportedException("Saving changes is not supported by a readonly db context.");
            }
            """
        };

        return methods.Select(m => SyntaxFactory.ParseMemberDeclaration(m)!.NormalizeWhitespace()).ToArray();
    }

    private static string GenerateReadOnlyDbContextInterface(string readonlyDbContextName,
        DbContextInfo dbContext, Compilation compilation, string commonNamespace, IReadOnlyList<QueryableSet> queryableSets)
    {
        var interfaceName = $"I{readonlyDbContextName}";

        var interfaceMembers = queryableSets
            .Select(set => SyntaxFactory.ParseMemberDeclaration($"IQueryable<{set.ElementTypeName}> {set.PropertyName} {{ get; }}")!)
            .ToList();

        const string setMethodText = "IQueryable<TEntity> Set<TEntity>() where TEntity : class;";
        var setMethod = SyntaxFactory.ParseMemberDeclaration(setMethodText)!.NormalizeWhitespace();
        interfaceMembers.Add(setMethod);
        const string databasePropertyText = "DatabaseFacade Database { get; }";
        var databaseProperty = SyntaxFactory.ParseMemberDeclaration(databasePropertyText)!.NormalizeWhitespace();
        interfaceMembers.Add(databaseProperty);

        var newBaseList = SyntaxFactory.BaseList(SyntaxFactory.SeparatedList(
        [
            (BaseTypeSyntax)SyntaxFactory.SimpleBaseType(SyntaxFactory.ParseTypeName("IDisposable"))!,
            SyntaxFactory.SimpleBaseType(SyntaxFactory.ParseTypeName("IAsyncDisposable"))!
        ]));

        // Create the interface declaration
        var interfaceDeclaration = SyntaxFactory.InterfaceDeclaration(interfaceName)
            .AddModifiers(SyntaxFactory.Token(SyntaxKind.PublicKeyword), SyntaxFactory.Token(SyntaxKind.PartialKeyword))
            .WithBaseList(newBaseList)
            .AddMembers(interfaceMembers.ToArray());

        var namespaceDeclaration = SyntaxFactory.NamespaceDeclaration(SyntaxFactory.ParseName(commonNamespace))
            .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed)
            .AddMembers(interfaceDeclaration)
            .NormalizeWhitespace();

        var combinedUsings = CombineUsings(dbContext.SyntaxNode, ["Microsoft.EntityFrameworkCore", "Microsoft.EntityFrameworkCore.Infrastructure", "System", "System.Linq"]);

        // The copied usings may contain annotated aliases (`using Names = List<string?>;`).
        var compilationUnit = WithNullableContext(
            SyntaxFactory.CompilationUnit()
                .AddUsings(combinedUsings.ToArray())
                .AddMembers(namespaceDeclaration),
            dbContext.SyntaxNode,
            compilation.GetSemanticModel(dbContext.SyntaxNode.SyntaxTree));

        // Convert the syntax tree to a string
        return compilationUnit.NormalizeWhitespace(eol: Environment.NewLine).ToFullString();
    }

    private static string ModifyEntityConfigSyntax(IReadOnlyDictionary<ITypeSymbol, string> typeNames,
        ClassDeclarationSyntax configSyntax, Compilation compilation, string commonNamespace, string readonlyEntityConfigTypeName, EntityShape shape)
    {
        var newIdentifier = SyntaxFactory.Identifier(readonlyEntityConfigTypeName);
        var sm = compilation.GetSemanticModel(configSyntax.SyntaxTree);

        var typeReferenceRewriter = new TypeReferenceRewriter(typeNames, sm, shape.KeepsCollections);

        var newConfigSyntax = (ClassDeclarationSyntax)typeReferenceRewriter.Visit(configSyntax);

        // Update class declaration with new base type
        newConfigSyntax = newConfigSyntax.WithIdentifier(newIdentifier);

        var combinedUsings = CombineUsings(configSyntax, ["System.Collections.Generic"]);

        var namespaceDeclaration = CreateGeneratedNamespace(commonNamespace, GetNamespaceScopedUsingLevels(configSyntax, sm), newConfigSyntax)
            .WithTrailingTrivia(SyntaxFactory.CarriageReturnLineFeed)
            .NormalizeWhitespace();

        var compilationUnit = SyntaxFactory.CompilationUnit()
            .AddUsings(combinedUsings.ToArray())
            .AddMembers(namespaceDeclaration);

        return WithNullableContext(compilationUnit, configSyntax, sm).NormalizeWhitespace(eol: Environment.NewLine).ToFullString();
    }
}
