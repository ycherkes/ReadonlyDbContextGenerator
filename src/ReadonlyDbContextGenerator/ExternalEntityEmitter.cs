using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;
using ReadonlyDbContextGenerator.Diagnostics;
using ReadonlyDbContextGenerator.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ReadonlyDbContextGenerator;

/// <summary>
/// Builds the readonly counterpart of an entity declared in another assembly (a domain project) from its metadata.
/// <para>
/// A referenced assembly has no source, so nothing is copied: the type is rebuilt from symbols of a compilation
/// that imports private members too (<see cref="MetadataImportOptions.All"/>), which shows private setters,
/// auto-property backing fields and private fields. Stored properties keep their accessors (setters become
/// <c>init</c>), collection navigations become <c>IReadOnlyCollection&lt;ReadOnlyX&gt;</c> over their backing field,
/// private fields are kept for <c>HasField</c> and <c>Property("_x")</c>, and EF Core and data-annotation attributes
/// are copied. Behaviour cannot be: method and accessor bodies exist only as IL. A computed property that a
/// readonly context or configuration references gets a getter that throws (RDCTX004), unless the user declares
/// it in their own part of the <c>partial</c> readonly type.
/// </para>
/// </summary>
internal sealed class ExternalEntityEmitter
{
    private static readonly string[] CopiedAttributeNamespaces =
    [
        "System.ComponentModel.DataAnnotations",
        "System.ComponentModel.DataAnnotations.Schema",
        "Microsoft.EntityFrameworkCore"
    ];

    private readonly GenerationAnalysis _analysis;
    private readonly Dictionary<string, string> _readonlyNameByMetadataName;
    private readonly EntityClassifier _classifier;
    private readonly string _namespace;
    private readonly Dictionary<string, Location> _referencedMembers;
    private readonly ModelManifestSet _manifests;
    private readonly Dictionary<string, string> _configuredFields = new(StringComparer.Ordinal);
    private readonly HashSet<IAssemblySymbol> _reportedReferenceAssemblies = new(SymbolEqualityComparer.Default);

    private readonly EntityShapes _shapes;

    public ExternalEntityEmitter(GenerationAnalysis analysis, IReadOnlyDictionary<ITypeSymbol, string> generatedTypeNames,
        EntityClassifier classifier, string generatedNamespace, IEnumerable<SyntaxNode> contextAndConfigurationSyntax,
        ModelManifestSet manifests, EntityShapes shapes)
    {
        _shapes = shapes;
        _manifests = manifests ?? ModelManifestSet.Empty;
        _analysis = analysis;
        _readonlyNameByMetadataName = generatedTypeNames.ToDictionary(pair => SymbolHelper.GetFullMetadataName(pair.Key), pair => pair.Value, StringComparer.Ordinal);
        _classifier = classifier;
        _namespace = generatedNamespace;
        var syntaxNodes = contextAndConfigurationSyntax.ToList();
        _referencedMembers = FindReferencedExternalMembers(syntaxNodes);
        FindConfiguredFields(syntaxNodes);
    }

    public static bool IsExternal(ITypeSymbol type) => type.DeclaringSyntaxReferences.Length == 0;

    /// <summary>A reference assembly (<c>[assembly: ReferenceAssembly]</c>) has no private members to read.</summary>
    private static bool IsReferenceAssembly(IAssemblySymbol assembly) =>
        assembly != null && assembly.GetAttributes().Any(attribute =>
            attribute.AttributeClass is { Name: "ReferenceAssemblyAttribute" } attributeClass
            && attributeClass.ContainingNamespace?.ToDisplayString() == "System.Runtime.CompilerServices");

    public (string HintName, string Source) Emit(INamedTypeSymbol type, string readonlyName, string hintName, Action<Diagnostic> reportDiagnostic)
    {
        if (IsReferenceAssembly(type.ContainingAssembly) && _reportedReferenceAssemblies.Add(type.ContainingAssembly))
        {
            reportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.ExternalEntityFromReferenceAssembly, Location.None, type.ContainingAssembly.Name));
        }

        var metadataName = SymbolHelper.GetFullMetadataName(type);
        var view = _analysis.AllMembersCompilation.GetTypeByMetadataName(metadataName) ?? type;
        var userPart = FindUserPart(readonlyName, type.Arity);
        var userMembers = new HashSet<string>(userPart?.GetMembers().Where(m => !m.IsImplicitlyDeclared).Select(m => m.Name) ?? [], StringComparer.Ordinal);

        var fields = view.GetMembers().OfType<IFieldSymbol>().Where(field => !field.IsStatic && !field.IsConst && !field.IsImplicitlyDeclared).ToList();
        var members = new StringBuilder();
        var shape = _shapes.Of(type);

        // EF Core materializes the entity through a parameterless constructor and the property accessors. Readonly
        // counterparts of derived types call it, so it is private only in sealed types. It stays public when the original is:
        // copied code creates such types (a default value in a conversion, new Settings()).
        if (userPart == null || !userPart.InstanceConstructors.Any(c => c.Parameters.Length == 0 && !c.IsImplicitlyDeclared))
        {
            var isPublic = !view.IsAbstract && view.InstanceConstructors.Any(c =>
                c.Parameters.Length == 0 && c.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public);
            members.AppendLine($"    {(isPublic ? "public" : view.IsSealed ? "private" : "protected")} {readonlyName}() {{ }}");
        }

        // Members of types that this project cannot name (internal to the other assembly) cannot be declared here.
        foreach (var field in fields.Where(field => !field.Name.StartsWith("<", StringComparison.Ordinal) && !userMembers.Contains(field.Name) && CanRender(field.Type)))
        {
            // Field initializers are IL only. A collection field gets an empty collection, as the original most likely does,
            // so an unloaded navigation is empty rather than null; a field declared nullable stays null.
            var initializer = !IsAnnotated(field.Type) && CollectionInitializer(field.Type) is { } collection ? " = " + collection : string.Empty;
            members.Append(Oblivious(field.Type,
                Attributes(field.GetAttributes(), "    ")
                + $"    {Accessibility(field.DeclaredAccessibility)} {(field.IsReadOnly ? "readonly " : "")}{Render(field.Type)} {Escape(field.Name)}{initializer};" + Environment.NewLine));
        }

        foreach (var property in view.GetMembers().OfType<IPropertySymbol>()
                     .Where(p => !p.IsStatic && !p.IsIndexer && !p.IsImplicitlyDeclared && p.ExplicitInterfaceImplementations.Length == 0)
                     .Where(p => !userMembers.Contains(p.Name) && CanRender(p.Type)))
        {
            var declaration = EmitProperty(view, property, fields, readonlyName, shape, reportDiagnostic);
            if (declaration != null)
            {
                members.Append(Oblivious(property.Type, Attributes(property.GetAttributes(), "    ") + declaration + Environment.NewLine));
            }
        }

        var source = new StringBuilder();
        source.AppendLine("#nullable enable annotations");
        // The methods that use the private fields are not reproduced; EF Core may still map the fields.
        source.AppendLine("#pragma warning disable CS0169, CS0414, CS0649");
        source.AppendLine("using System;");
        source.AppendLine("using System.Collections.Generic;");
        source.AppendLine();
        source.AppendLine($"namespace {_namespace}");
        source.AppendLine("{");
        source.Append(Attributes(TypeAttributes(view, readonlyName, reportDiagnostic), "    "));
        source.Append(EntityTypeConfigurationAttribute(view));
        source.AppendLine($"    {Header(view, readonlyName)}");
        source.AppendLine("    {");
        source.Append(Indent(members.ToString()));
        source.AppendLine("    }");
        source.AppendLine("}");
        return (hintName, source.ToString());
    }

    /// <summary>
    /// Whether this project can name a type as <see cref="Render"/> writes it: an internal type of the other assembly
    /// with a readonly counterpart is written as the counterpart, which this project declares.
    /// </summary>
    private bool CanRender(ITypeSymbol type) => type switch
    {
        ITypeParameterSymbol => true,
        IArrayTypeSymbol array => CanRender(array.ElementType),
        INamedTypeSymbol named => named.TypeArguments.All(CanRender) && (TryGetReadonlyName(named, out _) || IsAccessible(named.OriginalDefinition)),
        _ => IsAccessible(type)
    };

    private bool IsAccessible(ITypeSymbol type) =>
        _analysis.AllMembersCompilation.IsSymbolAccessibleWithin(type, _analysis.AllMembersCompilation.Assembly);

    private string EmitProperty(INamedTypeSymbol type, IPropertySymbol property, IReadOnlyList<IFieldSymbol> fields, string readonlyName,
        EntityShape shape, Action<Diagnostic> reportDiagnostic)
    {
        var accessibility = Accessibility(property.DeclaredAccessibility) + VirtualModifiers(property);
        var isCollectionNavigation = TryGetCollectionNavigationElement(property.Type, out var element);
        var exposesReadOnlyCollection = isCollectionNavigation && !shape.KeepsCollections;
        var propertyType = exposesReadOnlyCollection
            ? $"global::System.Collections.Generic.IReadOnlyCollection<{Render(element)}>{(IsAnnotated(property.Type) ? "?" : "")}"
            : Render(property.Type);
        var name = Escape(property.Name);
        var keepsSetter = shape.KeepsSetters && property.SetMethod is { IsInitOnly: false };
        var setter = keepsSetter || EntityClassifier.OverridesPropertyOfKeptBase(property) ? "set" : "init";

        // An auto-property: a stored value with the original accessors; a setter becomes init unless setters are kept.
        if (fields.Any(field => field.Name == $"<{property.Name}>k__BackingField"))
        {
            var accessors = new StringBuilder("{ ");
            accessors.Append(AccessorAccessibility(property, property.GetMethod)).Append("get; ");
            if (property.SetMethod != null)
            {
                accessors.Append(AccessorAccessibility(property, property.SetMethod)).Append(setter).Append("; ");
            }

            accessors.Append('}');

            // A collection navigation starts empty, as the original most likely does, unless it is declared nullable.
            var emptyCollection = !isCollectionNavigation || IsAnnotated(property.Type) ? null
                : exposesReadOnlyCollection ? $"new global::System.Collections.Generic.List<{Render(element)}>()"
                : CollectionInitializer(property.Type);
            var initializer = emptyCollection == null ? "" : $" = {emptyCollection};";
            return $"{accessibility} {propertyType} {name} {accessors}{initializer}";
        }

        // A property over the field a model manifest names, a field configured explicitly (HasField, [BackingField]),
        // or one EF Core finds by convention (_lines, _Lines, m_lines, m_Lines, lines).
        var backingField = (_manifests.FieldOf(type, property.Name) ?? ConfiguredField(type, property)) is { } knownField
            ? fields.FirstOrDefault(f => f.Name == knownField) ?? FindInheritedField(type, knownField)
            : null;
        backingField ??= BackingFieldCandidates(property.Name)
            .Select(candidate => fields.FirstOrDefault(f => f.Name == candidate) ?? FindInheritedField(type, candidate))
            .FirstOrDefault(f => f != null);
        if (backingField != null)
        {
            if (isCollectionNavigation && keepsSetter)
            {
                // The same type as without the setter (see below).
                var isReadOnlyField = IsReadOnlyCollection(backingField.Type);
                var converts = _analysis.AllMembersCompilation.HasImplicitConversion(backingField.Type, property.Type);
                var keepsType = !exposesReadOnlyCollection || (!isReadOnlyField && converts);
                var declaredType = keepsType ? Render(property.Type) : propertyType;
                var cast = (keepsType ? converts : isReadOnlyField) ? "" : $"({declaredType})";
                if (CollectionSetterBody(property, backingField, element, keepsType) is { } body)
                {
                    return $"{accessibility} {declaredType} {name} {{ {AccessorAccessibility(property, property.GetMethod)}get => {cast}{Escape(backingField.Name)}; {AccessorAccessibility(property, property.SetMethod)}set {body} }}";
                }
            }

            if (exposesReadOnlyCollection)
            {
                if (IsReadOnlyCollection(backingField.Type))
                {
                    return $"{accessibility} {propertyType} {name} => {Escape(backingField.Name)};";
                }

                // A collection that is not read-only (Bag<T> : ICollection<T>) cannot be cast to IReadOnlyCollection<T>:
                // the property keeps its own type, with readonly elements.
                if (_analysis.AllMembersCompilation.HasImplicitConversion(backingField.Type, property.Type))
                {
                    return $"{accessibility} {Render(property.Type)} {name} => {Escape(backingField.Name)};";
                }

                // The original casts as well (IReadOnlyCollection<T> Lines => (IReadOnlyCollection<T>)_lines).
                return $"{accessibility} {propertyType} {name} => ({propertyType}){Escape(backingField.Name)};";
            }

            // The field converts to the property type (List<IDomainEvent> to IReadOnlyCollection<IDomainEvent>).
            if (_analysis.AllMembersCompilation.HasImplicitConversion(backingField.Type, property.Type))
            {
                // EF Core maps a scalar property by convention only when it has a setter: keep it, as init.
                if (property.SetMethod != null && _analysis.AllMembersCompilation.HasImplicitConversion(property.Type, backingField.Type))
                {
                    var field = Escape(backingField.Name);
                    // Only an init accessor can assign a readonly field.
                    setter = backingField.IsReadOnly && keepsSetter ? "init" : setter;
                    return $"{accessibility} {propertyType} {name} {{ {AccessorAccessibility(property, property.GetMethod)}get => {field}; {AccessorAccessibility(property, property.SetMethod)}{setter} => {field} = value; }}";
                }

                return $"{accessibility} {propertyType} {name} => {Escape(backingField.Name)};";
            }

            if (isCollectionNavigation)
            {
                // The original casts as well (ICollection<T> Lines => (ICollection<T>)_lines).
                return $"{accessibility} {propertyType} {name} => ({propertyType}){Escape(backingField.Name)};";
            }
        }

        // A settable property without a field of its own: keep it as stored data.
        if (property.SetMethod != null)
        {
            return $"{accessibility} {propertyType} {name} {{ {AccessorAccessibility(property, property.GetMethod)}get; {AccessorAccessibility(property, property.SetMethod)}{setter}; }}";
        }

        // A computed property: its body is IL only. Readonly code that references it gets a getter that throws.
        if (_referencedMembers.TryGetValue($"{SymbolHelper.GetFullMetadataName(type)}.{property.Name}", out var location))
        {
            reportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.ExternalMemberWithoutSource, location,
                $"{type.ToDisplayString()}.{property.Name}", readonlyName,
                $"Its getter in '{readonlyName}' throws NotSupportedException; declare the property in a partial '{readonlyName}' in this project to give it a body."));
            return $"{accessibility} {propertyType} {name} => throw new global::System.NotSupportedException(\"'{type.Name}.{property.Name}' is computed in another assembly; declare it in a partial {readonlyName} to give it a body (see warning RDCTX004).\");";
        }

        return null;
    }

    /// <summary>
    /// The setter of a collection navigation over a field; the original body is IL only. The value is assigned when the
    /// field can hold it and copied to a collection of the field's type otherwise. A readonly field keeps its collection,
    /// which gets the new items. Null when the field can be set in none of these ways.
    /// </summary>
    /// <param name="keepsType">Whether the property has its own type rather than <c>IReadOnlyCollection</c>.</param>
    private string CollectionSetterBody(IPropertySymbol property, IFieldSymbol backingField, ITypeSymbol element, bool keepsType)
    {
        var field = Escape(backingField.Name);
        if (!backingField.IsReadOnly)
        {
            var accepts = keepsType
                ? _analysis.AllMembersCompilation.HasImplicitConversion(property.Type, backingField.Type)
                : IsGeneric(backingField.Type, SpecialType.System_Collections_Generic_IReadOnlyCollection_T, element)
                  || IsGeneric(backingField.Type, SpecialType.System_Collections_Generic_IEnumerable_T, element);
            if (accepts)
            {
                return $"=> {field} = value;";
            }

            if (CopyOfValue(backingField.Type, element) is { } copy)
            {
                return $"=> {field} = value is null ? null : {copy};";
            }
        }

        if (backingField.Type is INamedTypeSymbol { IsValueType: false } type
            && type.AllInterfaces.Concat([type]).Any(i => IsGeneric(i, SpecialType.System_Collections_Generic_ICollection_T, element)))
        {
            // The items are copied first: the value can be a view of the field.
            var item = Render(element);
            return $"{{ var items = new global::System.Collections.Generic.List<{item}>(value); var target = (global::System.Collections.Generic.ICollection<{item}>){field}; target.Clear(); foreach (var item in items) {{ target.Add(item); }} }}";
        }

        return null;
    }

    /// <summary>A new collection of a field's type with the items of <c>value</c>; null when it cannot be created from them.</summary>
    private string CopyOfValue(ITypeSymbol type, ITypeSymbol element)
    {
        if (type is not INamedTypeSymbol { TypeArguments.Length: 1 } named || !SymbolEqualityComparer.Default.Equals(named.TypeArguments[0], element))
        {
            return null;
        }

        if (named.TypeKind == TypeKind.Interface)
        {
            return CollectionInitializer(named) is { } empty && empty.EndsWith("()", StringComparison.Ordinal)
                ? empty.Substring(0, empty.Length - 2) + "(value)"
                : null;
        }

        return !named.IsAbstract && named.InstanceConstructors.Any(c => c.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public
                                                                       && c.Parameters.Length == 1
                                                                       && IsGeneric(c.Parameters[0].Type, SpecialType.System_Collections_Generic_IEnumerable_T, element))
            ? $"new {Render(named.WithNullableAnnotation(NullableAnnotation.NotAnnotated))}(value)"
            : null;
    }

    private static bool IsGeneric(ITypeSymbol type, SpecialType definition, ITypeSymbol argument) =>
        type is INamedTypeSymbol { TypeArguments.Length: 1 } named
        && named.OriginalDefinition.SpecialType == definition
        && SymbolEqualityComparer.Default.Equals(named.TypeArguments[0], argument);

    /// <summary>
    /// A field that a base type declares and the readonly counterpart of that base type keeps: a base type that is
    /// generated as well, and a field the derived type can access.
    /// </summary>
    private IFieldSymbol FindInheritedField(INamedTypeSymbol type, string name)
    {
        // The type is read with all members, so its base types are too, constructed with their type arguments
        // (Document<string>._number is a string, not a T).
        for (var baseType = type.BaseType; baseType != null && TryGetReadonlyName(baseType, out _); baseType = baseType.BaseType)
        {
            if (baseType.GetMembers(name).OfType<IFieldSymbol>().FirstOrDefault() is { } field)
            {
                return field.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Private ? null : field;
            }
        }

        return null;
    }

    private string Header(INamedTypeSymbol type, string readonlyName)
    {
        var modifiers = new List<string> { Accessibility(type.DeclaredAccessibility) };
        if (type.IsAbstract)
        {
            modifiers.Add("abstract");
        }
        else if (type.IsSealed)
        {
            modifiers.Add("sealed");
        }

        modifiers.Add("partial");
        modifiers.Add(type.IsRecord ? "record" : "class");

        var typeParameters = type.TypeParameters.Length == 0 ? "" : "<" + string.Join(", ", type.TypeParameters.Select(p => p.Name)) + ">";
        var baseList = type.BaseType != null && (TryGetReadonlyName(type.BaseType, out _) || EntityClassifier.IsKeptBaseType(type.BaseType)) ? " : " + Render(type.BaseType) : "";
        var constraints = string.Concat(type.TypeParameters.Select(Constraint));
        return $"{string.Join(" ", modifiers)} {readonlyName}{typeParameters}{baseList}{constraints}";
    }

    private string Constraint(ITypeParameterSymbol parameter)
    {
        var parts = new List<string>();
        if (parameter.HasReferenceTypeConstraint) parts.Add("class");
        if (parameter.HasValueTypeConstraint) parts.Add("struct");
        if (parameter.HasUnmanagedTypeConstraint) parts.Add("unmanaged");
        if (parameter.HasNotNullConstraint) parts.Add("notnull");
        parts.AddRange(parameter.ConstraintTypes.Select(Render));
        if (parameter.HasConstructorConstraint) parts.Add("new()");
        return parts.Count == 0 ? "" : $" where {parameter.Name} : {string.Join(", ", parts)}";
    }

    /// <summary>A type in C#, with readonly counterparts for generated types and nullable annotations kept.</summary>
    private string Render(ITypeSymbol type)
    {
        switch (type)
        {
            case ITypeParameterSymbol parameter:
                // T? of an unconstrained T is valid and keeps the optional mapping of Document<string>.Note.
                return parameter.Name + (IsAnnotated(type) && !type.IsValueType ? "?" : "");
            case IArrayTypeSymbol array:
                return Render(array.ElementType) + "[" + new string(',', array.Rank - 1) + "]" + (IsAnnotated(type) ? "?" : "");
            case INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable:
                return Render(nullable.TypeArguments[0]) + "?";
            case INamedTypeSymbol named:
                var arguments = named.TypeArguments.Length == 0 ? "" : "<" + string.Join(", ", named.TypeArguments.Select(Render)) + ">";
                var name = TryGetReadonlyName(named, out var readonlyName)
                    ? readonlyName
                    : named.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.WithGenericsOptions(SymbolDisplayGenericsOptions.None));
                return name + arguments + (IsAnnotated(type) && type.IsReferenceType ? "?" : "");
            default:
                return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }
    }

    private bool TryGetReadonlyName(ITypeSymbol type, out string readonlyName) =>
        _readonlyNameByMetadataName.TryGetValue(SymbolHelper.GetFullMetadataName(type.OriginalDefinition), out readonlyName);

    private bool TryGetCollectionNavigationElement(ITypeSymbol type, out ITypeSymbol element)
    {
        element = null;
        if (type is INamedTypeSymbol { IsGenericType: true, TypeArguments.Length: 1 } named
            && SymbolHelper.IsCollection(named.OriginalDefinition)
            && TryGetReadonlyName(named.TypeArguments[0], out _))
        {
            element = named.TypeArguments[0];
            return true;
        }

        return false;
    }

    private static IEnumerable<string> BackingFieldCandidates(string propertyName)
    {
        var camel = char.ToLowerInvariant(propertyName[0]) + propertyName.Substring(1);
        return ["_" + camel, "_" + propertyName, "m_" + camel, "m_" + propertyName, camel];
    }

    private static bool IsReadOnlyCollection(ITypeSymbol type) =>
        type is INamedTypeSymbol named
        && (named.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IReadOnlyCollection_T
            || named.AllInterfaces.Any(i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IReadOnlyCollection_T));

    /// <summary>
    /// An empty collection for a field of a collection type: <c>new()</c> of a constructible class, a List or HashSet of the
    /// readonly element type for a collection interface; null for other types.
    /// </summary>
    private string CollectionInitializer(ITypeSymbol type)
    {
        if (IsConstructibleCollection(type))
        {
            return "new()";
        }

        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Interface, IsGenericType: true, TypeArguments.Length: 1 } named
            || named.ContainingNamespace?.ToDisplayString() != "System.Collections.Generic")
        {
            return null;
        }

        var element = Render(named.TypeArguments[0]);
        return named.Name switch
        {
            "IEnumerable" or "ICollection" or "IList" or "IReadOnlyCollection" or "IReadOnlyList" => $"new global::System.Collections.Generic.List<{element}>()",
            "ISet" or "IReadOnlySet" => $"new global::System.Collections.Generic.HashSet<{element}>()",
            _ => null,
        };
    }

    private static bool IsConstructibleCollection(ITypeSymbol type) =>
        type is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, IsGenericType: true } named
        && SymbolHelper.IsCollection(named.OriginalDefinition)
        && named.InstanceConstructors.Any(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Microsoft.CodeAnalysis.Accessibility.Public);

    /// <summary>
    /// <c>virtual</c> (lazy-loading and change-tracking proxies need it), or <c>override</c> of a property of a generated base
    /// type; an override of another base type's property is declared as a new property.
    /// </summary>
    private string VirtualModifiers(IPropertySymbol property)
    {
        if (property.IsOverride)
        {
            return property.OverriddenProperty is { } overridden
                   && (TryGetReadonlyName(overridden.ContainingType, out _) || EntityClassifier.OverridesPropertyOfKeptBase(property))
                ? (property.IsSealed ? " sealed override" : " override")
                : "";
        }

        return property.IsVirtual && !property.ContainingType.IsSealed ? " virtual" : "";
    }

    private static bool IsAnnotated(ITypeSymbol type) => type.NullableAnnotation == NullableAnnotation.Annotated;

    /// <summary>
    /// A member whose reference type has no nullable annotation (a domain compiled without nullable reference types) is
    /// declared in a disabled annotation context, so EF Core infers the same optional column for the readonly copy.
    /// </summary>
    private static string Oblivious(ITypeSymbol type, string declaration) =>
        type.IsReferenceType && type.NullableAnnotation == NullableAnnotation.None
            ? "#nullable disable annotations" + Environment.NewLine + declaration + "#nullable restore annotations" + Environment.NewLine
            : declaration;

    private static string AccessorAccessibility(IPropertySymbol property, IMethodSymbol accessor) =>
        accessor == null || accessor.DeclaredAccessibility == property.DeclaredAccessibility ? "" : Accessibility(accessor.DeclaredAccessibility) + " ";

    private static string Accessibility(Accessibility accessibility) => accessibility switch
    {
        Microsoft.CodeAnalysis.Accessibility.Public => "public",
        Microsoft.CodeAnalysis.Accessibility.Internal => "internal",
        Microsoft.CodeAnalysis.Accessibility.Protected => "protected",
        Microsoft.CodeAnalysis.Accessibility.ProtectedOrInternal => "protected internal",
        Microsoft.CodeAnalysis.Accessibility.ProtectedAndInternal => "private protected",
        _ => "private"
    };

    private static bool IsEntityTypeConfigurationAttribute(AttributeData attribute) =>
        SymbolHelper.IsEfCoreAttribute(attribute, "EntityTypeConfigurationAttribute");

    /// <summary>
    /// Attributes of the type to copy. [EntityTypeConfiguration(typeof(X))] names a configuration of the original type,
    /// which EF Core rejects for the readonly type: it is emitted only for a configuration that has a readonly counterpart
    /// (<see cref="EntityTypeConfigurationAttribute"/>), and reported otherwise.
    /// </summary>
    private IEnumerable<AttributeData> TypeAttributes(INamedTypeSymbol type, string readonlyName, Action<Diagnostic> reportDiagnostic)
    {
        foreach (var attribute in type.GetAttributes())
        {
            if (!IsEntityTypeConfigurationAttribute(attribute))
            {
                yield return attribute;
            }
            else if (attribute.ConstructorArguments.FirstOrDefault().Value is not ITypeSymbol configuration || !TryGetReadonlyName(configuration, out _))
            {
                var configurationName = attribute.ConstructorArguments.FirstOrDefault().Value is ITypeSymbol named ? named.ToDisplayString() : "?";
                reportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.ExternalEntityTypeConfiguration, Location.None,
                    type.ToDisplayString(), configurationName, readonlyName));
            }
        }
    }

    private string EntityTypeConfigurationAttribute(INamedTypeSymbol type)
    {
        var attribute = type.GetAttributes().FirstOrDefault(IsEntityTypeConfigurationAttribute);
        return attribute?.ConstructorArguments.FirstOrDefault().Value is ITypeSymbol configuration && TryGetReadonlyName(configuration, out _)
            ? $"    [global::Microsoft.EntityFrameworkCore.EntityTypeConfigurationAttribute(typeof({Render(configuration)}))]" + Environment.NewLine
            : "";
    }

    /// <summary>EF Core and data-annotation attributes ([Key], [MaxLength], [Owned], ...), written fully qualified.</summary>
    private static string Attributes(IEnumerable<AttributeData> attributes, string indent)
    {
        var builder = new StringBuilder();
        foreach (var attribute in attributes)
        {
            var attributeNamespace = attribute.AttributeClass?.ContainingNamespace?.ToDisplayString();
            if (attributeNamespace == null || !CopiedAttributeNamespaces.Contains(attributeNamespace))
            {
                continue;
            }

            var arguments = attribute.ConstructorArguments.Select(RenderConstant)
                .Concat(attribute.NamedArguments.Select(argument => $"{argument.Key} = {RenderConstant(argument.Value)}"))
                .ToList();
            builder.Append(indent).Append('[').Append(attribute.AttributeClass.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            if (arguments.Count > 0)
            {
                builder.Append('(').Append(string.Join(", ", arguments)).Append(')');
            }

            builder.AppendLine("]");
        }

        return builder.ToString();
    }

    /// <summary>
    /// An attribute argument in C#. <c>ToCSharpString</c> writes an array as <c>{"A", "B"}</c>, which is not an expression:
    /// <c>[Index("A", "B")]</c> has a <c>params</c> array, also when it is empty.
    /// </summary>
    private static string RenderConstant(TypedConstant constant)
    {
        if (constant.Kind != TypedConstantKind.Array)
        {
            return constant.ToCSharpString();
        }

        if (constant.IsNull)
        {
            return "null";
        }

        var elementType = ((IArrayTypeSymbol)constant.Type).ElementType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return constant.Values.Length == 0
            ? $"new {elementType}[0]"
            : $"new {elementType}[] {{ {string.Join(", ", constant.Values.Select(RenderConstant))} }}";
    }

    /// <summary>The user's own part of the partial readonly type, if they declared one in the generated namespace.</summary>
    private INamedTypeSymbol FindUserPart(string readonlyName, int arity) =>
        _analysis.Compilation.GetTypeByMetadataName($"{_namespace}.{readonlyName}{(arity > 0 ? "`" + arity : "")}");

    /// <summary>The field configured for a property with <c>HasField("...")</c> or <c>[BackingField("...")]</c>.</summary>
    private string ConfiguredField(INamedTypeSymbol type, IPropertySymbol property)
    {
        if (_configuredFields.TryGetValue($"{SymbolHelper.GetFullMetadataName(type.OriginalDefinition)}.{property.Name}", out var field))
        {
            return field;
        }

        return property.GetAttributes()
            .Where(attribute => SymbolHelper.IsEfCoreAttribute(attribute, "BackingFieldAttribute"))
            .Select(attribute => attribute.ConstructorArguments.FirstOrDefault().Value as string)
            .FirstOrDefault(name => name != null);
    }

    /// <summary>
    /// Fields configured in the context and configurations: <c>Navigation(o =&gt; o.Lines).HasField("_items")</c>,
    /// <c>Property("Number").HasField("number")</c> and the like, for members of entities from other assemblies.
    /// </summary>
    private void FindConfiguredFields(IEnumerable<SyntaxNode> syntaxNodes)
    {
        foreach (var invocation in _analysis.Operations(syntaxNodes).OfType<IInvocationOperation>())
        {
            if (invocation.TargetMethod.Name == "HasField"
                && SymbolHelper.IsEfCoreSymbol(invocation.TargetMethod)
                && invocation.Arguments.FirstOrDefault()?.Value.ConstantValue is { HasValue: true, Value: string field }
                && SymbolHelper.ConfiguredPropertyOfReceivers(invocation) is { } property
                && IsExternal(property.ContainingType))
            {
                _configuredFields[$"{SymbolHelper.GetFullMetadataName(property.ContainingType.OriginalDefinition)}.{property.Name}"] = field;
            }
        }
    }

    private static readonly HashSet<string> MemberByNameMethods = new(StringComparer.Ordinal)
    {
        "Property", "Navigation", "HasOne", "HasMany", "OwnsOne", "OwnsMany", "ComplexProperty", "PrimitiveCollection", "Ignore",
    };

    /// <summary>The string argument of an EF builder call that names a member of the configured entity.</summary>
    private static IOperation MemberName(IInvocationOperation invocation)
        => MemberByNameMethods.Contains(invocation.TargetMethod.Name)
           && SymbolHelper.IsEfCoreSymbol(invocation.TargetMethod)
            ? invocation.Arguments.Select(a => a.Value).FirstOrDefault(v => v.ConstantValue is { HasValue: true, Value: string })
            : null;

    /// <summary>Members of entities from other assemblies that readonly contexts and configurations reference.</summary>
    private Dictionary<string, Location> FindReferencedExternalMembers(IEnumerable<SyntaxNode> syntaxNodes)
    {
        var result = new Dictionary<string, Location>(StringComparer.Ordinal);
        foreach (var operation in _analysis.Operations(syntaxNodes))
        {
            var (property, referenceSyntax) = operation switch
            {
                IPropertyReferenceOperation reference => (reference.Property, reference.Syntax),
                // Property("Gross"), Ignore("Gross"): a member named by a string is referenced too.
                IInvocationOperation invocation when MemberName(invocation) is { } name => (SymbolHelper.ConfiguredProperty(invocation), name.Syntax),
                _ => (null, null),
            };

            if (property != null && IsExternal(property.ContainingType))
            {
                var key = $"{SymbolHelper.GetFullMetadataName(property.ContainingType.OriginalDefinition)}.{property.Name}";
                if (!result.ContainsKey(key))
                {
                    result[key] = referenceSyntax!.GetLocation();
                }
            }
        }

        return result;
    }

    private static string Indent(string text) => string.Concat(text.Split('\n').Select(line => line.Length == 0 ? "" : "    " + line.TrimEnd('\r') + "\n"));

    private static string Escape(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
}
