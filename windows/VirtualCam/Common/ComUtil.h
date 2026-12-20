// Общие части COM DLL: счётчик ссылок модуля, фабрика классов, регистрация.
#pragma once

#include <windows.h>
#include <unknwn.h>

#include <atomic>
#include <string>

namespace phonecam {

inline std::atomic<long> g_objects{0};

struct ModuleRef {
    ModuleRef() { ++g_objects; }
    ~ModuleRef() { --g_objects; }
    ModuleRef(const ModuleRef&) = delete;
    ModuleRef& operator=(const ModuleRef&) = delete;
};

class SrwLock {
public:
    explicit SrwLock(SRWLOCK& lock) : lock_(lock) { AcquireSRWLockExclusive(&lock_); }
    ~SrwLock() { ReleaseSRWLockExclusive(&lock_); }
    SrwLock(const SrwLock&) = delete;
    SrwLock& operator=(const SrwLock&) = delete;

private:
    SRWLOCK& lock_;
};

using CreateFunction = HRESULT (*)(REFIID, void**);

class ClassFactory final : public IClassFactory {
public:
    explicit ClassFactory(CreateFunction create) : create_(create) {}

    STDMETHODIMP QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid != IID_IUnknown && iid != IID_IClassFactory) return E_NOINTERFACE;
        *out = static_cast<IClassFactory*>(this);
        AddRef();
        return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return ++refs_; }
    STDMETHODIMP_(ULONG) Release() override {
        const ULONG refs = --refs_;
        if (!refs) delete this;
        return refs;
    }
    STDMETHODIMP CreateInstance(IUnknown* outer, REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        return outer ? CLASS_E_NOAGGREGATION : create_(iid, out);
    }
    STDMETHODIMP LockServer(BOOL lock) override {
        lock ? ++g_objects : --g_objects;
        return S_OK;
    }

private:
    std::atomic<ULONG> refs_{1};
    CreateFunction create_;
    ModuleRef module_;
};

inline std::wstring GuidString(REFGUID guid) {
    wchar_t text[64] = {};
    StringFromGUID2(guid, text, 64);
    return text;
}

inline HRESULT SetRegistryString(const std::wstring& key, const wchar_t* name, const std::wstring& value) {
    return HRESULT_FROM_WIN32(RegSetKeyValueW(HKEY_LOCAL_MACHINE, key.c_str(), name, REG_SZ, value.c_str(),
                                              DWORD((value.size() + 1) * sizeof(wchar_t))));
}

inline HRESULT RegisterServer(HMODULE module, REFCLSID clsid, const wchar_t* description) {
    wchar_t path[MAX_PATH] = {};
    const DWORD length = GetModuleFileNameW(module, path, MAX_PATH);
    if (!length || length == MAX_PATH) return E_FAIL;
    const std::wstring key = L"Software\\Classes\\CLSID\\" + GuidString(clsid);
    HRESULT hr = SetRegistryString(key, nullptr, description);
    if (SUCCEEDED(hr)) hr = SetRegistryString(key + L"\\InprocServer32", nullptr, path);
    if (SUCCEEDED(hr)) hr = SetRegistryString(key + L"\\InprocServer32", L"ThreadingModel", L"Both");
    return hr;
}

inline HRESULT UnregisterServer(REFCLSID clsid) {
    const std::wstring key = L"Software\\Classes\\CLSID\\" + GuidString(clsid);
    const LSTATUS status = RegDeleteTreeW(HKEY_LOCAL_MACHINE, key.c_str());
    return status == ERROR_FILE_NOT_FOUND ? S_OK : HRESULT_FROM_WIN32(status);
}

}  // namespace phonecam
