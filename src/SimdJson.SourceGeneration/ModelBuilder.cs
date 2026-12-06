using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SimdJson.SourceGeneration;

/// <summary>
/// Builds the model of a type marked <c>[SimdJsonSerializable]</c> from its symbol, with the rules of System.Text.Json:
/// which members are read and written, in which order, under which names, and how the type is created.
/// </summary>
internal static class ModelBuilder
{
    public const string AttributeName = "SimdJson.SimdJsonSerializableAttribute";
    private const string InterfaceName = "SimdJson.ISimdJsonSerializable<TSelf>";
    private const string Stj = "System.Text.Json.Serialization.";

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
            if (attribute.AttributeClass?.ToDisplayString() == AttributeName)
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

        // The type and its containers: partial, not generic.
        bool partial = declaration.Modifiers.Any(SyntaxKind.PartialKeyword);
        bool generic = type.IsGenericType;
        var containers = new List<string>();
        for (INamedTypeSymbol? container = type.ContainingType; container is not null; container = container.ContainingType)
        {
            partial &= container.DeclaringSyntaxReferences.Any(r =>
                r.GetSyntax(cancellationToken) is TypeDeclarationSyntax t && t.Modifiers.Any(SyntaxKind.PartialKeyword));
            generic |= container.IsGenericType;
            containers.Insert(0, Declaration(container));
        }
        if (!partial)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.NotPartial, location, display));
        }
        if (generic)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedType, location, display, "generic types are not supported"));
        }
        if (type.IsStatic || type.IsRefLikeType || (type.IsAbstract && type.TypeKind == TypeKind.Class))
        {
            string reason = type.IsStatic ? "static classes have no instances"
                : type.IsRefLikeType ? "ref structs cannot be type arguments"
                : "abstract classes cannot be created";
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedType, location, display, reason));
        }

        // Type attributes.
        int? namingPolicy = NamingPolicy(context.Attributes[0]);
        bool disallowUnmapped = false;
        foreach (AttributeData attribute in type.GetAttributes())
        {
            string? name = attribute.AttributeClass?.ToDisplayString();
            if (name == Stj + "JsonUnmappedMemberHandlingAttribute")
            {
                disallowUnmapped = attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is int handling && handling == 1;
            }
            else if (name is Stj + "JsonPolymorphicAttribute" or Stj + "JsonDerivedTypeAttribute" or Stj + "JsonConverterAttribute"
                or Stj + "JsonNumberHandlingAttribute" or Stj + "JsonObjectCreationHandlingAttribute")
            {
                diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedAttribute, location, "[" + attribute.AttributeClass!.Name + "]", display));
            }
        }

        // Members, then the constructor that binds some of them; nothing more to say about a type that cannot be generated.
        bool unsupportedType = generic || type.IsStatic || type.IsRefLikeType || (type.IsAbstract && type.TypeKind == TypeKind.Class);
        List<MemberBuilder> members = unsupportedType ? [] : CollectMembers(type, compilation, diagnostics, display);
        IMethodSymbol? constructor = unsupportedType ? null : ChooseConstructor(type, diagnostics, location, display);
        var parameters = new List<ParameterModel>();
        var parameterTypes = new List<string>();
        if (constructor is not null)
        {
            foreach (IParameterSymbol parameter in constructor.Parameters)
            {
                parameterTypes.Add(parameter.Type.ToDisplayString(FullyQualified));
                int index = members.FindIndex(m => string.Equals(m.Symbol.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
                if (index < 0 || !SymbolEqualityComparer.Default.Equals(members[index].Type.WithNullableAnnotation(NullableAnnotation.None), parameter.Type.WithNullableAnnotation(NullableAnnotation.None)))
                {
                    diagnostics.Add(Diagnostics.Create(Diagnostics.NoConstructor, LocationInfo.From(parameter) ?? location, display,
                        $"the parameter '{parameter.Name}' of its constructor matches no property or field of the same type (the names are compared ignoring case)"));
                    continue;
                }
                members[index].Setter = SetterKind.Constructor;
                parameters.Add(new ParameterModel(index, DefaultValue(parameter)));
            }
        }

        bool hasRequired = HasRequiredMembers(type);
        bool setsRequired = constructor is not null && constructor.GetAttributes().Any(a =>
            a.AttributeClass?.ToDisplayString() == "System.Diagnostics.CodeAnalysis.SetsRequiredMembersAttribute");
        bool implicitStructConstructor = type.IsValueType && (constructor is null || constructor.IsImplicitlyDeclared);
        bool constructorAccessor = hasRequired && !setsRequired && !implicitStructConstructor;

        MemberModel[] memberModels = members.Select(m => m.ToModel()).ToArray();
        string hintName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "") + ".SimdJson.g.cs";

        return new TypeModel(
            type.ContainingNamespace.IsGlobalNamespace ? null : type.ContainingNamespace.ToDisplayString(),
            new EquatableArray<string>([.. containers]),
            Declaration(type),
            type.Name,
            display,
            type.ToDisplayString(FullyQualified),
            hintName,
            type.IsValueType,
            namingPolicy,
            disallowUnmapped,
            new EquatableArray<MemberModel>(memberModels),
            new EquatableArray<ParameterModel>([.. parameters]),
            constructorAccessor,
            new EquatableArray<string>([.. parameterTypes]),
            type.IsValueType && constructor is null && !constructorAccessor,
            !unsupportedType && CanContainItself(type, cancellationToken),
            new EquatableArray<DiagnosticInfo>([.. diagnostics]));
    }

    // ------------------------------------------------------------------ members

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
    private static List<MemberBuilder> CollectMembers(INamedTypeSymbol type, Compilation compilation, List<DiagnosticInfo> diagnostics, string display)
    {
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
                MemberBuilder? builder = AnalyzeMember(member, type, compilation, diagnostics, display, out int order);
                if (builder is not null)
                {
                    result.Add((builder, order));
                }
            }
        }
        return [.. result.OrderBy(m => m.Order).Select(m => m.Member)];
    }

    private static MemberBuilder? AnalyzeMember(ISymbol member, INamedTypeSymbol type, Compilation compilation, List<DiagnosticInfo> diagnostics, string display, out int order)
    {
        order = 0;
        bool include = false, required = false, stringEnum = false, unsupported = false;
        int ignore = IgnoreNever;
        string? jsonName = null;
        LocationInfo? location = LocationInfo.From(member);
        foreach (AttributeData attribute in member.GetAttributes())
        {
            switch (attribute.AttributeClass?.ToDisplayString())
            {
                case Stj + "JsonIncludeAttribute":
                    include = true;
                    break;
                case Stj + "JsonIgnoreAttribute":
                    ignore = IgnoreAlways;
                    foreach (KeyValuePair<string, TypedConstant> argument in attribute.NamedArguments)
                    {
                        if (argument.Key == "Condition" && argument.Value.Value is int ignoreCondition)
                        {
                            ignore = ignoreCondition;
                        }
                    }
                    break;
                case Stj + "JsonPropertyNameAttribute":
                    jsonName = attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null;
                    break;
                case Stj + "JsonPropertyOrderAttribute":
                    order = attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is int o ? o : 0;
                    break;
                case Stj + "JsonRequiredAttribute":
                    required = true;
                    break;
                case Stj + "JsonConverterAttribute":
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
                case Stj + "JsonExtensionDataAttribute":
                case Stj + "JsonNumberHandlingAttribute":
                case Stj + "JsonObjectCreationHandlingAttribute":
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

        TypeShape? shape = GetShape(memberType, stringEnum, out string? reason);
        if (shape is null)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedMember, location, member.Name, display, reason ?? "its type is not supported"));
            return null;
        }
        if (stringEnum && shape.Enum is null && shape.Element?.Enum is null)
        {
            diagnostics.Add(Diagnostics.Create(Diagnostics.UnsupportedAttribute, location, "[JsonConverter(typeof(JsonStringEnumConverter))] on a member that is not an enum", display + "." + member.Name));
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
        string name = EscapeIdentifier(member.Name);
        string metadataName = member.Name;
        string declaringName = declaring.ToDisplayString(FullyQualified);
        bool declaringIsValueType = declaring.IsValueType;
        return new MemberBuilder(member, memberType, kind => new MemberModel(
            name, metadataName, jsonName, shape, canGet, kind == SetterKind.None ? setter : kind,
            declaringName, declaringIsValueType, required, condition, 0, location));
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
                    if (named.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == AttributeName))
                    {
                        pending.Push(named);
                    }
                    else if (named.AllInterfaces.Any(i => i.OriginalDefinition.ToDisplayString() == InterfaceName))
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
        IMethodSymbol? marked = constructors.FirstOrDefault(c => c.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == Stj + "JsonConstructorAttribute"));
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
            float f => f.ToString("R", CultureInfo.InvariantCulture) + "F",
            double d => d.ToString("R", CultureInfo.InvariantCulture) + "D",
            decimal m => m.ToString(CultureInfo.InvariantCulture) + "M",
            IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
            _ => "default",
        };
        return $"({type})({literal})";
    }

    // ------------------------------------------------------------------ shapes

    /// <summary>How the generated code reads and writes a value of <paramref name="type"/>; null (with a reason) when it cannot.</summary>
    internal static TypeShape? GetShape(ITypeSymbol type, bool stringEnum, out string? reason)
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
        if (simple is null && type is INamedTypeSymbol { ContainingType: null } named && named.ContainingNamespace?.ToDisplayString() == "System")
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
            TypeShape? inner = GetShape(nullable.TypeArguments[0], stringEnum, out reason);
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
            TypeShape? element = GetShape(array.ElementType, false, out reason);
            return element is null ? null : new TypeShape(ShapeKind.Array, name, display, false, element, null, null, false);
        }

        if (type.TypeKind == TypeKind.Enum && type is INamedTypeSymbol enumType)
        {
            return EnumShapeOf(enumType, name, display, stringEnum, out reason);
        }

        if (type is INamedTypeSymbol namedType)
        {
            INamedTypeSymbol definition = namedType.OriginalDefinition;
            string metadata = definition.ContainingNamespace?.ToDisplayString() + "." + definition.MetadataName;
            switch (metadata)
            {
                case "System.Collections.Generic.List`1":
                case "System.Collections.Generic.IList`1":
                case "System.Collections.Generic.ICollection`1":
                case "System.Collections.Generic.IEnumerable`1":
                case "System.Collections.Generic.IReadOnlyList`1":
                case "System.Collections.Generic.IReadOnlyCollection`1":
                {
                    TypeShape? element = GetShape(namedType.TypeArguments[0], false, out reason);
                    return element is null ? null : new TypeShape(ShapeKind.List, name, display, false, element,
                        $"global::System.Collections.Generic.List<{element.TypeName}>", null, false);
                }
                case "System.Collections.Generic.Dictionary`2":
                case "System.Collections.Generic.IDictionary`2":
                case "System.Collections.Generic.IReadOnlyDictionary`2":
                {
                    if (namedType.TypeArguments[0].SpecialType != SpecialType.System_String)
                    {
                        reason = "dictionaries must have string keys";
                        return null;
                    }
                    TypeShape? value = GetShape(namedType.TypeArguments[1], false, out reason);
                    return value is null ? null : new TypeShape(ShapeKind.Dictionary, name, display, false, value,
                        $"global::System.Collections.Generic.Dictionary<string, {value.TypeName}>", null, false);
                }
            }

            if (namedType.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == AttributeName) && !namedType.IsGenericType)
            {
                return new TypeShape(ShapeKind.Object, name, display, namedType.IsValueType, null, null, null, DirectCall: true);
            }
            if (namedType.AllInterfaces.Any(i => i.OriginalDefinition.ToDisplayString() == InterfaceName
                && SymbolEqualityComparer.Default.Equals(i.TypeArguments[0], namedType)))
            {
                return new TypeShape(ShapeKind.Object, name, display, namedType.IsValueType, null, null, null, DirectCall: false);
            }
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
        bool asString = stringEnum || type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == Stj + "JsonConverterAttribute" && IsStringEnumConverter(a));
        bool flags = type.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "System.FlagsAttribute");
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
                    if (attribute.AttributeClass?.ToDisplayString() == Stj + "JsonStringEnumMemberNameAttribute"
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
        string name = converter.OriginalDefinition.ToDisplayString();
        return name is Stj + "JsonStringEnumConverter" or Stj + "JsonStringEnumConverter<TEnum>";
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
        return modifiers + keyword + " " + EscapeIdentifier(type.Name);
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
