using System.Runtime.InteropServices;
using System.Text;

namespace HeadlessProbe;

/// <summary>
/// Managed re-implementations of the few Godot natives that game logic touches incidentally
/// (String / StringName / NodePath creation in static fields of UI classes).
/// Memory layout matches Godot's CowData: [refcount:int64][size:int64][UTF-32 chars + NUL], pointer at chars.
/// StringNames/NodePaths are interned so pointer equality == string equality, as in Godot.
/// </summary>
public static unsafe class FakeNatives
{
    static readonly Dictionary<string, nint> Interned = new();
    static readonly object Gate = new();

    public static readonly (string slot, nint fn)[] Table =
    [
        ("godotsharp_string_new_with_utf16_chars", (nint)(delegate* unmanaged<nint*, char*, void>)&StringNewUtf16),
        ("godotsharp_string_destroy", (nint)(delegate* unmanaged<nint*, void>)&StringDestroy),
        ("godotsharp_string_name_new_from_string", (nint)(delegate* unmanaged<nint*, nint*, void>)&InternFromString),
        ("godotsharp_string_name_new_copy", (nint)(delegate* unmanaged<nint*, nint*, void>)&CopyPtr),
        ("godotsharp_string_name_destroy", (nint)(delegate* unmanaged<nint*, void>)&NoopDestroy),
        ("godotsharp_string_name_as_string", (nint)(delegate* unmanaged<nint*, nint*, void>)&InternedAsString),
        ("godotsharp_node_path_new_from_string", (nint)(delegate* unmanaged<nint*, nint*, void>)&InternFromString),
        ("godotsharp_node_path_new_copy", (nint)(delegate* unmanaged<nint*, nint*, void>)&CopyPtr),
        ("godotsharp_node_path_destroy", (nint)(delegate* unmanaged<nint*, void>)&NoopDestroy),
        ("godotsharp_node_path_as_string", (nint)(delegate* unmanaged<nint*, nint*, void>)&InternedAsString),
    ];

    public static nint Alloc(string s)
    {
        var bytes = Encoding.UTF32.GetBytes(s + "\0");
        var block = (byte*)NativeMemory.Alloc((nuint)(16 + bytes.Length));
        *(long*)block = 1;
        *(long*)(block + 8) = s.Length + 1;
        bytes.CopyTo(new Span<byte>(block + 16, bytes.Length));
        return (nint)(block + 16);
    }

    public static string Read(nint ptr)
    {
        if (ptr == 0) return "";
        long size = *(long*)(ptr - 8);
        return size <= 1 ? "" : Encoding.UTF32.GetString((byte*)ptr, (int)(size - 1) * 4);
    }

    [UnmanagedCallersOnly] static void StringNewUtf16(nint* dest, char* p) => *dest = Alloc(p == null ? "" : new string(p));
    [UnmanagedCallersOnly] static void StringNewCopy(nint* dest, nint* src) => *dest = Alloc(Read(*src));
    [UnmanagedCallersOnly] static void StringDestroy(nint* self)
    {
        if (*self != 0) NativeMemory.Free((void*)(*self - 16));
        *self = 0;
    }

    [UnmanagedCallersOnly] static void InternFromString(nint* dest, nint* str)
    {
        var s = Read(*str);
        if (s.Length == 0) { *dest = 0; return; }
        lock (Gate)
        {
            if (!Interned.TryGetValue(s, out var p)) Interned[s] = p = Alloc(s);
            *dest = p;
        }
    }

    [UnmanagedCallersOnly] static void CopyPtr(nint* dest, nint* src) => *dest = *src;
    [UnmanagedCallersOnly] static void NoopDestroy(nint* self) => *self = 0;
    [UnmanagedCallersOnly] static void InternedAsString(nint* dest, nint* name) => *dest = Alloc(Read(*name));
}
