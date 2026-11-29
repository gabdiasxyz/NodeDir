using System.Runtime.InteropServices;

namespace NodeDir.Core;

public sealed record WindowsFileProperty(string CanonicalName, string DisplayName, string? SortType);

public static partial class WindowsPropertySort
{
    private sealed record CatalogEntry(WindowsFileProperty Property, PortType ValueType);
    private static readonly Lazy<Dictionary<string, PortType>> DeclaredTypes = new(() => WithCom(() =>
        ReadCatalog().ToDictionary(entry => entry.Property.CanonicalName, entry => entry.ValueType, StringComparer.OrdinalIgnoreCase)));

    internal static PortType GetValuePortType(string name)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(name))
            return PortType.String;
        try
        {
            return DeclaredTypes.Value.GetValueOrDefault(name.Trim(), PortType.String);
        }
        catch (ExternalException) { return PortType.String; }
    }

    public static IReadOnlyList<WindowsFileProperty> GetPropertyCatalog() => WithCom(() =>
        ReadCatalog().Select(entry => entry.Property).OrderBy(property => property.CanonicalName, StringComparer.OrdinalIgnoreCase).ToArray());

    private static T WithCom<T>(Func<T> execute)
    {
        var uninitialize = InitializeCom();
        try { return execute(); }
        finally { UninitializeCom(uninitialize); }
    }

    private static List<CatalogEntry> ReadCatalog()
    {
        const uint all = 0; // PDEF_ALL
        var listId = typeof(IPropertyDescriptionList).GUID;
        var descriptionId = typeof(IPropertyDescription).GUID;
        Marshal.ThrowExceptionForHR(PSEnumeratePropertyDescriptions(all, in listId, out var list));
        try
        {
            Marshal.ThrowExceptionForHR(list.GetCount(out var count));
            var result = new List<CatalogEntry>((int)count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (uint i = 0; i < count; i++)
            {
                if (list.GetAt(i, in descriptionId, out var description) < 0)
                    continue;
                try
                {
                    if (description.GetCanonicalName(out var name) < 0 ||
                        string.IsNullOrWhiteSpace(name) || !seen.Add(name))
                        continue;
                    var displayName = description.GetDisplayName(out var label) >= 0 && !string.IsNullOrWhiteSpace(label)
                        ? label : name[(name.LastIndexOf('.') + 1)..];
                    var nativeType = description.GetPropertyType(out var rawType) >= 0 ? (VarEnum)rawType : VarEnum.VT_EMPTY;
                    result.Add(new(new(name, displayName, DescribeType(nativeType)), ValuePortType(nativeType)));
                }
                finally { Marshal.ReleaseComObject(description); }
            }
            return result;
        }
        finally { Marshal.ReleaseComObject(list); }
    }

    private static bool IsNumeric(VarEnum type) => type is
        VarEnum.VT_I1 or VarEnum.VT_UI1 or VarEnum.VT_I2 or VarEnum.VT_UI2 or VarEnum.VT_I4 or VarEnum.VT_UI4 or
        VarEnum.VT_INT or VarEnum.VT_UINT or VarEnum.VT_I8 or VarEnum.VT_UI8 or VarEnum.VT_CY or VarEnum.VT_R4 or VarEnum.VT_R8;

    private static PortType ValuePortType(VarEnum type) => IsNumeric(type) ? PortType.Number
        : type == VarEnum.VT_BOOL ? PortType.Boolean : PortType.String;

    private static string? DescribeType(VarEnum type) => IsNumeric(type) ? "Number" : type switch
    {
        VarEnum.VT_FILETIME or VarEnum.VT_DATE => "Date/time",
        VarEnum.VT_BOOL => "Boolean",
        VarEnum.VT_LPWSTR or VarEnum.VT_LPSTR or VarEnum.VT_BSTR => "Text",
        (VarEnum.VT_VECTOR | VarEnum.VT_LPWSTR) or (VarEnum.VT_VECTOR | VarEnum.VT_LPSTR) or
        (VarEnum.VT_VECTOR | VarEnum.VT_BSTR) => "Text list (first value)",
        _ => null
    };

    [ComImport, Guid("1f9fc1d0-c39b-4b26-817f-011967d3440e")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyDescriptionList
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, in Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out IPropertyDescription description);
    }

    [ComImport, Guid("6f79d558-3e96-4549-a1d1-7d75d2288814")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyDescription
    {
        [PreserveSig] int GetPropertyKey(out PropertyKey key);
        [PreserveSig] int GetCanonicalName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int GetPropertyType(out ushort type);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string label);
    }

    [DllImport("propsys.dll", ExactSpelling = true)]
    private static extern int PSEnumeratePropertyDescriptions(uint filter, in Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyDescriptionList descriptions);
}
