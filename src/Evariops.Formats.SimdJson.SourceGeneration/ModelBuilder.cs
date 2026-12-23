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
        bool union = IsUnion(type);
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
        if (union)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedType, location, display, "unions, which System.Text.Json writes as the value they hold, are not supported"));
        }
        if (oldLanguage)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedType, location, display, "the generated code needs C# 11 or later (LangVersion)"));
        }
        if (reserved is not null)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedType, location, display, $"its member '{reserved}' has a name that the generated code uses"));
        }

        // Type attributes. Whatever System.Text.Json has that is not listed here is refused, what a later .NET adds
        // included: an attribute that the generator does not know must not be a silent difference.
        int namingPolicy = NamingPolicy(context.Attributes[0]) ?? AssemblyNamingPolicy(compilation);
        if (!NamingPolicies.IsKnown(namingPolicy))
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedAttribute, location,
                $"PropertyNamingPolicy = (JsonKnownNamingPolicy){namingPolicy.ToString(CultureInfo.InvariantCulture)}", display));
        }
        bool disallowUnmapped = false;
        foreach (AttributeData attribute in type.GetAttributes())
        {
            switch (StjAttribute(attribute))
            {
                case null:
                case "JsonSerializableAttribute":            // for the contexts of System.Text.Json's own generator:
                case "JsonSourceGenerationOptionsAttribute": // no effect on a model
                    break;
                case "JsonUnmappedMemberHandlingAttribute"
                    when attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is int handling and (0 or 1):
                    disallowUnmapped = handling == 1;
                    break;
                default:
                    diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedAttribute, location, "[" + attribute.AttributeClass!.Name + "]", display));
                    break;
            }
        }

        // Members, then the constructor that binds some of them. Nothing more to say about a type that cannot be created
        // or whose members cannot be described: generic, static, a ref struct, abstract or file-local (each reported above).
        bool unsupportedType = generic || type.IsStatic || type.IsRefLikeType || (type.IsAbstract && type.TypeKind == TypeKind.Class) || fileLocal || union;
        var suppressions = new SortedSet<string>(StringComparer.Ordinal);
        var memberContext = new MemberContext(type, compilation, diagnostics, display, namingPolicy, suppressions, cancellationToken);
        List<ContractMember> contract = unsupportedType ? [] : CollectMembers(memberContext);
        List<MemberBuilder> members = [.. contract.Where(m => m.Builder is not null).Select(m => m.Builder!)];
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
                // As System.Text.Json: the members of the contract, those left out with [JsonIgnore] included, by type and
                // by name ignoring case; one of them, no more.
                ContractMember[] matches = [.. contract.Where(m => string.Equals(m.Symbol.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)
                    && SameType(m.Type, parameter.Type))];
                if (matches.Length == 1)
                {
                    // A parameter bound to a member that is left out gets its default value. (So does one bound to a member
                    // with an error of its own, which is reported already.)
                    int index = matches[0].Builder is MemberBuilder builder ? members.IndexOf(builder) : -1;
                    if (index >= 0)
                    {
                        members[index].Setter = SetterKind.Constructor;
                    }
                    parameters.Add(new ParameterModel(index, DefaultValue(parameter)));
                    continue;
                }
                diagnostics.Add(Diagnostics.Create(Diagnostics.NoConstructor, LocationInfo.From(parameter) ?? location, display, matches.Length == 0
                    ? $"the parameter '{parameter.Name}' of its constructor matches no property or field of the same type (the names are compared ignoring case)"
                    : $"the parameter '{parameter.Name}' of its constructor matches more than one member: {string.Join(", ", matches.Select(m => $"'{m.Symbol.ToDisplayString(Short)}'"))} (the names are compared ignoring case)"));
            }
        }

        bool hasRequired = HasRequiredMembers(type);
        bool setsRequired = constructor is not null && constructor.GetAttributes().Any(a =>
            IsType(a.AttributeClass, "System.Diagnostics.CodeAnalysis", "SetsRequiredMembersAttribute"));
        bool implicitStructConstructor = type.IsValueType && (constructor is null || constructor.IsImplicitlyDeclared);
        bool constructorAccessor = hasRequired && !setsRequired && !implicitStructConstructor;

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
            // What the type knows but does not read is no unknown property.
            new EquatableArray<string>(disallowUnmapped ? [.. contract.Where(m => m.Ignore == IgnoreAlways).Select(m => m.JsonName)] : []),
            new EquatableArray<MemberModel>([.. members.Select(m => m.ToModel())]),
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
        return !type.IsStatic && !type.IsRefLikeType && !IsUnion(type) && ReservedName(type) is null;
    }

    /// <summary>Whether <paramref name="type"/> is a union of C# 15, declared as one or by hand (<c>[Union]</c>, <c>IUnion</c>).</summary>
    private static bool IsUnion(INamedTypeSymbol type)
        => type.GetAttributes().Any(a => IsType(a.AttributeClass, "System.Runtime.CompilerServices", "UnionAttribute"))
            || type.AllInterfaces.Any(i => IsType(i, "System.Runtime.CompilerServices", "IUnion"));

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

    /// <summary>The model of a member, which waits for its constructor binding.</summary>
    private sealed class MemberBuilder(Func<SetterKind, MemberModel> model)
    {
        public SetterKind Setter { get; set; } = SetterKind.None;

        public MemberModel ToModel() => model(Setter);
    }

    /// <summary>
    /// A member of the JSON contract, or one left out of it with <c>[JsonIgnore]</c>: what its attributes say, before its
    /// type is looked at.
    /// </summary>
    private sealed class ContractMember(ISymbol symbol, string jsonName)
    {
        public ISymbol Symbol { get; } = symbol;

        public ITypeSymbol Type => Symbol is IPropertySymbol property ? property.Type : ((IFieldSymbol)Symbol).Type;

        public string JsonName { get; set; } = jsonName;

        /// <summary>A JsonIgnoreCondition.</summary>
        public int Ignore { get; set; } = IgnoreNever;

        public int Order { get; set; }

        /// <summary><c>[JsonInclude]</c>.</summary>
        public bool Include { get; set; }

        /// <summary><c>[JsonRequired]</c> or C# <c>required</c>.</summary>
        public bool Required { get; set; }

        /// <summary><c>[JsonConverter(typeof(JsonStringEnumConverter))]</c>.</summary>
        public bool StringEnum { get; set; }

        /// <summary><c>[SimdJsonRepeated]</c>.</summary>
        public bool Repeated { get; set; }

        /// <summary><c>[SimdJsonSkippable]</c>.</summary>
        public bool Skippable { get; set; }

        /// <summary>The attribute that the generator does not support, if any.</summary>
        public string? UnsupportedAttribute { get; set; }

        /// <summary>What the generated code is made from; null for a member left out, or with an error of its own.</summary>
        public MemberBuilder? Builder { get; set; }
    }

    /// <summary>
    /// The members of the JSON contract, in the order System.Text.Json writes them: the type's own members before those
    /// of its base types; at each level the properties, then the fields; then by <c>[JsonPropertyOrder]</c> (stable).
    /// </summary>
    /// <remarks>
    /// Two members with one JSON name are settled as System.Text.Json does (<c>AddPropertyWithConflictResolution</c>): a
    /// member of the contract hides those of the base types with its C# name, a member left out does not (unless both are
    /// one virtual property), and members with different C# names are an error. A member that is not in the contract, a
    /// private one for instance, hides nothing.
    /// </remarks>
    private static List<ContractMember> CollectMembers(MemberContext context)
    {
        var members = new List<ContractMember>();
        var byJsonName = new Dictionary<string, int>(StringComparer.Ordinal);
        var ignored = new Dictionary<string, ContractMember>(StringComparer.Ordinal); // by C# name
        for (INamedTypeSymbol? level = context.Type; level is not null && level.SpecialType is not (SpecialType.System_Object or SpecialType.System_ValueType); level = level.BaseType)
        {
            var candidates = new List<ContractMember>();
            var fields = new List<ContractMember>();
            foreach (ISymbol symbol in level.GetMembers())
            {
                if (symbol.IsStatic)
                {
                    continue;
                }
                if (symbol is IPropertySymbol { IsIndexer: false } property && property.ExplicitInterfaceImplementations.IsEmpty)
                {
                    // A property left out takes the declarations it overrides with it.
                    if (ignored.TryGetValue(property.Name, out ContractMember? over) && IsVirtual(property) && over.Symbol is IPropertySymbol overriding
                        && IsVirtual(overriding) && SameType(property.Type, overriding.Type))
                    {
                        continue;
                    }
                    ContractMember member = ReadAttributes(property, context.NamingPolicy);
                    if (member.Include || property.GetMethod?.DeclaredAccessibility == Accessibility.Public || property.SetMethod?.DeclaredAccessibility == Accessibility.Public)
                    {
                        candidates.Add(member);
                    }
                }
                else if (symbol is IFieldSymbol { IsConst: false, IsImplicitlyDeclared: false, AssociatedSymbol: null } field)
                {
                    ContractMember member = ReadAttributes(field, context.NamingPolicy);
                    if (member.Include)
                    {
                        fields.Add(member); // only with [JsonInclude], as System.Text.Json by default
                    }
                }
            }
            candidates.AddRange(fields);
            foreach (ContractMember member in candidates)
            {
                string name = member.Symbol.Name;
                if (!byJsonName.TryGetValue(member.JsonName, out int index))
                {
                    byJsonName.Add(member.JsonName, members.Count);
                    members.Add(member);
                }
                else if (members[index].Ignore == IgnoreAlways)
                {
                    members[index] = member; // in its place
                }
                else if (member.Ignore != IgnoreAlways && members[index].Symbol.Name != name && !ignored.ContainsKey(name))
                {
                    context.Diagnostics.Add(Diagnostics.Create(Diagnostics.DuplicateName, LocationInfo.From(member.Symbol) ?? LocationInfo.From(context.Type), member.JsonName, context.Display));
                }
                if (member.Ignore == IgnoreAlways)
                {
                    ignored[name] = member;
                }
            }
        }
        List<ContractMember> contract = [.. members.OrderBy(m => m.Order)];
        foreach (ContractMember member in contract)
        {
            member.Builder = AnalyzeMember(member, context);
        }
        return contract;
    }

    /// <summary>
    /// Whether the runtime sees <paramref name="property"/> as virtual: declared so, or the implementation of an interface's
    /// property, which the compiler emits as a sealed virtual one.
    /// </summary>
    private static bool IsVirtual(IPropertySymbol property)
        => property.IsVirtual || property.IsOverride || property.IsAbstract
            || property.ContainingType.AllInterfaces.Any(i => i.GetMembers(property.Name).Any(m =>
                SymbolEqualityComparer.Default.Equals(property.ContainingType.FindImplementationForInterfaceMember(m), property)));

    private static ContractMember ReadAttributes(ISymbol symbol, int namingPolicy)
    {
        var member = new ContractMember(symbol, NamingPolicies.Apply(namingPolicy, symbol.Name))
        {
            Required = symbol is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true },
        };
        foreach (AttributeData attribute in symbol.GetAttributes())
        {
            switch (StjAttribute(attribute))
            {
                case null:
                    member.Repeated |= IsType(attribute.AttributeClass, SimdJson, "SimdJsonRepeatedAttribute");
                    member.Skippable |= IsType(attribute.AttributeClass, SimdJson, "SimdJsonSkippableAttribute");
                    break;
                case "JsonStringEnumMemberNameAttribute": // allowed on any field, read on those of enums
                    break;
                case "JsonIncludeAttribute":
                    member.Include = true;
                    break;
                case "JsonIgnoreAttribute":
                    member.Ignore = IgnoreAlways;
                    foreach (KeyValuePair<string, TypedConstant> argument in attribute.NamedArguments)
                    {
                        if (argument.Key == "Condition" && argument.Value.Value is int condition)
                        {
                            member.Ignore = condition;
                        }
                    }
                    if (member.Ignore is < IgnoreNever or > IgnoreWhenReading)
                    {
                        member.UnsupportedAttribute = "[JsonIgnore] with a condition the generator does not know";
                    }
                    break;
                case "JsonPropertyNameAttribute":
                    if (attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is string jsonName)
                    {
                        member.JsonName = jsonName;
                    }
                    else
                    {
                        member.UnsupportedAttribute = "[JsonPropertyName(null)]";
                    }
                    break;
                case "JsonPropertyOrderAttribute":
                    member.Order = attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is int order ? order : 0;
                    break;
                case "JsonRequiredAttribute":
                    member.Required = true;
                    break;
                case "JsonConverterAttribute" when IsStringEnumConverter(attribute):
                    member.StringEnum = true;
                    break;
                case "JsonConverterAttribute":
                    member.UnsupportedAttribute = "[JsonConverter] with a custom converter";
                    break;
                default:
                    member.UnsupportedAttribute = "[" + attribute.AttributeClass!.Name + "]";
                    break;
            }
        }
        return member;
    }

    /// <summary>
    /// Whether <c>value.X</c>, in the code of <paramref name="type"/>, may name another member than <paramref name="member"/>,
    /// one of its base types: a member between the two has its name. The generated code then goes through the base type.
    /// </summary>
    private static bool IsHidden(ISymbol member, INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? level = type; level is not null && !SymbolEqualityComparer.Default.Equals(level, member.ContainingType); level = level.BaseType)
        {
            if (!level.GetMembers(member.Name).IsEmpty)
            {
                return true;
            }
        }
        return false;
    }

    private const string RequiredButNotRead = "it is required but never read (it has no public setter, or [JsonIgnore] leaves it out), which System.Text.Json refuses too";

    /// <summary>How a member of the contract is read and written; null when it is left out, or reported as an error.</summary>
    private static MemberBuilder? AnalyzeMember(ContractMember contract, MemberContext context)
    {
        ISymbol member = contract.Symbol;
        INamedTypeSymbol type = context.Type;
        Compilation compilation = context.Compilation;
        List<DiagnosticInfo> diagnostics = context.Diagnostics;
        string display = context.Display;
        bool include = contract.Include, required = contract.Required, stringEnum = contract.StringEnum;
        int ignore = contract.Ignore;
        LocationInfo? location = LocationInfo.From(member);
        // One error per member: an unsupported attribute says it all. None for what a member left out has.
        if (ignore != IgnoreAlways && contract.UnsupportedAttribute is not null)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedAttribute, location, contract.UnsupportedAttribute, display + "." + member.Name));
            return null;
        }
        if (ignore == IgnoreAlways)
        {
            if (required)
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedMember, location, member.Name, display, RequiredButNotRead));
            }
            return null;
        }
        if (HasLoneSurrogate(contract.JsonName))
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedMember, location, member.Name, display, "its JSON name has a lone surrogate, which UTF-8 cannot represent"));
            return null;
        }

        // Through its own type if another member hides it: what protected allows on this type, it does not on the base.
        bool hidden = IsHidden(member, type);
        INamedTypeSymbol through = hidden ? member.ContainingType : type;
        ITypeSymbol memberType;
        bool canGet, canSet, initOnly = false;
        if (member is IPropertySymbol property)
        {
            bool publicGet = property.GetMethod?.DeclaredAccessibility == Accessibility.Public;
            bool publicSet = property.SetMethod?.DeclaredAccessibility == Accessibility.Public;
            memberType = property.Type;
            canGet = property.GetMethod is not null && (publicGet || include);
            canSet = property.SetMethod is not null && (publicSet || include);
            initOnly = property.SetMethod?.IsInitOnly == true;
            if ((canGet && !compilation.IsSymbolAccessibleWithin(property.GetMethod!, type, through))
                || (canSet && !initOnly && !compilation.IsSymbolAccessibleWithin(property.SetMethod!, type, through)))
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedMember, location, member.Name, display,
                    "its accessor is not accessible from the type (a private member of a base type, or a protected one that another member hides)"));
                return null;
            }
        }
        else
        {
            var field = (IFieldSymbol)member;
            memberType = field.Type;
            canGet = true;
            canSet = !field.IsReadOnly;
            if (!compilation.IsSymbolAccessibleWithin(field, type, through))
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedMember, location, member.Name, display,
                    "it is not accessible from the type (a private member of a base type, or a protected one that another member hides)"));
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
        if (required && !canSet)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedMember, location, member.Name, display, RequiredButNotRead));
            return null;
        }
        if (IsObsoleteError(member) || UsesObsoleteError(memberType) || (hidden && UsesObsoleteError(member.ContainingType)))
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

        if (contract.Repeated && !shape.HoldsStrings)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedAttribute, location,
                "[SimdJsonRepeated] on a member that is not a string, a collection of strings or a dictionary", display + "." + member.Name));
            return null;
        }
        if (contract.Skippable && required)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedAttribute, location,
                "[SimdJsonSkippable] on a required member", display + "." + member.Name));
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
        string resolvedName = contract.JsonName;
        string declaringName = declaring.ToDisplayString(FullyQualified);
        bool declaringIsValueType = declaring.IsValueType;
        return new MemberBuilder(kind => new MemberModel(
            name, metadataName, resolvedName, shape, canGet, kind == SetterKind.None ? setter : kind,
            declaringName, declaringIsValueType, hidden, genericInit, required, condition,
            contract.Repeated, contract.Skippable));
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
        IMethodSymbol[] allMarked = [.. constructors.Where(c => c.GetAttributes().Any(a => StjAttribute(a) == "JsonConstructorAttribute"))];
        if (allMarked.Length > 1)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.NoConstructor, location, display, "more than one is marked [JsonConstructor]"));
            return null;
        }
        if (allMarked.Length == 1)
        {
            IMethodSymbol marked = allMarked[0];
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
        // A converter on the member takes precedence over the one of the enum.
        bool asString = stringEnum;
        foreach (AttributeData attribute in type.GetAttributes())
        {
            string? stj = StjAttribute(attribute);
            if (stj is null || stringEnum)
            {
                continue;
            }
            if (stj != "JsonConverterAttribute" || !IsStringEnumConverter(attribute))
            {
                reason = $"the enum '{display}' has [{attribute.AttributeClass!.Name}], which the generator does not support but for JsonStringEnumConverter itself (a class derived from it is a converter of its own)";
                return null;
            }
            asString = true;
        }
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
                    string? stj = StjAttribute(attribute);
                    if (stj is null || !asString || FieldAttributes.Contains(stj))
                    {
                        continue;
                    }
                    if (stj != "JsonStringEnumMemberNameAttribute")
                    {
                        reason = $"the member '{field.Name}' of the enum '{display}' has [{attribute.AttributeClass!.Name}], which the generator does not support";
                        return null;
                    }
                    if (attribute.ConstructorArguments.Length != 1 || attribute.ConstructorArguments[0].Value is not string custom
                        || custom.Trim().Length != custom.Length || HasLoneSurrogate(custom))
                    {
                        reason = $"the JSON name of the member '{field.Name}' of the enum '{display}' is null, starts or ends with a space, or has a lone surrogate";
                        return null;
                    }
                    jsonName = custom;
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

    /// <summary>
    /// The attributes of System.Text.Json that a field may have and that mean nothing on the member of an enum, where
    /// System.Text.Json does not look for them.
    /// </summary>
    private static readonly HashSet<string> FieldAttributes = new(StringComparer.Ordinal)
    {
        "JsonConverterAttribute", "JsonExtensionDataAttribute", "JsonIgnoreAttribute", "JsonIncludeAttribute", "JsonNamingPolicyAttribute",
        "JsonNumberHandlingAttribute", "JsonObjectCreationHandlingAttribute", "JsonPropertyNameAttribute", "JsonPropertyOrderAttribute", "JsonRequiredAttribute",
    };

    /// <summary>
    /// The name of <paramref name="attribute"/>'s class if it is an attribute of System.Text.Json.Serialization; null for
    /// any other attribute. A class derived from one of them (<c>JsonConverterAttribute</c> is made for that), which
    /// System.Text.Json honors as its base, gets a name that no list has, so that it is refused.
    /// </summary>
    private static string? StjAttribute(AttributeData attribute)
    {
        for (INamedTypeSymbol? type = attribute.AttributeClass; type is not null; type = type.BaseType)
        {
            if (type is { ContainingType: null, Arity: 0 } && IsNamespace(type.ContainingNamespace, Stj))
            {
                return type.Name == "JsonAttribute" ? null // their common base: an attribute of the user's own
                    : ReferenceEquals(type, attribute.AttributeClass) ? type.Name
                    : "derived from " + type.Name;
            }
        }
        return null;
    }

    private static bool HasLoneSurrogate(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i]))
            {
                continue;
            }
            if (!char.IsSurrogatePair(text, i))
            {
                return true;
            }
            i++;
        }
        return false;
    }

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
