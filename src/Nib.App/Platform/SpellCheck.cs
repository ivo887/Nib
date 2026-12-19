using System;
using System.Runtime.InteropServices;

namespace Nib.App.Platform;

/// <summary>
/// The dictionaries of Windows: whether a word exists. Called through the function tables of its COM objects, because the
/// AOT build knows no other way that needs no wrapper classes. One thread at a time.
/// </summary>
internal sealed unsafe partial class SpellCheck : IDisposable
{
    private static readonly Guid Factory = new("7AB36653-1796-484B-BDFA-E74F1DB7C1DC"), IFactory = new("8E018A9D-2415-4677-BF08-794EA61F94BB");
    private nint _checker;

    private SpellCheck(nint checker) => _checker = checker;

    /// <param name="language">Such as "en-US". Null when Windows has no dictionary for it.</param>
    public static SpellCheck? Open(string language)
    {
        CoInitializeEx(0, 0); // harmless when the thread has been set up
        if (CoCreateInstance(Factory, 0, 1, IFactory, out nint factory) < 0) return null;
        try
        {
            nint checker = 0;
            fixed (char* l = language)
                if (((delegate* unmanaged[Stdcall]<nint, char*, nint*, int>)Slot(factory, 5))(factory, l, &checker) < 0) return null;
            return checker == 0 ? null : new SpellCheck(checker);
        }
        finally { Marshal.Release(factory); }
    }

    public bool Knows(string word)
    {
        if (_checker == 0) return false;
        nint errors = 0, error = 0;
        fixed (char* w = word)
            if (((delegate* unmanaged[Stdcall]<nint, char*, nint*, int>)Slot(_checker, 4))(_checker, w, &errors) < 0 || errors == 0) return false;
        ((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(errors, 3))(errors, &error);
        Marshal.Release(errors);
        if (error == 0) return true;
        Marshal.Release(error);
        return false;
    }

    /// <summary>Keeps the shared (MTA) apartment alive for the life of the process.</summary>
    public static void KeepSharedApartment() => CoIncrementMTAUsage(out _);

    private static void* Slot(nint obj, int index) => (*(void***)obj)[index];

    public void Dispose()
    {
        if (_checker != 0) Marshal.Release(_checker);
        _checker = 0;
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoIncrementMTAUsage(out nint cookie);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint kind);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid type, nint outer, uint context, in Guid iid, out nint obj);
}
