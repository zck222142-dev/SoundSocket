// SoundSocket mic plug-in.
//
// A Windows "audio processing object" (APO) that SoundSocket installs on a microphone as an
// endpoint effect. It runs inside Windows' own audio engine (audiodg.exe), so it needs no driver.
//
//  * Everything the real mic hears is copied to SoundSocket (ring A).
//  * While SoundSocket is running, apps that use this mic (Discord, OBS, games…) get SoundSocket's
//    processed audio instead (ring B).
//  * If SoundSocket isn't running, the mic works exactly as normal.
//
// Written from Microsoft's documentation of the APO interfaces (audioenginebaseapo.h).
// APOProcess runs on a real-time thread: no allocations, no locks, no waiting in there.

#include <initguid.h>
#include <windows.h>
#include <sddl.h>
#include <objbase.h>
#include <mmdeviceapi.h>
#include <audioenginebaseapo.h>
#include <audiomediatype.h>
#include <atomic>
#include <new>
#include <cwctype>
#include <cstring>
#include <cstdio>
#include <cwchar>
#include "SharedLayout.h"

// {BBD65C7C-72C1-49D3-AE98-81AEB55D3A08}
static const CLSID CLSID_SoundSocketMic =
    { 0xbbd65c7c, 0x72c1, 0x49d3, { 0xae, 0x98, 0x81, 0xae, 0xb5, 0x5d, 0x3a, 0x08 } };

// KSDATAFORMAT_SUBTYPE_IEEE_FLOAT {00000003-0000-0010-8000-00aa00389b71}
static const GUID FloatFormat =
    { 0x00000003, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xaa, 0x00, 0x38, 0x9b, 0x71 } };

static std::atomic<long> g_objects{ 0 };
static std::atomic<long> g_locks{ 0 };

class SoundSocketMic final :
    public IAudioProcessingObject,
    public IAudioProcessingObjectRT,
    public IAudioProcessingObjectConfiguration,
    public IAudioSystemEffects
{
public:
    SoundSocketMic() { g_objects++; m_endpoint[0] = 0; }
    ~SoundSocketMic() { CloseShared(); g_objects--; }

    // ----- IUnknown -----
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (riid == __uuidof(IUnknown) || riid == __uuidof(IAudioProcessingObject))
            *ppv = static_cast<IAudioProcessingObject*>(this);
        else if (riid == __uuidof(IAudioProcessingObjectRT))
            *ppv = static_cast<IAudioProcessingObjectRT*>(this);
        else if (riid == __uuidof(IAudioProcessingObjectConfiguration))
            *ppv = static_cast<IAudioProcessingObjectConfiguration*>(this);
        else if (riid == __uuidof(IAudioSystemEffects))
            *ppv = static_cast<IAudioSystemEffects*>(this);
        else
            return E_NOINTERFACE;
        AddRef();
        return S_OK;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return ++m_refs; }
    STDMETHODIMP_(ULONG) Release() override
    {
        ULONG r = --m_refs;
        if (r == 0) delete this;
        return r;
    }

    // ----- IAudioProcessingObject -----
    STDMETHODIMP Reset() override { return S_OK; }

    STDMETHODIMP GetLatency(HNSTIME* pTime) override
    {
        if (!pTime) return E_POINTER;
        *pTime = 0;
        return S_OK;
    }

    STDMETHODIMP GetRegistrationProperties(APO_REG_PROPERTIES** ppRegProps) override
    {
        if (!ppRegProps) return E_POINTER;
        auto* p = static_cast<APO_REG_PROPERTIES*>(CoTaskMemAlloc(sizeof(APO_REG_PROPERTIES)));
        if (!p) return E_OUTOFMEMORY;
        ZeroMemory(p, sizeof(*p));
        p->clsid = CLSID_SoundSocketMic;
        p->Flags = APO_FLAG_DEFAULT;
        wcscpy_s(p->szFriendlyName, L"SoundSocket Mic");
        wcscpy_s(p->szCopyrightInfo, L"SoundSocket");
        p->u32MajorVersion = 1;
        p->u32MinorVersion = 0;
        p->u32MinInputConnections = 1;
        p->u32MaxInputConnections = 1;
        p->u32MinOutputConnections = 1;
        p->u32MaxOutputConnections = 1;
        p->u32MaxInstances = 0xFFFFFFFF;
        p->u32NumAPOInterfaces = 1;
        p->iidAPOInterfaceList[0] = __uuidof(IAudioProcessingObject);
        *ppRegProps = p;
        return S_OK;
    }

    STDMETHODIMP Initialize(UINT32 cbDataSize, BYTE* pbyData) override
    {
        // For system effects Windows passes APOInitSystemEffects(2). Both start with the same
        // fields, and pAPOEndpointProperties tells us which microphone we're on.
        if (pbyData && cbDataSize >= sizeof(APOInitSystemEffects))
        {
            auto* init = reinterpret_cast<APOInitSystemEffects*>(pbyData);
            if (init->pAPOEndpointProperties)
            {
                PROPVARIANT pv;
                PropVariantInit(&pv);
                if (SUCCEEDED(init->pAPOEndpointProperties->GetValue(PKEY_AudioEndpoint_GUID, &pv))
                    && pv.vt == VT_LPWSTR && pv.pwszVal)
                {
                    wcsncpy_s(m_endpoint, pv.pwszVal, _TRUNCATE);
                    // Names are case-sensitive; SoundSocket uses lowercase too.
                    for (wchar_t* c = m_endpoint; *c; c++) *c = static_cast<wchar_t>(towlower(*c));
                }
                PropVariantClear(&pv);
            }
        }
        return S_OK;
    }

    STDMETHODIMP IsInputFormatSupported(IAudioMediaType* pOppositeFormat, IAudioMediaType* pRequestedInputFormat,
                                        IAudioMediaType** ppSupportedInputFormat) override
    {
        return CheckFormat(pOppositeFormat, pRequestedInputFormat, ppSupportedInputFormat);
    }

    STDMETHODIMP IsOutputFormatSupported(IAudioMediaType* pOppositeFormat, IAudioMediaType* pRequestedOutputFormat,
                                         IAudioMediaType** ppSupportedOutputFormat) override
    {
        return CheckFormat(pOppositeFormat, pRequestedOutputFormat, ppSupportedOutputFormat);
    }

    STDMETHODIMP GetInputChannelCount(UINT32* pu32ChannelCount) override
    {
        if (!pu32ChannelCount) return E_POINTER;
        *pu32ChannelCount = m_channels;
        return S_OK;
    }

    // ----- IAudioProcessingObjectConfiguration -----
    STDMETHODIMP LockForProcess(UINT32 u32NumInputConnections, APO_CONNECTION_DESCRIPTOR** ppInputConnections,
                                UINT32 u32NumOutputConnections, APO_CONNECTION_DESCRIPTOR** ppOutputConnections) override
    {
        if (u32NumInputConnections < 1 || u32NumOutputConnections < 1 || !ppInputConnections || !ppOutputConnections)
            return E_INVALIDARG;
        UNCOMPRESSEDAUDIOFORMAT f{};
        if (!ppInputConnections[0]->pFormat || FAILED(ppInputConnections[0]->pFormat->GetUncompressedAudioFormat(&f)))
            return E_INVALIDARG;
        m_channels = f.dwSamplesPerFrame ? f.dwSamplesPerFrame : 1;
        m_rate = static_cast<UINT32>(f.fFramesPerSecond + 0.5f);
        OpenShared();
        m_locked = true;
        return S_OK;
    }

    STDMETHODIMP UnlockForProcess() override
    {
        m_locked = false;
        CloseShared();
        return S_OK;
    }

    // ----- IAudioProcessingObjectRT -----
    void STDMETHODCALLTYPE APOProcess(UINT32 u32NumInputConnections, APO_CONNECTION_PROPERTY** ppInputConnections,
                                      UINT32 u32NumOutputConnections, APO_CONNECTION_PROPERTY** ppOutputConnections) override
    {
        if (u32NumInputConnections < 1 || u32NumOutputConnections < 1) return;
        APO_CONNECTION_PROPERTY* in = ppInputConnections[0];
        APO_CONNECTION_PROPERTY* out = ppOutputConnections[0];
        const UINT32 frames = in->u32ValidFrameCount;
        const UINT32 ch = m_channels;
        const float* src = reinterpret_cast<const float*>(in->pBuffer);
        float* dst = reinterpret_cast<float*>(out->pBuffer);
        const bool silent = (in->u32BufferFlags == BUFFER_SILENT);

        out->u32ValidFrameCount = frames;

        if (!m_view)
        {
            PassThrough(src, dst, frames, ch, silent, out);
            return;
        }

        using namespace SharedLayout;
        const int64_t mask = CapacityFrames - 1;

        // 1) What the mic hears -> SoundSocket (ring A), as stereo.
        int64_t w = ReadAcquire64(I64(OffMicWrite));
        for (UINT32 i = 0; i < frames; i++)
        {
            float l = silent ? 0.f : src[i * ch];
            float r = (silent || ch < 2) ? l : src[i * ch + 1];
            int64_t slot = ((w + i) & mask) * 2;
            m_ringA[slot] = l;
            m_ringA[slot + 1] = r;
        }
        WriteRelease64(I64(OffMicWrite), w + frames);
        const int64_t now = static_cast<int64_t>(GetTickCount64());
        WriteRelease64(I64(OffApoHeartbeat), now);

        // 2) SoundSocket not running? Then the mic behaves normally.
        const int64_t appBeat = ReadAcquire64(I64(OffAppHeartbeat));
        if (now - appBeat > AliveMs)
        {
            PassThrough(src, dst, frames, ch, silent, out);
            return;
        }

        // 3) Give apps SoundSocket's processed audio (ring B).
        const int64_t ow = ReadAcquire64(I64(OffOutWrite));
        int64_t rd = ReadAcquire64(I64(OffOutRead));
        int64_t avail = ow - rd;
        if (avail < 0 || avail > TargetFrames * 3) // fell behind or drifted: jump to ~20 ms behind
        {
            rd = ow - TargetFrames;
            avail = TargetFrames;
        }
        const UINT32 n = static_cast<UINT32>(avail < frames ? avail : frames);
        for (UINT32 i = 0; i < n; i++)
        {
            int64_t slot = ((rd + i) & mask) * 2;
            float l = m_ringB[slot], r = m_ringB[slot + 1];
            if (ch == 1) dst[i] = (l + r) * 0.5f;
            else
            {
                float* f = dst + i * ch;
                f[0] = l;
                f[1] = r;
                for (UINT32 c = 2; c < ch; c++) f[c] = (c & 1) ? r : l;
            }
        }
        if (n < frames) memset(dst + static_cast<size_t>(n) * ch, 0, static_cast<size_t>(frames - n) * ch * sizeof(float));
        WriteRelease64(I64(OffOutRead), rd + n);
        out->u32BufferFlags = BUFFER_VALID;
    }

    UINT32 STDMETHODCALLTYPE CalcInputFrames(UINT32 u32OutputFrameCount) override { return u32OutputFrameCount; }
    UINT32 STDMETHODCALLTYPE CalcOutputFrames(UINT32 u32InputFrameCount) override { return u32InputFrameCount; }

private:
    static HRESULT CheckFormat(IAudioMediaType* opposite, IAudioMediaType* requested, IAudioMediaType** supported)
    {
        if (!requested || !supported) return E_POINTER;
        *supported = nullptr;
        UNCOMPRESSEDAUDIOFORMAT f{};
        if (FAILED(requested->GetUncompressedAudioFormat(&f))) return APOERR_FORMAT_NOT_SUPPORTED;
        if (f.guidFormatType != FloatFormat || f.dwBytesPerSampleContainer != 4) return APOERR_FORMAT_NOT_SUPPORTED;
        if (opposite)
        {
            UNCOMPRESSEDAUDIOFORMAT o{};
            if (SUCCEEDED(opposite->GetUncompressedAudioFormat(&o))
                && (o.dwSamplesPerFrame != f.dwSamplesPerFrame || o.fFramesPerSecond != f.fFramesPerSecond))
                return APOERR_FORMAT_NOT_SUPPORTED;
        }
        requested->AddRef();
        *supported = requested;
        return S_OK;
    }

    static void PassThrough(const float* src, float* dst, UINT32 frames, UINT32 ch, bool silent, APO_CONNECTION_PROPERTY* out)
    {
        size_t bytes = static_cast<size_t>(frames) * ch * sizeof(float);
        if (silent) { memset(dst, 0, bytes); out->u32BufferFlags = BUFFER_SILENT; }
        else { if (dst != src) memmove(dst, src, bytes); out->u32BufferFlags = BUFFER_VALID; }
    }

    LONG64 volatile* I64(uint32_t offset) const
    {
        return reinterpret_cast<LONG64 volatile*>(m_view + offset);
    }

    void OpenShared()
    {
        CloseShared();
        if (!m_endpoint[0]) return;

        wchar_t name[160];
        swprintf_s(name, L"Global\\SoundSocketMic-%s", m_endpoint);

        // Anyone on this PC (including the SoundSocket app) may open it.
        PSECURITY_DESCRIPTOR sd = nullptr;
        SECURITY_ATTRIBUTES sa{ sizeof(sa), nullptr, FALSE };
        if (ConvertStringSecurityDescriptorToSecurityDescriptorW(
                L"D:(A;;GA;;;WD)(A;;GA;;;SY)(A;;GA;;;AC)S:(ML;;NW;;;LW)", SDDL_REVISION_1, &sd, nullptr))
            sa.lpSecurityDescriptor = sd;

        m_map = CreateFileMappingW(INVALID_HANDLE_VALUE, &sa, PAGE_READWRITE, 0, SharedLayout::TotalBytes, name);
        if (sd) LocalFree(sd);
        if (!m_map) return;

        m_view = static_cast<BYTE*>(MapViewOfFile(m_map, FILE_MAP_ALL_ACCESS, 0, 0, SharedLayout::TotalBytes));
        if (!m_view) { CloseHandle(m_map); m_map = nullptr; return; }

        using namespace SharedLayout;
        m_ringA = reinterpret_cast<float*>(m_view + OffRingA);
        m_ringB = reinterpret_cast<float*>(m_view + OffRingB);
        *reinterpret_cast<uint32_t*>(m_view + OffVersion) = Version;
        *reinterpret_cast<uint32_t*>(m_view + OffSampleRate) = m_rate;
        *reinterpret_cast<uint32_t*>(m_view + OffChannels) = Channels;
        *reinterpret_cast<uint32_t*>(m_view + OffCapacity) = CapacityFrames;
        MemoryBarrier();
        *reinterpret_cast<uint32_t volatile*>(m_view + OffMagic) = Magic;
    }

    void CloseShared()
    {
        BYTE* v = m_view;
        m_view = nullptr;
        m_ringA = m_ringB = nullptr;
        if (v) UnmapViewOfFile(v);
        if (m_map) { CloseHandle(m_map); m_map = nullptr; }
    }

    std::atomic<ULONG> m_refs{ 1 };
    wchar_t m_endpoint[64];
    UINT32 m_channels = 2;
    UINT32 m_rate = 48000;
    bool m_locked = false;
    HANDLE m_map = nullptr;
    BYTE* m_view = nullptr;
    float* m_ringA = nullptr;
    float* m_ringB = nullptr;
};

// ----- Class factory and DLL exports -----

class Factory final : public IClassFactory
{
public:
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == __uuidof(IUnknown) || riid == __uuidof(IClassFactory)) { *ppv = this; AddRef(); return S_OK; }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    STDMETHODIMP_(ULONG) AddRef() override { return 2; }   // static object
    STDMETHODIMP_(ULONG) Release() override { return 1; }

    STDMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        *ppv = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        auto* obj = new (std::nothrow) SoundSocketMic();
        if (!obj) return E_OUTOFMEMORY;
        HRESULT hr = obj->QueryInterface(riid, ppv);
        obj->Release();
        return hr;
    }
    STDMETHODIMP LockServer(BOOL lock) override
    {
        if (lock) g_locks++; else g_locks--;
        return S_OK;
    }
};

static Factory g_factory;

extern "C" HRESULT __stdcall DllGetClassObject(REFCLSID rclsid, REFIID riid, void** ppv)
{
    if (rclsid != CLSID_SoundSocketMic) return CLASS_E_CLASSNOTAVAILABLE;
    return g_factory.QueryInterface(riid, ppv);
}

extern "C" HRESULT __stdcall DllCanUnloadNow()
{
    return (g_objects == 0 && g_locks == 0) ? S_OK : S_FALSE;
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH) DisableThreadLibraryCalls(module);
    return TRUE;
}
