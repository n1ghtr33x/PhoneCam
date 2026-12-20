using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PhoneCam.Core;

public enum VirtualCameraState { Ready, NotInstalled, Failed }

public sealed record VirtualCameraStatus(VirtualCameraState State, string Message);

/// <summary>
/// Windows 11 — камера Media Foundation, которую регистрирует студия; Windows 10 — фильтр DirectShow,
/// который регистрирует установщик.
/// </summary>
public static partial class VirtualCamera
{
    private const string MediaFoundationClsid = "{6E0B7C53-5E2F-4B0C-9B2D-7A1C4D3F8E21}";
    private const string DirectShowClsid = "{A4C0F2D7-3B61-4E8A-8F15-2C9D6E7B1A43}";

    public static bool UsesMediaFoundation => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>Создаёт камеру, если её ещё нет. Может занять секунду, вызывать не из UI-потока.</summary>
    public static VirtualCameraStatus Install()
    {
        if (!IsRegistered(UsesMediaFoundation ? MediaFoundationClsid : DirectShowClsid))
            return new(VirtualCameraState.NotInstalled, "Компонент камеры не зарегистрирован. Переустановите PhoneCam");
        if (!UsesMediaFoundation) return new(VirtualCameraState.Ready, "Камера «PhoneCam» готова (DirectShow)");
        try
        {
            int hr = PhoneCamInstallCamera();
            return hr >= 0
                ? new(VirtualCameraState.Ready, "Камера «PhoneCam» готова")
                : new(VirtualCameraState.Failed, $"Windows не создала камеру (0x{hr:X8}): {Marshal.GetExceptionForHR(hr)?.Message}");
        }
        catch (DllNotFoundException e)
        {
            return new(VirtualCameraState.Failed, e.Message);
        }
    }

    public static int Remove()
    {
        if (!UsesMediaFoundation) return 0;
        try { return PhoneCamRemoveCamera(); }
        catch (DllNotFoundException) { return 0; }
    }

    private static bool IsRegistered(string clsid)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"Software\Classes\CLSID\{clsid}\InprocServer32");
        return key?.GetValue(null) is string path && File.Exists(path);
    }

    [LibraryImport("PhoneCamMF.dll")]
    private static partial int PhoneCamInstallCamera();

    [LibraryImport("PhoneCamMF.dll")]
    private static partial int PhoneCamRemoveCamera();
}
