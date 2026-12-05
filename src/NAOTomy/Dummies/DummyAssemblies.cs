namespace NAOTomy.Dummies;

/// <summary>
/// Rebuilds the assemblies described by the embedded metadata as reference DLLs, like Il2CppDumper's DummyDll:
/// the same types, members, signatures and custom attributes, method bodies that throw, and <c>[Address]</c>
/// attributes with RVAs, offsets and vtable slots. The attribute is declared in NAOTomy.dll, written next to them.
/// Not carried over: custom modifiers, and function pointer signatures (written as <c>IntPtr</c>).
/// </summary>
public static class DummyAssemblies
{
    /// <returns>The paths of the written DLLs: one per assembly in the image, then NAOTomy.dll.</returns>
    public static IReadOnlyList<string> Write(AotImage image, string directory)
    {
        var index = new TypeIndex(image.Metadata);
        var names = index.Scopes.Select(s => s.GetScopeDefinition(image.Metadata).Name.GetConstantStringValue(image.Metadata).Value);
        if (names.Contains(DummyAssemblyWriter.AddressAssembly))
            throw new NotSupportedException("the image has its own NAOTomy assembly, which NAOTomy.dll would overwrite");

        Directory.CreateDirectory(directory);

        var paths = index.Scopes.Select(scope => new DummyAssemblyWriter(image, index, scope).Write(directory)).ToList();
        paths.Add(new DummyAssemblyWriter(image, index, default).WriteAddressAssembly(directory));
        return paths;
    }
}
