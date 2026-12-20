#include <windows.h>
#include <objbase.h>
#include <initguid.h>

#include "MediaSource.h"

#include <mfvirtualcamera.h>

using namespace phonecam;

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, void*) {
    if (reason == DLL_PROCESS_ATTACH) {
        g_module = module;
        DisableThreadLibraryCalls(module);
    }
    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID iid, void** out) {
    if (!out) return E_POINTER;
    *out = nullptr;
    if (clsid != CLSID_PhoneCamSource) return CLASS_E_CLASSNOTAVAILABLE;
    auto* factory = new (std::nothrow) ClassFactory(CreateActivator);
    if (!factory) return E_OUTOFMEMORY;
    const HRESULT hr = factory->QueryInterface(iid, out);
    factory->Release();
    return hr;
}

STDAPI DllCanUnloadNow() { return g_objects == 0 ? S_OK : S_FALSE; }

STDAPI DllRegisterServer() { return RegisterServer(g_module, CLSID_PhoneCamSource, L"PhoneCam Virtual Camera"); }

STDAPI DllUnregisterServer() { return UnregisterServer(CLSID_PhoneCamSource); }

namespace {

// MFCreateVirtualCamera есть только в Windows 11, поэтому ищем её во время выполнения.
HRESULT OpenVirtualCamera(IMFVirtualCamera** camera) {
    HMODULE library = LoadLibraryExW(L"mfsensorgroup.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!library) return HRESULT_FROM_WIN32(GetLastError());
    const auto create =
        reinterpret_cast<decltype(&MFCreateVirtualCamera)>(GetProcAddress(library, "MFCreateVirtualCamera"));
    if (!create) return HRESULT_FROM_WIN32(ERROR_OLD_WIN_VERSION);
    const std::wstring source = GuidString(CLSID_PhoneCamSource);
    return create(MFVirtualCameraType_SoftwareCameraSource, MFVirtualCameraLifetime_System,
                  MFVirtualCameraAccess_CurrentUser, L"PhoneCam", source.c_str(), nullptr, 0, camera);
}

template <typename Action>
HRESULT WithVirtualCamera(Action action) {
    const HRESULT com = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    HRESULT hr = MFStartup(MF_VERSION);
    if (SUCCEEDED(hr)) {
        {
            ComPtr<IMFVirtualCamera> camera;
            hr = OpenVirtualCamera(&camera);
            if (SUCCEEDED(hr)) {
                hr = action(camera.Get());
                camera->Shutdown();
            }
        }
        MFShutdown();
    }
    if (SUCCEEDED(com)) CoUninitialize();
    return hr;
}

}  // namespace

// Вызываются студией. Камера с Lifetime_System остаётся в системе и после закрытия студии.
STDAPI PhoneCamInstallCamera() {
    return WithVirtualCamera([](IMFVirtualCamera* camera) { return camera->Start(nullptr); });
}

STDAPI PhoneCamRemoveCamera() {
    return WithVirtualCamera([](IMFVirtualCamera* camera) { return camera->Remove(); });
}
