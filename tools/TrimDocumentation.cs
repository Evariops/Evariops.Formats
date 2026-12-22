// Keeps in the XML documentation of a library what its users can see.
// Usage: dotnet run tools/TrimDocumentation.cs <assembly.dll>...
//
// The compiler documents every member that has a comment, private ones included: more than half of the file here, which
// every user of the package would download. `dotnet pack` runs this on the files it packs (Directory.Build.targets).
//
// A member is kept when its type is visible and has a visible member of that name: an internal overload of a public
// method keeps its comment.
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Xml.Linq;

foreach (string assembly in args)
{
    HashSet<string> visible = VisibleMembers(assembly);
    string path = Path.ChangeExtension(assembly, ".xml");
    XDocument documentation = XDocument.Load(path, LoadOptions.PreserveWhitespace);
    XElement[] members = documentation.Descendants("member").ToArray();
    XElement[] hidden = members.Where(member => !visible.Contains(WithoutSignature(member.Attribute("name")!.Value))).ToArray();
    if (members.Length == hidden.Length)
    {
        Console.Error.WriteLine($"{path}: no visible member left, out of {members.Length}");
        return 1;
    }
    foreach (XElement member in hidden)
    {
        if (member.PreviousNode is XText indentation)
        {
            indentation.Remove();
        }
        member.Remove();
    }
    documentation.Save(path, SaveOptions.DisableFormatting);
    Console.WriteLine($"{path}: {members.Length - hidden.Length} members kept, {hidden.Length} internal ones dropped");
}
return 0;

// "M:Some.Type`1.Method``1(System.Int32)" -> "M:Some.Type`1.Method"
static string WithoutSignature(string id)
{
    int end = id.IndexOfAny(['(', '~']);
    id = end < 0 ? id : id[..end];
    int arity = id.IndexOf("``", StringComparison.Ordinal);
    return arity < 0 ? id : id[..arity];
}

static HashSet<string> VisibleMembers(string assembly)
{
    using var file = new PEReader(File.OpenRead(assembly));
    MetadataReader metadata = file.GetMetadataReader();
    var visible = new HashSet<string>();
    foreach (TypeDefinitionHandle handle in metadata.TypeDefinitions)
    {
        TypeDefinition type = metadata.GetTypeDefinition(handle);
        if (!IsVisible(type))
        {
            continue;
        }
        string name = FullName(type);
        visible.Add("T:" + name);
        foreach (FieldDefinitionHandle field in type.GetFields())
        {
            FieldDefinition definition = metadata.GetFieldDefinition(field);
            if ((definition.Attributes & FieldAttributes.FieldAccessMask) is FieldAttributes.Public or FieldAttributes.Family or FieldAttributes.FamORAssem)
            {
                visible.Add($"F:{name}.{metadata.GetString(definition.Name)}");
            }
        }
        foreach (MethodDefinitionHandle method in type.GetMethods())
        {
            if (IsVisibleMethod(method))
            {
                visible.Add($"M:{name}.{metadata.GetString(metadata.GetMethodDefinition(method).Name).Replace('.', '#')}");
            }
        }
        foreach (PropertyDefinitionHandle property in type.GetProperties())
        {
            PropertyDefinition definition = metadata.GetPropertyDefinition(property);
            PropertyAccessors accessors = definition.GetAccessors();
            if (IsVisibleMethod(accessors.Getter) || IsVisibleMethod(accessors.Setter))
            {
                visible.Add($"P:{name}.{metadata.GetString(definition.Name)}");
            }
        }
        foreach (EventDefinitionHandle @event in type.GetEvents())
        {
            EventDefinition definition = metadata.GetEventDefinition(@event);
            if (IsVisibleMethod(definition.GetAccessors().Adder))
            {
                visible.Add($"E:{name}.{metadata.GetString(definition.Name)}");
            }
        }
    }
    return visible;

    bool IsVisible(TypeDefinition type) => (type.Attributes & TypeAttributes.VisibilityMask) switch
    {
        TypeAttributes.Public => true,
        TypeAttributes.NestedPublic or TypeAttributes.NestedFamily or TypeAttributes.NestedFamORAssem => IsVisible(metadata.GetTypeDefinition(type.GetDeclaringType())),
        _ => false,
    };

    bool IsVisibleMethod(MethodDefinitionHandle method) => !method.IsNil
        && (metadata.GetMethodDefinition(method).Attributes & MethodAttributes.MemberAccessMask) is MethodAttributes.Public or MethodAttributes.Family or MethodAttributes.FamORAssem;

    string FullName(TypeDefinition type)
    {
        string name = metadata.GetString(type.Name);
        if (type.IsNested)
        {
            return FullName(metadata.GetTypeDefinition(type.GetDeclaringType())) + "." + name;
        }
        string space = metadata.GetString(type.Namespace);
        return space.Length == 0 ? name : space + "." + name;
    }
}
