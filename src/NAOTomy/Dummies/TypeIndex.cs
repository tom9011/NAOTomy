using NF = Internal.Metadata.NativeFormat;

namespace NAOTomy.Dummies;

/// <summary>Where each type definition lives, with the types of each assembly in declaration order (nested after enclosing).</summary>
internal sealed class TypeIndex
{
    public sealed record Entry(NF.ScopeDefinitionHandle Scope, string Namespace, string Name, NF.TypeDefinitionHandle Enclosing);

    readonly NF.MetadataReader _md;
    readonly Dictionary<NF.TypeDefinitionHandle, Entry> _entries = [];

    public TypeIndex(NF.MetadataReader md)
    {
        _md = md;
        foreach (NF.ScopeDefinitionHandle scope in md.ScopeDefinitions)
        {
            Scopes.Add(scope);
            TypesOf[scope] = [];

            var definition = scope.GetScopeDefinition(md);
            AddNamespace(scope, definition.RootNamespaceDefinition, "", definition.GlobalModuleType);
        }
    }

    public List<NF.ScopeDefinitionHandle> Scopes { get; } = [];
    public Dictionary<NF.ScopeDefinitionHandle, List<NF.TypeDefinitionHandle>> TypesOf { get; } = [];
    public Entry this[NF.TypeDefinitionHandle type] => _entries[type];

    public string FullName(NF.TypeDefinitionHandle type)
    {
        var e = _entries[type];
        if (!e.Enclosing.IsNil)
            return FullName(e.Enclosing) + "+" + e.Name;

        return e.Namespace.Length == 0 ? e.Name : e.Namespace + "." + e.Name;
    }

    void AddNamespace(NF.ScopeDefinitionHandle scope, NF.NamespaceDefinitionHandle h, string parent, NF.TypeDefinitionHandle moduleType)
    {
        var ns = h.GetNamespaceDefinition(_md);
        string name = ns.Name.IsNil ? "" : ns.Name.GetConstantStringValue(_md).Value;
        string full = parent.Length == 0 ? name : name.Length == 0 ? parent : parent + "." + name;

        foreach (NF.TypeDefinitionHandle type in ns.TypeDefinitions)
        {
            if (!type.Equals(moduleType))
                AddType(scope, type, full, default);
        }

        foreach (NF.NamespaceDefinitionHandle child in ns.NamespaceDefinitions)
            AddNamespace(scope, child, full, moduleType);
    }

    void AddType(NF.ScopeDefinitionHandle scope, NF.TypeDefinitionHandle h, string ns, NF.TypeDefinitionHandle enclosing)
    {
        var type = h.GetTypeDefinition(_md);
        _entries[h] = new Entry(scope, enclosing.IsNil ? ns : "", type.Name.GetConstantStringValue(_md).Value, enclosing);
        TypesOf[scope].Add(h);

        foreach (NF.TypeDefinitionHandle nested in type.NestedTypes)
            AddType(scope, nested, "", h);
    }
}
