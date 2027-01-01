using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using ReadonlyDbContextGenerator.Helpers;
using ReadonlyDbContextGenerator.Model;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ReadonlyDbContextGenerator;

/// <summary>
/// Decides which types get a readonly counterpart.
/// <list type="bullet">
/// <item>Entities listed by the contexts (DbSets, owned types), and reference types with source in the project.</item>
/// <item>Classes from another assembly that holds entities of a context (a domain project): their readonly
/// counterparts are built from metadata (<see cref="ExternalEntityEmitter"/>).</item>
/// <item>Not converted types: a type EF Core stores through a value conversion (strongly typed ids and smart enums
/// declared as classes) is a scalar, not an entity, so it keeps its original type. Its converters keep matching it,
/// and static data such as smart enum instances keeps working.</item>
/// </list>
/// </summary>
internal sealed class EntityClassifier
{
    private readonly HashSet<ITypeSymbol> _listedEntities;
    private readonly HashSet<ITypeSymbol> _convertedTypes;
    private readonly HashSet<ITypeSymbol> _mappedTypes;
    private readonly HashSet<IAssemblySymbol> _entityAssemblies;

    private EntityClassifier(IReadOnlyList<EntityInfo> entities, HashSet<ITypeSymbol> convertedTypes, HashSet<ITypeSymbol> mappedTypes)
    {
        _convertedTypes = convertedTypes;
        _mappedTypes = mappedTypes;
        _listedEntities = new HashSet<ITypeSymbol>(entities.Select(entity => entity.Type.OriginalDefinition), SymbolEqualityComparer.Default);
        _listedEntities.UnionWith(mappedTypes);
        _entityAssemblies = new HashSet<IAssemblySymbol>(
            entities.Where(entity => entity.Type.DeclaringSyntaxReferences.Length == 0).Select(entity => entity.Type.ContainingAssembly).Where(assembly => assembly != null),
            SymbolEqualityComparer.Default);
    }

    public static EntityClassifier Create(IReadOnlyList<EntityInfo> entities, IEnumerable<SyntaxNode> contextAndConfigurationSyntax, GenerationAnalysis analysis,
        ModelManifestSet manifests = null)
    {
        var converted = FindConvertedTypes(contextAndConfigurationSyntax, analysis);
        var mapped = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);

        // A manifest knows exactly which types the model maps as entities and which it stores through a conversion,
        // also when that is configured where the generator does not look (a base context or a convention elsewhere).
        foreach (var name in manifests?.ConvertedTypeNames ?? [])
        {
            if (analysis.Compilation.GetTypeByMetadataName(name) is { IsReferenceType: true, SpecialType: SpecialType.None } type)
            {
                converted.Add(type.OriginalDefinition);
            }
        }

        foreach (var name in manifests?.MappedTypeNames ?? [])
        {
            if (analysis.Compilation.GetTypeByMetadataName(name) is { } type)
            {
                mapped.Add(type.OriginalDefinition);
            }
        }

        return new EntityClassifier(entities, converted, mapped);
    }

    /// <summary>The same classification for more listed entities: converted types do not depend on them.</summary>
    public EntityClassifier WithEntities(IReadOnlyList<EntityInfo> entities) => new(entities, _convertedTypes, _mappedTypes);

    public bool IsConverted(ITypeSymbol type) => type != null && _convertedTypes.Contains(type.OriginalDefinition);

    /// <summary>Whether a navigation-like member of this type points at an entity that gets a readonly counterpart.</summary>
    public bool IsEntityType(ITypeSymbol type)
    {
        if (type == null || !type.IsReferenceType || IsConverted(type))
        {
            return false;
        }

        if (_listedEntities.Contains(type.OriginalDefinition) || SyntaxHelper.FindEntityClassOrInterface(type) != null)
        {
            return true;
        }

        return IsExternalClass(type) && _entityAssemblies.Contains(type.ContainingAssembly);
    }

    /// <summary>
    /// Whether a base type of an entity gets a readonly counterpart: base classes with source, and base classes from
    /// other non-framework assemblies (a shared kernel's <c>Entity&lt;TId&gt;</c>).
    /// </summary>
    public bool IsGeneratedBaseType(ITypeSymbol baseType) =>
        baseType != null && !IsConverted(baseType)
        && (SyntaxHelper.FindEntityClassOrInterface(baseType) != null || IsExternalClass(baseType));

    /// <summary>
    /// Fluent API methods whose type arguments (or <c>typeof</c> arguments, in their non-generic forms) name entity
    /// types: a derived TPH type that only <c>HasValue&lt;CardPayment&gt;</c> mentions has no DbSet and no navigation
    /// pointing at it, but the readonly model needs its counterpart.
    /// </summary>
    private static readonly HashSet<string> EntityTypeMethods = new(StringComparer.Ordinal)
    {
        "Entity", "SharedTypeEntity", "HasValue", "HasBaseType", "HasOne", "HasMany", "OwnsOne", "OwnsMany", "Owned",
        "HasForeignKey", "HasPrincipalKey", "UsingEntity", "ComplexProperty", "ApplyConfiguration"
    };

    /// <summary>Entity types named by Fluent API calls in contexts and configurations (see <see cref="EntityTypeMethods"/>).</summary>
    public IReadOnlyList<INamedTypeSymbol> FindConfiguredEntityTypes(IEnumerable<SyntaxNode> contextAndConfigurationSyntax, GenerationAnalysis analysis)
    {
        var result = new List<INamedTypeSymbol>();
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var operation in analysis.Operations(contextAndConfigurationSyntax))
        {
            if (operation is not IInvocationOperation invocation
                || !EntityTypeMethods.Contains(invocation.TargetMethod.Name)
                || !SymbolHelper.IsEfCoreSymbol(invocation.TargetMethod))
            {
                continue;
            }

            foreach (var typeArgument in invocation.TargetMethod.TypeArguments)
            {
                Add(typeArgument);
            }

            foreach (var argument in invocation.Arguments)
            {
                if (argument.Value is ITypeOfOperation typeOf)
                {
                    Add(typeOf.TypeOperand);
                }
            }
        }

        return result;

        void Add(ITypeSymbol type)
        {
            if (type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsStatic: false, SpecialType: SpecialType.None } named
                && !IsConverted(named)
                && (SyntaxHelper.FindEntityClassOrInterface(named) != null || IsExternalClass(named))
                && seen.Add(named.OriginalDefinition))
            {
                result.Add((INamedTypeSymbol)named.OriginalDefinition);
            }
        }
    }

    /// <summary>A class or record declared in a referenced, non-framework assembly.</summary>
    public static bool IsExternalClass(ITypeSymbol type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsStatic: false, SpecialType: SpecialType.None } named
        && named.DeclaringSyntaxReferences.Length == 0
        && named.ContainingAssembly != null
        && !IsFrameworkAssembly(named.ContainingAssembly);

    /// <summary>
    /// A framework base class of an entity (<c>IdentityUser</c>) that the readonly counterpart derives from as well: its
    /// properties are mapped columns, and types such as <c>IdentityDbContext&lt;TUser&gt;</c> require it. It needs a
    /// parameterless constructor and no abstract members, which the readonly counterpart may not implement.
    /// </summary>
    public static bool IsKeptBaseType(ITypeSymbol baseType)
    {
        if (baseType is not INamedTypeSymbol { TypeKind: TypeKind.Class, SpecialType: SpecialType.None, IsStatic: false } named
            || named.DeclaringSyntaxReferences.Length > 0
            || named.ContainingAssembly == null
            || !IsFrameworkAssembly(named.ContainingAssembly)
            || !named.InstanceConstructors.Any(constructor => constructor.Parameters.Length == 0
                && constructor.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal))
        {
            return false;
        }

        for (var type = named; type != null; type = type.BaseType)
        {
            if (type.GetMembers().Any(member => member.IsAbstract))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether the property overrides one of a base class that is kept as it is (<see cref="IsKeptBaseType"/>): the
    /// override must have the same accessors, so its setter does not become <c>init</c>.
    /// </summary>
    public static bool OverridesPropertyOfKeptBase(IPropertySymbol property)
    {
        var root = property;
        while (root?.OverriddenProperty != null)
        {
            root = root.OverriddenProperty;
        }

        return root != null && !SymbolEqualityComparer.Default.Equals(root, property) && IsKeptBaseType(root.ContainingType);
    }

    private static bool IsFrameworkAssembly(IAssemblySymbol assembly)
    {
        var name = assembly.Identity.Name;
        return name is "mscorlib" or "netstandard" or "System" || name.StartsWith("System.", StringComparison.Ordinal)
               || name.StartsWith("Microsoft.", StringComparison.Ordinal);
    }

    /// <summary>
    /// Types EF Core stores through a value conversion: the model type of a <c>ValueConverter&lt;TModel, TProvider&gt;</c>
    /// declared in the project, the type of a property configured with <c>HasConversion</c>, and the type of
    /// <c>Properties&lt;T&gt;()</c> or <c>Properties(typeof(T))</c> in <c>ConfigureConventions</c>.
    /// </summary>
    private static HashSet<ITypeSymbol> FindConvertedTypes(IEnumerable<SyntaxNode> contextAndConfigurationSyntax, GenerationAnalysis analysis)
    {
        var result = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var valueConverter = analysis.ValueConverter;
        if (valueConverter == null)
        {
            return result;
        }

        foreach (var modelType in analysis.SourceConverterModelTypes)
        {
            AddReferenceType(modelType);
        }

        foreach (var invocation in analysis.Operations(contextAndConfigurationSyntax).OfType<IInvocationOperation>())
        {
            if (invocation.TargetMethod.Name == "HasConversion"
                && invocation.Instance?.Type is INamedTypeSymbol { IsGenericType: true } builder
                && builder.TypeArguments.Length == 1)
            {
                AddReferenceType(builder.TypeArguments[0]);
            }
            else if (invocation.TargetMethod.Name == "HasConversion" && SymbolHelper.IsEfCoreSymbol(invocation.TargetMethod))
            {
                // A non-generic PropertyBuilder (Property("Id")): the type of the property it configures, and the model
                // type of a converter given as an instance, a type argument or a typeof.
                AddReferenceType(SymbolHelper.ConfiguredPropertyOfReceivers(invocation)?.Type);

                var converters = invocation.TargetMethod.TypeArguments
                    .Concat(invocation.Arguments.Select(argument => argument.Value switch
                    {
                        ITypeOfOperation typeOf => typeOf.TypeOperand,
                        IConversionOperation conversion => conversion.Operand.Type,
                        var value => value.Type,
                    }));
                foreach (var converter in converters)
                {
                    AddReferenceType(SymbolHelper.ValueConverterModelType(converter, valueConverter));
                }
            }
            else if (invocation.TargetMethod is { Name: "Properties", IsGenericMethod: true, TypeArguments.Length: 1 })
            {
                AddReferenceType(invocation.TargetMethod.TypeArguments[0]);
            }
            else if (invocation.TargetMethod is { Name: "Properties", IsGenericMethod: false }
                     && SymbolHelper.IsEfCoreSymbol(invocation.TargetMethod)
                     && invocation.Arguments.FirstOrDefault()?.Value is ITypeOfOperation typeOf)
            {
                // Properties(typeof(CustomerId)) in ConfigureConventions.
                AddReferenceType(typeOf.TypeOperand);
            }
        }

        return result;

        void AddReferenceType(ITypeSymbol type)
        {
            if (type is { IsReferenceType: true, SpecialType: SpecialType.None })
            {
                result.Add(type.OriginalDefinition);
            }
        }
    }
}
