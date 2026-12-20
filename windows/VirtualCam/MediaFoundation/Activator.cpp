// IMFActivate: Frame Server создаёт этот объект по CLSID и получает от него медиаисточник.
#include "MediaSource.h"

#include <mfvirtualcamera.h>

namespace phonecam {

namespace {

class Activator final : public IMFActivate {
public:
    HRESULT Initialize() {
        HRESULT hr = MFCreateAttributes(&attributes_, 2);
        if (SUCCEEDED(hr)) hr = attributes_->SetUINT32(MF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES, 1);
        if (SUCCEEDED(hr)) hr = attributes_->SetGUID(MFT_TRANSFORM_CLSID_Attribute, CLSID_PhoneCamSource);
        return hr;
    }

    STDMETHODIMP QueryInterface(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        if (iid != __uuidof(IUnknown) && iid != __uuidof(IMFAttributes) && iid != __uuidof(IMFActivate))
            return E_NOINTERFACE;
        *out = static_cast<IMFActivate*>(this);
        AddRef();
        return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return ++refs_; }
    STDMETHODIMP_(ULONG) Release() override {
        const ULONG refs = --refs_;
        if (!refs) delete this;
        return refs;
    }

    STDMETHODIMP ActivateObject(REFIID iid, void** out) override {
        if (!out) return E_POINTER;
        *out = nullptr;
        SrwLock guard(lock_);
        if (!source_) {
            ComPtr<MediaSource> source;
            source.Attach(new (std::nothrow) MediaSource());
            if (!source) return E_OUTOFMEMORY;
            const HRESULT hr = source->Initialize(attributes_.Get());
            if (FAILED(hr)) return hr;
            source_ = source;
        }
        return source_->QueryInterface(iid, out);
    }
    STDMETHODIMP ShutdownObject() override {
        SrwLock guard(lock_);
        if (source_) source_->Shutdown();
        source_.Reset();
        return S_OK;
    }
    STDMETHODIMP DetachObject() override {
        SrwLock guard(lock_);
        source_.Reset();
        return S_OK;
    }

    // IMFAttributes целиком передаётся внутреннему хранилищу.
    STDMETHODIMP GetItem(REFGUID k, PROPVARIANT* v) override { return attributes_->GetItem(k, v); }
    STDMETHODIMP GetItemType(REFGUID k, MF_ATTRIBUTE_TYPE* t) override { return attributes_->GetItemType(k, t); }
    STDMETHODIMP CompareItem(REFGUID k, REFPROPVARIANT v, BOOL* r) override { return attributes_->CompareItem(k, v, r); }
    STDMETHODIMP Compare(IMFAttributes* a, MF_ATTRIBUTES_MATCH_TYPE t, BOOL* r) override {
        return attributes_->Compare(a, t, r);
    }
    STDMETHODIMP GetUINT32(REFGUID k, UINT32* v) override { return attributes_->GetUINT32(k, v); }
    STDMETHODIMP GetUINT64(REFGUID k, UINT64* v) override { return attributes_->GetUINT64(k, v); }
    STDMETHODIMP GetDouble(REFGUID k, double* v) override { return attributes_->GetDouble(k, v); }
    STDMETHODIMP GetGUID(REFGUID k, GUID* v) override { return attributes_->GetGUID(k, v); }
    STDMETHODIMP GetStringLength(REFGUID k, UINT32* l) override { return attributes_->GetStringLength(k, l); }
    STDMETHODIMP GetString(REFGUID k, LPWSTR v, UINT32 s, UINT32* l) override { return attributes_->GetString(k, v, s, l); }
    STDMETHODIMP GetAllocatedString(REFGUID k, LPWSTR* v, UINT32* l) override {
        return attributes_->GetAllocatedString(k, v, l);
    }
    STDMETHODIMP GetBlobSize(REFGUID k, UINT32* s) override { return attributes_->GetBlobSize(k, s); }
    STDMETHODIMP GetBlob(REFGUID k, UINT8* b, UINT32 s, UINT32* l) override { return attributes_->GetBlob(k, b, s, l); }
    STDMETHODIMP GetAllocatedBlob(REFGUID k, UINT8** b, UINT32* s) override {
        return attributes_->GetAllocatedBlob(k, b, s);
    }
    STDMETHODIMP GetUnknown(REFGUID k, REFIID i, LPVOID* v) override { return attributes_->GetUnknown(k, i, v); }
    STDMETHODIMP SetItem(REFGUID k, REFPROPVARIANT v) override { return attributes_->SetItem(k, v); }
    STDMETHODIMP DeleteItem(REFGUID k) override { return attributes_->DeleteItem(k); }
    STDMETHODIMP DeleteAllItems() override { return attributes_->DeleteAllItems(); }
    STDMETHODIMP SetUINT32(REFGUID k, UINT32 v) override { return attributes_->SetUINT32(k, v); }
    STDMETHODIMP SetUINT64(REFGUID k, UINT64 v) override { return attributes_->SetUINT64(k, v); }
    STDMETHODIMP SetDouble(REFGUID k, double v) override { return attributes_->SetDouble(k, v); }
    STDMETHODIMP SetGUID(REFGUID k, REFGUID v) override { return attributes_->SetGUID(k, v); }
    STDMETHODIMP SetString(REFGUID k, LPCWSTR v) override { return attributes_->SetString(k, v); }
    STDMETHODIMP SetBlob(REFGUID k, const UINT8* b, UINT32 s) override { return attributes_->SetBlob(k, b, s); }
    STDMETHODIMP SetUnknown(REFGUID k, IUnknown* v) override { return attributes_->SetUnknown(k, v); }
    STDMETHODIMP LockStore() override { return attributes_->LockStore(); }
    STDMETHODIMP UnlockStore() override { return attributes_->UnlockStore(); }
    STDMETHODIMP GetCount(UINT32* c) override { return attributes_->GetCount(c); }
    STDMETHODIMP GetItemByIndex(UINT32 i, GUID* k, PROPVARIANT* v) override { return attributes_->GetItemByIndex(i, k, v); }
    STDMETHODIMP CopyAllItems(IMFAttributes* d) override { return attributes_->CopyAllItems(d); }

private:
    ~Activator() = default;
    std::atomic<ULONG> refs_{1};
    ModuleRef module_;
    SRWLOCK lock_ = SRWLOCK_INIT;
    ComPtr<IMFAttributes> attributes_;
    ComPtr<MediaSource> source_;
};

}  // namespace

HRESULT CreateActivator(REFIID iid, void** out) {
    ComPtr<Activator> activator;
    activator.Attach(new (std::nothrow) Activator());
    if (!activator) return E_OUTOFMEMORY;
    const HRESULT hr = activator->Initialize();
    return FAILED(hr) ? hr : activator->QueryInterface(iid, out);
}

}  // namespace phonecam
