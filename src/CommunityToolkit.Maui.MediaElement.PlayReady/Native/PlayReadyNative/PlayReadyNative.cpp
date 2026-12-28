// CommunityToolkit.Maui.MediaElement.PlayReady.Native.dll: the native half of CommunityToolkit.Maui.MediaElement.PlayReady.
//
// Adapted from christosk92/fluent-gpu (ops/tools/playready-native/PlayReadyNative.cpp), MIT licensed (see
// LICENSE-fluent-gpu.txt). Only the in-process protected-DASH player the package uses is kept.
//
// PlayReadyNativePlayer.windows.cs drives this DLL. CtmPlayReadyRunEx opens a session and blocks on the caller's MTA
// thread until the player stops it (CtmPlayReadyStopSession) or it fails:
//   1. The fragmented-MP4/CENC init and media segments named by the open descriptor are downloaded and demuxed in-app
//      (CencMediaSource.h). A short burst is fetched up front; a background feeder streams the rest behind playback.
//   2. A Media Foundation PlayReady CDM (IMFContentDecryptionModule) is created. The license challenge is handed to
//      the managed license callback, which POSTs it and returns the license; the license goes to the CDM session.
//   3. A custom IMFMediaSource serves the still-encrypted samples, with their CENC attributes, to an IMFMediaEngine in
//      windowless swap-chain mode. Media Foundation decrypts and decodes them in Windows' Protected Media Path.
//   4. The engine's swap-chain handle (a DirectComposition surface handle in this process) is published in the
//      snapshot; the managed side shows it in a SwapChainPanel.
// The transport exports (play, pause, seek, volume, rate) only publish requests; the session thread applies them.

#include <windows.h>
#include <d3d11.h>
#include <mfapi.h>
#include <mfmediaengine.h>
#include <mfidl.h>
#include <mferror.h>
#include <mfcontentdecryptionmodule.h>
#include <windows.media.protection.h>   // ABI::...::IMediaProtectionPMPServer (the CDM's PMP server for the engine)
#include <propsys.h>
#include <propvarutil.h>
#include <wincrypt.h>

#include <string>
#include <sstream>
#include <iomanip>
#include <chrono>
#include <thread>
#include <cstdint>
#include <cstddef>      // offsetof: the per-field ABI guards (CTM_DESC_HAS, CTM_SNAPSHOT_HAS)
#include <cmath>
#include <cstdio>
#include <atomic>
#include <mutex>
#include <new>          // placement-new for the never-destroyed session HttpClient
#include <functional>   // the feeder's cancel predicate (a seek or shutdown must not wait out an in-flight segment GET)
#include <algorithm>
#include <vector>

#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Media.Protection.h>
#include <winrt/Windows.Storage.Streams.h>
#include <winrt/Windows.Web.Http.h>
#include <winrt/Windows.Web.Http.Headers.h>

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mfuuid.lib")
#pragma comment(lib, "mf.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "oleaut32.lib")
#pragma comment(lib, "propsys.lib")
#pragma comment(lib, "crypt32.lib")

namespace WWH = winrt::Windows::Web::Http;

// ── Session state published to the managed side ────────────────────────────────────────────────────────────────────
// PlayReadyNativePlayer polls this small blittable snapshot (PlayReadyNativeSnapshot mirrors it field for field).
struct CtmPlayReadySnapshot
{
    int state;          // 0 idle, 1 loading, 2 playing, 3 paused, 4 stopped, 5 error, 6 ended
    int errorHr;
    uint64_t handle;    // same-process DirectComposition surface HANDLE
    int width;
    int height;
    int64_t positionMs;
    int64_t durationMs;
    uint64_t playAppliedSeq;
    uint64_t seekAppliedSeq;
    uint64_t volumeAppliedSeq;
    uint64_t rateAppliedSeq;
};

static std::atomic<int>      g_desktopState{0};
static std::atomic<int>      g_desktopErrorHr{0};
static std::atomic<uint64_t> g_desktopHandle{0};
static std::atomic<int>      g_desktopWidth{0}, g_desktopHeight{0};
static std::atomic<int64_t>  g_desktopPositionMs{0}, g_desktopDurationMs{0};
// Transport requests are separate slots so one never overwrites another (a Play must not clobber a Seek issued in the
// same tick). Play/pause is a LEVEL the session loop reconciles against the engine's real paused state; seek, volume
// and rate are latest-wins slots, each with a request sequence that the loop acknowledges once applied.
static std::atomic<int>      g_desktopDesiredPlay{1};   // 1 = playing, 0 = paused (managed writes; loop reconciles)
static std::atomic<int64_t>  g_desktopSeekMs{0};
// 0 = exact (SetCurrentTime), 1 = approximate (SetCurrentTimeEx + MF_MEDIA_ENGINE_SEEK_MODE_APPROXIMATE). There is
// ONE seek slot (latest-wins) because MF queues seeks FIFO and a UI can issue them far faster than the pipeline.
static std::atomic<int32_t>  g_desktopSeekMode{0};
static std::atomic<int64_t>  g_desktopVolMilli{1000000};
static std::atomic<int64_t>  g_desktopRateMilli{1000000};
static std::atomic<uint64_t> g_desktopPlayRequestSeq{0}, g_desktopPlayAppliedSeq{0};
static std::atomic<uint64_t> g_desktopSeekRequestSeq{0}, g_desktopSeekAppliedSeq{0};
// A seek may target a segment the bounded feeder has not downloaded yet. The session loop does not call
// SetCurrentTime until the target video/audio segment is buffered; otherwise the source could only choose the last
// buffered keyframe and playback would spend a long time catching up to the requested position.
static std::atomic<uint64_t> g_desktopSeekBufferedSeq{0};
static std::atomic<uint64_t> g_desktopVolumeRequestSeq{0}, g_desktopVolumeAppliedSeq{0};
static std::atomic<uint64_t> g_desktopRateRequestSeq{0}, g_desktopRateAppliedSeq{0};
static std::atomic<bool>     g_desktopRunning{false};
static std::atomic<bool>     g_shutdownRequested{false};
static std::atomic<uint64_t> g_desktopBytesDownloaded{0};
static std::atomic<uint64_t> g_desktopDownloadElapsedMs{0};
static std::atomic<int64_t>  g_desktopForwardBufferedMs{0};
static std::atomic<int32_t>  g_desktopActiveVideoRepresentation{-1};
static std::atomic<int32_t>  g_desktopDecodedWidth{0}, g_desktopDecodedHeight{0};

// Adaptive-bitrate telemetry. V2 is a separate export: extending the original snapshot in place would make a newer
// DLL overwrite an older caller's smaller buffer. Every field is copied only when the caller-provided size contains it.
struct CtmPlayReadySnapshotV2
{
    uint32_t structSize;
    CtmPlayReadySnapshot legacy;
    uint64_t bytesDownloaded;
    int64_t forwardBufferedMs;
    int32_t activeVideoRepresentation;
    uint64_t representationAppliedSeq;
    uint64_t downloadElapsedMs;
    int32_t decodedWidth;    // the size of the video that is shown now: `legacy` has the size of the surface
    int32_t decodedHeight;
};

#define CTM_SNAPSHOT_HAS(value, size, field) \
    ((size) >= (uint32_t)(offsetof(CtmPlayReadySnapshotV2, field) + sizeof((value)->field)))

// A pending video representation switch (CtmPlayReadySelectVideoRepresentation); the feeder applies it.
struct CtmVideoSwitchRequest
{
    int32_t index = -1;
    std::wstring initUrl, segmentBaseUrl, segmentPrefix, segmentSuffix;
    bool keepsBuffer = false;
};
static std::mutex            g_videoSwitchMx;
static CtmVideoSwitchRequest  g_videoSwitch;
static std::atomic<uint64_t> g_videoSwitchRequestSeq{0}, g_videoSwitchAppliedSeq{0};
static std::atomic<bool>     g_videoSwitchKeepsBuffer{false};   // of the newest request

// ── Open ABI ───────────────────────────────────────────────────────────────────────────────────────────────────────
// The managed side hands native a SOURCE DESCRIPTOR (a DASH init + numbered-segment URL template for video and,
// optionally, audio) plus a LICENSE CALLBACK. When the CDM produces a license challenge, native invokes the callback
// with the challenge bytes and gives the returned license to the CDM session. Native never holds a token or a header.
//
// Native calls the callback to receive the license for a challenge; managed calls `deliver` to hand the bytes back
// (native owns the destination buffer, so there is no cross-allocator free).
typedef void    (__stdcall *CtmLicenseDeliver)(void* deliverCtx, const uint8_t* license, int32_t licenseLen);
// Called on a CDM/MF thread. Returns 0 (S_OK) when `deliver` was called with a license, negative on failure (native
// then surfaces a DRM error). `keyIdHex` may be null.
typedef int32_t (__stdcall *CtmLicenseCallback)(void* ctx, const uint8_t* challenge, int32_t challengeLen,
                                               const wchar_t* keyIdHex, CtmLicenseDeliver deliver, void* deliverCtx);

struct CtmPlayReadyOpenDesc
{
    uint32_t       structSize;      // sizeof(CtmPlayReadyOpenDesc) as the caller knows it (per-field ABI guard)
    int32_t        mode;            // must be 0 (protected CENC source); other values are rejected
    const wchar_t* initUrl;         // video init-segment URL (required)
    const wchar_t* segmentBaseUrl;  // base URL for numbered media segments
    const wchar_t* segmentPrefix;   // segment name prefix
    const wchar_t* segmentSuffix;   // segment name suffix (e.g. ".m4s")
    int32_t        startNumber;     // first segment number
    int32_t        segmentCount;    // segment count to fetch
    const uint8_t* pssh;            // optional explicit PlayReady PSSH init data (null => parse from init)
    int32_t        psshLen;
    const wchar_t* httpHeaders;     // optional "Name: Value\n" lines applied to segment fetches (null => none)
    const wchar_t* licenseServerUrl;// license server; only used as LA_URL when a PSSH has to be synthesized
    int32_t        segmentStride;   // ABI-appended: segment-number step (1 = consecutive $Number$). Guarded on structSize.
    // ABI-appended: the audio representation. It sits on the SAME segment grid as the video (startNumber /
    // segmentCount / segmentStride are shared) under the SAME content key, so it needs no separate license. All null =>
    // video only.
    const wchar_t* audioInitUrl;
    const wchar_t* audioSegmentBaseUrl;
    const wchar_t* audioSegmentPrefix;
    const wchar_t* audioSegmentSuffix;
    // ABI-appended: the CDM session type that is tried first (the other one follows when the server issues a license of
    // the other type). 0 = MF_MEDIAKEYSESSION_TYPE_TEMPORARY, 1 = MF_MEDIAKEYSESSION_TYPE_PERSISTENT_LICENSE.
    int32_t        persistentLicense;
    // ABI-appended: the presentation duration from the manifest, in milliseconds (0 => extrapolated from the first
    // segments), and the caller's session id (CtmPlayReadyStopSession, CtmPlayReadyGetSessionId; 0 => none).
    int64_t        durationMs;
    uint64_t       sessionId;
    // ABI-appended: which of the caller's video representations opens, and the size of the surface: the size of the best
    // representation, because the surface keeps its size when the video switches (0 => the size of the one that opens).
    int32_t        videoRepresentation;
    int32_t        surfaceWidth;
    int32_t        surfaceHeight;
};

// An ABI-appended field is present iff the caller's struct is large enough to CONTAIN it. A `structSize >= sizeof(whole
// struct)` test breaks the moment another field is appended (every older but still valid caller would fail the check
// for fields it does send), so the fields are versioned individually.
#define CTM_DESC_HAS(desc, field) \
    ((desc)->structSize >= (uint32_t)(offsetof(CtmPlayReadyOpenDesc, field) + sizeof((desc)->field)))

// The active open descriptor (deep-copied by CtmPlayReadyRunEx) + the managed license callback.
static std::wstring       g_openInitUrl, g_openSegBase, g_openSegPrefix, g_openSegSuffix, g_openHeaders, g_openLicenseUrl;
static std::wstring       g_openAudioInitUrl, g_openAudioSegBase, g_openAudioSegPrefix, g_openAudioSegSuffix;
static int                g_openStartNumber = 1, g_openSegCount = 6, g_openSegStride = 1;
static std::vector<uint8_t> g_openPssh;
static bool                g_openPersistentLicense = false;
static int64_t             g_openDurationMs = 0;
static int                 g_openSurfaceWidth = 0, g_openSurfaceHeight = 0;
static CtmLicenseCallback  g_licenseCallback = nullptr;
static void*              g_licenseCtx = nullptr;
static std::wstring       g_kidHex;   // hex of the content KID (parsed from init), passed to the license callback

// Diagnostics go to OutputDebugString and stderr only; the library writes no files.
static void LogLine(const std::string& s)
{
    OutputDebugStringA((s + "\n").c_str());
    std::fputs((s + "\n").c_str(), stderr);
}

static std::string HrText(HRESULT hr)
{
    std::stringstream ss;
    ss << "0x" << std::hex << std::setw(8) << std::setfill('0') << (uint32_t)hr;
    return ss.str();
}

// The session a snapshot belongs to: a player that has not started yet must not take the state, the surface or the
// error of the session before it (CtmPlayReadyGetSessionId). Stops are per session too (CtmPlayReadyStopSession): the
// stop of a player that is being disposed must neither be lost because its session has not started yet, nor stop the
// session of the player that replaced it. Session ids grow, so stopping a session stops every older one.
static std::atomic<uint64_t> g_activeSessionId{0};
static std::atomic<uint64_t> g_stopThroughSessionId{0};

// Once a session has failed, nothing it does later may report it as playing again: the transport loop, the surface and
// the ENDED event all leave state 5 alone.
static std::atomic<bool>     g_sessionFailed{false};

static bool StopRequested()
{
    if (g_shutdownRequested.load(std::memory_order_acquire)) return true;
    uint64_t session = g_activeSessionId.load(std::memory_order_acquire);
    return session != 0 && session <= g_stopThroughSessionId.load(std::memory_order_acquire);
}

static void SurfaceSessionError(HRESULT hr)
{
    g_desktopErrorHr.store((int)hr, std::memory_order_release);
    g_sessionFailed.store(true, std::memory_order_release);
    g_desktopState.store(5, std::memory_order_release);   // 5 = error
}

static void StoreSessionState(int state)
{
    if (!g_sessionFailed.load(std::memory_order_acquire)) g_desktopState.store(state, std::memory_order_release);
}

// Publishes the swap-chain surface: the managed side starts showing it as soon as the handle is non-zero, and reports the
// media as opened, so the duration is published first.
static void PublishSurface(uint64_t handle, int w, int h, int64_t durationMs)
{
    g_desktopDurationMs.store(durationMs, std::memory_order_release);
    g_desktopHandle.store(handle, std::memory_order_release);
    g_desktopWidth.store(w, std::memory_order_release);
    g_desktopHeight.store(h, std::memory_order_release);
    StoreSessionState(g_desktopDesiredPlay.load(std::memory_order_acquire) != 0 ? 2 : 3);
}

// Media engine events: playing/paused/ended/error.
struct MediaEngineNotify : public IMFMediaEngineNotify
{
    std::atomic<long> rc{1};
    std::atomic<bool> metadata{false}, canplay{false}, playing{false}, error{false};
    std::atomic<int> errCode{0}, errHr{0};

    HRESULT __stdcall QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == __uuidof(IUnknown) || riid == __uuidof(IMFMediaEngineNotify)) { *ppv = this; AddRef(); return S_OK; }
        *ppv = nullptr; return E_NOINTERFACE;
    }
    ULONG __stdcall AddRef() override { return (ULONG)++rc; }
    ULONG __stdcall Release() override { long v = --rc; if (v == 0) delete this; return (ULONG)v; }
    HRESULT __stdcall EventNotify(DWORD ev, DWORD_PTR p1, DWORD p2) override
    {
        switch (ev)
        {
            case MF_MEDIA_ENGINE_EVENT_LOADEDMETADATA: metadata = true; break;
            case MF_MEDIA_ENGINE_EVENT_CANPLAY:        canplay = true; break;
            case MF_MEDIA_ENGINE_EVENT_PLAYING:
                playing = true; canplay = true;
                LogLine("[playready] playing");
                break;
            case MF_MEDIA_ENGINE_EVENT_PAUSE:
                playing = false;
                LogLine("[playready] paused");
                break;
            case MF_MEDIA_ENGINE_EVENT_ENDED:
                // Natural end of media. Ended is a STATE, not a shutdown: the session stays alive so a seek after the
                // end still works, and the managed side sees the end (state 6) instead of a plain pause.
                playing = false;
                LogLine("[playready] ended");
                StoreSessionState(6);
                break;
            case MF_MEDIA_ENGINE_EVENT_ERROR:
                error = true; errCode = (int)p1; errHr = (int)p2;
                LogLine("[playready] media engine error code=" + std::to_string((int)p1) + " hr=" + HrText((HRESULT)p2));
                break;
        }
        return S_OK;
    }
};

// Reconciles the media engine with the managed transport requests. Applies the pending seek, then asserts the desired
// play/pause LEVEL against IMFMediaEngine::IsPaused (a command is reissued only while the engine has not reached the
// requested level), then applies the pending volume and rate slots. Runs on the session thread only. The custom CENC source implements the
// corresponding pause/resume/seek events in CencMediaSource.h.
static void ReconcileTransport(IMFMediaEngine* engine, IMFMediaEngineEx* engineEx, bool waitForSeekBuffer = false)
{
    uint64_t seekSeq = g_desktopSeekRequestSeq.load(std::memory_order_acquire);
    bool hasAppliedSeek = false;
    if (seekSeq != g_desktopSeekAppliedSeq.load(std::memory_order_acquire) &&
        (!waitForSeekBuffer || g_desktopSeekBufferedSeq.load(std::memory_order_acquire) == seekSeq))
    {
        int64_t seekMs = g_desktopSeekMs.load(std::memory_order_acquire);
        // Scrub/preview seeks ask for APPROXIMATE: the engine lands on the nearest keyframe instead of decoding a
        // preroll to the exact frame. The commit seek is exact. The surface is never blanked here: in windowless
        // swap-chain mode UpdateVideoStream(nullptr,nullptr,nullptr) on the session tick repaints the latest frame, so
        // the old picture holds until the new one decodes.
        const bool approximate = g_desktopSeekMode.load(std::memory_order_acquire) != 0;
        HRESULT hr = (approximate && engineEx)
            ? engineEx->SetCurrentTimeEx((double)seekMs / 1000.0, MF_MEDIA_ENGINE_SEEK_MODE_APPROXIMATE)
            : engine->SetCurrentTime((double)seekMs / 1000.0);
        if (FAILED(hr))
            LogLine("[transport] seek to " + std::to_string((long long)seekMs) + "ms failed hr=" + HrText(hr));
        if (SUCCEEDED(hr))
        {
            hasAppliedSeek = true;
            // At rate 0 the MF video renderer does not pre-roll, so a seek issued while PAUSED decodes nothing and the
            // surface keeps showing the pre-seek frame. One frame step forces the new frame out.
            if (engineEx && engine->IsPaused())
            {
                HRESULT hrStep = engineEx->FrameStep(TRUE);
                if (FAILED(hrStep)) LogLine("[transport] FrameStep after paused seek failed hr=" + HrText(hrStep));
            }
        }
    }

    double nowSec = engine->GetCurrentTime();
    uint64_t playSeq = g_desktopPlayRequestSeq.load(std::memory_order_acquire);
    bool wantsPlay = g_desktopDesiredPlay.load(std::memory_order_acquire) != 0;
    double durSec = engine->GetDuration();
    bool atEnd = durSec > 0.0 && nowSec >= durSec - 0.05;
    if (wantsPlay)
    {
        if (!atEnd && engine->IsPaused())
        {
            HRESULT hr = engine->Play();
            if (FAILED(hr)) LogLine("[transport] Play failed hr=" + HrText(hr));
        }
    }
    else
    {
        if (!engine->IsPaused())
        {
            HRESULT hr = engine->Pause();
            if (FAILED(hr)) LogLine("[transport] Pause failed hr=" + HrText(hr));
        }
    }
    bool paused = engine->IsPaused();
    if ((wantsPlay && !paused) || (!wantsPlay && paused))
        g_desktopPlayAppliedSeq.store(playSeq, std::memory_order_release);
    // After the play level: an engine that opened playing silently, for an app that wants it paused, is paused before
    // the app's volume is applied, so it is never heard
    uint64_t volumeSeq = g_desktopVolumeRequestSeq.load(std::memory_order_acquire);
    if (volumeSeq != g_desktopVolumeAppliedSeq.load(std::memory_order_acquire))
    {
        int64_t volMilli = g_desktopVolMilli.load(std::memory_order_acquire);
        HRESULT hr = engine->SetVolume((double)volMilli / 1000000.0);
        if (FAILED(hr)) LogLine("[transport] SetVolume failed hr=" + HrText(hr));
        else g_desktopVolumeAppliedSeq.store(volumeSeq, std::memory_order_release);
    }
    uint64_t rateSeq = g_desktopRateRequestSeq.load(std::memory_order_acquire);
    if (rateSeq != g_desktopRateAppliedSeq.load(std::memory_order_acquire))
    {
        int64_t rateMilli = g_desktopRateMilli.load(std::memory_order_acquire);
        HRESULT hr = engine->SetPlaybackRate((double)rateMilli / 1000000.0);
        if (FAILED(hr)) LogLine("[transport] SetPlaybackRate failed hr=" + HrText(hr));
        else g_desktopRateAppliedSeq.store(rateSeq, std::memory_order_release);
    }
    // 6 = ended: play intent is standing but the clock sits at the end of the presentation. Storing plain paused (3)
    // here would overwrite the ENDED event's state every tick and hide the end from the managed side. The atEnd check
    // also covers a missed ENDED event. A seek to the end while PAUSED keeps reading as paused (no play intent).
    StoreSessionState(wantsPlay && atEnd ? 6 : paused ? 3 : 2);
    g_desktopPositionMs.store((int64_t)(nowSec * 1000.0), std::memory_order_release);
    // Published after the state and position it produced, and the snapshot reads it first: a snapshot that shows the
    // seek applied never shows the state from before it (the managed player reads that "ended" as a new end of the media)
    if (hasAppliedSeek)
        g_desktopSeekAppliedSeq.store(seekSeq, std::memory_order_release);
}

// Used only when the caller passes no base directory: the directory of the host executable.
static std::wstring DefaultDir()
{
    wchar_t buf[MAX_PATH]; DWORD n = GetModuleFileNameW(nullptr, buf, MAX_PATH);
    std::wstring p(buf, n); size_t slash = p.find_last_of(L"\\/");
    return slash == std::wstring::npos ? L"." : p.substr(0, slash);
}

// ── CDM session and license relay ──────────────────────────────────────────────────────────────────────────────────
static std::atomic<bool> g_cdmUsable{false};
// The license callback runs on a Media Foundation thread while the session thread can release the CDM session: the
// pointer and the key status it reads are only touched under this lock
static std::mutex        g_cdmSessionMx;
static IMFContentDecryptionModuleSession* g_cdmSession = nullptr;
static std::string       g_cdmKeyStatus = "<none>";

// What Update() returns for a license whose persistence does not match its session's type (the TypeError of EME)
static constexpr HRESULT kLicenseTypeError = (HRESULT)0x80704005;
// Set while the other session type can still be tried: a type error then sets g_isLicenseTypeRejected instead of failing the session
static std::atomic<bool> g_canTryOtherLicenseType{false};
static std::atomic<bool> g_isLicenseTypeRejected{false};

// The license callback calls into the managed player, whose callback context is freed once CtmPlayReadyRunEx returns,
// and its HTTP request can outlast the session. CtmPlayReadyRunEx closes the session to license requests and waits for
// those in flight before it returns, so a license can neither reach a freed context nor fail the next session.
static std::atomic<bool> g_isLicenseRelayOpen{false};
static std::atomic<int>  g_licenseRequestsInFlight{0};

static std::vector<uint8_t> Base64Decode(const std::wstring& b64)
{
    DWORD n = 0;
    CryptStringToBinaryW(b64.c_str(), (DWORD)b64.size(), CRYPT_STRING_BASE64, nullptr, &n, nullptr, nullptr);
    std::vector<uint8_t> out(n);
    if (n) CryptStringToBinaryW(b64.c_str(), (DWORD)b64.size(), CRYPT_STRING_BASE64, out.data(), &n, nullptr, nullptr);
    return out;
}

// Returns the key status it read, for the log
static std::string QueryCdmKeyStatus()
{
    // The CDM is not called under the lock: it raises KeyStatusChanged, which takes it, from its own threads
    winrt::com_ptr<IMFContentDecryptionModuleSession> session;
    {
        std::lock_guard<std::mutex> lock(g_cdmSessionMx);
        if (!g_cdmSession) return g_cdmKeyStatus;
        session.copy_from(g_cdmSession);
    }
    MFMediaKeyStatus* st = nullptr; UINT n = 0;
    if (SUCCEEDED(session->GetKeyStatuses(&st, &n)) && st)
    {
        std::string s;
        for (UINT i = 0; i < n; i++) { if (i) s += ","; s += std::to_string((int)st[i].eMediaKeyStatus); }
        // MF_MEDIAKEY_STATUS_USABLE == 0
        for (UINT i = 0; i < n; i++) if (st[i].eMediaKeyStatus == MF_MEDIAKEY_STATUS_USABLE) g_cdmUsable = true;
        CoTaskMemFree(st);
        std::lock_guard<std::mutex> lock(g_cdmSessionMx);
        g_cdmKeyStatus = n ? s : "<empty>";
    }
    std::lock_guard<std::mutex> lock(g_cdmSessionMx);
    return g_cdmKeyStatus;
}

static void SetCdmSession(IMFContentDecryptionModuleSession* session)
{
    std::lock_guard<std::mutex> lock(g_cdmSessionMx);
    g_cdmSession = session;
}

static void SurfaceLicenseError(HRESULT hr)
{
    SurfaceSessionError(hr);
}

// The license session is kept alive through decode (DriveCdmLicenseProactive); every exit of the session releases it.
static void ReleaseCdmSession()
{
    IMFContentDecryptionModuleSession* session = nullptr;
    {
        std::lock_guard<std::mutex> lock(g_cdmSessionMx);
        std::swap(session, g_cdmSession);
    }
    if (session) session->Release();
}

// The session's KeyMessage: hand the challenge to the managed license callback and Update() the session with the
// license it returns.
static void HandleCdmKeyMessage(const BYTE* msg, DWORD cb)
{
    // Counted before the relay is checked: CtmPlayReadyRunEx closes the relay before it waits, so either this request
    // sees it closed or the wait sees this request
    g_licenseRequestsInFlight.fetch_add(1);
    struct InFlight { ~InFlight() { g_licenseRequestsInFlight.fetch_sub(1); } } inFlight;
    if (!g_isLicenseRelayOpen.load() || StopRequested()) return;
    try
    {
        // The PlayReady KeyMessage is a UTF-16 XML envelope: <Challenge encoding="base64encoded">B64</Challenge> plus
        // the HTTP headers the license server expects. The license server is sent the decoded challenge.
        std::wstring xml((const wchar_t*)msg, cb / sizeof(wchar_t));
        std::vector<uint8_t> challenge;
        size_t ctag = xml.find(L"<Challenge");
        size_t cgt = ctag != std::wstring::npos ? xml.find(L'>', ctag) : std::wstring::npos;
        size_t ce = xml.find(L"</Challenge>");
        if (cgt != std::wstring::npos && ce != std::wstring::npos)
        {
            std::wstring inner = xml.substr(cgt + 1, ce - (cgt + 1));
            // strip a possible CDATA wrapper
            size_t cd = inner.find(L"<![CDATA["); if (cd != std::wstring::npos) { inner = inner.substr(cd + 9); size_t e = inner.find(L"]]>"); if (e != std::wstring::npos) inner = inner.substr(0, e); }
            // trim whitespace
            while (!inner.empty() && iswspace(inner.front())) inner.erase(inner.begin());
            while (!inner.empty() && iswspace(inner.back())) inner.pop_back();
            challenge = Base64Decode(inner);
        }
        else challenge.assign(msg, msg + cb);

        CtmLicenseCallback licenseCallback = g_licenseCallback;
        void* licenseCtx = g_licenseCtx;
        if (!licenseCallback)
        {
            LogLine("[cdm] no license callback; the key cannot become usable");
            SurfaceLicenseError(kLicenseTypeError);
            return;
        }

        std::vector<uint8_t> license;
        int32_t rc = licenseCallback(licenseCtx, challenge.data(), (int32_t)challenge.size(),
                                     g_kidHex.empty() ? nullptr : g_kidHex.c_str(),
                                     [](void* ctx, const uint8_t* lic, int32_t n)
                                     { auto* v = (std::vector<uint8_t>*)ctx; v->assign(lic, lic + (size_t)n); },
                                     &license);
        // The player stopped the session while the request ran (the managed side cancels it then): its outcome is no
        // longer this session's
        if (StopRequested())
        {
            LogLine("[cdm] the license request ended after the session was stopped; its result is dropped");
            return;
        }
        winrt::com_ptr<IMFContentDecryptionModuleSession> session;
        {
            std::lock_guard<std::mutex> lock(g_cdmSessionMx);
            session.copy_from(g_cdmSession);
        }
        if (rc == 0 && !license.empty() && session)
        {
            // Outside the lock: Update can raise KeyStatusChanged on this thread, which takes it
            HRESULT hu = session->Update(license.data(), (DWORD)license.size());
            LogLine("[cdm] license received (" + std::to_string(license.size()) + " bytes), Update hr=" + HrText(hu));
            QueryCdmKeyStatus();
            // Surface an error only when Update() itself failed: a rejected license would otherwise leave every layer
            // above waiting in Loading. Do not gate on g_cdmUsable here: the key status settles asynchronously
            // (KeyStatusChanged fires a moment later), so right after a successful Update() it is still false.
            if (hu == kLicenseTypeError && g_canTryOtherLicenseType.load()) g_isLicenseTypeRejected.store(true);
            else if (FAILED(hu)) SurfaceLicenseError(hu);
        }
        else
        {
            LogLine("[cdm] license callback failed rc=" + HrText((HRESULT)rc) + " (" + std::to_string(license.size()) +
                    " bytes); the key cannot become usable");
            SurfaceLicenseError(kLicenseTypeError);
        }
    }
    catch (winrt::hresult_error const& e) { LogLine("[cdm] KeyMessage failed hr=" + HrText(e.code().value)); }
}

struct CdmSessionCallbacks : public IMFContentDecryptionModuleSessionCallbacks
{
    std::atomic<long> rc{1};
    HRESULT __stdcall QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == __uuidof(::IUnknown) || riid == __uuidof(IMFContentDecryptionModuleSessionCallbacks)) { *ppv = this; AddRef(); return S_OK; }
        *ppv = nullptr; return E_NOINTERFACE;
    }
    ULONG __stdcall AddRef() override { return (ULONG)++rc; }
    ULONG __stdcall Release() override { long v = --rc; if (!v) delete this; return (ULONG)v; }
    HRESULT __stdcall KeyMessage(MF_MEDIAKEYSESSION_MESSAGETYPE, const BYTE* msg, DWORD cb, LPCWSTR) override
    { HandleCdmKeyMessage(msg, cb); return S_OK; }
    HRESULT __stdcall KeyStatusChanged() override { LogLine("[cdm] key status " + QueryCdmKeyStatus()); return S_OK; }
};

// ── CDM creation and the Protected Media Path host ─────────────────────────────────────────────────────────────────
// IMFMediaEngine + the MF Content Decryption Module (EME). The legacy IMFMediaEngineClassFactoryEx::CreateMediaKeys path
// returns MF_NOT_SUPPORTED_ERR for PlayReady on current Windows. The working wiring (Microsoft's MediaEngineEMEUWPSample)
// connects the CDM to the engine through MF_MEDIA_ENGINE_ENABLE_PROTECTED_CONTENT and
// IMFMediaEngineProtectedContent::SetContentProtectionManager with a protection manager that exposes the CDM's PMP
// server and routes content-enabler requests to the CDM.
static IMFContentDecryptionModule* g_emeCdm = nullptr;   // the CDM shared by the protection manager + the media engine

// Missing from the Windows SDK (confirmed by Microsoft in microsoft/media-foundation#37), but required by the Win32
// IMFPMPHost -> IMFPMPHostApp bridge (the same bridge Firefox and Chromium use).
static const GUID kGuidObjectStream =
    { 0x3e73735c, 0xe6c0, 0x481d, { 0x82, 0x60, 0xee, 0x5d, 0xb1, 0x34, 0x3b, 0x5f } };
static const GUID kGuidClassName =
    { 0x77631a31, 0xe5e7, 0x4785, { 0xbf, 0x17, 0x20, 0xf5, 0x7b, 0x22, 0x48, 0x02 } };
static const GUID kClsidEmeStoreActivate =
    { 0x2df7b51e, 0x797b, 0x4d06, { 0xbe, 0x71, 0xd1, 0x4a, 0x52, 0xcf, 0x84, 0x21 } };

// Ordinary desktop processes receive IMFPMPHost (not IMFPMPHostApp) from the OS CDM service. Adapt it with the
// activation envelope browsers use: runtime-class name + optional object stream -> serialized MF attributes ->
// CLSID_EMEStoreActivate -> IMFActivate::ActivateObject. No package or AppContainer is involved.
struct DesktopPmpHostApp : winrt::implements<DesktopPmpHostApp, IMFPMPHostApp>
{
    winrt::com_ptr<IMFPMPHost> m_host;
    explicit DesktopPmpHostApp(IMFPMPHost* host) { m_host.copy_from(host); }

    IFACEMETHODIMP LockProcess() noexcept override { return m_host ? m_host->LockProcess() : E_FAIL; }
    IFACEMETHODIMP UnlockProcess() noexcept override { return m_host ? m_host->UnlockProcess() : E_FAIL; }

    IFACEMETHODIMP ActivateClassById(LPCWSTR id, IStream* input, REFIID riid, void** activated) noexcept override
    {
        if (!id || !activated || !m_host) return E_POINTER;
        *activated = nullptr;

        winrt::com_ptr<IMFAttributes> attrs;
        HRESULT hr = MFCreateAttributes(attrs.put(), 2);
        if (FAILED(hr)) return hr;
        if (FAILED(hr = attrs->SetString(kGuidClassName, id))) return hr;

        if (input)
        {
            STATSTG stat{};
            if (FAILED(hr = input->Stat(&stat, STATFLAG_NOOPEN | STATFLAG_NONAME))) return hr;
            if (stat.cbSize.HighPart != 0) return E_INVALIDARG;
            if (stat.cbSize.LowPart)
            {
                std::vector<uint8_t> blob(stat.cbSize.LowPart);
                ULONG read = 0;
                if (FAILED(hr = input->Read(blob.data(), (ULONG)blob.size(), &read))) return hr;
                if (read > blob.size()) return E_UNEXPECTED;
                if (FAILED(hr = attrs->SetBlob(kGuidObjectStream, blob.data(), read))) return hr;
            }
        }

        winrt::com_ptr<IStream> serialized;
        if (FAILED(hr = CreateStreamOnHGlobal(nullptr, TRUE, serialized.put()))) return hr;
        if (FAILED(hr = MFSerializeAttributesToStream(attrs.get(), 0, serialized.get()))) return hr;
        LARGE_INTEGER zero{};
        if (FAILED(hr = serialized->Seek(zero, STREAM_SEEK_SET, nullptr))) return hr;

        winrt::com_ptr<IMFActivate> activator;
        if (FAILED(hr = m_host->CreateObjectByCLSID(kClsidEmeStoreActivate, serialized.get(),
                                                    __uuidof(IMFActivate), (void**)activator.put())))
        {
            LogLine("[pmp] CreateObjectByCLSID(EMEStoreActivate) failed hr=" + HrText(hr));
            return hr;
        }
        hr = activator->ActivateObject(riid, activated);
        if (FAILED(hr)) LogLine("[pmp] ActivateObject failed hr=" + HrText(hr));
        return hr;
    }
};

// Creates the CDM (factory4 -> CDM factory -> access -> CDM with an explicit store path) and gives it its PMP host.
static IMFContentDecryptionModule* CreateAndPrepareCdm(const wchar_t* keySystem, const std::wstring& storePath)
{
    IMFMediaEngineClassFactory* baseFactory = nullptr;
    IMFMediaEngineClassFactory4* factory4 = nullptr;
    IMFContentDecryptionModuleFactory* cdmFactory = nullptr;
    IMFContentDecryptionModuleAccess* cdmAccess = nullptr;
    IMFContentDecryptionModule* cdm = nullptr;
    HRESULT hr;
    do {
        if (FAILED(hr = CoCreateInstance(CLSID_MFMediaEngineClassFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&baseFactory)))) { LogLine("[cdm] CoCreateInstance(MFMediaEngineClassFactory) failed hr=" + HrText(hr)); break; }
        if (FAILED(hr = baseFactory->QueryInterface(IID_PPV_ARGS(&factory4)))) { LogLine("[cdm] QueryInterface(IMFMediaEngineClassFactory4) failed hr=" + HrText(hr)); break; }
        GUID iidCdmFac = __uuidof(IMFContentDecryptionModuleFactory);
        if (FAILED(hr = factory4->CreateContentDecryptionModuleFactory(keySystem, iidCdmFac, (void**)&cdmFactory)) || !cdmFactory) { LogLine("[cdm] CreateContentDecryptionModuleFactory failed hr=" + HrText(hr)); break; }

        IPropertyStore* cfg = nullptr; PSCreateMemoryPropertyStore(IID_PPV_ARGS(&cfg));
        auto setVecBstr = [&](const PROPERTYKEY& key, const wchar_t* one){ PROPVARIANT pv; memset(&pv,0,sizeof(pv)); BSTR* arr=(BSTR*)CoTaskMemAlloc(sizeof(BSTR)); arr[0]=SysAllocString(one); pv.vt=VT_VECTOR|VT_BSTR; pv.cabstr.cElems=1; pv.cabstr.pElems=arr; cfg->SetValue(key,pv); PropVariantClear(&pv); };
        auto setVecUI4x2 = [&](const PROPERTYKEY& key, ULONG a, ULONG b){ PROPVARIANT pv; memset(&pv,0,sizeof(pv)); ULONG* arr=(ULONG*)CoTaskMemAlloc(sizeof(ULONG)*2); arr[0]=a; arr[1]=b; pv.vt=VT_VECTOR|VT_UI4; pv.caul.cElems=2; pv.caul.pElems=arr; cfg->SetValue(key,pv); PropVariantClear(&pv); };
        auto setUI4      = [&](const PROPERTYKEY& key, ULONG v){ PROPVARIANT pv; memset(&pv,0,sizeof(pv)); pv.vt=VT_UI4; pv.ulVal=v; cfg->SetValue(key,pv); };
        auto setEmptyVec = [&](const PROPERTYKEY& key){ PROPVARIANT pv; memset(&pv,0,sizeof(pv)); pv.vt=VT_VECTOR|VT_VARIANT; pv.capropvar.cElems=0; cfg->SetValue(key,pv); };
        setVecBstr(MF_EME_INITDATATYPES, L"cenc");
        setEmptyVec(MF_EME_AUDIOCAPABILITIES);
        setEmptyVec(MF_EME_VIDEOCAPABILITIES);
        setUI4(MF_EME_DISTINCTIVEID, MF_MEDIAKEYS_REQUIREMENT_OPTIONAL);
        setUI4(MF_EME_PERSISTEDSTATE, MF_MEDIAKEYS_REQUIREMENT_OPTIONAL);
        // Both session types: the license session may be persistent-license (see DriveCdmLicenseProactive), and a
        // persistent session MUST be declared here or CreateSession rejects it.
        setVecUI4x2(MF_EME_SESSIONTYPES,
                    (ULONG)MF_MEDIAKEYSESSION_TYPE_TEMPORARY, (ULONG)MF_MEDIAKEYSESSION_TYPE_PERSISTENT_LICENSE);
        IPropertyStore* cfgArr = cfg;
        hr = cdmFactory->CreateContentDecryptionModuleAccess(keySystem, &cfgArr, 1, &cdmAccess);
        cfg->Release();
        if (FAILED(hr) || !cdmAccess) { LogLine("[cdm] CreateContentDecryptionModuleAccess failed hr=" + HrText(hr)); break; }

        IPropertyStore* cdmProps = nullptr; PSCreateMemoryPropertyStore(IID_PPV_ARGS(&cdmProps));
        { PROPERTYKEY k = MF_CONTENTDECRYPTIONMODULE_STOREPATH; PROPVARIANT sp; InitPropVariantFromString(storePath.c_str(), &sp); cdmProps->SetValue(k, sp); PropVariantClear(&sp); }
        hr = cdmAccess->CreateContentDecryptionModule(cdmProps, &cdm);
        cdmProps->Release();
        if (FAILED(hr) || !cdm) { LogLine("[cdm] CreateContentDecryptionModule failed hr=" + HrText(hr)); SurfaceSessionError(FAILED(hr) ? hr : E_FAIL); cdm = nullptr; break; }

        // SetPMPHostApp is required before GenerateRequest / protected decode.
        IMFGetService* svc = nullptr;
        if (SUCCEEDED(cdm->QueryInterface(IID_PPV_ARGS(&svc))) && svc)
        {
            IMFPMPHostApp* hostApp = nullptr;
            HRESULT hrApp = svc->GetService(MF_CONTENTDECRYPTIONMODULE_SERVICE, __uuidof(IMFPMPHostApp), (void**)&hostApp);
            if (hostApp)
            {
                HRESULT hrSet = cdm->SetPMPHostApp(hostApp);
                if (FAILED(hrSet)) LogLine("[cdm] SetPMPHostApp failed hr=" + HrText(hrSet));
                hostApp->Release();
            }
            else
            {
                winrt::com_ptr<IMFPMPHost> host;
                HRESULT hrHost = svc->GetService(MF_CONTENTDECRYPTIONMODULE_SERVICE, __uuidof(IMFPMPHost),
                                                 (void**)host.put());
                if (SUCCEEDED(hrHost) && host)
                {
                    auto wrapper = winrt::make_self<DesktopPmpHostApp>(host.get());
                    HRESULT hrSet = cdm->SetPMPHostApp(wrapper.get());
                    if (FAILED(hrSet))
                    {
                        LogLine("[cdm] SetPMPHostApp(desktop PMP host) failed hr=" + HrText(hrSet));
                        cdm->Release(); cdm = nullptr;
                    }
                }
                else
                {
                    LogLine("[cdm] no PMP host: IMFPMPHostApp hr=" + HrText(hrApp) + ", IMFPMPHost hr=" + HrText(hrHost));
                }
            }
            svc->Release();
        }
    } while (false);
    if (cdmAccess) cdmAccess->Release();
    if (cdmFactory) cdmFactory->Release();
    if (factory4) factory4->Release();
    if (baseFactory) baseFactory->Release();
    return cdm;
}

// The protection manager the media engine talks to: implements IMFContentProtectionManager + WinRT
// IMediaProtectionManager, exposes the CDM's PMP server, and routes content-enabler requests to the CDM.
// (Port of Microsoft's MediaEngineEMEUWPSample MediaEngineProtectionManager.)
struct MediaEngineProtectionManager
    : winrt::implements<MediaEngineProtectionManager, IMFContentProtectionManager, winrt::Windows::Media::Protection::IMediaProtectionManager>
{
    winrt::com_ptr<IMFContentDecryptionModule> m_cdm;
    winrt::Windows::Foundation::Collections::PropertySet m_props;

    MediaEngineProtectionManager(IMFContentDecryptionModule* cdm)
    {
        m_cdm.copy_from(cdm);
        winrt::com_ptr<IMFGetService> svc = m_cdm.as<IMFGetService>();
        winrt::com_ptr<ABI::Windows::Media::Protection::IMediaProtectionPMPServer> abiPmp;
        winrt::check_hresult(svc->GetService(MF_CONTENTDECRYPTIONMODULE_SERVICE, IID_PPV_ARGS(abiPmp.put())));
        winrt::Windows::Media::Protection::MediaProtectionPMPServer pmp{ nullptr };
        winrt::copy_from_abi(pmp, abiPmp.get());
        auto map = m_props.as<winrt::Windows::Foundation::Collections::IMap<winrt::hstring, winrt::Windows::Foundation::IInspectable>>();
        // Only the PMP-server property, as in Firefox's desktop MFCDM path: the software/hardware protection layer is
        // decided by the CDM's own configuration. Forcing UseSoftwareProtectionLayer here creates a protection context
        // that diverges from the CDM's PMP server and fails the protected topology with DRM_E_CH_BAD_KEY.
        map.Insert(L"Windows.Media.Protection.MediaProtectionPMPServer", pmp);
    }

    // IMFContentProtectionManager
    IFACEMETHODIMP BeginEnableContent(IMFActivate* enablerActivate, IMFTopology*, IMFAsyncCallback* callback, ::IUnknown* state) noexcept override
    {
        winrt::com_ptr<::IUnknown> obj;
        winrt::com_ptr<IMFAsyncResult> asyncResult;
        HRESULT hr = MFCreateAsyncResult(nullptr, callback, state, asyncResult.put());
        if (FAILED(hr)) return hr;
        hr = enablerActivate->ActivateObject(IID_PPV_ARGS(obj.put()));
        if (FAILED(hr)) { LogLine("[pmp] content enabler ActivateObject failed hr=" + HrText(hr)); return hr; }
        GUID enablerType = GUID_NULL;
        winrt::com_ptr<IMFContentEnabler> enabler = obj.try_as<IMFContentEnabler>();
        if (enabler) enabler->GetEnableType(&enablerType);
        if (enablerType == MFENABLETYPE_MF_RebootRequired) { LogLine("[pmp] content enabler: reboot required"); return MF_E_REBOOT_REQUIRED; }
        if (enablerType == MFENABLETYPE_MF_UpdateRevocationInformation) { LogLine("[pmp] content enabler: revocation information update required"); return MF_E_GRL_VERSION_TOO_LOW; }
        if (enablerType == MFENABLETYPE_MF_UpdateUntrustedComponent) { LogLine("[pmp] content enabler: untrusted component update required"); return HRESULT_FROM_WIN32(ERROR_INVALID_IMAGE_HASH); }
        hr = m_cdm->SetContentEnabler(enabler.get(), asyncResult.get());
        if (FAILED(hr)) LogLine("[pmp] SetContentEnabler failed hr=" + HrText(hr));
        return hr;
    }
    IFACEMETHODIMP EndEnableContent(IMFAsyncResult*) noexcept override { return S_OK; }

    // IMediaProtectionManager (only Properties() is consumed by the media engine; events are unused).
    winrt::event_token ServiceRequested(winrt::Windows::Media::Protection::ServiceRequestedEventHandler const) { throw winrt::hresult_not_implemented(); }
    void ServiceRequested(winrt::event_token const) {}
    winrt::event_token RebootNeeded(winrt::Windows::Media::Protection::RebootNeededEventHandler const) { throw winrt::hresult_not_implemented(); }
    void RebootNeeded(winrt::event_token const) {}
    winrt::event_token ComponentLoadFailed(winrt::Windows::Media::Protection::ComponentLoadFailedEventHandler const) { throw winrt::hresult_not_implemented(); }
    void ComponentLoadFailed(winrt::event_token const) {}
    winrt::Windows::Foundation::Collections::PropertySet Properties() { return m_props; }
};

// The engine's NeedKey callback. The license session is opened up front by DriveCdmLicenseProactive, so this only acts
// if the engine raises NeedKey before a session exists.
struct EmeNeedKeyNotify : public IMFMediaEngineNeedKeyNotify
{
    std::atomic<long> rc{1};
    HRESULT __stdcall QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == __uuidof(::IUnknown) || riid == __uuidof(IMFMediaEngineNeedKeyNotify)) { *ppv = this; AddRef(); return S_OK; }
        *ppv = nullptr; return E_NOINTERFACE;
    }
    ULONG __stdcall AddRef() override { return (ULONG)++rc; }
    ULONG __stdcall Release() override { long v = --rc; if (!v) delete this; return (ULONG)v; }
    void __stdcall NeedKey(const BYTE* initData, DWORD cb) override
    {
        {
            std::lock_guard<std::mutex> lock(g_cdmSessionMx);
            if (!g_emeCdm || g_cdmSession) return;
        }
        CdmSessionCallbacks* cb2 = new CdmSessionCallbacks();
        IMFContentDecryptionModuleSession* session = nullptr;
        HRESULT hr = g_emeCdm->CreateSession(MF_MEDIAKEYSESSION_TYPE_TEMPORARY, cb2, &session);
        if (FAILED(hr)) LogLine("[cdm] NeedKey CreateSession failed hr=" + HrText(hr));
        if (SUCCEEDED(hr) && session)
        {
            SetCdmSession(session);
            HRESULT hrg = session->GenerateRequest(L"cenc", initData, cb);   // fires KeyMessage -> HandleCdmKeyMessage
            if (FAILED(hrg)) LogLine("[cdm] NeedKey GenerateRequest failed hr=" + HrText(hrg));
        }
        cb2->Release();
    }
};

// ── HTTP ───────────────────────────────────────────────────────────────────────────────────────────────────────────
// ONE HttpClient for the whole process: a per-request client gets no connection pool and no TLS session cache, so every
// segment would pay a fresh connect and handshake. WinRT's HttpClient is agile and safe to share across the feeder and
// the session thread. Constructed once into static storage and never destroyed: a WinRT object released during CRT/DLL
// teardown would call into an apartment that no longer exists.
static WWH::HttpClient& SessionHttpClient()
{
    alignas(WWH::HttpClient) static unsigned char storage[sizeof(WWH::HttpClient)];
    static WWH::HttpClient* client = ::new (static_cast<void*>(storage)) WWH::HttpClient();
    return *client;
}

// Far above a segment of 4K video: a response without an end must not exhaust the app's memory
static constexpr uint64_t kMaxDownloadBytes = 256ULL * 1024 * 1024;

// Synchronous HTTP GET -> bytes. `mediaSegment` counts the transfer in the adaptive-bitrate telemetry (body bytes and
// body transfer time only: connect, TLS and time-to-first-byte are round-trip time, not throughput), while it runs, so that
// a connection that becomes slow shows before a large segment has arrived. `cancel`, when
// supplied, is polled while the request is in flight so a seek or a shutdown does not wait out a whole segment.
static std::vector<uint8_t> HttpGetBytes(const std::wstring& url, int& status, const std::wstring& extraHeaders = L"",
                                         bool mediaSegment = false, const std::function<bool()>& cancel = nullptr)
{
    status = 0;
    try
    {
        WWH::HttpRequestMessage req{ WWH::HttpMethod::Get(), winrt::Windows::Foundation::Uri{ winrt::hstring(url) } };
        // Optional app-supplied request headers ("Name: Value\n" lines).
        for (size_t p = 0; p < extraHeaders.size(); )
        {
            size_t nl = extraHeaders.find(L'\n', p);
            std::wstring line = extraHeaders.substr(p, nl == std::wstring::npos ? std::wstring::npos : nl - p);
            p = nl == std::wstring::npos ? extraHeaders.size() : nl + 1;
            size_t colon = line.find(L':');
            if (colon == std::wstring::npos) continue;
            std::wstring name = line.substr(0, colon), value = line.substr(colon + 1);
            while (!value.empty() && iswspace(value.front())) value.erase(value.begin());
            while (!name.empty() && iswspace(name.back())) name.pop_back();
            if (!name.empty()) try { req.Headers().TryAppendWithoutValidation(winrt::hstring(name), winrt::hstring(value)); } catch (...) {}
        }

        // ResponseHeadersRead (not the default ResponseContentRead) splits the two phases: this returns once the status
        // line and headers are in, so everything after it is body transfer.
        auto sendOp = SessionHttpClient().SendRequestAsync(req, WWH::HttpCompletionOption::ResponseHeadersRead);
        if (cancel)
        {
            while (sendOp.Status() == winrt::Windows::Foundation::AsyncStatus::Started)
            {
                if (cancel()) { sendOp.Cancel(); status = -1; return {}; }
                std::this_thread::sleep_for(std::chrono::milliseconds(10));
            }
        }
        auto resp = sendOp.get();
        status = (int)resp.StatusCode();

        const uint64_t bodyStartMs = GetTickCount64();
        // Shared: a cancelled read can still report its progress after this function has returned
        auto receivedBytes = std::make_shared<std::atomic<uint64_t>>(0);
        auto readOp = resp.Content().ReadAsBufferAsync();
        readOp.Progress([receivedBytes](auto&&, uint64_t bytes) { receivedBytes->store(bytes, std::memory_order_relaxed); });
        uint64_t countedBytes = 0, countedMs = 0;
        auto countTransfer = [&](uint64_t bytes, uint64_t elapsedMs)
        {
            if (!mediaSegment || status != 200 || bytes <= countedBytes) return;
            g_desktopBytesDownloaded.fetch_add(bytes - countedBytes, std::memory_order_relaxed);
            g_desktopDownloadElapsedMs.fetch_add(elapsedMs - countedMs, std::memory_order_relaxed);
            countedBytes = bytes;
            countedMs = elapsedMs;
        };
        constexpr uint64_t kCountIntervalMs = 250;
        while (readOp.Status() == winrt::Windows::Foundation::AsyncStatus::Started)
        {
            const uint64_t elapsedMs = GetTickCount64() - bodyStartMs;
            if (elapsedMs >= countedMs + kCountIntervalMs) countTransfer(receivedBytes->load(std::memory_order_relaxed), elapsedMs);
            if (cancel && cancel()) { readOp.Cancel(); status = -1; return {}; }
            if (receivedBytes->load(std::memory_order_relaxed) > kMaxDownloadBytes)
            {
                readOp.Cancel();
                LogLine("[http] a download was stopped at " + std::to_string(kMaxDownloadBytes >> 20) + " MB");
                status = -(int)ERROR_FILE_TOO_LARGE;
                return {};
            }
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
        }
        auto buf = readOp.get();
        const uint64_t transferMs = GetTickCount64() - bodyStartMs;

        std::vector<uint8_t> out(buf.Length());
        if (buf.Length()) winrt::Windows::Storage::Streams::DataReader::FromBuffer(buf).ReadBytes(winrt::array_view<uint8_t>(out.data(), out.data() + out.size()));
        countTransfer((uint64_t)out.size(), std::max<uint64_t>(countedMs + 1, transferMs));
        return out;
    }
    catch (winrt::hresult_error const& e) { status = -(int)(uint32_t)e.code().value; return {}; }
}

// The media engine extension (MF_MEDIA_ENGINE_EXTENSION): its BeginCreateObject hands the engine our custom source, so
// engine->SetSource(<any url>) resolves to it instead of to a real byte-stream/URL resolver.
struct CustomSourceEngineExtension : public IMFMediaEngineExtension
{
    std::atomic<long> rc{1};
    IUnknown* m_source = nullptr;   // owned (the source's IUnknown: the object the engine resolves the URL to)
    ~CustomSourceEngineExtension() { if (m_source) m_source->Release(); }
    HRESULT __stdcall QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == __uuidof(::IUnknown) || riid == __uuidof(IMFMediaEngineExtension)) { *ppv = this; AddRef(); return S_OK; }
        *ppv = nullptr; return E_NOINTERFACE;
    }
    ULONG __stdcall AddRef() override { return (ULONG)++rc; }
    ULONG __stdcall Release() override { long v = --rc; if (!v) delete this; return (ULONG)v; }
    HRESULT __stdcall CanPlayType(BOOL, BSTR, MF_MEDIA_ENGINE_CANPLAY* answer) override
    { if (answer) *answer = MF_MEDIA_ENGINE_CANPLAY_PROBABLY; return S_OK; }
    HRESULT __stdcall BeginCreateObject(BSTR, IMFByteStream*, MF_OBJECT_TYPE type, IUnknown** cancelCookie,
                                        IMFAsyncCallback* callback, IUnknown* state) override
    {
        if (cancelCookie) *cancelCookie = nullptr;
        if (type != MF_OBJECT_MEDIASOURCE || !m_source) return MF_E_UNSUPPORTED_BYTESTREAM_TYPE;
        IMFAsyncResult* result = nullptr;
        HRESULT hr = MFCreateAsyncResult(m_source, callback, state, &result);
        if (FAILED(hr)) return hr;
        result->SetStatus(S_OK);
        hr = MFInvokeCallback(result);
        result->Release();
        return hr;
    }
    HRESULT __stdcall CancelObjectCreation(IUnknown*) override { return S_OK; }
    HRESULT __stdcall EndCreateObject(IMFAsyncResult* result, IUnknown** ppObject) override
    {
        if (!ppObject) return E_POINTER;
        *ppObject = nullptr;
        HRESULT hr = result ? result->GetStatus() : E_UNEXPECTED;
        if (SUCCEEDED(hr) && result) { IUnknown* o = nullptr; result->GetObject(&o); *ppObject = o; }
        return hr;
    }
};

// ════════════════════════════════════════════════════════════════════════════════════════════════════════════════
//  The custom CENC IMFMediaSource route (Microsoft's MediaEngineEMEUWPSample `CdmMediaSource` model): fragmented-MP4/CENC
//  is demuxed in-app (CencMediaSource.h) and the media engine is given a custom IMFMediaSource whose streams emit
//  still-ENCRYPTED IMFSamples carrying the CENC per-sample attributes (protection scheme, KID, IV, subsample map). With
//  the CDM and the protection manager wired, the engine's protected pipeline decrypts and decodes them into the
//  windowless swap chain. (The built-in MSE source rejects protected byte streams with MF_E_DRM_UNSUPPORTED.)
// ════════════════════════════════════════════════════════════════════════════════════════════════════════════════
#include "CencMediaSource.h"

// Requests a license in a session of `sessionType` and waits until its key is usable, the license is rejected or the
// session stops. The session is kept in g_cdmSession, so that the key stays usable during decode.
// PlayReady keeps its data in one store per folder. Processes that open it at the same moment fail in turn: the CDM is not
// created, the license is not requested, or it is not stored. So they take turns from there until the key is usable, which
// takes about a second. A process that does not get its turn goes on without it: most likely it works.
struct DataStoreTurn
{
    HANDLE mutex = CreateMutexW(nullptr, FALSE, L"Local\\CommunityToolkit.Maui.MediaElement.PlayReady.DataStore");
    bool isOwned = false;
    DataStoreTurn()
    {
        constexpr DWORD kPollMs = 50;
        const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(20);
        while (mutex && !isOwned && !StopRequested() && std::chrono::steady_clock::now() < deadline)
        {
            // Abandoned: the process that had its turn has ended, and its turn with it
            const DWORD result = WaitForSingleObject(mutex, kPollMs);
            isOwned = result == WAIT_OBJECT_0 || result == WAIT_ABANDONED;
            if (result == WAIT_FAILED) break;
        }
    }
    void End()
    {
        if (isOwned) ReleaseMutex(mutex);
        isOwned = false;
        if (mutex) CloseHandle(mutex);
        mutex = nullptr;
    }
    ~DataStoreTurn() { End(); }
    DataStoreTurn(const DataStoreTurn&) = delete;
    DataStoreTurn& operator=(const DataStoreTurn&) = delete;
};

static void RequestLicense(MF_MEDIAKEYSESSION_TYPE sessionType, const std::vector<uint8_t>& initData)
{
    winrt::com_ptr<IMFContentDecryptionModuleSessionCallbacks> callbacks;
    callbacks.attach(new CdmSessionCallbacks());
    IMFContentDecryptionModuleSession* session = nullptr;
    HRESULT hr = g_emeCdm->CreateSession(sessionType, callbacks.get(), &session);
    if (SUCCEEDED(hr) && session)
    {
        SetCdmSession(session);   // kept alive (not released here) so the key persists through decode
        hr = session->GenerateRequest(L"cenc", initData.data(), (DWORD)initData.size());
    }
    if (FAILED(hr))
    {
        // No license will arrive: the media fails now instead of waiting for one
        LogLine("[cdm] the license could not be requested, hr=" + HrText(hr));
        SurfaceSessionError(hr);
        return;
    }

    auto dl = std::chrono::steady_clock::now() + std::chrono::seconds(30);
    while (!g_cdmUsable && !StopRequested() && !g_sessionFailed.load(std::memory_order_acquire) &&
           !g_isLicenseTypeRejected.load() && std::chrono::steady_clock::now() < dl)
        std::this_thread::sleep_for(std::chrono::milliseconds(20));
}

// Acquires the license into the CDM before playback (the custom source does not surface a PSSH for the engine's NeedKey,
// so the session is driven directly with the content's init data). Returns true once the key reaches USABLE.
static bool DriveCdmLicenseProactive(const std::vector<uint8_t>& initData)
{
    if (!g_emeCdm) return false;
    if (initData.empty()) { LogLine("[cdm] no PSSH init data for GenerateRequest"); return false; }

    // The session type must match the license's persistence, which only the license server knows: Update() rejects a
    // persistent license in a TEMPORARY session and the other way round. Browsers always use temporary sessions, so a
    // service that also plays in a browser issues non-persistent licenses.
    const MF_MEDIAKEYSESSION_TYPE firstType = g_openPersistentLicense
        ? MF_MEDIAKEYSESSION_TYPE_PERSISTENT_LICENSE : MF_MEDIAKEYSESSION_TYPE_TEMPORARY;
    const MF_MEDIAKEYSESSION_TYPE otherType = g_openPersistentLicense
        ? MF_MEDIAKEYSESSION_TYPE_TEMPORARY : MF_MEDIAKEYSESSION_TYPE_PERSISTENT_LICENSE;
    g_isLicenseTypeRejected.store(false);
    g_canTryOtherLicenseType.store(true);
    RequestLicense(firstType, initData);
    g_canTryOtherLicenseType.store(false);
    if (g_isLicenseTypeRejected.exchange(false) && !StopRequested())
    {
        LogLine("[cdm] the license is of the other type (persistent or temporary); requesting it again in a session of that type");
        ReleaseCdmSession();
        RequestLicense(otherType, initData);
    }

    std::string keyStatus = QueryCdmKeyStatus();
    LogLine(std::string("[cdm] key ") + (g_cdmUsable ? "usable" : "NOT usable") + " (status " + keyStatus + ")");
    return g_cdmUsable;
}

// The session: demux the descriptor's CENC representation(s), build the custom IMFMediaSource, wire it to the
// CDM-backed media engine, publish the swap-chain handle and run the transport loop until the session is stopped or fails. Returns true
// if playback started (a usable swap-chain handle was published).
static bool RunCustomSourceAttempt(const std::wstring& storePath)
{
    g_cdmUsable = false; SetCdmSession(nullptr);

    // ── 1. Demux: fetch the init segment(s) and a short burst of media segments, parse CENC. ───────────────────────
    if (g_openInitUrl.empty()) { LogLine("[cenc] the open descriptor has no init URL"); return false; }
    std::wstring initUrl    = g_openInitUrl;
    std::wstring segBase    = g_openSegBase;
    std::wstring segPrefix  = g_openSegPrefix;
    std::wstring segSuffix  = g_openSegSuffix.empty() ? L".m4s" : g_openSegSuffix;
    int startNumber         = g_openStartNumber >= 0 ? g_openStartNumber : 1;   // DASH $Number$ may start at 0
    int segCount            = g_openSegCount   > 0 ? g_openSegCount   : 1;
    int segStride           = g_openSegStride  > 0 ? g_openSegStride   : 1;     // 1 = consecutive segment numbers
    std::wstring segHeaders = g_openHeaders;
    // The audio representation rides the SAME segment grid (same start number, count and stride); only the
    // representation in its URL differs, so one loop drives both tracks. Empty => video only.
    std::wstring aInitUrl   = g_openAudioInitUrl;
    std::wstring aSegBase   = g_openAudioSegBase;
    std::wstring aSegPrefix = g_openAudioSegPrefix;
    std::wstring aSegSuffix = g_openAudioSegSuffix;

    // A player disposed while its session opens (the app sets another source, or leaves the page) stops the session: the
    // next one cannot start before this one has ended
    const std::function<bool()> stopFetch = []() { return StopRequested(); };

    int st = 0;
    auto initSeg = HttpGetBytes(initUrl, st, segHeaders, false, stopFetch);
    if (StopRequested()) return false;
    cenc::InitInfo info;
    if (!cenc::ParseInit(initSeg, info))
    {
        LogLine("[cenc] video init segment unusable (HTTP " + std::to_string(st) + ", " + std::to_string(initSeg.size()) +
                " bytes): no usable H.264 sample entry");
        SurfaceSessionError(st == 200 ? MF_E_UNSUPPORTED_FORMAT : MF_E_NET_READ);
        return false;
    }
    if (info.kind != cenc::TrackKind::Video || info.scheme == 1 || info.nalLenSize != 4)
    {
        LogLine(std::string("[cenc] unsupported video: ") + (info.kind != cenc::TrackKind::Video ? "the track is audio" :
                info.scheme == 1 ? "encrypted with cbcs" : "NAL lengths of " + std::to_string(info.nalLenSize) + " bytes"));
        SurfaceSessionError(MF_E_UNSUPPORTED_FORMAT);
        return false;
    }
    // The KID (hex) for the managed license callback.
    { std::wstringstream ks; for (int i = 0; i < 16; i++) ks << std::hex << std::setw(2) << std::setfill(L'0') << (int)info.kid[i]; g_kidHex = ks.str(); }

    // The audio init segment: a separate single-track file under the same key. The session plays video only when it cannot
    // be downloaded, and fails when it describes audio that cannot play.
    cenc::InitInfo audioInfo;
    bool haveAudio = false;
    if (!aInitUrl.empty())
    {
        int ast = 0;
        auto aInitSeg = HttpGetBytes(aInitUrl, ast, segHeaders, false, stopFetch);
        if (StopRequested()) return false;
        if (ast == 200 && !aInitSeg.empty())
        {
            if (!cenc::ParseInit(aInitSeg, audioInfo) || audioInfo.kind != cenc::TrackKind::Audio || audioInfo.scheme == 1)
            {
                LogLine("[cenc] unsupported audio: no usable AAC sample entry, or encrypted with cbcs");
                SurfaceSessionError(MF_E_UNSUPPORTED_FORMAT);
                return false;
            }
            haveAudio = true;
        }
        else
        {
            LogLine("[cenc] audio init segment unusable (HTTP " + std::to_string(ast) + ", " +
                    std::to_string(aInitSeg.size()) + " bytes); playing video only");
        }
    }

    // Fetch a SHORT initial burst, then let the rest stream in behind playback: downloading the whole track first
    // would keep the first frame waiting for every segment.
    // Four segments: enough buffered headroom for an adaptive-bitrate upshift to be possible from the start.
    constexpr int kInitialBurstSegments = 4;
    constexpr size_t kMaxSamplesAhead   = 900;  // fetch-ahead ceiling per track (~30s of video) so memory stays bounded
    constexpr int    kSegmentRetries    = 3;    // retries of a failed media segment, 1 s, 2 s and 3 s apart

    std::vector<cenc::Sample> samples, audioSamples;
    uint64_t decodeTicks = 0, audioDecodeTicks = 0;
    int burst = segCount < kInitialBurstSegments ? segCount : kInitialBurstSegments;
    int nextSegment = 0;   // index of the first segment the background feeder must fetch
    for (int i = 0; i < burst; i++)
    {
        int num = startNumber + i * segStride;
        std::wstring url = segBase + segPrefix + std::to_wstring(num) + segSuffix;
        auto seg = HttpGetBytes(url, st, segHeaders, true, stopFetch);
        if (StopRequested()) return false;
        if (st != 200 || seg.empty()) { LogLine("[cenc] video segment " + std::to_string(num) + " failed (HTTP " + std::to_string(st) + ")"); break; }
        cenc::ParseSegment(seg, info, samples, decodeTicks);
        if (haveAudio)
        {
            int ast = 0;
            std::wstring aUrl = aSegBase + aSegPrefix + std::to_wstring(num) + aSegSuffix;
            auto aSeg = HttpGetBytes(aUrl, ast, segHeaders, true, stopFetch);
            if (StopRequested()) return false;
            if (ast == 200 && !aSeg.empty())
            {
                cenc::ParseSegment(aSeg, audioInfo, audioSamples, audioDecodeTicks);
            }
            else
            {
                LogLine("[cenc] audio segment " + std::to_string(num) + " failed (HTTP " + std::to_string(ast) + "); playing video only");
                haveAudio = false; audioSamples.clear();
            }
        }
        nextSegment = i + 1;
    }
    if (samples.empty())
    {
        LogLine("[cenc] no video samples demuxed");
        SurfaceSessionError(st == 200 ? MF_E_UNSUPPORTED_FORMAT : MF_E_NET_READ);
        return false;
    }
    bool streaming = nextSegment < segCount;

    // ── 2. D3D11 + MF DXGI manager (shared, multithread-protected). ─────────────────────────────────────────────────
    HRESULT hr;
    ID3D11Device* d3d = nullptr; ID3D11DeviceContext* ctx = nullptr;
    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
    if (FAILED(hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags, nullptr, 0, D3D11_SDK_VERSION, &d3d, nullptr, &ctx)))
    { LogLine("[cenc] D3D11CreateDevice failed hr=" + HrText(hr)); return false; }
    if (ctx) ctx->Release();
    // ID3D10Multithread::SetMultithreadProtected(TRUE) (vtable slot 5): required when the D3D11 device is shared with
    // Media Foundation, or source resolution can deadlock.
    {   void* mt = nullptr; GUID iidMt = { 0x9b7e4e00, 0x342c, 0x4106, {0xa1,0x9f,0x4f,0x27,0x04,0xf6,0x89,0xf0} };
        if (SUCCEEDED(d3d->QueryInterface(iidMt, &mt)) && mt)
        { auto setProt = (int (STDMETHODCALLTYPE*)(void*, int))(*(void***)mt)[5]; setProt(mt, 1); ((::IUnknown*)mt)->Release(); } }
    UINT resetToken = 0; IMFDXGIDeviceManager* dxgiMgr = nullptr;
    if (FAILED(hr = MFCreateDXGIDeviceManager(&resetToken, &dxgiMgr))) { LogLine("[cenc] MFCreateDXGIDeviceManager failed hr=" + HrText(hr)); d3d->Release(); return false; }
    if (FAILED(hr = dxgiMgr->ResetDevice((::IUnknown*)d3d, resetToken))) { LogLine("[cenc] IMFDXGIDeviceManager::ResetDevice failed hr=" + HrText(hr)); dxgiMgr->Release(); d3d->Release(); return false; }

    // ── 3. CDM + license (to USABLE) + protection manager. ─────────────────────────────────────────────────────────
    DataStoreTurn dataStoreTurn;
    if (StopRequested()) { dxgiMgr->Release(); d3d->Release(); return false; }
    g_emeCdm = CreateAndPrepareCdm(L"com.microsoft.playready.recommendation", storePath);
    if (!g_emeCdm) { LogLine("[cdm] PlayReady CDM could not be created"); dxgiMgr->Release(); d3d->Release(); return false; }

    std::vector<uint8_t> initData = info.pssh;
    if (!g_openPssh.empty()) initData = g_openPssh;
    if (initData.empty()) initData = BuildPlayReadyPssh(info.kid, g_openLicenseUrl);
    // A key that is not usable without a reported error still gets its chance with the engine (its status can settle
    // late), but a rejected license, or a stop, ends the session here: publishing a surface would report the media as
    // playing over the error, and show nothing.
    DriveCdmLicenseProactive(initData);
    dataStoreTurn.End();
    if (StopRequested() || g_sessionFailed.load(std::memory_order_acquire))
    {
        ReleaseCdmSession(); g_emeCdm->Release(); g_emeCdm = nullptr; dxgiMgr->Release(); d3d->Release(); return false;
    }

    winrt::com_ptr<MediaEngineProtectionManager> pm;
    try { pm = winrt::make_self<MediaEngineProtectionManager>(g_emeCdm); }
    catch (winrt::hresult_error const& e) { LogLine("[pmp] protection manager failed hr=" + HrText(e.code().value)); ReleaseCdmSession(); g_emeCdm->Release(); g_emeCdm=nullptr; dxgiMgr->Release(); d3d->Release(); return false; }

    // ── 4. Build the custom source and wire it to the media engine through MF_MEDIA_ENGINE_EXTENSION. ─────────────
    CencAudioFeed audioFeed;
    if (haveAudio) { audioFeed.info = audioInfo; audioFeed.samples = std::move(audioSamples); }
    // The WHOLE track's duration: the manifest's, when the descriptor carries it. Without it, it is extrapolated from the
    // burst (the media time covered by `nextSegment` segments scaled to `segCount`), which runs long when the last segment
    // is shorter, so the end of the media would never be reached. Without either the presentation would claim to be only
    // as long as the burst.
    uint64_t burstEnd100ns = info.timescale ? MFllMulDiv((LONGLONG)decodeTicks, 10000000LL, (LONGLONG)info.timescale, 0) : 0;
    uint64_t total100ns = g_openDurationMs > 0
        ? (uint64_t)g_openDurationMs * 10000ULL
        : (streaming && nextSegment > 0)
            ? burstEnd100ns * (uint64_t)segCount / (uint64_t)nextSegment
            : 0;
    {
        char cc[5] = { (char)(info.codec4cc >> 24), (char)(info.codec4cc >> 16), (char)(info.codec4cc >> 8), (char)info.codec4cc, 0 };
        LogLine("[playready] opened: video " + std::to_string(info.width) + "x" + std::to_string(info.height) + " " + cc +
                " " + (info.scheme == 1 ? "cbcs" : "cenc") + ", audio " +
                (haveAudio ? std::to_string(audioInfo.channels) + "ch/" + std::to_string(audioInfo.sampleRate) + "Hz" : std::string("none")) +
                ", " + std::to_string(segCount) + " segments" +
                (total100ns ? ", ~" + std::to_string(total100ns / 10000000ULL) + "s" : std::string()));
    }
    winrt::com_ptr<CencMediaSource> source =
        BuildCencSource(info, std::move(samples), haveAudio ? &audioFeed : nullptr, streaming, total100ns);
    g_desktopForwardBufferedMs.store(source->m_streams[0]->AheadDurationMs(), std::memory_order_release);

    // ── 4b. The background feeder: keeps fetching and demuxing behind the playhead, bounded so memory does not grow
    //        with the whole track. It owns strong refs to the streams, and the joiner below guarantees it is stopped
    //        and joined before those streams (and this frame) go away, on EVERY exit path, including the failure ones.
    std::atomic<bool> feedStop{ false };
    std::thread feeder;
    struct FeedJoiner
    {
        std::atomic<bool>& stop; std::thread& t;
        ~FeedJoiner() { stop.store(true, std::memory_order_release); if (t.joinable()) t.join(); }
    } feedJoiner{ feedStop, feeder };

    if (streaming)
    {
        auto videoStream = source->m_streams[0];
        // The audio stream, and the one the feeder still feeds: null once the audio ended or failed
        auto audioTrack = source->m_streams.size() > 1 ? source->m_streams[1] : nullptr;
        auto audioStream = audioTrack;
        auto feed = [=, &feedStop]() mutable
        {
            int hrInit = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            uint64_t vTicks = decodeTicks, aTicks = audioDecodeTicks;
            int i = nextSegment;
            int audioNextSegment = nextSegment;
            // The segment whose samples were appended last, per track: vTicks and aTicks hold where it ends
            int lastFedVideoSegment = nextSegment - 1;
            int lastFedAudioSegment = nextSegment - 1;
            auto aborting = [&]() -> bool
            {
                return feedStop.load(std::memory_order_acquire) || StopRequested() || videoStream->IsShutdown();
            };
            uint64_t seenSwitch = g_videoSwitchAppliedSeq.load(std::memory_order_acquire);
            uint64_t seenSeek = g_desktopSeekAppliedSeq.load(std::memory_order_acquire);
            uint64_t servingSeek = seenSeek;   // the newest seek this iteration has already retargeted for
            uint64_t segmentDurationMs = nextSegment > 0 && info.timescale > 0
                ? ((decodeTicks * 1000ULL) / info.timescale) / (uint64_t)nextSegment
                : (uint64_t)(segStride > 1 ? segStride : 1) * 1000ULL;
            if (segmentDurationMs == 0) segmentDurationMs = 1000;
            // Polled WHILE an HTTP request is in flight, so a seek or a teardown does not wait out the in-flight segment.
            auto cancelFetch = [&]() -> bool
            {
                return aborting() || g_desktopSeekRequestSeq.load(std::memory_order_acquire) > servingSeek;
            };
            // The connection became too slow for the current representation. Finishing its segment could take longer than the
            // buffer lasts, so the smaller one replaces it.
            auto isDownSwitchPending = [&]() -> bool
            {
                return g_videoSwitchRequestSeq.load(std::memory_order_acquire) > seenSwitch &&
                       g_videoSwitchKeepsBuffer.load(std::memory_order_acquire);
            };
            // A seek is "already buffered" only when BOTH tracks can serve it (video from a keyframe at or before the
            // target, audio from any sample) with contiguous coverage past it.
            auto bufferedSeekTarget = [&](int64_t targetMs) -> bool
            {
                return videoStream->CanSeekTo(targetMs, true) &&
                       (!audioTrack || audioTrack->CanSeekTo(targetMs, false));
            };
            bool hasFedLastSegment = false;
            // Segments come again: a stream that ended, at the end of the media or (audio) on a failed segment, must wait for
            // them instead of ending at once
            auto reopenFeeds = [&]()
            {
                if (hasFedLastSegment)
                {
                    hasFedLastSegment = false;
                    videoStream->Reopen();
                }
                if (!audioStream && audioTrack)
                {
                    audioTrack->Reopen();
                    audioStream = audioTrack;
                }
            };
            // The segment that starts nearest to `ms`: a run ends on a segment boundary, and the nearest one absorbs the error
            // of the average segment duration either way
            auto segmentNearest = [&](int64_t ms) -> int
            {
                return std::clamp((int)(((uint64_t)(ms > 0 ? ms : 0) + segmentDurationMs / 2) / segmentDurationMs), 0, segCount);
            };
            while (true)
            {
                if (i >= segCount)
                {
                    // Every segment is fed. The streams end when they run dry, and the feeder waits for a seek: ended is
                    // a state, not the end of the session, so a seek back into the media must still get its segments.
                    if (!hasFedLastSegment)
                    {
                        hasFedLastSegment = true;
                        videoStream->MarkComplete();
                        if (audioStream) audioStream->MarkComplete();
                        audioStream = nullptr;
                    }
                    while (!aborting() && g_desktopSeekRequestSeq.load(std::memory_order_acquire) <= seenSeek)
                        std::this_thread::sleep_for(std::chrono::milliseconds(50));
                    if (aborting()) break;
                }
                bool switching = false;
                bool seeking = false;
                int feederIndex = i;
                uint64_t requestedSeek = g_desktopSeekRequestSeq.load(std::memory_order_acquire);
                servingSeek = requestedSeek;
                if (requestedSeek > seenSeek)
                {
                    int64_t targetMs = g_desktopSeekMs.load(std::memory_order_acquire);
                    if (bufferedSeekTarget(targetMs))
                    {
                        // The target is already in memory: open the transport gate now and keep feeding from the end of
                        // the run that holds it. Rewinding the feeder would refetch it and leave the sample buffer duplicated.
                        seenSeek = requestedSeek;
                        g_desktopSeekBufferedSeq.store(requestedSeek, std::memory_order_release);

                        // The cursor can point elsewhere: an earlier seek that the buffer could not serve moved it (a seek
                        // far ahead, then one back into the buffer before the far segment arrived), or a run was fed there
                        // since. Fed from there, the far run would play right after this one and skip everything between.
                        const int64_t videoRunEndMs = videoStream->RunEndMs(targetMs, true);
                        const int64_t audioRunEndMs = audioTrack ? audioTrack->RunEndMs(targetMs, false) : videoRunEndMs;
                        // -1 when the stream shut down since bufferedSeekTarget: the cursors then stay
                        if (videoRunEndMs >= 0 && audioRunEndMs >= 0)
                        {
                            // A run that reaches the end of the last segment fed for its track continues right after that
                            // segment. The average segment duration is only an estimate for a run that ends earlier: used
                            // for every run, it maps the end of a short last segment back to its start, so a seek near
                            // the end would fetch the last segment again.
                            auto segmentAfterRun = [&](int64_t runEndMs, int lastFedSegment, uint64_t fedTicks, uint64_t timescale) -> int
                            {
                                const int64_t fedEndMs = timescale > 0 ? (int64_t)((fedTicks * 1000ULL) / timescale) : -1;
                                return lastFedSegment >= 0 && fedEndMs >= 0 && runEndMs >= fedEndMs
                                    ? lastFedSegment + 1
                                    : segmentNearest(runEndMs);
                            };
                            int videoRunEnd = segmentAfterRun(videoRunEndMs, lastFedVideoSegment, vTicks, info.timescale);
                            const int audioRunEnd = audioTrack
                                ? segmentAfterRun(audioRunEndMs, lastFedAudioSegment, aTicks, audioInfo.timescale)
                                : videoRunEnd;
                            // Video never continues ahead of a feeding audio track. A newer seek can cancel the audio request
                            // after the video segment of the same number was appended; video would then stay a segment ahead
                            // for the rest of the media, and the end of the media, which waits for video only, would end the
                            // audio without its last segment. The video segment fetched again replaces itself in the buffer.
                            if (audioStream) videoRunEnd = (std::min)(videoRunEnd, audioRunEnd);
                            if (videoRunEnd != i || audioRunEnd != audioNextSegment)
                            {
                                i = videoRunEnd;
                                audioNextSegment = audioRunEnd;
                                if (i < segCount) reopenFeeds();
                            }
                        }
                    }
                    else
                    {
                        int boundary = (int)((uint64_t)(targetMs > 0 ? targetMs : 0) / segmentDurationMs);
                        i = std::clamp(boundary, 0, segCount - 1);
                        audioNextSegment = i;
                        seeking = true;
                        reopenFeeds();
                    }
                }
                // A seek that was already buffered changes nothing at the end of the media: wait for the next one
                if (i >= segCount) continue;
                uint64_t requestedSwitch = g_videoSwitchRequestSeq.load(std::memory_order_acquire);
                CtmVideoSwitchRequest requestedRepresentation;
                cenc::InitInfo requestedInfo;
                if (!seeking && requestedSwitch > seenSwitch)
                {
                    {
                        std::lock_guard<std::mutex> lock(g_videoSwitchMx);
                        requestedRepresentation = g_videoSwitch;
                    }
                    int initStatus = 0;
                    auto nextInitBytes = HttpGetBytes(requestedRepresentation.initUrl, initStatus, segHeaders,
                                                      false, cancelFetch);
                    cenc::InitInfo nextInfo;
                    if (initStatus == 200 && cenc::ParseInit(nextInitBytes, nextInfo) &&
                        nextInfo.kind == cenc::TrackKind::Video && nextInfo.timescale == info.timescale &&
                        memcmp(nextInfo.kid, info.kid, sizeof(info.kid)) == 0)
                    {
                        // THE SWITCH BOUNDARY. A switch that keeps the buffer continues at the feeder's own cursor, where
                        // the buffer ends. Any other one replaces what is buffered, so that the better video shows soon, but
                        // only from a segment some seconds after the next undelivered sample: the video in between plays
                        // while the replacement downloads. CEIL, not floor, so that at least that much stays.
                        constexpr uint64_t kKeptMs = 8000;
                        const int64_t nextTimeMs = videoStream->NextSampleTimeMs();
                        int boundary = requestedRepresentation.keepsBuffer || videoStream->Ahead() == 0
                            ? i
                            : (int)(((uint64_t)std::max<int64_t>(nextTimeMs, 0) + kKeptMs + segmentDurationMs - 1) / segmentDurationMs);
                        i = std::clamp(boundary, 0, i);
                        requestedInfo = std::move(nextInfo);
                        switching = true;
                    }
                    else if (initStatus == -1 && cancelFetch())
                    {
                        // Cancelled in flight by a newer seek (or teardown): the switch stays PENDING, not rejected.
                        if (aborting()) break;
                        continue;
                    }
                    else
                    {
                        LogLine("[cenc-feed] representation switch rejected: init segment HTTP " +
                                std::to_string(initStatus) + " or incompatible KID/timescale");
                        seenSwitch = requestedSwitch;
                        g_videoSwitchAppliedSeq.store(requestedSwitch, std::memory_order_release);
                    }
                }
                // Backpressure: stay a bounded distance ahead of the playhead. While paused the playhead stops, so this
                // stops fetching too instead of racing to download the rest of the track.
                while (!switching && !seeking && !aborting() && videoStream->Ahead() > kMaxSamplesAhead
                       && g_desktopSeekRequestSeq.load(std::memory_order_acquire) <= seenSeek
                       && g_videoSwitchRequestSeq.load(std::memory_order_acquire) <= seenSwitch)
                    std::this_thread::sleep_for(std::chrono::milliseconds(50));
                if (aborting()) break;
                // A seek or a representation switch arrived while backpressure was sleeping. Re-enter the top of the loop
                // so it is handled before the next sequential segment is fetched.
                if (!seeking && !switching &&
                    (g_desktopSeekRequestSeq.load(std::memory_order_acquire) > seenSeek ||
                     g_videoSwitchRequestSeq.load(std::memory_order_acquire) > seenSwitch))
                    continue;

                int num = startNumber + i * segStride;
                int status = 0;
                std::wstring videoUrl = switching
                    ? requestedRepresentation.segmentBaseUrl + requestedRepresentation.segmentPrefix +
                        std::to_wstring(num) + requestedRepresentation.segmentSuffix
                    : segBase + segPrefix + std::to_wstring(num) + segSuffix;
                const std::function<bool()> cancelVideoFetch = [&]() -> bool
                {
                    return cancelFetch() || (!switching && !seeking && isDownSwitchPending());
                };
                auto seg = HttpGetBytes(videoUrl, status, segHeaders, true, cancelVideoFetch);
                // A network blip or a busy CDN fails one request: retry it, after a growing pause, before giving up
                for (int attempt = 1; !switching && (status != 200 || seg.empty()) && attempt <= kSegmentRetries &&
                                      !cancelVideoFetch(); attempt++)
                {
                    for (int waited = 0; waited < attempt * 1000 && !cancelVideoFetch(); waited += 50)
                        std::this_thread::sleep_for(std::chrono::milliseconds(50));
                    if (cancelVideoFetch()) break;
                    seg = HttpGetBytes(videoUrl, status, segHeaders, true, cancelVideoFetch);
                }
                if (aborting()) break;
                // Cancelled mid-flight because a NEWER seek landed: drop this segment and let the loop top retarget.
                if (g_desktopSeekRequestSeq.load(std::memory_order_acquire) > servingSeek) continue;
                // Cancelled for a smaller representation, which the loop top now fetches instead
                if (!switching && !seeking && (status != 200 || seg.empty()) && isDownSwitchPending()) continue;
                if (switching && (status != 200 || seg.empty()))
                {
                    LogLine("[cenc-feed] representation switch rejected: segment " + std::to_string(num) +
                            " HTTP " + std::to_string(status));
                    i = feederIndex;
                    num = startNumber + i * segStride;
                    seg = HttpGetBytes(segBase + segPrefix + std::to_wstring(num) + segSuffix, status, segHeaders,
                                       true, cancelFetch);
                    switching = false;
                    seenSwitch = requestedSwitch;
                    g_videoSwitchAppliedSeq.store(requestedSwitch, std::memory_order_release);
                }
                // The rest of the media cannot be played: a failure, not its end (ending the streams would report it as
                // played to the end)
                if (status != 200 || seg.empty())
                {
                    LogLine("[cenc-feed] video segment " + std::to_string(num) + " failed (HTTP " + std::to_string(status) + "); the session fails");
                    SurfaceSessionError(MF_E_NET_READ);
                    break;
                }
                std::vector<cenc::Sample> more;
                cenc::ParseSegment(seg, switching ? requestedInfo : info, more, vTicks);
                if (switching && !more.empty() && more[0].keyframe)
                {
                    initUrl = requestedRepresentation.initUrl;
                    segBase = requestedRepresentation.segmentBaseUrl;
                    segPrefix = requestedRepresentation.segmentPrefix;
                    segSuffix = requestedRepresentation.segmentSuffix;
                    info = std::move(requestedInfo);
                    videoStream->SwitchVideoRepresentation(info, std::move(more));
                    lastFedVideoSegment = i;
                    seenSwitch = requestedSwitch;
                    g_desktopActiveVideoRepresentation.store(requestedRepresentation.index, std::memory_order_release);
                    g_videoSwitchAppliedSeq.store(requestedSwitch, std::memory_order_release);
                }
                else
                {
                    if (switching)
                    {
                        LogLine("[cenc-feed] representation switch rejected: segment " + std::to_string(num) +
                                " does not start with a keyframe");
                        // Keep the current representation continuous. The target boundary may be behind the feeder's
                        // cursor, so fetch the original cursor rather than appending target samples or skipping an
                        // old-representation segment.
                        i = feederIndex;
                        num = startNumber + i * segStride;
                        int fallbackStatus = 0;
                        auto fallback = HttpGetBytes(segBase + segPrefix + std::to_wstring(num) + segSuffix,
                                                     fallbackStatus, segHeaders, true, cancelFetch);
                        more.clear();
                        if (fallbackStatus != 200 || fallback.empty())
                        {
                            LogLine("[cenc-feed] video segment " + std::to_string(num) + " failed (HTTP " +
                                    std::to_string(fallbackStatus) + "); the session fails");
                            SurfaceSessionError(MF_E_NET_READ);
                            break;
                        }
                        cenc::ParseSegment(fallback, info, more, vTicks);
                        seenSwitch = requestedSwitch;
                        g_videoSwitchAppliedSeq.store(requestedSwitch, std::memory_order_release);
                    }
                    videoStream->AppendSamples(std::move(more));
                    lastFedVideoSegment = i;
                }
                g_desktopForwardBufferedMs.store(videoStream->AheadDurationMs(), std::memory_order_release);

                if (audioStream && audioNextSegment >= segCount)
                {
                    audioStream->MarkComplete();
                    audioStream = nullptr;
                }
                else if (audioStream)
                {
                    int audioNum = startNumber + audioNextSegment * segStride;
                    int aStatus = 0;
                    std::wstring audioUrl = aSegBase + aSegPrefix + std::to_wstring(audioNum) + aSegSuffix;
                    auto aSeg = HttpGetBytes(audioUrl, aStatus, segHeaders, true, cancelFetch);
                    // Retried like a video segment: one failed request would otherwise silence the rest of the media
                    for (int attempt = 1; (aStatus != 200 || aSeg.empty()) && attempt <= kSegmentRetries && !cancelFetch();
                         attempt++)
                    {
                        for (int waited = 0; waited < attempt * 1000 && !cancelFetch(); waited += 50)
                            std::this_thread::sleep_for(std::chrono::milliseconds(50));
                        if (cancelFetch()) break;
                        aSeg = HttpGetBytes(audioUrl, aStatus, segHeaders, true, cancelFetch);
                    }
                    if (aborting()) break;
                    if (aStatus == 200 && !aSeg.empty())
                    {
                        std::vector<cenc::Sample> aMore;
                        cenc::ParseSegment(aSeg, audioInfo, aMore, aTicks);
                        audioStream->AppendSamples(std::move(aMore));
                        lastFedAudioSegment = audioNextSegment;
                        audioNextSegment++;
                    }
                    else if (g_desktopSeekRequestSeq.load(std::memory_order_acquire) > servingSeek)
                    {
                        // Cancelled by a newer seek, not a real failure: retarget instead of ending the audio track.
                        continue;
                    }
                    else
                    {
                        // Audio ran out (or kept failing) but video has not: end the audio stream cleanly so the
                        // presentation still ends on the video, rather than leaving a stream that can never satisfy
                        // another request. A later seek that needs audio fetches it again.
                        LogLine("[cenc-feed] audio segment " + std::to_string(audioNum) + " failed (HTTP " +
                                std::to_string(aStatus) + "); ending the audio feed");
                        audioStream->MarkComplete();
                        audioStream = nullptr;
                    }
                }
                if (seeking)
                {
                    seenSeek = requestedSeek;
                    g_desktopSeekBufferedSeq.store(requestedSeek, std::memory_order_release);
                }
                i++;
            }
            // Whatever the reason the feed stopped, both streams must be told: a stream left incomplete would park
            // requests forever instead of reporting end-of-stream.
            videoStream->MarkComplete();
            if (audioStream) audioStream->MarkComplete();
            if (SUCCEEDED(hrInit)) CoUninitialize();
        };
        feeder = std::thread([feed]() mutable
        {
            // An exception that leaves a thread ends the app's process
            try { feed(); }
            catch (std::exception const& e)
            {
                LogLine(std::string("[cenc-feed] failed: ") + e.what());
                SurfaceSessionError(E_OUTOFMEMORY);
            }
        });
    }

    // The protected source exposes the CDM's trusted input so Media Foundation can obtain the per-stream Input Trust
    // Authority (decrypter + output policy) inside Windows' protected process.
    IMFTrustedInput* trustedInput = nullptr;
    // The license session above already supplied the PSSH. Let the CDM associate that session with the trusted input
    // (as Firefox's desktop MFCDM path does): passing the same PSSH again creates a second content binding whose ITA
    // proxy some PlayReady implementations reject during protected-topology negotiation.
    hr = g_emeCdm->CreateTrustedInput(nullptr, 0, &trustedInput);
    if (FAILED(hr) || !trustedInput)
    {
        LogLine("[cenc] CreateTrustedInput failed hr=" + HrText(hr));
        ReleaseCdmSession(); g_emeCdm->Release(); g_emeCdm = nullptr; dxgiMgr->Release(); d3d->Release(); return false;
    }
    source->m_trustedInput.attach(trustedInput);

    IMFMediaEngineClassFactory* factory = nullptr;
    if (FAILED(hr = CoCreateInstance(CLSID_MFMediaEngineClassFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory))))
    { LogLine("[cenc] CoCreateInstance(MFMediaEngineClassFactory) failed hr=" + HrText(hr)); ReleaseCdmSession(); g_emeCdm->Release(); g_emeCdm=nullptr; dxgiMgr->Release(); d3d->Release(); return false; }

    CustomSourceEngineExtension* ext = new CustomSourceEngineExtension();
    source->QueryInterface(__uuidof(::IUnknown), (void**)&ext->m_source);   // the engine resolves SetSource to it

    MediaEngineNotify* notify = new MediaEngineNotify();
    EmeNeedKeyNotify* needKey = new EmeNeedKeyNotify();
    IMFAttributes* attrs = nullptr; MFCreateAttributes(&attrs, 10);
    attrs->SetUnknown(MF_MEDIA_ENGINE_CALLBACK, (::IUnknown*)notify);
    attrs->SetUnknown(MF_MEDIA_ENGINE_DXGI_MANAGER, (::IUnknown*)dxgiMgr);
    attrs->SetUnknown(MF_MEDIA_ENGINE_EXTENSION, (::IUnknown*)ext);
    attrs->SetUnknown(MF_MEDIA_ENGINE_NEEDKEY_CALLBACK, (::IUnknown*)needKey);
    // As in Firefox's desktop MFCDM path: the creation attributes carry ONLY MF_MEDIA_ENGINE_ENABLE_PROTECTED_CONTENT;
    // the protection manager is attached after creation through IMFMediaEngineProtectedContent (below).
    attrs->SetUINT32(MF_MEDIA_ENGINE_CONTENT_PROTECTION_FLAGS, MF_MEDIA_ENGINE_ENABLE_PROTECTED_CONTENT);
    attrs->SetUINT32(MF_MEDIA_ENGINE_VIDEO_OUTPUT_FORMAT, DXGI_FORMAT_B8G8R8A8_UNORM);
    IMFMediaEngine* engine = nullptr;
    hr = factory->CreateInstance(0, attrs, &engine);
    attrs->Release();
    if (FAILED(hr) || !engine)
    {
        LogLine("[cenc] IMFMediaEngine CreateInstance failed hr=" + HrText(hr));
        needKey->Release(); notify->Release(); ext->Release(); factory->Release(); ReleaseCdmSession(); if (g_emeCdm){g_emeCdm->Release();g_emeCdm=nullptr;} dxgiMgr->Release(); d3d->Release(); return false;
    }

    IMFMediaEngineProtectedContent* prot = nullptr;
    if (SUCCEEDED(engine->QueryInterface(IID_PPV_ARGS(&prot))) && prot)
    {
        auto cpm = pm.as<IMFContentProtectionManager>();
        HRESULT hs = prot->SetContentProtectionManager(cpm.get());
        if (FAILED(hs)) LogLine("[cenc] SetContentProtectionManager failed hr=" + HrText(hs));
    }
    else LogLine("[cenc] the media engine has no IMFMediaEngineProtectedContent");

    IMFMediaEngineEx* engineEx = nullptr;
    engine->QueryInterface(IID_PPV_ARGS(&engineEx));
    if (engineEx) engineEx->EnableWindowlessSwapchainMode(TRUE);

    BSTR burl = SysAllocString(L"cenc://playready/protected.mp4");
    hr = engineEx ? engineEx->SetSource(burl) : engine->SetSource(burl);
    SysFreeString(burl);
    if (FAILED(hr)) LogLine("[cenc] SetSource failed hr=" + HrText(hr));
    // The engine plays to decode its first frame, before the session loop applies the app's levels. It plays at the app's
    // volume, and silent while the app wants it paused, so that neither a muted element nor one that does not play
    // automatically is heard. The loop's first reconcile then applies the app's volume (the applied sequence differs).
    engine->SetVolume(g_desktopDesiredPlay.load(std::memory_order_acquire) != 0
        ? (double)g_desktopVolMilli.load(std::memory_order_acquire) / 1000000.0
        : 0.0);
    g_desktopVolumeAppliedSeq.store(g_desktopVolumeRequestSeq.load(std::memory_order_acquire) - 1, std::memory_order_release);
    engine->Play();

    bool ok = false; HANDLE swHandle = nullptr; DWORD nvw = 0, nvh = 0;
    auto metaDl = std::chrono::steady_clock::now() + std::chrono::seconds(45);
    while (!notify->canplay && !notify->metadata && !notify->error && !StopRequested() &&
           std::chrono::steady_clock::now() < metaDl)
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
    if (notify->error)
        SurfaceSessionError(FAILED(notify->errHr) ? (HRESULT)notify->errHr : MF_E_UNEXPECTED);

    if ((notify->metadata || notify->canplay) && engineEx && !StopRequested() && !g_sessionFailed.load(std::memory_order_acquire))
    {
        engineEx->GetNativeVideoSize(&nvw, &nvh); if (!nvw) { nvw = info.width ? info.width : 1280; nvh = info.height ? info.height : 720; }
        // Media Foundation scales the video to this size, also after a switch to another representation
        if (g_openSurfaceWidth > 0 && g_openSurfaceHeight > 0) { nvw = (DWORD)g_openSurfaceWidth; nvh = (DWORD)g_openSurfaceHeight; }
        // MF only creates the windowless swap chain once UpdateVideoStream has given it a NON-ZERO destination
        // rectangle. An invalid handle with a SUCCEEDED (typically S_FALSE) hr means "not ready yet", never "done".
        RECT dst = { 0, 0, (LONG)nvw, (LONG)nvh }; MFARGB border = { 0, 0, 0, 255 };
        auto handleUsable = [](HRESULT h, HANDLE v) { return SUCCEEDED(h) && v != nullptr && v != INVALID_HANDLE_VALUE; };
        auto hdlDl = std::chrono::steady_clock::now() + std::chrono::seconds(12);
        while (std::chrono::steady_clock::now() < hdlDl && !notify->error && !StopRequested())
        {
            LONGLONG pts; engine->OnVideoStreamTick(&pts);
            engineEx->UpdateVideoStream(nullptr, &dst, &border);
            hr = engineEx->GetVideoSwapchainHandle(&swHandle);
            if (handleUsable(hr, swHandle)) break;
            swHandle = nullptr;   // S_FALSE hands back a null/invalid handle; never publish one
            std::this_thread::sleep_for(std::chrono::milliseconds(60));
        }
        ok = handleUsable(hr, swHandle);
        if (!ok && !StopRequested()) LogLine("[cenc] no swap-chain handle within 12s, GetVideoSwapchainHandle hr=" + HrText(hr));
    }
    else if (!StopRequested())
    {
        LogLine(std::string("[cenc] playback did not start: ") +
                (notify->error ? "media engine error code=" + std::to_string(notify->errCode) + " hr=" + HrText(notify->errHr)
                               : std::string("no metadata within 45s")));
    }

    if (ok)
    {
        RECT dst = { 0, 0, (LONG)nvw, (LONG)nvh }; MFARGB border = { 0, 0, 0, 255 };
        engineEx->UpdateVideoStream(nullptr, &dst, &border);
        std::stringstream hs; hs << "0x" << std::hex << (uint64_t)(uintptr_t)swHandle;
        LogLine("[playready] first frame: swap-chain handle " + hs.str() + " " + std::to_string(nvw) + "x" + std::to_string(nvh));
        double startDurSec = engine->GetDuration();
        PublishSurface((uint64_t)(uintptr_t)swHandle, (int)nvw, (int)nvh,
                       std::isfinite(startDurSec) && startDurSec > 0.0 ? (int64_t)(startDurSec * 1000.0) : 0);
        // Until the player stops the session, or the session fails: an engine error after the first frame (a lost
        // device, an output protection failure), a rejected license renewal, or a segment the feeder could not get
        while (!StopRequested() && !g_sessionFailed.load(std::memory_order_acquire))
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(80));
            if (notify->error)
            {
                LogLine("[playready] media engine error code=" + std::to_string((int)notify->errCode) + " during playback");
                SurfaceSessionError(FAILED(notify->errHr) ? (HRESULT)notify->errHr : MF_E_UNEXPECTED);
                break;
            }
            LONGLONG pts; engine->OnVideoStreamTick(&pts);
            engineEx->UpdateVideoStream(nullptr, nullptr, nullptr);
            DWORD decodedWidth = 0, decodedHeight = 0;
            if (SUCCEEDED(engineEx->GetNativeVideoSize(&decodedWidth, &decodedHeight)))
            {
                g_desktopDecodedWidth.store((int32_t)decodedWidth, std::memory_order_release);
                g_desktopDecodedHeight.store((int32_t)decodedHeight, std::memory_order_release);
            }
            // The seek gate, re-evaluated against the CURRENT buffer every tick. If the target already lies in both
            // tracks' buffers the gate opens here with no download, so SetCurrentTime fires on this tick instead of
            // waiting for the feeder. The feeder opens the same gate for a target it had to fetch. Media that the startup
            // burst loaded whole has no feeder: nothing more will arrive, so the gate opens for every target, also one at
            // or past the end of a track (Start() repositions to the last keyframe before it, and the streams then end).
            {
                uint64_t pendingSeek = g_desktopSeekRequestSeq.load(std::memory_order_acquire);
                if (pendingSeek != g_desktopSeekBufferedSeq.load(std::memory_order_acquire) &&
                    pendingSeek != g_desktopSeekAppliedSeq.load(std::memory_order_acquire))
                {
                    int64_t targetMs = g_desktopSeekMs.load(std::memory_order_acquire);
                    bool videoReady = !streaming || source->m_streams[0]->CanSeekTo(targetMs, true);
                    bool audioReady = !streaming || source->m_streams.size() < 2 ||
                                      source->m_streams[1]->CanSeekTo(targetMs, false);
                    if (videoReady && audioReady)
                        g_desktopSeekBufferedSeq.store(pendingSeek, std::memory_order_release);
                }
            }
            ReconcileTransport(engine, engineEx, true);
            double durSec = engine->GetDuration();
            if (std::isfinite(durSec) && durSec > 0.0)
                g_desktopDurationMs.store((int64_t)(durSec * 1000.0), std::memory_order_release);
            g_desktopForwardBufferedMs.store(source->m_streams[0]->AheadDurationMs(), std::memory_order_release);
        }
    }

    // Stop and join the feeder BEFORE tearing the source down. Its streams hold a weak back-pointer to this source, so
    // an append (or an end-of-stream notification) racing with the releases below would touch freed memory. The RAII
    // joiner above remains the backstop for the early-return paths; here it becomes a no-op.
    feedStop.store(true, std::memory_order_release);
    if (feeder.joinable()) feeder.join();

    engine->Shutdown();
    ReleaseCdmSession();
    if (engineEx) engineEx->Release();
    if (prot) prot->Release();
    engine->Release();
    needKey->Release(); notify->Release();
    ext->Release();
    factory->Release();
    source = nullptr;
    pm = nullptr;
    if (g_emeCdm) { g_emeCdm->Release(); g_emeCdm = nullptr; }
    dxgiMgr->Release(); d3d->Release();
    return ok;
}

// ── Exports ────────────────────────────────────────────────────────────────────────────────────────────────────────
// CtmPlayReadyRunEx is blocking and runs on one managed MTA background thread. The control and snapshot exports are
// lock-free and safe to call from the UI thread.
extern "C" __declspec(dllexport) int __stdcall CtmPlayReadyRunEx(const wchar_t* baseDir,
                                                                 const CtmPlayReadyOpenDesc* desc,
                                                                 CtmLicenseCallback licenseCallback, void* licenseCtx)
{
    bool expected = false;
    if (!g_desktopRunning.compare_exchange_strong(expected, true)) return HRESULT_FROM_WIN32(ERROR_BUSY);

    // A session whose player was disposed before it got here does not start: its state would replace the state of the
    // player that is current
    uint64_t sessionId = desc && CTM_DESC_HAS(desc, sessionId) ? desc->sessionId : 0;
    if (sessionId != 0 && sessionId <= g_stopThroughSessionId.load(std::memory_order_acquire))
    {
        g_desktopRunning.store(false, std::memory_order_release);
        return S_FALSE;
    }

    g_shutdownRequested.store(false, std::memory_order_release);
    g_sessionFailed.store(false, std::memory_order_release);
    // The play/pause level is preserved: the managed side may request Play before this worker enters RunEx. One-shot
    // requests left by a previous session are acknowledged so they do not replay. Play is intentionally not acknowledged
    // here: the session loop must reach the requested level first.
    g_desktopSeekAppliedSeq.store(g_desktopSeekRequestSeq.load(std::memory_order_acquire), std::memory_order_release);
    g_desktopSeekBufferedSeq.store(g_desktopSeekRequestSeq.load(std::memory_order_acquire), std::memory_order_release);
    g_desktopSeekMode.store(0, std::memory_order_release);
    // Volume and rate are levels, like play/pause: the managed side sets them for this session, possibly before this worker
    // gets here, so the latest of each is applied to the new engine instead of being acknowledged unapplied.
    g_desktopVolumeAppliedSeq.store(0, std::memory_order_release);
    g_desktopRateAppliedSeq.store(0, std::memory_order_release);
    g_desktopPlayAppliedSeq.store(0, std::memory_order_release);
    g_desktopErrorHr.store(0);
    g_desktopHandle.store(0);
    g_desktopWidth.store(0); g_desktopHeight.store(0);
    g_desktopPositionMs.store(0); g_desktopDurationMs.store(0);
    g_desktopBytesDownloaded.store(0); g_desktopDownloadElapsedMs.store(0); g_desktopForwardBufferedMs.store(0);
    g_desktopActiveVideoRepresentation.store(desc && CTM_DESC_HAS(desc, videoRepresentation) ? desc->videoRepresentation : -1);
    g_desktopDecodedWidth.store(0); g_desktopDecodedHeight.store(0);
    // A switch that the previous session did not get to is not for this one
    g_videoSwitchAppliedSeq.store(g_videoSwitchRequestSeq.load(std::memory_order_acquire), std::memory_order_release);
    g_desktopState.store(1, std::memory_order_release);
    // Published after the reset above: a snapshot with this id never shows the previous session's values
    g_activeSessionId.store(sessionId, std::memory_order_release);

    if (!desc || desc->mode != 0)
    {
        LogLine("[playready] invalid open descriptor (null or unsupported mode)");
        g_desktopErrorHr.store(E_INVALIDARG); g_desktopState.store(5); g_desktopRunning.store(false);
        return E_INVALIDARG;
    }

    // Deep-copy the descriptor into the active-open globals (the caller's pointers may not outlive this call).
    g_openInitUrl.clear(); g_openSegBase.clear(); g_openSegPrefix.clear(); g_openSegSuffix.clear();
    g_openHeaders.clear(); g_openLicenseUrl.clear(); g_openPssh.clear(); g_kidHex.clear();
    g_openAudioInitUrl.clear(); g_openAudioSegBase.clear(); g_openAudioSegPrefix.clear(); g_openAudioSegSuffix.clear();
    g_openStartNumber = 1; g_openSegCount = 6; g_openSegStride = 1;
    g_openPersistentLicense = false;
    g_openDurationMs = 0;
    g_openSurfaceWidth = g_openSurfaceHeight = 0;
    if (CTM_DESC_HAS(desc, surfaceHeight))
    {
        g_openSurfaceWidth = desc->surfaceWidth;
        g_openSurfaceHeight = desc->surfaceHeight;
    }
    if (CTM_DESC_HAS(desc, durationMs) && desc->durationMs > 0) g_openDurationMs = desc->durationMs;
    if (desc->initUrl)          g_openInitUrl     = desc->initUrl;
    if (desc->segmentBaseUrl)   g_openSegBase     = desc->segmentBaseUrl;
    if (desc->segmentPrefix)    g_openSegPrefix   = desc->segmentPrefix;
    if (desc->segmentSuffix)    g_openSegSuffix   = desc->segmentSuffix;
    if (desc->startNumber >= 0) g_openStartNumber = desc->startNumber;   // DASH $Number$ may start at 0
    if (desc->segmentCount > 0) g_openSegCount    = desc->segmentCount;
    // ABI-appended fields: each read only when the caller's struct is large enough to carry it.
    if (CTM_DESC_HAS(desc, segmentStride) && desc->segmentStride > 0) g_openSegStride = desc->segmentStride;
    if (desc->httpHeaders)      g_openHeaders     = desc->httpHeaders;
    if (desc->licenseServerUrl) g_openLicenseUrl  = desc->licenseServerUrl;
    if (desc->pssh && desc->psshLen > 0) g_openPssh.assign(desc->pssh, desc->pssh + desc->psshLen);
    if (CTM_DESC_HAS(desc, audioSegmentSuffix))
    {
        if (desc->audioInitUrl)        g_openAudioInitUrl   = desc->audioInitUrl;
        if (desc->audioSegmentBaseUrl) g_openAudioSegBase   = desc->audioSegmentBaseUrl;
        if (desc->audioSegmentPrefix)  g_openAudioSegPrefix = desc->audioSegmentPrefix;
        if (desc->audioSegmentSuffix)  g_openAudioSegSuffix = desc->audioSegmentSuffix;
    }
    if (CTM_DESC_HAS(desc, persistentLicense)) g_openPersistentLicense = desc->persistentLicense != 0;
    g_licenseCallback = licenseCallback;
    g_licenseCtx = licenseCtx;
    g_isLicenseRelayOpen.store(true);

    std::wstring root = (baseDir && *baseDir) ? baseDir : DefaultDir();
    CreateDirectoryW(root.c_str(), nullptr);

    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    bool uninit = SUCCEEDED(hr);
    if (FAILED(hr) && hr != RPC_E_CHANGED_MODE)
    {
        LogLine("[playready] CoInitializeEx failed hr=" + HrText(hr));
        g_desktopErrorHr.store(hr); g_desktopState.store(5); g_desktopRunning.store(false);
        return hr;
    }
    hr = MFStartup(MF_VERSION, MFSTARTUP_FULL);
    if (FAILED(hr))
    {
        LogLine("[playready] MFStartup failed hr=" + HrText(hr));
        g_desktopErrorHr.store(hr); g_desktopState.store(5); g_desktopRunning.store(false);
        if (uninit) CoUninitialize();
        return hr;
    }

    // The CDM keeps its PlayReady state under the caller's data directory.
    std::wstring storePath = root + L"\\PRStore";
    CreateDirectoryW(storePath.c_str(), nullptr);
    bool ok = false;
    // An exception must not leave this export: its caller is managed code, and the app would end
    try { ok = RunCustomSourceAttempt(storePath); }
    catch (winrt::hresult_error const& e) { LogLine("[playready] failed hr=" + HrText(e.code().value)); SurfaceSessionError(e.code().value); }
    catch (std::exception const& e) { LogLine(std::string("[playready] failed: ") + e.what()); SurfaceSessionError(E_OUTOFMEMORY); }

    // The managed callback must not be invoked after this call returns (the managed context is freed then): no license
    // request starts from here on, and the ones in flight are waited for. The player cancels its request when it stops
    // the session, so this wait is short unless the session ended on its own during a slow license request.
    g_isLicenseRelayOpen.store(false);
    if (g_licenseRequestsInFlight.load() > 0)
    {
        LogLine("[cdm] waiting for the license request in flight");
        while (g_licenseRequestsInFlight.load() > 0) std::this_thread::sleep_for(std::chrono::milliseconds(20));
    }
    g_licenseCallback = nullptr; g_licenseCtx = nullptr;

    MFShutdown();
    if (uninit) CoUninitialize();
    // A session that failed, or that could not start without being asked to stop, ends in error; a stopped one in Stopped.
    // A failure is stored again: a state stored while the failure was being reported on another thread can have replaced it.
    if (g_sessionFailed.load(std::memory_order_acquire)) g_desktopState.store(5, std::memory_order_release);
    else if (!ok && !StopRequested()) SurfaceSessionError(FAILED(g_desktopErrorHr.load()) ? (HRESULT)g_desktopErrorHr.load() : E_FAIL);
    else g_desktopState.store(4, std::memory_order_release);
    // A session stopped before its playback started did not fail
    const bool wasStopped = !g_sessionFailed.load(std::memory_order_acquire) && StopRequested();
    g_desktopRunning.store(false, std::memory_order_release);
    if (ok || wasStopped)
    {
        LogLine("[playready] stopped");
        return S_OK;
    }
    HRESULT failure = (HRESULT)g_desktopErrorHr.load(std::memory_order_acquire);
    LogLine("[playready] session failed hr=" + HrText(FAILED(failure) ? failure : E_FAIL));
    return FAILED(failure) ? failure : E_FAIL;
}

extern "C" __declspec(dllexport) int __stdcall CtmPlayReadyGetSnapshot(CtmPlayReadySnapshot* value)
{
    if (!value) return E_POINTER;
    // Read first: ReconcileTransport publishes it after the state and position of the seek (see there)
    value->seekAppliedSeq = g_desktopSeekAppliedSeq.load(std::memory_order_acquire);
    value->state = g_desktopState.load(std::memory_order_acquire);
    value->errorHr = g_desktopErrorHr.load(std::memory_order_acquire);
    value->handle = g_desktopHandle.load(std::memory_order_acquire);
    value->width = g_desktopWidth.load(std::memory_order_acquire);
    value->height = g_desktopHeight.load(std::memory_order_acquire);
    value->positionMs = g_desktopPositionMs.load(std::memory_order_acquire);
    value->durationMs = g_desktopDurationMs.load(std::memory_order_acquire);
    value->playAppliedSeq = g_desktopPlayAppliedSeq.load(std::memory_order_acquire);
    value->volumeAppliedSeq = g_desktopVolumeAppliedSeq.load(std::memory_order_acquire);
    value->rateAppliedSeq = g_desktopRateAppliedSeq.load(std::memory_order_acquire);
    return S_OK;
}

static uint64_t NextTransportSeq(std::atomic<uint64_t>& seq)
{
    return seq.fetch_add(1, std::memory_order_acq_rel) + 1;
}

// Adaptive bitrate: the snapshot plus download telemetry, and the representation switch request.
extern "C" __declspec(dllexport) int __stdcall CtmPlayReadyGetSnapshotV2(CtmPlayReadySnapshotV2* value, uint32_t size)
{
    if (!value || size < sizeof(uint32_t)) return E_POINTER;
    value->structSize = size;
    if (CTM_SNAPSHOT_HAS(value, size, legacy)) CtmPlayReadyGetSnapshot(&value->legacy);
    if (CTM_SNAPSHOT_HAS(value, size, bytesDownloaded))
        value->bytesDownloaded = g_desktopBytesDownloaded.load(std::memory_order_acquire);
    if (CTM_SNAPSHOT_HAS(value, size, forwardBufferedMs))
        value->forwardBufferedMs = g_desktopForwardBufferedMs.load(std::memory_order_acquire);
    if (CTM_SNAPSHOT_HAS(value, size, activeVideoRepresentation))
        value->activeVideoRepresentation = g_desktopActiveVideoRepresentation.load(std::memory_order_acquire);
    if (CTM_SNAPSHOT_HAS(value, size, representationAppliedSeq))
        value->representationAppliedSeq = g_videoSwitchAppliedSeq.load(std::memory_order_acquire);
    if (CTM_SNAPSHOT_HAS(value, size, downloadElapsedMs))
        value->downloadElapsedMs = g_desktopDownloadElapsedMs.load(std::memory_order_acquire);
    if (CTM_SNAPSHOT_HAS(value, size, decodedHeight))
    {
        value->decodedWidth = g_desktopDecodedWidth.load(std::memory_order_acquire);
        value->decodedHeight = g_desktopDecodedHeight.load(std::memory_order_acquire);
    }
    return S_OK;
}

// Asks for another representation of the video, with the same segments and key. `keepsBuffer` plays what is buffered first
// (the connection became too slow); otherwise the new representation replaces it from a few seconds ahead. The returned
// sequence appears in representationAppliedSeq when the switch was made or refused: activeVideoRepresentation tells which.
extern "C" __declspec(dllexport) uint64_t __stdcall CtmPlayReadySelectVideoRepresentation(
    int32_t index, const wchar_t* initUrl, const wchar_t* segmentBaseUrl,
    const wchar_t* segmentPrefix, const wchar_t* segmentSuffix, int32_t keepsBuffer)
{
    if (index < 0 || !initUrl || !*initUrl || !segmentBaseUrl || !segmentPrefix || !segmentSuffix) return 0;
    {
        std::lock_guard<std::mutex> lock(g_videoSwitchMx);
        g_videoSwitch.index = index;
        g_videoSwitch.initUrl = initUrl;
        g_videoSwitch.segmentBaseUrl = segmentBaseUrl;
        g_videoSwitch.segmentPrefix = segmentPrefix;
        g_videoSwitch.segmentSuffix = segmentSuffix;
        g_videoSwitch.keepsBuffer = keepsBuffer != 0;
        g_videoSwitchKeepsBuffer.store(keepsBuffer != 0, std::memory_order_release);
    }
    return NextTransportSeq(g_videoSwitchRequestSeq);
}

// Independent sequence-numbered transport slots. The returned sequence appears in CtmPlayReadySnapshot only after the
// session thread has applied (or, for play/pause, actually reached) the requested state.
extern "C" __declspec(dllexport) uint64_t __stdcall CtmPlayReadyPlay()
{
    g_desktopDesiredPlay.store(1, std::memory_order_release);
    return NextTransportSeq(g_desktopPlayRequestSeq);
}
extern "C" __declspec(dllexport) uint64_t __stdcall CtmPlayReadyPause()
{
    g_desktopDesiredPlay.store(0, std::memory_order_release);
    return NextTransportSeq(g_desktopPlayRequestSeq);
}
// Stops whichever session runs. The managed player stops its own session with CtmPlayReadyStopSession; this export stays
// for callers built against the earlier exports.
extern "C" __declspec(dllexport) void __stdcall CtmPlayReadyStop()
{
    g_desktopDesiredPlay.store(0, std::memory_order_release);
    g_shutdownRequested.store(true, std::memory_order_release);
}
// Stops the session `sessionId` and every older one, whether it is running, still opening, or not started yet. A newer
// session is left alone. The play level is not touched: it belongs to the newest player.
extern "C" __declspec(dllexport) void __stdcall CtmPlayReadyStopSession(uint64_t sessionId)
{
    uint64_t current = g_stopThroughSessionId.load(std::memory_order_acquire);
    while (sessionId > current &&
           !g_stopThroughSessionId.compare_exchange_weak(current, sessionId, std::memory_order_acq_rel)) { }
}
// The session the snapshot belongs to (0 before the first session that has an id).
extern "C" __declspec(dllexport) uint64_t __stdcall CtmPlayReadyGetSessionId()
{
    return g_activeSessionId.load(std::memory_order_acquire);
}
// mode: 0 = exact (frame-accurate; the commit of a scrub, or a direct jump), 1 = approximate (nearest keyframe; what a
// scrub/preview wants, with no preroll decode). ONE latest-wins slot either way: seeks are never queued, because MF
// applies queued seeks FIFO and a dragging thumb would leave the pipeline chasing positions the user has already left.
extern "C" __declspec(dllexport) uint64_t __stdcall CtmPlayReadySeekEx(int64_t positionMs, int32_t mode)
{
    g_desktopSeekMs.store(positionMs < 0 ? 0 : positionMs, std::memory_order_release);
    g_desktopSeekMode.store(mode != 0 ? 1 : 0, std::memory_order_release);
    return NextTransportSeq(g_desktopSeekRequestSeq);
}
extern "C" __declspec(dllexport) uint64_t __stdcall CtmPlayReadySetVolume(double volume)
{
    if (volume < 0.0) volume = 0.0; else if (volume > 1.0) volume = 1.0;
    g_desktopVolMilli.store((int64_t)(volume * 1000000.0), std::memory_order_release);
    return NextTransportSeq(g_desktopVolumeRequestSeq);
}
extern "C" __declspec(dllexport) uint64_t __stdcall CtmPlayReadySetRate(double rate)
{
    if (!std::isfinite(rate) || rate <= 0.0) rate = 1.0;
    g_desktopRateMilli.store((int64_t)(rate * 1000000.0), std::memory_order_release);
    return NextTransportSeq(g_desktopRateRequestSeq);
}
