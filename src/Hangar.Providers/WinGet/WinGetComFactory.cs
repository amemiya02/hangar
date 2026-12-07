using System.Runtime.InteropServices;
using Microsoft.Management.Deployment;
using WinRT;

namespace Hangar.Providers.WinGet;

/// <summary>
/// Activates official Windows Package Manager (WinGet) COM objects (Microsoft.Management.Deployment):
/// 1. Primary path for unpackaged desktop processes: calls DllGetActivationFactory on the official
///    Microsoft.Management.Deployment.dll OutOfProc factory (works without MSIX package identity).
/// 2. Fallback path: PackagedCOM out-of-proc CoCreateInstance(CLSCTX_LOCAL_SERVER).
/// ZERO winget.exe process spawning or stdout scraping.
/// </summary>
public static class WinGetComFactory
{
    private static readonly Guid ClsidPackageManager = new("C53A4F16-787E-42A4-B304-29EFFB4BF597");
    private static readonly Guid ClsidFindPackagesOptions = new("572DED96-9C60-4526-8F92-EE7D91D38C1A");
    private static readonly Guid ClsidCreateCompositePackageCatalogOptions = new("526534B8-7E46-47C8-8416-B1685C327D37");
    private static readonly Guid ClsidInstallOptions = new("1095F097-EB96-453B-B4E6-1613637F3B14");
    private static readonly Guid ClsidUninstallOptions = new("E1D9A11E-9F85-4D87-9C17-2B93143ADB8D");
    private static readonly Guid ClsidPackageMatchFilter = new("D02C9DAF-99DC-429C-B503-4E504E4AB000");

    private static readonly Guid IidIUnknown = new("00000000-0000-0000-C000-000000000046");
    private const uint ClsctxLocalServer = 0x4;

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsCreateString([MarshalAs(UnmanagedType.LPWStr)] string sourceString, uint length, out nint hstring);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint hstring);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoCreateInstance(
        [In] ref Guid rclsid,
        nint pUnkOuter,
        uint dwClsContext,
        [In] ref Guid riid,
        out nint ppv);

    public static PackageManager CreatePackageManager() =>
        Activate<PackageManager>("Microsoft.Management.Deployment.PackageManager", ClsidPackageManager);

    public static FindPackagesOptions CreateFindPackagesOptions() =>
        Activate<FindPackagesOptions>("Microsoft.Management.Deployment.FindPackagesOptions", ClsidFindPackagesOptions);

    public static CreateCompositePackageCatalogOptions CreateCompositeCatalogOptions() =>
        Activate<CreateCompositePackageCatalogOptions>("Microsoft.Management.Deployment.CreateCompositePackageCatalogOptions", ClsidCreateCompositePackageCatalogOptions);

    public static InstallOptions CreateInstallOptions() =>
        Activate<InstallOptions>("Microsoft.Management.Deployment.InstallOptions", ClsidInstallOptions);

    public static UninstallOptions CreateUninstallOptions() =>
        Activate<UninstallOptions>("Microsoft.Management.Deployment.UninstallOptions", ClsidUninstallOptions);

    public static PackageMatchFilter CreatePackageMatchFilter() =>
        Activate<PackageMatchFilter>("Microsoft.Management.Deployment.PackageMatchFilter", ClsidPackageMatchFilter);

    public static bool TryCreatePackageManager(out PackageManager? manager, out string? error)
    {
        try
        {
            manager = CreatePackageManager();
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            manager = null;
            error = ex.Message;
            return false;
        }
    }

    private static T Activate<T>(string activatableClassId, Guid fallbackClsid) where T : class
    {
        try
        {
            return ActivateViaOutOfProcDll<T>(activatableClassId);
        }
        catch (Exception primaryEx)
        {
            try
            {
                return ActivateViaCoCreateInstance<T>(fallbackClsid);
            }
            catch (Exception fallbackEx)
            {
                throw new InvalidOperationException(
                    $"WinGet COM activation failed. OutOfProcDll error: [{primaryEx.GetType().Name}] {primaryEx.Message} | CoCreateInstance error: [{fallbackEx.GetType().Name}] {fallbackEx.Message}",
                    primaryEx);
            }
        }
    }

    private static unsafe T ActivateViaOutOfProcDll<T>(string className) where T : class
    {
        nint moduleHandle = EnsureOutOfProcDllLoaded();
        nint exportPtr = NativeLibrary.GetExport(moduleHandle, "DllGetActivationFactory");
        var getFactory = (delegate* unmanaged[Stdcall]<nint, nint*, int>)exportPtr;

        int hr = WindowsCreateString(className, (uint)className.Length, out nint hstring);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            nint factoryPtr = nint.Zero;
            hr = getFactory(hstring, &factoryPtr);
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                // IActivationFactory::ActivateInstance is vtable slot 6 (after IUnknown[0..2] + IInspectable[3..5]).
                nint* vtbl = *(nint**)factoryPtr;
                var activateInstance = (delegate* unmanaged[Stdcall]<nint, nint*, int>)vtbl[6];
                nint instancePtr = nint.Zero;
                hr = activateInstance(factoryPtr, &instancePtr);
                Marshal.ThrowExceptionForHR(hr);
                try
                {
                    return MarshalInspectable<T>.FromAbi(instancePtr);
                }
                finally
                {
                    Marshal.Release(instancePtr);
                }
            }
            finally
            {
                Marshal.Release(factoryPtr);
            }
        }
        finally
        {
            _ = WindowsDeleteString(hstring);
        }
    }

    private static nint _cachedModuleHandle;

    private static nint EnsureOutOfProcDllLoaded()
    {
        nint existing = Volatile.Read(ref _cachedModuleHandle);
        if (existing != nint.Zero)
        {
            return existing;
        }

        string baseCandidate = Path.Combine(AppContext.BaseDirectory, "Microsoft.Management.Deployment.dll");
        nint loaded = File.Exists(baseCandidate)
            ? NativeLibrary.Load(baseCandidate)
            : NativeLibrary.Load("Microsoft.Management.Deployment.dll");

        Interlocked.CompareExchange(ref _cachedModuleHandle, loaded, nint.Zero);
        return Volatile.Read(ref _cachedModuleHandle);
    }

    private static T ActivateViaCoCreateInstance<T>(Guid clsid) where T : class
    {
        Guid iid = IidIUnknown;
        int hr = CoCreateInstance(ref clsid, nint.Zero, ClsctxLocalServer, ref iid, out nint ptr);
        if (hr < 0 || ptr == nint.Zero)
        {
            Marshal.ThrowExceptionForHR(hr != 0 ? hr : unchecked((int)0x80040154));
        }

        try
        {
            return MarshalInspectable<T>.FromAbi(ptr);
        }
        finally
        {
            Marshal.Release(ptr);
        }
    }
}
