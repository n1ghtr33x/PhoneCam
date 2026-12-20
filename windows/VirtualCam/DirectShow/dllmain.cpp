#include "Filter.h"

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
    if (clsid != CLSID_PhoneCamFilter) return CLASS_E_CLASSNOTAVAILABLE;
    auto* factory = new (std::nothrow) ClassFactory(CreateFilter);
    if (!factory) return E_OUTOFMEMORY;
    const HRESULT hr = factory->QueryInterface(iid, out);
    factory->Release();
    return hr;
}

STDAPI DllCanUnloadNow() { return g_objects == 0 ? S_OK : S_FALSE; }

namespace {

template <typename Action>
HRESULT WithFilterMapper(Action action) {
    const HRESULT com = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    HRESULT hr;
    {
        ComPtr<IFilterMapper2> mapper;
        hr = CoCreateInstance(CLSID_FilterMapper2, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&mapper));
        if (SUCCEEDED(hr)) hr = action(mapper.Get());
    }
    if (SUCCEEDED(com)) CoUninitialize();
    return hr;
}

}  // namespace

STDAPI DllRegisterServer() {
    const HRESULT hr = RegisterServer(g_module, CLSID_PhoneCamFilter, kCameraName);
    if (FAILED(hr)) return hr;
    return WithFilterMapper([](IFilterMapper2* mapper) {
        const REGPINTYPES types = {&MEDIATYPE_Video, &MEDIASUBTYPE_YUY2};
        wchar_t pinName[] = L"Capture";
        REGFILTERPINS pin = {};
        pin.strName = pinName;
        pin.bOutput = TRUE;
        pin.nMediaTypes = 1;
        pin.lpMediaType = &types;
        REGFILTER2 filter = {};
        filter.dwVersion = 1;
        filter.dwMerit = MERIT_DO_NOT_USE;  // не подключать фильтр автоматически при воспроизведении
        filter.cPins = 1;
        filter.rgPins = &pin;
        return mapper->RegisterFilter(CLSID_PhoneCamFilter, kCameraName, nullptr, &CLSID_VideoInputDeviceCategory,
                                      kCameraName, &filter);
    });
}

STDAPI DllUnregisterServer() {
    WithFilterMapper([](IFilterMapper2* mapper) {
        return mapper->UnregisterFilter(&CLSID_VideoInputDeviceCategory, kCameraName, CLSID_PhoneCamFilter);
    });
    return UnregisterServer(CLSID_PhoneCamFilter);
}
