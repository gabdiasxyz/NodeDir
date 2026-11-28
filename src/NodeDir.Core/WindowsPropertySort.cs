using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NodeDir.Core;

/// <summary>Sorts files by a canonical Windows Shell property without a per-property registry.</summary>
[SupportedOSPlatform("windows")]
public static partial class WindowsPropertySort
{
    private const int ChangedApartmentMode = unchecked((int)0x80010106);
    private const uint ApartmentThreaded = 2;
    private const int ParallelReadThreshold = 32;
    private const int MaximumReaders = 4;
    private static readonly Guid PropertyStoreId = typeof(IPropertyStore).GUID;

    internal static IComparable?[] ReadValues(IReadOnlyList<string> paths, string property)
    {
        var uninitialize = InitializeCom();
        try { return ReadSortKeys(paths, ResolveKey(property)); }
        finally { UninitializeCom(uninitialize); }
    }

    private static PropertyKey ResolveKey(string property) => PSGetPropertyKeyFromName(property, out var key) >= 0
        ? key : throw new ArgumentException($"Unknown Windows property: {property}", nameof(property));

    public static (IReadOnlyList<string> Paths, IReadOnlyList<string> MissingPaths) Sort(
        IReadOnlyList<string> paths, string property, bool descending)
    {
        var uninitialize = InitializeCom();
        try
        {
            var keys = ReadSortKeys(paths, ResolveKey(property));
            var supported = new List<(string Path, IComparable Key)>();
            var missing = new List<string>();
            for (var index = 0; index < paths.Count; index++)
            {
                if (keys[index] is { } sortKey)
                    supported.Add((paths[index], sortKey));
                else
                    missing.Add(paths[index]);
            }

            var comparer = Comparer<IComparable>.Create(CompareKeys);
            var ordered = descending
                ? supported.OrderByDescending(item => item.Key, comparer)
                : supported.OrderBy(item => item.Key, comparer);
            return (ordered.Select(item => item.Path).Concat(missing).ToArray(), missing);
        }
        finally
        {
            UninitializeCom(uninitialize);
        }
    }

    private static IComparable?[] ReadSortKeys(IReadOnlyList<string> paths, PropertyKey key)
    {
        var keys = new IComparable?[paths.Count];
        var readers = Math.Min(MaximumReaders, Environment.ProcessorCount);
        if (paths.Count < ParallelReadThreshold || readers == 1)
        {
            for (var i = 0; i < paths.Count; i++)
                keys[i] = ReadSortKey(paths[i], key);
            return keys;
        }

        // Writing by index keeps ties and missing files in input order.
        Parallel.For(0, paths.Count, new ParallelOptions { MaxDegreeOfParallelism = readers },
            InitializeCom,
            (i, _, uninitialize) =>
            {
                keys[i] = ReadSortKey(paths[i], key);
                return uninitialize;
            },
            UninitializeCom);
        return keys;
    }

    private static bool InitializeCom()
    {
        var result = CoInitializeEx(IntPtr.Zero, ApartmentThreaded);
        if (result < 0 && result != ChangedApartmentMode)
            Marshal.ThrowExceptionForHR(result);

        // Both S_OK and S_FALSE must be balanced on the calling thread.
        return result >= 0;
    }

    private static void UninitializeCom(bool initialized)
    {
        if (initialized)
            CoUninitialize();
    }

    internal static int CompareKeys(IComparable left, IComparable right)
    {
        if (left is string leftText && right is string rightText)
            return StringComparer.CurrentCultureIgnoreCase.Compare(leftText, rightText);
        if (left.GetType() == right.GetType())
            return left.CompareTo(right);
        return (left, right) switch
        {
            (decimal a, double b) => ((double)a).CompareTo(b),
            (double a, decimal b) => a.CompareTo((double)b),
            // Canonical fields normally have one type; keep heterogeneous values deterministic.
            _ => StringComparer.Ordinal.Compare(left.GetType().Name, right.GetType().Name)
        };
    }

    private static IComparable? ReadSortKey(string path, PropertyKey key)
    {
        var store = OpenPropertyStore(path);
        if (store is null)
            return null;
        try { return ReadSortKey(store, key); }
        finally { Marshal.ReleaseComObject(store); }
    }

    private static IPropertyStore? OpenPropertyStore(string path)
    {
        const uint bestEffort = 0x40;
        return SHGetPropertyStoreFromParsingName(path, IntPtr.Zero, bestEffort, in PropertyStoreId, out var store) >= 0 ? store : null;
    }

    private static IComparable? ReadSortKey(IPropertyStore store, PropertyKey key)
    {
        var value = default(PropertyVariant);
        try
        {
            return store.GetValue(in key, out value) >= 0 ? value.ToSortKey() : null;
        }
        finally
        {
            PropVariantClear(ref value);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CountedVector
    {
        public uint Count;
        public IntPtr Elements;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropertyVariant
    {
        private const VarEnum UnicodeVector = VarEnum.VT_VECTOR | VarEnum.VT_LPWSTR;
        private const VarEnum AnsiVector = VarEnum.VT_VECTOR | VarEnum.VT_LPSTR;
        private const VarEnum BstrVector = VarEnum.VT_VECTOR | VarEnum.VT_BSTR;

        [FieldOffset(0)] private readonly ushort _type;
        [FieldOffset(8)] private readonly long _integer;
        [FieldOffset(8)] private readonly double _double;
        [FieldOffset(8)] private readonly float _float;
        [FieldOffset(8)] private readonly IntPtr _pointer;
        // The vector gives the native union its correct size on both 32-bit and 64-bit Windows.
        [FieldOffset(8)] private readonly CountedVector _vector;

        public readonly IComparable? ToSortKey() => (VarEnum)_type switch
        {
            VarEnum.VT_I1 => (decimal)(sbyte)_integer,
            VarEnum.VT_UI1 => (decimal)(byte)_integer,
            VarEnum.VT_I2 => (decimal)(short)_integer,
            VarEnum.VT_UI2 => (decimal)(ushort)_integer,
            VarEnum.VT_I4 or VarEnum.VT_INT => (decimal)(int)_integer,
            VarEnum.VT_UI4 or VarEnum.VT_UINT => (decimal)(uint)_integer,
            VarEnum.VT_I8 => (decimal)_integer,
            VarEnum.VT_UI8 => (decimal)(ulong)_integer,
            VarEnum.VT_CY => _integer / 10_000m,
            VarEnum.VT_R4 when float.IsFinite(_float) => (double)_float,
            VarEnum.VT_R8 when double.IsFinite(_double) => _double,
            VarEnum.VT_BOOL => (short)_integer != 0,
            VarEnum.VT_FILETIME when _integer >= 0 && _integer <= DateTime.MaxValue.ToFileTimeUtc()
                => DateTime.FromFileTimeUtc(_integer),
            VarEnum.VT_DATE when _double > -657435 && _double < 2958466 => DateTime.FromOADate(_double),
            VarEnum.VT_LPWSTR or VarEnum.VT_LPSTR or VarEnum.VT_BSTR => ReadText(_pointer, (VarEnum)_type),
            UnicodeVector or AnsiVector or BstrVector
                when _vector.Count > 0 && _vector.Elements != IntPtr.Zero
                => ReadText(Marshal.ReadIntPtr(_vector.Elements), (VarEnum)_type & ~VarEnum.VT_VECTOR),
            _ => null
        };

        private static string? ReadText(IntPtr pointer, VarEnum type)
        {
            if (pointer == IntPtr.Zero)
                return null;
            var text = type switch
            {
                VarEnum.VT_LPSTR => Marshal.PtrToStringAnsi(pointer),
                VarEnum.VT_BSTR => Marshal.PtrToStringBSTR(pointer),
                _ => Marshal.PtrToStringUni(pointer)
            };
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        // The first two slots precede GetValue in the native interface.
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(in PropertyKey key, out PropertyVariant value);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint apartment);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropertyVariant value);

    [DllImport("propsys.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int PSGetPropertyKeyFromName(string name, out PropertyKey key);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetPropertyStoreFromParsingName(
        string path, IntPtr bindContext, uint flags, in Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);
}
