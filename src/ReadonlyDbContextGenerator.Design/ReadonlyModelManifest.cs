using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace ReadonlyDbContextGenerator.Design;

/// <summary>
/// The EF Core model manifest that ReadonlyDbContextGenerator reads as an additional file
/// (<c>{Namespace}.{Context}.readonlymodel.json</c>). It lists what the model maps for each CLR type of an entity or complex
/// type: properties, navigations, complex properties, the fields EF Core uses for them, and which properties are stored
/// through a value conversion.
/// The generator then classifies members exactly instead of inferring it from names (entities from another assembly,
/// converted types). It is written by <c>dotnet ef migrations add</c> and <c>remove</c>
/// (<see cref="ReadonlyModelDesignTimeServices"/>), or by <see cref="Write(DbContext, string)"/>.
/// </summary>
public static class ReadonlyModelManifest
{
    /// <summary>The version of the manifest format. The generator reports manifests of other versions.</summary>
    public const int FormatVersion = 1;

    /// <summary>
    /// The file name of the manifest of a context: <c>{Namespace}.{ContextName}.readonlymodel.json</c>, so contexts with the
    /// same name in different namespaces of one project do not share a file.
    /// </summary>
    public static string GetFileName(Type contextType)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var name = string.Concat((contextType.FullName ?? contextType.Name).Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c));
        return $"{name}.readonlymodel.json";
    }

    /// <summary>Writes the manifest of <paramref name="context"/> to <paramref name="directory"/> and returns its path.</summary>
    public static string Write(DbContext context, string directory)
    {
        var path = Path.Combine(directory, GetFileName(context.GetType()));
        var json = ToJson(GetDesignTimeModel(context), context.GetType());

        // Unchanged content is not rewritten, so the file does not show up as modified.
        if (!File.Exists(path) || File.ReadAllText(path) != json)
        {
            File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        return path;
    }

    /// <summary>The model with all design-time information, or the runtime model when it is not available.</summary>
    public static IModel GetDesignTimeModel(DbContext context) =>
        context.GetService<IDesignTimeModel>()?.Model ?? context.Model;

    /// <summary>The manifest of <paramref name="model"/>, the model of a context of type <paramref name="contextType"/>.</summary>
    public static string ToJson(IModel model, Type contextType)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("formatVersion", FormatVersion);
            writer.WriteString("context", TypeName(contextType));
            writer.WriteStartArray("entityTypes");
            // Property bags (join entities) have no CLR members. An owned type used by several ownerships is an entity type
            // per ownership with a shared CLR type: its members are merged, and different mappings of one member are
            // all written, so the generator reports them.
            foreach (var group in model.GetEntityTypes()
                         .Where(entityType => !entityType.HasSharedClrType || entityType.FindOwnership() != null)
                         .GroupBy(entityType => entityType.ClrType)
                         .OrderBy(group => TypeName(group.Key), StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("clrType", TypeName(group.Key));
                if (group.Any(entityType => entityType.IsOwned()))
                {
                    writer.WriteBoolean("owned", true);
                }

                writer.WriteStartArray("members");
                foreach (var member in group.SelectMany(Members).Distinct())
                {
                    Write(writer, member);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();

            // Complex types are not entity types: their members, nested complex properties included, are listed apart.
            var complexTypes = model.GetEntityTypes().SelectMany(ComplexTypes)
                .GroupBy(complexType => complexType.ClrType)
                .OrderBy(group => TypeName(group.Key), StringComparer.Ordinal)
                .ToList();
            if (complexTypes.Count > 0)
            {
                writer.WriteStartArray("complexTypes");
                foreach (var group in complexTypes)
                {
                    writer.WriteStartObject();
                    writer.WriteString("clrType", TypeName(group.Key));
                    writer.WriteStartArray("members");
                    foreach (var member in group.SelectMany(Members).Distinct())
                    {
                        Write(writer, member);
                    }

                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray()).ReplaceLineEndings("\n") + "\n";
    }

    private sealed record Member(string Name, string Kind, string? DeclaringType, bool FieldOnly, string? Field, string ClrType, bool Converted,
        string? Target, bool Collection);

    /// <summary>The complex types of the complex properties of a type, nested ones included.</summary>
    private static IEnumerable<IComplexType> ComplexTypes(ITypeBase type) =>
        type.GetDeclaredComplexProperties().SelectMany(complexProperty => ComplexTypes(complexProperty.ComplexType).Prepend(complexProperty.ComplexType));

    private static IEnumerable<Member> Members(ITypeBase type)
    {
        foreach (var property in type.GetDeclaredProperties().Where(property => !property.IsShadowProperty()))
        {
            // An indexer property (IndexerProperty("Extra")) is stored through the indexer, not a CLR property of its name.
            yield return Describe(property.IsIndexerProperty() ? "indexer" : "property", property, property.ClrType, IsConverted(property));
        }

        foreach (var complexProperty in type.GetDeclaredComplexProperties())
        {
            yield return Describe("complex", complexProperty, complexProperty.ClrType, converted: false);
        }

        if (type is not IEntityType entityType)
        {
            yield break;
        }

        foreach (var navigation in entityType.GetDeclaredNavigations().Where(navigation => !navigation.IsShadowProperty()))
        {
            yield return Describe("navigation", navigation, navigation.ClrType, converted: false, navigation.TargetEntityType, navigation.IsCollection);
        }

        foreach (var navigation in entityType.GetDeclaredSkipNavigations().Where(navigation => !navigation.IsShadowProperty()))
        {
            yield return Describe("skipNavigation", navigation, navigation.ClrType, converted: false, navigation.TargetEntityType, navigation.IsCollection);
        }
    }

    private static Member Describe(string kind, IReadOnlyPropertyBase member, Type clrType, bool converted,
        IReadOnlyEntityType? target = null, bool collection = false)
    {
        // Inherited members are declared on a base class that may not be an entity type (Entity<TId>.Id).
        var declaringType = member.PropertyInfo?.DeclaringType ?? member.FieldInfo?.DeclaringType;
        return new Member(
            member.Name,
            kind,
            declaringType != null && declaringType != member.DeclaringType.ClrType ? TypeName(declaringType) : null,
            member.PropertyInfo == null,
            member.FieldInfo?.Name,
            TypeName(clrType),
            converted,
            target != null && (!target.HasSharedClrType || target.FindOwnership() != null) ? TypeName(target.ClrType) : null,
            collection);
    }

    private static void Write(Utf8JsonWriter writer, Member member)
    {
        writer.WriteStartObject();
        writer.WriteString("name", member.Name);
        writer.WriteString("kind", member.Kind);
        if (member.DeclaringType != null)
        {
            writer.WriteString("declaringType", member.DeclaringType);
        }

        if (member.FieldOnly)
        {
            writer.WriteBoolean("fieldOnly", true);
        }

        if (member.Field != null)
        {
            writer.WriteString("field", member.Field);
        }

        writer.WriteString("clrType", member.ClrType);
        if (member.Converted)
        {
            writer.WriteBoolean("converted", true);
        }

        if (member.Target != null)
        {
            writer.WriteString("target", member.Target);
        }

        if (member.Collection)
        {
            writer.WriteBoolean("collection", true);
        }

        writer.WriteEndObject();
    }

    private static bool IsConverted(IReadOnlyProperty property) =>
        property.GetValueConverter() != null || property.FindTypeMapping()?.Converter != null;

    /// <summary>
    /// The metadata name of a type, as Roslyn's <c>Compilation.GetTypeByMetadataName</c> takes it: the namespace, nested
    /// types separated by <c>+</c>, generic types by their definition (<c>Shop.Entity`1</c>), and nullable value types by
    /// their underlying type.
    /// </summary>
    internal static string TypeName(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type.IsArray)
        {
            return TypeName(type.GetElementType()!) + "[]";
        }

        if (type.IsGenericType && !type.IsGenericTypeDefinition)
        {
            type = type.GetGenericTypeDefinition();
        }

        return type.FullName ?? type.Name;
    }
}
