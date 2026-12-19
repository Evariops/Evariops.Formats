using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Evariops.Formats.SimdJson.SourceGeneration;

/// <summary>
/// Builds the model of a type marked <c>[SimdJsonSerializable]</c> from its symbol, with the rules of System.Text.Json:
/// which members are read and written, in which order, under which names, and how the type is created.
/// </summary>
internal static class ModelBuilder
{
    public const string AttributeName = "Evariops.Formats.SimdJson.SimdJsonSerializableAttribute";
    private const string SimdJson = "Evariops.Formats.SimdJson";
    private const string Stj = "System.Text.Json.Serialization";

    // JsonIgnoreCondition values.
    private const int IgnoreNever = 0;
    private const int IgnoreAlways = 1;
    private const int IgnoreWhenWritingDefault = 2;
    private const int IgnoreWhenWritingNull = 3;
    private const int IgnoreWhenWriting = 4;
    private const int IgnoreWhenReading = 5;

    private static readonly SymbolDisplayFormat FullyQualified = SymbolDisplayFormat.FullyQualifiedFormat;

    /// <summary>Short names for messages, without the nullable annotations of reference types.</summary>
    private static readonly SymbolDisplayFormat Short = SymbolDisplayFormat.MinimallyQualifiedFormat
        .RemoveMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>The naming policy of the assembly's <c>[SimdJsonSerializable]</c> (the default of its types).</summary>
    public static int AssemblyNamingPolicy(Compilation compilation)
    {
        foreach (AttributeData attribute in compilation.Assembly.GetAttributes())
        {
            if (IsType(attribute.AttributeClass, SimdJson, "SimdJsonSerializableAttribute"))
            {
                return NamingPolicy(attribute) ?? NamingPolicies.Unspecified;
            }
        }
        return NamingPolicies.Unspecified;
    }

    public static TypeModel Build(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        var type = (INamedTypeSymbol)context.TargetSymbol;
        Compilation compilation = context.SemanticModel.Compilation;
        var diagnostics = new List<DiagnosticInfo>();
        var declaration = (TypeDeclarationSyntax)context.TargetNode;
        LocationInfo? location = LocationInfo.From(declaration.Identifier.GetLocation());
        string display = type.ToDisplayString(Short);

        // The type and its containers: partial, containers not generic, not file-local; C# 11 for the generated code.
        bool partial = declaration.Modifiers.Any(SyntaxKind.PartialKeyword);
        bool generic = false;
        bool fileLocal = type.IsFileLocal;
        var containers = new List<string>();
        for (INamedTypeSymbol? container = type.ContainingType; container is not null; container = container.ContainingType)
        {
            partial &= IsPartial(container, cancellationToken);
            generic |= container.IsGenericType;
            fileLocal |= container.IsFileLocal;
            containers.Insert(0, Declaration(container));
        }
        bool oldLanguage = compilation is CSharpCompilation { LanguageVersion: < LanguageVersion.CSharp11 };
        string? reserved = ReservedName(type);
        if (!partial)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.NotPartial, location, display));
        }
        if (generic)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedType, location, display, "a type nested in a generic type is not supported"));
        }
        if (type.IsStatic || type.IsRefLikeType || (type.IsAbstract && type.TypeKind == TypeKind.Class))
        {
            string reason = type.IsStatic ? "static classes have no instances"
                : type.IsRefLikeType ? "ref structs cannot be type arguments"
                : "abstract classes cannot be created";
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedType, location, display, reason));
        }
        if (fileLocal)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedType, location, display, "a file-local type cannot have a part in the generated file"));
        }
        if (oldLanguage)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedType, location, display, "the generated code needs C# 11 or later (LangVersion)"));
        }
        if (reserved is not null)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedType, location, display, $"its member '{reserved}' has a name that the generated code uses"));
        }

        // Type attributes.
        int namingPolicy = NamingPolicy(context.Attributes[0]) ?? AssemblyNamingPolicy(compilation);
        bool disallowUnmapped = false;
        foreach (AttributeData attribute in type.GetAttributes())
        {
            string? name = StjAttribute(attribute);
            if (name == "JsonUnmappedMemberHandlingAttribute")
            {
                disallowUnmapped = attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is int handling && handling == 1;
            }
            else if (name is "JsonPolymorphicAttribute" or "JsonDerivedTypeAttribute" or "JsonConverterAttribute"
                or "JsonNumberHandlingAttribute" or "JsonObjectCreationHandlingAttribute")
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedAttribute, location, "[" + attribute.AttributeClass!.Name + "]", display));
            }
        }

        // Members, then the constructor that binds some of them. Nothing more to say about a type that cannot be created
        // or whose members cannot be described: generic, static, a ref struct, abstract or file-local (each reported above).
        bool unsupportedType = generic || type.IsStatic || type.IsRefLikeType || (type.IsAbstract && type.TypeKind == TypeKind.Class) || fileLocal;
        var suppressions = new SortedSet<string>(StringComparer.Ordinal);
        var memberContext = new MemberContext(type, compilation, diagnostics, display, namingPolicy, suppressions, cancellationToken);
        List<MemberBuilder> members = unsupportedType ? [] : CollectMembers(memberContext);
        IMethodSymbol? constructor = unsupportedType ? null : ChooseConstructor(type, diagnostics, location, display);
        var parameters = new List<ParameterModel>();
        var parameterTypes = new List<string>();
        if (constructor is not null)
        {
            CollectSuppressions(constructor, suppressions);
            foreach (IParameterSymbol parameter in constructor.Parameters)
            {
                parameterTypes.Add(parameter.Type.ToDisplayString(FullyQualified));
                CollectTypeSuppressions(parameter.Type, suppressions);
                int index = members.FindIndex(m => string.Equals(m.Symbol.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
                if (index >= 0 && SameType(members[index].Type, parameter.Type))
                {
                    members[index].Setter = SetterKind.Constructor;
                    parameters.Add(new ParameterModel(index, DefaultValue(parameter)));
                }
                else if (index < 0 && IsIgnoredMember(type, parameter))
                {
                    // As System.Text.Json: a parameter bound to a member left out with [JsonIgnore] gets its default value.
                    parameters.Add(new ParameterModel(-1, DefaultValue(parameter)));
                }
                else
                {
                    diagnostics.Add(Diagnostics.Create(Diagnostics.NoConstructor, LocationInfo.From(parameter) ?? location, display,
                        $"the parameter '{parameter.Name}' of its constructor matches no property or field of the same type (the names are compared ignoring case)"));
                }
            }
        }

        bool hasRequired = HasRequiredMembers(type);
        bool setsRequired = constructor is not null && constructor.GetAttributes().Any(a =>
            IsType(a.AttributeClass, "System.Diagnostics.CodeAnalysis", "SetsRequiredMembersAttribute"));
        bool implicitStructConstructor = type.IsValueType && (constructor is null || constructor.IsImplicitlyDeclared);
        bool constructorAccessor = hasRequired && !setsRequired && !implicitStructConstructor;

        // Two members with one JSON name: reported here, with the member's location, so that the models keep none.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        MemberModel[] memberModels = members.Select(m => m.ToModel()).ToArray();
        for (int i = 0; i < memberModels.Length; i++)
        {
            if (!seen.Add(memberModels[i].JsonName))
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.DuplicateName, LocationInfo.From(members[i].Symbol) ?? location, memberModels[i].JsonName, display));
            }
        }

        // The type's own attributes and those of its containers matter too: the generated part names it.
        for (INamedTypeSymbol? level = type; level is not null; level = level.ContainingType)
        {
            CollectSuppressions(level, suppressions);
        }
        CollectSuppressions(type.ContainingAssembly, suppressions);
        CollectSuppressions(type.ContainingModule, suppressions);

        return new TypeModel(
            type.ContainingNamespace.IsGlobalNamespace ? null : NamespaceName(type.ContainingNamespace),
            new EquatableArray<string>([.. containers]),
            Declaration(type),
            type.Name,
            display,
            type.ToDisplayString(FullyQualified),
            HintName(type),
            type.IsValueType,
            disallowUnmapped,
            new EquatableArray<MemberModel>(memberModels),
            new EquatableArray<ParameterModel>([.. parameters]),
            constructorAccessor,
            new EquatableArray<string>([.. parameterTypes]),
            type.IsValueType && constructor is null && !constructorAccessor,
            // A type argument can be anything, the generic type itself included: generic types check the stack.
            !unsupportedType && (type.IsGenericType || CanContainItself(type, cancellationToken)),
            new EquatableArray<string>([.. suppressions]),
            !oldLanguage && CanHavePart(type, cancellationToken),
            new EquatableArray<DiagnosticInfo>([.. diagnostics]));
    }

    /// <summary>
    /// Whether a type marked <c>[SimdJsonSerializable]</c> can get a generated part, as far as its declaration says: it and
    /// its containers are partial, no container is generic, none is file-local, it is not static or a ref struct, and no member of it
    /// has a name that the generated code uses. (C# 11, the other condition, holds for a whole compilation.) The part of
    /// a type with other errors (an abstract class, a member that cannot be read...) throws, so that the code that names
    /// the type still compiles; the types that hold it call that part.
    /// </summary>
    private static bool CanHavePart(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        for (INamedTypeSymbol? level = type; level is not null; level = level.ContainingType)
        {
            if (!IsPartial(level.OriginalDefinition, cancellationToken) || (level.IsGenericType && !ReferenceEquals(level, type)) || level.IsFileLocal)
            {
                return false;
            }
        }
        return !type.IsStatic && !type.IsRefLikeType && ReservedName(type) is null;
    }

    private static bool IsPartial(INamedTypeSymbol type, CancellationToken cancellationToken)
        => type.DeclaringSyntaxReferences.Any(r => r.GetSyntax(cancellationToken) is TypeDeclarationSyntax t && t.Modifiers.Any(SyntaxKind.PartialKeyword));

    /// <summary>A member of the type whose name the generated code declares (helpers, accessors), or null.</summary>
    private static string? ReservedName(INamedTypeSymbol type)
    {
        static bool Numbered(string name, string prefix)
            => name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.Ordinal) && name.Skip(prefix.Length).All(c => c is >= '0' and <= '9');

        foreach (ISymbol member in type.GetMembers())
        {
            string name = member.Name;
            if (name is "SimdJsonTryRead" or "SimdJsonWrite" or "SimdJsonCreate" or "SimdJsonReadGeneric" or "SimdJsonWriteGeneric"
                || Numbered(name, "SimdJsonRead") || Numbered(name, "SimdJsonWrite") || Numbered(name, "SimdJsonInit"))
            {
                return name;
            }
        }
        return null;
    }

    /// <summary>
    /// The name of the generated file: the metadata names (never an <c>@</c>), <c>+</c> between nested types as in
    /// reflection, and <c>_</c> for any other character Roslyn could refuse.
    /// </summary>
    private static string HintName(INamedTypeSymbol type)
    {
        var name = new StringBuilder();
        var namespaces = new List<string>();
        for (INamespaceSymbol? ns = type.ContainingNamespace; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace)
        {
            namespaces.Insert(0, ns.MetadataName);
        }
        var types = new List<string>();
        for (INamedTypeSymbol? level = type; level is not null; level = level.ContainingType)
        {
            types.Insert(0, level.MetadataName);
        }
        name.Append(string.Join(".", namespaces));
        if (namespaces.Count > 0)
        {
            name.Append('.');
        }
        name.Append(string.Join("+", types));
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (!char.IsLetterOrDigit(c) && c is not ('_' or '.' or '+'))
            {
                name[i] = '_';
            }
        }
        return name.Append(".SimdJson.g.cs").ToString();
    }

    /// <summary>The namespace as C# writes it, keywords escaped (<c>Acme.@event.Models</c>).</summary>
    private static string NamespaceName(INamespaceSymbol ns)
    {
        var segments = new List<string>();
        for (INamespaceSymbol? level = ns; level is { IsGlobalNamespace: false }; level = level.ContainingNamespace)
        {
            segments.Insert(0, EscapeIdentifier(level.Name));
        }
        return string.Join(".", segments);
    }

    private static bool SameType(ITypeSymbol a, ITypeSymbol b)
        => SymbolEqualityComparer.Default.Equals(a.WithNullableAnnotation(NullableAnnotation.None), b.WithNullableAnnotation(NullableAnnotation.None));

    /// <summary>Whether <paramref name="parameter"/> matches a property or field left out with <c>[JsonIgnore]</c> (always).</summary>
    private static bool IsIgnoredMember(INamedTypeSymbol type, IParameterSymbol parameter)
    {
        for (INamedTypeSymbol? level = type; level is not null; level = level.BaseType)
        {
            foreach (ISymbol member in level.GetMembers())
            {
                ITypeSymbol? memberType = member switch
                {
                    IPropertySymbol { IsStatic: false, IsIndexer: false } property => property.Type,
                    IFieldSymbol { IsStatic: false, IsConst: false } field => field.Type,
                    _ => null,
                };
                if (memberType is null || !string.Equals(member.Name, parameter.Name, StringComparison.OrdinalIgnoreCase) || !SameType(memberType, parameter.Type))
                {
                    continue;
                }
                foreach (AttributeData attribute in member.GetAttributes())
                {
                    if (StjAttribute(attribute) == "JsonIgnoreAttribute"
                        && !attribute.NamedArguments.Any(a => a.Key == "Condition" && a.Value.Value is int condition && condition != IgnoreAlways))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ attributes that the generated code must honor

    /// <summary>
    /// Adds the diagnostic IDs that using <paramref name="symbol"/> raises and that the generated file may disable: those of
    /// <c>[Experimental]</c> and of <c>[Obsolete]</c> with a <c>DiagnosticId</c> (plain obsolete warnings are disabled
    /// in every generated file). The user's own declarations already accepted them.
    /// </summary>
    private static void CollectSuppressions(ISymbol? symbol, SortedSet<string> ids)
    {
        if (symbol is null)
        {
            return;
        }
        foreach (AttributeData attribute in symbol.GetAttributes())
        {
            string? id = null;
            if (IsType(attribute.AttributeClass, "System.Diagnostics.CodeAnalysis", "ExperimentalAttribute"))
            {
                id = attribute.ConstructorArguments.Length >= 1 ? attribute.ConstructorArguments[0].Value as string : null;
            }
            else if (IsType(attribute.AttributeClass, "System", "ObsoleteAttribute"))
            {
                id = attribute.NamedArguments.FirstOrDefault(a => a.Key == "DiagnosticId").Value.Value as string;
            }
            if (id is { Length: > 0 } && id.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_'))
            {
                ids.Add(id);
            }
        }
    }

    /// <summary><see cref="CollectSuppressions"/> for a type, its containers, its elements and its type arguments.</summary>
    private static void CollectTypeSuppressions(ITypeSymbol type, SortedSet<string> ids)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                CollectTypeSuppressions(array.ElementType, ids);
                break;
            case INamedTypeSymbol named:
                for (INamedTypeSymbol? level = named; level is not null; level = level.ContainingType)
                {
                    CollectSuppressions(level.OriginalDefinition, ids);
                }
                CollectSuppressions(named.ContainingAssembly, ids);
                CollectSuppressions(named.ContainingModule, ids);
                foreach (ITypeSymbol argument in named.TypeArguments)
                {
                    CollectTypeSuppressions(argument, ids);
                }
                break;
        }
    }

    /// <summary>Whether <paramref name="symbol"/> is marked <c>[Obsolete(..., true)]</c>: using it is an error no pragma disables.</summary>
    private static bool IsObsoleteError(ISymbol symbol)
        => symbol.GetAttributes().Any(a => IsType(a.AttributeClass, "System", "ObsoleteAttribute")
            && a.ConstructorArguments.Length == 2 && a.ConstructorArguments[1].Value is true);

    /// <summary><see cref="IsObsoleteError"/> for a type, its containers, its elements and its type arguments.</summary>
    private static bool UsesObsoleteError(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => UsesObsoleteError(array.ElementType),
        INamedTypeSymbol named => IsObsoleteError(named.OriginalDefinition)
            || (named.ContainingType is not null && UsesObsoleteError(named.ContainingType))
            || named.TypeArguments.Any(UsesObsoleteError),
        _ => false,
    };

    // ------------------------------------------------------------------ members

    /// <summary>What the analysis of the members needs to know about their type.</summary>
    private sealed record MemberContext(
        INamedTypeSymbol Type,
        Compilation Compilation,
        List<DiagnosticInfo> Diagnostics,
        string Display,
        int NamingPolicy,
        SortedSet<string> Suppressions,
        CancellationToken CancellationToken);

    /// <summary>A member while the model is built: its symbol, and its constructor binding once known.</summary>
    private sealed class MemberBuilder(ISymbol symbol, ITypeSymbol type, Func<SetterKind, MemberModel> model)
    {
        public ISymbol Symbol { get; } = symbol;

        public ITypeSymbol Type { get; } = type;

        public SetterKind Setter { get; set; } = SetterKind.None;

        public MemberModel ToModel() => model(Setter);
    }

    /// <summary>
    /// The members of the JSON contract, in the order System.Text.Json writes them: the type's own members before those
    /// of its base types; at each level the properties, then the fields; then by <c>[JsonPropertyOrder]</c> (stable).
    /// </summary>
    private static List<MemberBuilder> CollectMembers(MemberContext context)
    {
        INamedTypeSymbol type = context.Type;
        var result = new List<(MemberBuilder Member, int Order)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (INamedTypeSymbol? level = type; level is not null && level.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType); level = level.BaseType)
        {
            var properties = new List<ISymbol>();
            var fields = new List<ISymbol>();
            foreach (ISymbol member in level.GetMembers())
            {
                if (member.IsStatic)
                {
                    continue;
                }
                if (member is IPropertySymbol { IsIndexer: false } property && property.ExplicitInterfaceImplementations.IsEmpty)
                {
                    properties.Add(property);
                }
                else if (member is IFieldSymbol { IsConst: false, IsImplicitlyDeclared: false, AssociatedSymbol: null } field)
                {
                    fields.Add(field);
                }
            }
            foreach (ISymbol member in properties.Concat(fields))
            {
                // A member hides the base members of the same name, whether it is part of the contract or not.
                if (!seen.Add(member.Name))
                {
                    continue;
                }
                MemberBuilder? builder = AnalyzeMember(member, context, out int order);
                if (builder is not null)
                {
                    result.Add((builder, order));
                }
            }
        }
        return [.. result.OrderBy(m => m.Order).Select(m => m.Member)];
    }

    private static MemberBuilder? AnalyzeMember(ISymbol member, MemberContext context, out int order)
    {
        INamedTypeSymbol type = context.Type;
        Compilation compilation = context.Compilation;
        List<DiagnosticInfo> diagnostics = context.Diagnostics;
        string display = context.Display;
        order = 0;
        bool include = false, required = false, stringEnum = false, unsupported = false;
        int ignore = IgnoreNever;
        string? jsonName = null;
        LocationInfo? location = LocationInfo.From(member);
        foreach (AttributeData attribute in member.GetAttributes())
        {
            switch (StjAttribute(attribute))
            {
                case "JsonIncludeAttribute":
                    include = true;
                    break;
                case "JsonIgnoreAttribute":
                    ignore = IgnoreAlways;
                    foreach (KeyValuePair<string, TypedConstant> argument in attribute.NamedArguments)
                    {
                        if (argument.Key == "Condition" && argument.Value.Value is int ignoreCondition)
                        {
                            ignore = ignoreCondition;
                        }
                    }
                    break;
                case "JsonPropertyNameAttribute":
                    jsonName = attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null;
                    break;
                case "JsonPropertyOrderAttribute":
                    order = attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is int o ? o : 0;
                    break;
                case "JsonRequiredAttribute":
                    required = true;
                    break;
                case "JsonConverterAttribute":
                    if (IsStringEnumConverter(attribute))
                    {
                        stringEnum = true;
                    }
                    else
                    {
                        diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedAttribute, location, "[JsonConverter] with a custom converter", display + "." + member.Name));
                        unsupported = true;
                    }
                    break;
                case "JsonExtensionDataAttribute":
                case "JsonNumberHandlingAttribute":
                case "JsonObjectCreationHandlingAttribute":
                    diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedAttribute, location, "[" + attribute.AttributeClass!.Name + "]", display + "." + member.Name));
                    unsupported = true;
                    break;
            }
        }
        // One error per member: an unsupported attribute says it all.
        if (ignore == IgnoreAlways || unsupported)
        {
            return null;
        }

        ITypeSymbol memberType;
        bool canGet, canSet, initOnly = false;
        if (member is IPropertySymbol property)
        {
            bool publicGet = property.GetMethod?.DeclaredAccessibility == Accessibility.Public;
            bool publicSet = property.SetMethod?.DeclaredAccessibility == Accessibility.Public;
            if (!include && !publicGet && !publicSet)
            {
                return null;
            }
            memberType = property.Type;
            canGet = property.GetMethod is not null && (publicGet || include);
            canSet = property.SetMethod is not null && (publicSet || include);
            initOnly = property.SetMethod?.IsInitOnly == true;
            required |= property.IsRequired;
            if ((canGet && !compilation.IsSymbolAccessibleWithin(property.GetMethod!, type))
                || (canSet && !initOnly && !compilation.IsSymbolAccessibleWithin(property.SetMethod!, type)))
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedMember, location, member.Name, display,
                    "its accessor is not accessible from the type (a private member of a base type)"));
                return null;
            }
        }
        else
        {
            var field = (IFieldSymbol)member;
            if (!include)
            {
                return null; // fields only with [JsonInclude], as System.Text.Json by default
            }
            memberType = field.Type;
            canGet = true;
            canSet = !field.IsReadOnly;
            required |= field.IsRequired;
            if (!compilation.IsSymbolAccessibleWithin(field, type))
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedMember, location, member.Name, display,
                    "it is not accessible from the type (a private member of a base type)"));
                return null;
            }
        }
        if (ignore == IgnoreWhenWriting)
        {
            canGet = false;
        }
        else if (ignore == IgnoreWhenReading)
        {
            canSet = false;
        }
        if (IsObsoleteError(member) || UsesObsoleteError(memberType))
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedMember, location, member.Name, display,
                "it uses an API marked [Obsolete] as an error, which generated code cannot name (leave the member out with [JsonIgnore])"));
            return null;
        }

        TypeShape? shape = GetShape(memberType, stringEnum, compilation.Assembly, context.CancellationToken, out string? reason);
        if (shape is null)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedMember, location, member.Name, display, reason ?? "its type is not supported"));
            return null;
        }
        if (stringEnum && shape.Enum is null && !(shape.Kind == ShapeKind.Nullable && shape.Element?.Enum is not null))
        {
            // System.Text.Json refuses the converter on a collection of enums (InvalidOperationException): it applies to
            // the member's own type, an enum or a nullable enum.
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedAttribute, location,
                "[JsonConverter(typeof(JsonStringEnumConverter))] on a member that is not an enum or a nullable enum (for a collection, put it on the enum type)",
                display + "." + member.Name));
            return null;
        }

        WriteCondition condition = WriteCondition.Always;
        if (ignore == IgnoreWhenWritingNull)
        {
            if (shape.IsValueType && shape.Kind != ShapeKind.Nullable)
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedMember, location, member.Name, display,
                    "JsonIgnoreCondition.WhenWritingNull applies only to reference types and nullable value types"));
                return null;
            }
            condition = WriteCondition.WhenNotNull;
        }
        else if (ignore == IgnoreWhenWritingDefault)
        {
            condition = shape.IsValueType && shape.Kind != ShapeKind.Nullable ? WriteCondition.WhenNotDefault : WriteCondition.WhenNotNull;
        }

        SetterKind setter = !canSet ? SetterKind.None : initOnly ? SetterKind.Init : SetterKind.Assignment;
        INamedTypeSymbol declaring = member.ContainingType;
        GenericAccessor? genericInit = null;
        if (setter == SetterKind.Init && IsGeneric(declaring) && !SymbolEqualityComparer.Default.Equals(declaring.OriginalDefinition, type.OriginalDefinition))
        {
            // An init member of a generic base class. (One of the generic type itself is set by an accessor declared in
            // the type, over its own parameters.)
            genericInit = GenericInitAccessor((IPropertySymbol)member, type, out string? genericReason);
            if (genericInit is null)
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedMember, location, member.Name, display, genericReason!));
                return null;
            }
        }
        CollectSuppressions(member, context.Suppressions);
        CollectSuppressions(declaring, context.Suppressions);
        CollectTypeSuppressions(memberType, context.Suppressions);

        string name = EscapeIdentifier(member.Name);
        string metadataName = member.Name;
        string resolvedName = jsonName ?? NamingPolicies.Apply(context.NamingPolicy, member.Name);
        string declaringName = declaring.ToDisplayString(FullyQualified);
        bool declaringIsValueType = declaring.IsValueType;
        return new MemberBuilder(member, memberType, kind => new MemberModel(
            name, metadataName, resolvedName, shape, canGet, kind == SetterKind.None ? setter : kind,
            declaringName, declaringIsValueType, genericInit, required, condition));
    }

    private static bool IsGeneric(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? level = type; level is not null; level = level.ContainingType)
        {
            if (level.IsGenericType)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// The generic <c>UnsafeAccessor</c> of an <c>init</c> property declared in a generic class: the runtime finds
    /// <c>set_V</c> of <c>Base&lt;int&gt;</c> only through an accessor declared over the type parameters of
    /// <c>Base&lt;T&gt;</c>, in a generic type with the same parameters and constraints.
    /// </summary>
    private static GenericAccessor? GenericInitAccessor(IPropertySymbol property, INamedTypeSymbol type, out string? reason)
    {
        reason = null;
        var chain = new List<INamedTypeSymbol>();
        for (INamedTypeSymbol? level = property.ContainingType; level is not null; level = level.ContainingType)
        {
            chain.Insert(0, level);
        }
        var parameters = new List<ITypeParameterSymbol>();
        var arguments = new List<ITypeSymbol>();
        foreach (INamedTypeSymbol level in chain)
        {
            parameters.AddRange(level.OriginalDefinition.TypeParameters);
            arguments.AddRange(level.TypeArguments);
        }
        if (parameters.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != parameters.Count)
        {
            reason = "its init accessor is declared in a generic class whose type parameters share a name with those of a containing class";
            return null;
        }
        if (parameters.Any(p => type.TypeParameters.Any(t => t.Name == p.Name)))
        {
            reason = "its init accessor is declared in a generic base class whose type parameters share a name with those of the type (rename one of them)";
            return null;
        }
        var constraints = new List<string>();
        foreach (ITypeParameterSymbol parameter in parameters)
        {
            var parts = new List<string>();
            if (parameter.HasReferenceTypeConstraint)
            {
                parts.Add("class");
            }
            else if (parameter.HasUnmanagedTypeConstraint)
            {
                parts.Add("unmanaged");
            }
            else if (parameter.HasValueTypeConstraint)
            {
                parts.Add("struct");
            }
            else if (parameter.HasNotNullConstraint)
            {
                parts.Add("notnull");
            }
            parts.AddRange(parameter.ConstraintTypes.Select(c => c.ToDisplayString(FullyQualified)));
            if (parameter.HasConstructorConstraint && !parameter.HasValueTypeConstraint)
            {
                parts.Add("new()");
            }
            if (parameter.AllowsRefLikeType)
            {
                parts.Add("allows ref struct");
            }
            if (parts.Count > 0)
            {
                constraints.Add($"where {EscapeIdentifier(parameter.Name)} : {string.Join(", ", parts)}");
            }
        }
        return new GenericAccessor(
            string.Join(", ", parameters.Select(p => EscapeIdentifier(p.Name))),
            string.Join(" ", constraints),
            property.ContainingType.OriginalDefinition.ToDisplayString(FullyQualified),
            property.OriginalDefinition.Type.ToDisplayString(FullyQualified),
            string.Join(", ", arguments.Select(a => a.ToDisplayString(FullyQualified))));
    }

    /// <summary>
    /// Whether a value of <paramref name="type"/> can hold another one: through a member, an element of a collection, or
    /// the members of the serializable types of the same assembly that it holds in turn. Every instance property and
    /// field counts, in the contract or not: a type found recursive by mistake only checks the stack for nothing. A type
    /// of the assembly that implements <c>ISimdJsonSerializable</c> by hand counts as recursive, its code being unknown.
    /// </summary>
    private static bool CanContainItself(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        var visited = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default) { type };
        var pending = new Stack<INamedTypeSymbol>();
        pending.Push(type);
        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            INamedTypeSymbol current = pending.Pop();
            for (INamedTypeSymbol? level = current; level is not null && level.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType); level = level.BaseType)
            {
                foreach (ISymbol member in level.GetMembers())
                {
                    ITypeSymbol? memberType = member switch
                    {
                        IPropertySymbol { IsStatic: false, IsIndexer: false } property => property.Type,
                        IFieldSymbol { IsStatic: false, IsConst: false } field => field.Type,
                        _ => null,
                    };
                    if (memberType is not null && Reaches(memberType, type, visited, pending))
                    {
                        return true;
                    }
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Whether <paramref name="memberType"/> is <paramref name="target"/> or holds it as an element or a type argument;
    /// queues the serializable types of the assembly it holds, for <see cref="CanContainItself"/>.
    /// </summary>
    private static bool Reaches(ITypeSymbol memberType, INamedTypeSymbol target, HashSet<ITypeSymbol> visited, Stack<INamedTypeSymbol> pending)
    {
        switch (memberType)
        {
            case IArrayTypeSymbol array:
                return Reaches(array.ElementType, target, visited, pending);
            case INamedTypeSymbol named:
                if (SymbolEqualityComparer.Default.Equals(named, target))
                {
                    return true;
                }
                foreach (ITypeSymbol argument in named.TypeArguments)
                {
                    if (Reaches(argument, target, visited, pending))
                    {
                        return true;
                    }
                }
                if (named.TypeKind is TypeKind.Class or TypeKind.Struct
                    && SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, target.ContainingAssembly)
                    && visited.Add(named))
                {
                    if (named.GetAttributes().Any(a => IsType(a.AttributeClass, SimdJson, "SimdJsonSerializableAttribute")))
                    {
                        pending.Push(named);
                    }
                    else if (named.AllInterfaces.Any(i => IsType(i.OriginalDefinition, SimdJson, "ISimdJsonSerializable", 1)))
                    {
                        return true;
                    }
                }
                return false;
            default:
                return false;
        }
    }

    private static bool HasRequiredMembers(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? level = type; level is not null; level = level.BaseType)
        {
            foreach (ISymbol member in level.GetMembers())
            {
                if (member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true })
                {
                    return true;
                }
            }
        }
        return false;
    }

    // ------------------------------------------------------------------ constructor

    /// <summary>
    /// The constructor System.Text.Json uses: <c>[JsonConstructor]</c>, else the public parameterless one, else the only
    /// public one. A struct without <c>[JsonConstructor]</c> is created as <c>default</c> (null here).
    /// </summary>
    private static IMethodSymbol? ChooseConstructor(INamedTypeSymbol type, List<DiagnosticInfo> diagnostics, LocationInfo? location, string display)
    {
        IMethodSymbol[] constructors = [.. type.InstanceConstructors];
        IMethodSymbol? marked = constructors.FirstOrDefault(c => c.GetAttributes().Any(a => StjAttribute(a) == "JsonConstructorAttribute"));
        if (marked is not null)
        {
            return marked.Parameters.Length == 0 && type.IsValueType && marked.IsImplicitlyDeclared ? null : marked;
        }
        if (type.IsValueType)
        {
            // An explicit parameterless constructor runs; otherwise default.
            return constructors.FirstOrDefault(c => c.Parameters.Length == 0 && !c.IsImplicitlyDeclared);
        }
        if (type.IsAbstract)
        {
            return null;
        }
        IMethodSymbol? parameterless = constructors.FirstOrDefault(c => c.Parameters.Length == 0 && c.DeclaredAccessibility == Accessibility.Public);
        if (parameterless is not null)
        {
            return parameterless;
        }
        IMethodSymbol[] publicConstructors = [.. constructors.Where(c => c.DeclaredAccessibility == Accessibility.Public)];
        if (publicConstructors.Length == 1)
        {
            return publicConstructors[0];
        }
        diagnostics.Add(Diagnostics.Create(Diagnostics.NoConstructor, location, display, publicConstructors.Length == 0
            ? "it has no public constructor (mark one with [JsonConstructor])"
            : "it has several public constructors with parameters (mark one with [JsonConstructor])"));
        return null;
    }

    private static string DefaultValue(IParameterSymbol parameter)
    {
        if (!parameter.HasExplicitDefaultValue || parameter.ExplicitDefaultValue is null)
        {
            return "default";
        }
        string type = parameter.Type.ToDisplayString(FullyQualified);
        object value = parameter.ExplicitDefaultValue;
        string literal = value switch
        {
            string s => SymbolDisplay.FormatLiteral(s, quote: true),
            char c => SymbolDisplay.FormatLiteral(c, quote: true),
            bool b => b ? "true" : "false",
            // From the bits: exact for every value, NaN and infinities included, whatever runtime hosts the generator
            // (ToString("R") is not exact on .NET Framework, which Visual Studio runs it on).
            float f => "global::System.BitConverter.UInt32BitsToSingle(0x" + BitConverter.ToUInt32(BitConverter.GetBytes(f), 0).ToString("X8", CultureInfo.InvariantCulture) + "U)",
            double d => "global::System.BitConverter.UInt64BitsToDouble(0x" + unchecked((ulong)BitConverter.DoubleToInt64Bits(d)).ToString("X16", CultureInfo.InvariantCulture) + "UL)",
            decimal m => m.ToString(CultureInfo.InvariantCulture) + "M",
            IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
            _ => "default",
        };
        return $"({type})({literal})";
    }

    // ------------------------------------------------------------------ shapes

    /// <summary>How the generated code reads and writes a value of <paramref name="type"/>; null (with a reason) when it cannot.</summary>
    internal static TypeShape? GetShape(ITypeSymbol type, bool stringEnum, IAssemblySymbol assembly, CancellationToken cancellationToken, out string? reason)
    {
        reason = null;
        string name = type.ToDisplayString(FullyQualified);
        string display = type.ToDisplayString(Short);
        ShapeKind? simple = type.SpecialType switch
        {
            SpecialType.System_Boolean => ShapeKind.Boolean,
            SpecialType.System_Byte => ShapeKind.Byte,
            SpecialType.System_SByte => ShapeKind.SByte,
            SpecialType.System_Int16 => ShapeKind.Int16,
            SpecialType.System_UInt16 => ShapeKind.UInt16,
            SpecialType.System_Int32 => ShapeKind.Int32,
            SpecialType.System_UInt32 => ShapeKind.UInt32,
            SpecialType.System_Int64 => ShapeKind.Int64,
            SpecialType.System_UInt64 => ShapeKind.UInt64,
            SpecialType.System_Single => ShapeKind.Single,
            SpecialType.System_Double => ShapeKind.Double,
            SpecialType.System_Decimal => ShapeKind.Decimal,
            SpecialType.System_Char => ShapeKind.Char,
            SpecialType.System_String => ShapeKind.String,
            SpecialType.System_DateTime => ShapeKind.DateTime,
            _ => null,
        };
        if (simple is null && type is INamedTypeSymbol { ContainingType: null } named && IsNamespace(named.ContainingNamespace, "System"))
        {
            simple = named.MetadataName switch
            {
                "DateTimeOffset" => ShapeKind.DateTimeOffset,
                "DateOnly" => ShapeKind.DateOnly,
                "TimeOnly" => ShapeKind.TimeOnly,
                "TimeSpan" => ShapeKind.TimeSpan,
                "Guid" => ShapeKind.Guid,
                "Uri" => ShapeKind.Uri,
                _ => null,
            };
        }
        if (simple is not null)
        {
            return new TypeShape(simple.Value, name, display, type.IsValueType, null, null, null, false);
        }

        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
        {
            TypeShape? inner = GetShape(nullable.TypeArguments[0], stringEnum, assembly, cancellationToken, out reason);
            return inner is null ? null : new TypeShape(ShapeKind.Nullable, name, display, true, inner, null, null, false);
        }

        if (type is IArrayTypeSymbol array)
        {
            if (!array.IsSZArray)
            {
                reason = "multidimensional arrays are not supported";
                return null;
            }
            if (array.ElementType.SpecialType == SpecialType.System_Byte)
            {
                return new TypeShape(ShapeKind.Base64, name, display, false, null, null, null, false);
            }
            TypeShape? element = GetShape(array.ElementType, false, assembly, cancellationToken, out reason);
            return element is null ? null : new TypeShape(ShapeKind.Array, name, display, false, element, null, null, false);
        }

        if (type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol enumType)
        {
            return EnumShapeOf(enumType, name, display, stringEnum, out reason);
        }

        if (type is INamedTypeSymbol namedType)
        {
            INamedTypeSymbol definition = namedType.OriginalDefinition;
            string? metadata = IsNamespace(definition.ContainingNamespace, "System.Collections.Generic") ? definition.MetadataName : null;
            switch (metadata)
            {
                case "List`1":
                case "IList`1":
                case "ICollection`1":
                case "IEnumerable`1":
                case "IReadOnlyList`1":
                case "IReadOnlyCollection`1":
                {
                    TypeShape? element = GetShape(namedType.TypeArguments[0], false, assembly, cancellationToken, out reason);
                    return element is null ? null : new TypeShape(ShapeKind.List, name, display, false, element,
                        $"global::System.Collections.Generic.List<{element.TypeName}>", null, false);
                }
                case "Dictionary`2":
                case "IDictionary`2":
                case "IReadOnlyDictionary`2":
                {
                    if (namedType.TypeArguments[0].SpecialType != SpecialType.System_String)
                    {
                        reason = "dictionaries must have string keys";
                        return null;
                    }
                    TypeShape? value = GetShape(namedType.TypeArguments[1], false, assembly, cancellationToken, out reason);
                    return value is null ? null : new TypeShape(ShapeKind.Dictionary, name, display, false, value,
                        $"global::System.Collections.Generic.Dictionary<string, {value.TypeName}>", null, false);
                }
            }

            // A serializable type of this assembly: its generated methods are internal and called directly. Its code is
            // generated even when it has errors of its own (a part that throws), unless its declaration rules out a part.
            if (SymbolEqualityComparer.Default.Equals(namedType.ContainingAssembly, assembly)
                && namedType.GetAttributes().Any(a => IsType(a.AttributeClass, SimdJson, "SimdJsonSerializableAttribute")))
            {
                if (!CanHavePart(namedType, cancellationToken))
                {
                    reason = $"the type '{display}' cannot receive generated code (see the error reported on it)";
                    return null;
                }
                return new TypeShape(ShapeKind.Object, name, display, namedType.IsValueType, null, null, null, DirectCall: true);
            }
            if (namedType.AllInterfaces.Any(i => IsType(i.OriginalDefinition, SimdJson, "ISimdJsonSerializable", 1)
                && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], namedType)))
            {
                return new TypeShape(ShapeKind.Object, name, display, namedType.IsValueType, null, null, null, DirectCall: false);
            }
        }

        // A type parameter of a generic type, read and written by the code of its type argument.
        if (type is ITypeParameterSymbol parameter)
        {
            if (parameter.ConstraintTypes.Any(c => c is INamedTypeSymbol constraint && IsType(constraint.OriginalDefinition, SimdJson, "ISimdJsonSerializable", 1)
                && SymbolEqualityComparer.Default.Equals(constraint.TypeArguments[0], parameter)))
            {
                return new TypeShape(ShapeKind.Object, name, display, parameter.HasValueTypeConstraint, null, null, null, DirectCall: false);
            }
            reason = $"the type parameter '{display}' must be constrained to ISimdJsonSerializable<{display}> (where {display} : ISimdJsonSerializable<{display}>)";
            return null;
        }

        reason = $"the type '{display}' is not supported (mark it [SimdJsonSerializable], or leave the member out with [JsonIgnore])";
        return null;
    }

    private static TypeShape? EnumShapeOf(INamedTypeSymbol type, string name, string display, bool stringEnum, out string? reason)
    {
        reason = null;
        INamedTypeSymbol underlying = type.EnumUnderlyingType!;
        ShapeKind kind = underlying.SpecialType switch
        {
            SpecialType.System_Byte => ShapeKind.Byte,
            SpecialType.System_SByte => ShapeKind.SByte,
            SpecialType.System_Int16 => ShapeKind.Int16,
            SpecialType.System_UInt16 => ShapeKind.UInt16,
            SpecialType.System_UInt32 => ShapeKind.UInt32,
            SpecialType.System_Int64 => ShapeKind.Int64,
            SpecialType.System_UInt64 => ShapeKind.UInt64,
            _ => ShapeKind.Int32,
        };
        bool asString = stringEnum || type.GetAttributes().Any(a => StjAttribute(a) == "JsonConverterAttribute" && IsStringEnumConverter(a));
        bool flags = type.GetAttributes().Any(a => IsType(a.AttributeClass, "System", "FlagsAttribute"));
        if (asString && flags)
        {
            reason = $"the [Flags] enum '{display}' is written as names, which the generator does not support yet (write it as numbers)";
            return null;
        }
        var members = new List<EnumMember>();
        foreach (ISymbol member in type.GetMembers())
        {
            if (member is IFieldSymbol { HasConstantValue: true } field)
            {
                string jsonName = field.Name;
                foreach (AttributeData attribute in field.GetAttributes())
                {
                    if (StjAttribute(attribute) == "JsonStringEnumMemberNameAttribute"
                        && attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is string custom)
                    {
                        jsonName = custom;
                    }
                }
                members.Add(new EnumMember(EscapeIdentifier(field.Name), jsonName, IntegerLiteral(field.ConstantValue!, kind)));
            }
        }
        return new TypeShape(ShapeKind.Enum, name, display, true, null, null,
            new EnumShape(kind, underlying.ToDisplayString(), asString, new EquatableArray<EnumMember>([.. members])), false);
    }

    // ------------------------------------------------------------------ helpers

    private static int? NamingPolicy(AttributeData attribute)
    {
        foreach (KeyValuePair<string, TypedConstant> argument in attribute.NamedArguments)
        {
            if (argument.Key == "PropertyNamingPolicy" && argument.Value.Value is int value)
            {
                return value;
            }
        }
        return null;
    }

    private static bool IsStringEnumConverter(AttributeData attribute)
    {
        if (attribute.ConstructorArguments.Length != 1 || attribute.ConstructorArguments[0].Value is not INamedTypeSymbol converter)
        {
            return false;
        }
        return IsType(converter, Stj, "JsonStringEnumConverter") || IsType(converter.OriginalDefinition, Stj, "JsonStringEnumConverter", 1);
    }

    /// <summary>
    /// Whether <paramref name="type"/> is <paramref name="ns"/>.<paramref name="name"/>, a top-level type with
    /// <paramref name="arity"/> type parameters. Compared by names, without building display strings: the transform runs
    /// again on every edit in the IDE.
    /// </summary>
    private static bool IsType(ITypeSymbol? type, string ns, string name, int arity = 0)
        => type is INamedTypeSymbol { ContainingType: null } named && named.Arity == arity && named.Name == name
            && IsNamespace(named.ContainingNamespace, ns);

    /// <summary>Whether <paramref name="symbol"/> is the namespace <paramref name="ns"/> (dotted, not the global one).</summary>
    private static bool IsNamespace(INamespaceSymbol? symbol, string ns)
    {
        int end = ns.Length;
        for (; symbol is { IsGlobalNamespace: false }; symbol = symbol.ContainingNamespace)
        {
            string part = symbol.Name;
            int start = end - part.Length;
            if (start < 0 || string.CompareOrdinal(ns, start, part, 0, part.Length) != 0)
            {
                return false;
            }
            if (start == 0)
            {
                return symbol.ContainingNamespace is null or { IsGlobalNamespace: true };
            }
            if (ns[start - 1] != '.')
            {
                return false;
            }
            end = start - 1;
        }
        return false;
    }

    /// <summary>The name of <paramref name="attribute"/>'s class if it is an attribute of System.Text.Json.Serialization.</summary>
    private static string? StjAttribute(AttributeData attribute)
        => attribute.AttributeClass is { ContainingType: null, Arity: 0 } type && IsNamespace(type.ContainingNamespace, Stj) ? type.Name : null;

    private static string Declaration(INamedTypeSymbol type)
    {
        string keyword = type.TypeKind switch
        {
            TypeKind.Struct => type.IsRecord ? "record struct" : "struct",
            TypeKind.Interface => "interface",
            _ => type.IsRecord ? "record" : "class",
        };
        string modifiers = type.TypeKind == TypeKind.Struct && type.IsReadOnly ? "readonly partial " : "partial ";
        string parameters = type.TypeParameters.Length == 0 ? "" : "<" + string.Join(", ", type.TypeParameters.Select(p => EscapeIdentifier(p.Name))) + ">";
        return modifiers + keyword + " " + EscapeIdentifier(type.Name) + parameters;
    }

    internal static string EscapeIdentifier(string name)
        => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static string IntegerLiteral(object value, ShapeKind kind)
    {
        string digits = Convert.ToString(value, CultureInfo.InvariantCulture)!;
        return kind switch
        {
            ShapeKind.Int64 => digits + "L",
            ShapeKind.UInt64 => digits + "UL",
            ShapeKind.UInt32 => digits + "U",
            _ => digits,
        };
    }
}
