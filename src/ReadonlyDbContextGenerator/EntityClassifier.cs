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
    private const string ValueConverterMetadataName = "Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter`2";

    private readonly HashSet<ITypeSymbol> _listedEntities;
    private readonly HashSet<ITypeSymbol> _convertedTypes;
    private readonly HashSet<IAssemblySymbol> _entityAssemblies;

    private EntityClassifier(HashSet<ITypeSymbol> listedEntities, HashSet<ITypeSymbol> convertedTypes, HashSet<IAssemblySymbol> entityAssemblies)
    {
        _listedEntities = listedEntities;
        _convertedTypes = convertedTypes;
        _entityAssemblies = entityAssemblies;
    }

    public static EntityClassifier Create(IReadOnlyList<EntityInfo> entities, IEnumerable<SyntaxNode> contextAndConfigurationSyntax, Compilation compilation,
        ModelManifestSet manifests = null)
    {
        var listed = new HashSet<ITypeSymbol>(entities.Select(entity => entity.Type.OriginalDefinition), SymbolEqualityComparer.Default);
        var assemblies = new HashSet<IAssemblySymbol>(
            entities.Where(entity => entity.Type.DeclaringSyntaxReferences.Length == 0).Select(entity => entity.Type.ContainingAssembly).Where(assembly => assembly != null),
            SymbolEqualityComparer.Default);
        var converted = FindConvertedTypes(contextAndConfigurationSyntax, compilation);

        // A manifest knows exactly which types the model maps as entities and which it stores through a conversion,
        // also when that is configured where the generator does not look (a base context or a convention elsewhere).
        foreach (var name in manifests?.ConvertedTypeNames ?? [])
        {
            if (compilation.GetTypeByMetadataName(name) is { IsReferenceType: true, SpecialType: SpecialType.None } type)
            {
                converted.Add(type.OriginalDefinition);
            }
        }

        foreach (var name in manifests?.EntityTypeNames ?? [])
        {
            if (compilation.GetTypeByMetadataName(name) is { } type)
            {
                listed.Add(type.OriginalDefinition);
            }
        }

        return new EntityClassifier(listed, converted, assemblies);
    }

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
    public IReadOnlyList<INamedTypeSymbol> FindConfiguredEntityTypes(IEnumerable<SyntaxNode> contextAndConfigurationSyntax, Compilation compilation)
    {
        var result = new List<INamedTypeSymbol>();
        var seen = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var syntax in contextAndConfigurationSyntax)
        {
            var semanticModel = compilation.GetSemanticModel(syntax.SyntaxTree);
            foreach (var operation in MemberTransferPlan.Operations(syntax, semanticModel).SelectMany(o => o.DescendantsAndSelf()))
            {
                if (operation is not IInvocationOperation invocation
                    || !EntityTypeMethods.Contains(invocation.TargetMethod.Name)
                    || invocation.TargetMethod.ContainingNamespace?.ToDisplayString() is not { } methodNamespace
                    || !methodNamespace.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal))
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
    private static HashSet<ITypeSymbol> FindConvertedTypes(IEnumerable<SyntaxNode> contextAndConfigurationSyntax, Compilation compilation)
    {
        var result = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var valueConverter = compilation.GetTypeByMetadataName(ValueConverterMetadataName);
        if (valueConverter == null)
        {
            return result;
        }

        foreach (var type in AllSourceTypes(compilation.Assembly.GlobalNamespace))
        {
            for (var current = type.BaseType; current != null; current = current.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, valueConverter))
                {
                    AddReferenceType(current.TypeArguments[0]);
                    break;
                }
            }
        }

        foreach (var syntax in contextAndConfigurationSyntax)
        {
            var semanticModel = compilation.GetSemanticModel(syntax.SyntaxTree);
            foreach (var operation in MemberTransferPlan.Operations(syntax, semanticModel).SelectMany(o => o.DescendantsAndSelf()))
            {
                if (operation is not IInvocationOperation invocation)
                {
                    continue;
                }

                if (invocation.TargetMethod.Name == "HasConversion"
                    && invocation.Instance?.Type is INamedTypeSymbol { IsGenericType: true } builder
                    && builder.TypeArguments.Length == 1)
                {
                    AddReferenceType(builder.TypeArguments[0]);
                }
                else if (invocation.TargetMethod.Name == "HasConversion"
                         && invocation.TargetMethod.ContainingNamespace?.ToDisplayString().StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) == true)
                {
                    // A non-generic PropertyBuilder (Property("Id")): the type of the property it configures, and the model
                    // type of a converter given as an instance, a type argument or a typeof.
                    for (var receiver = invocation.Instance as IInvocationOperation; receiver != null; receiver = receiver.Instance as IInvocationOperation)
                    {
                        if (ExternalEntityEmitter.ConfiguredProperty(receiver) is { } property)
                        {
                            AddReferenceType(property.Type);
                            break;
                        }
                    }

                    var converters = invocation.TargetMethod.TypeArguments
                        .Concat(invocation.Arguments.Select(argument => argument.Value switch
                        {
                            ITypeOfOperation typeOf => typeOf.TypeOperand,
                            IConversionOperation conversion => conversion.Operand.Type,
                            var value => value.Type,
                        }));
                    foreach (var converter in converters)
                    {
                        for (var current = converter as INamedTypeSymbol; current != null; current = current.BaseType)
                        {
                            if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, valueConverter))
                            {
                                AddReferenceType(current.TypeArguments[0]);
                                break;
                            }
                        }
                    }
                }
                else if (invocation.TargetMethod is { Name: "Properties", IsGenericMethod: true, TypeArguments.Length: 1 })
                {
                    AddReferenceType(invocation.TargetMethod.TypeArguments[0]);
                }
                else if (invocation.TargetMethod is { Name: "Properties", IsGenericMethod: false }
                         && invocation.TargetMethod.ContainingNamespace?.ToDisplayString().StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) == true
                         && invocation.Arguments.FirstOrDefault()?.Value is ITypeOfOperation typeOf)
                {
                    // Properties(typeof(CustomerId)) in ConfigureConventions.
                    AddReferenceType(typeOf.TypeOperand);
                }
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

    private static IEnumerable<INamedTypeSymbol> AllSourceTypes(INamespaceSymbol namespaceSymbol)
    {
        foreach (var type in namespaceSymbol.GetTypeMembers())
        {
            foreach (var nested in WithNested(type))
            {
                yield return nested;
            }
        }

        foreach (var child in namespaceSymbol.GetNamespaceMembers())
        {
            foreach (var type in AllSourceTypes(child))
            {
                yield return type;
            }
        }

        static IEnumerable<INamedTypeSymbol> WithNested(INamedTypeSymbol type)
        {
            yield return type;
            foreach (var nested in type.GetTypeMembers().SelectMany(WithNested))
            {
                yield return nested;
            }
        }
    }
}
