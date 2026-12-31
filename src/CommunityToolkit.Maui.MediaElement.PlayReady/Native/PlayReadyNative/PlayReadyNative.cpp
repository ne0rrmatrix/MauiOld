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
#include <cstddef>      // offsetof: the per-field ABI guard (CTM_SNAPSHOT_HAS)
#include <cmath>
#include <cstdio>
#include <atomic>
#include <mutex>
#include <optional>
#include <new>          // placement-new for the never-destroyed session HttpClient
#include <functional>   // the feeder's cancel predicate (a seek or shutdown must not wait out an in-flight segment GET)
#include <algorithm>
#include <array>
#include <map>
#include <memory>
#include <set>
#include <vector>

#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Media.Protection.h>
#include <winrt/Windows.Storage.Streams.h>
#include <winrt/Windows.Web.Http.h>
#include <winrt/Windows.Web.Http.Headers.h>

#include "SegmentTimeline.h"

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
    int state;          // 0 idle, 1 loading, 2 playing, 3 paused, 4 stopped, 5 error, 6 ended, 7 waiting for media to arrive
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
    uint32_t renderedFrames; // since the start or the last seek: the position also moves on when only the sound plays
    int32_t wasSwitchLost;   // 1 when the last representation switch was not made because of the connection: it can be asked for again
    int32_t isBehindWindow;  // 1 when a broadcast has deleted what comes next: only a seek brings more media
};

#define CTM_SNAPSHOT_HAS(value, size, field) \
    ((size) >= (uint32_t)(offsetof(CtmPlayReadySnapshotV2, field) + sizeof((value)->field)))

// A pending video representation switch (CtmPlayReadySelectVideoRepresentation); the feeder applies it.
struct CtmVideoSwitchRequest
{
    int32_t index = -1;
    SegmentTimeline segments;
    bool keepsBuffer = false;
};

// What a broadcast offers now (CtmPlayReadyUpdateSegments); the feeder applies it.
struct CtmSegmentUpdate
{
    int videoRepresentation = -1;
    SegmentTimeline video, audio;
    bool isEnded = false;
};

// ── Open ABI ───────────────────────────────────────────────────────────────────────────────────────────────────────
// The managed side hands native a SOURCE DESCRIPTOR (the URL of the DASH init segment and of every media segment, for video
// and, optionally, audio) plus a LICENSE CALLBACK. When the CDM produces a license challenge, native invokes the callback
// with the challenge bytes and gives the returned license to the CDM session. Native never holds a token or a header.
//
// Native calls the callback to receive the license for a challenge; managed calls `deliver` to hand the bytes back
// (native owns the destination buffer, so there is no cross-allocator free).
typedef void    (__stdcall *CtmLicenseDeliver)(void* deliverCtx, const uint8_t* license, int32_t licenseLen);
// Called on a CDM/MF thread. Returns 0 (S_OK) when `deliver` was called with a license, 1 (kLicenseRefusedByServer) when the
// server answered with a refusal, 2 (kLicenseServerNotReached) when it could not be reached or was too busy, and negative on
// another failure. `keyIdHex` may be null.
typedef int32_t (__stdcall *CtmLicenseCallback)(void* ctx, const uint8_t* challenge, int32_t challengeLen,
                                               const wchar_t* keyIdHex, CtmLicenseDeliver deliver, void* deliverCtx);

// The managed side and this DLL ship together, so a descriptor of any other size is refused.
struct CtmPlayReadyOpenDesc
{
    uint32_t       structSize;      // sizeof(CtmPlayReadyOpenDesc) as the caller knows it
    int32_t        mode;            // must be 0 (protected CENC source); other values are rejected
    CtmPlayReadyTrack video;
    CtmPlayReadyTrack audio;        // no periods => video only
    const wchar_t* httpHeaders;     // optional "Name: Value\n" lines applied to segment fetches (null => none)
    const wchar_t* licenseServerUrl;// license server; only used as LA_URL when neither the media nor the manifest has a PlayReady header
    // The CDM session type that is tried first (the other one follows when the server issues a license of the other type).
    // 0 = MF_MEDIAKEYSESSION_TYPE_TEMPORARY, 1 = MF_MEDIAKEYSESSION_TYPE_PERSISTENT_LICENSE.
    int32_t        persistentLicense;
    int64_t        durationMs;      // the presentation duration from the manifest (0 => where the last video segment ends)
    // Which of the caller's video representations opens, and the size of the surface: the size of the best representation,
    // because the surface keeps its size when the video switches (0 => the size of the one that opens).
    int32_t        videoRepresentation;
    int32_t        surfaceWidth;
    int32_t        surfaceHeight;
    int32_t        isLive;          // 1 for a broadcast: more segments follow, with CtmPlayReadyUpdateSegments
    int64_t        startMs;         // where the media starts to play
};

// Diagnostics go to OutputDebugString and stderr only; the library writes no files.
static void LogLine(const std::string& s)
{
    OutputDebugStringA((s + "\n").c_str());
    std::fputs((s + "\n").c_str(), stderr);
}

// The time that the PC was awake: a PC that slept has not waited for the network, which needs a moment to come back afterwards
static uint64_t AwakeMs()
{
    ULONGLONG time = 0;
    QueryUnbiasedInterruptTime(&time);
    return time / 10'000;
}

// The position of media that starts later than at 0, such as a broadcast. The media engine reports 0 until it has started, which can be after its
// picture is shown.
class StartedPosition
{
public:
    explicit StartedPosition(int64_t startMs) : m_startMs(startMs) {}

    int64_t GetPositionMs(int64_t engineMs, bool hasAppliedSeek)
    {
        m_hasStarted = m_hasStarted || hasAppliedSeek || engineMs > 0;
        return m_hasStarted ? engineMs : m_startMs;
    }

private:
    int64_t m_startMs;
    bool m_hasStarted = false;
};

// Tells when the picture has stood still for too long although it should move
class PictureStall
{
public:
    explicit PictureStall(uint64_t nowMs) : m_lastProgressMs(nowMs), m_lastCheckMs(nowMs) {}

    // Call it on every tick of the session, with the time of AwakeMs
    bool HasStalled(uint64_t nowMs, bool shouldMove, uint32_t renderedFrames)
    {
        constexpr uint64_t kTimeoutMs = 15'000;
        // Ticks are 80 ms apart. In Modern Standby the app stands still although Windows can count the PC as awake
        constexpr uint64_t kLongestTickMs = 5'000;
        const bool wasSuspended = nowMs - m_lastCheckMs > kLongestTickMs;
        m_lastCheckMs = nowMs;
        if (!shouldMove || wasSuspended || renderedFrames != m_renderedFrames) m_lastProgressMs = nowMs;
        m_renderedFrames = renderedFrames;
        return nowMs - m_lastProgressMs > kTimeoutMs;
    }

private:
    uint64_t m_lastProgressMs;
    uint64_t m_lastCheckMs;
    uint32_t m_renderedFrames = 0;
};

static std::string HrText(HRESULT hr)
{
    std::stringstream ss;
    ss << "0x" << std::hex << std::setw(8) << std::setfill('0') << (uint32_t)hr;
    return ss.str();
}

// ── The playback session ───────────────────────────────────────────────────────────────────────────────────────────
// A key ID in the byte order of a Windows GUID, in which the CDM reports it. The media has the same ID in big-endian order.
using KeyId = std::array<uint8_t, 16>;

struct PlaybackSession;

// The license request for one key, and the CDM session that it was made in. The session keeps the keys of its license usable, so
// all of them live until the end of the playback session.
struct LicenseRequest
{
    // Windows can still call back about the license after the playback session has ended
    const std::shared_ptr<PlaybackSession> playbackSession;
    explicit LicenseRequest(std::shared_ptr<PlaybackSession> owner) : playbackSession(std::move(owner)) {}

    KeyId keyId{};
    bool isPersistent = false;
    winrt::com_ptr<IMFContentDecryptionModuleSession> session;   // under m_licenseMx of the playback session
    std::atomic<HRESULT> error{ S_OK };
    // Set while the other session type can still be tried: a type error then sets isTypeRejected instead of failing the request
    std::atomic<bool> canTryOtherType{ false };
    std::atomic<bool> isTypeRejected{ false };
    // Set while the display does not have the protection that the license requires
    std::atomic<bool> isOutputRestricted{ false };
    // Whether EnsureKey still waits for the outcome. An error that comes later is reported right away.
    std::atomic<bool> isAwaited{ true };
};

// Defined with the functions that use them
namespace cenc { struct InitInfo; struct Sample; }
struct FetchedTrack;
enum class FetchResult;

// One opened media: what the player asks for, what it reads back, and everything that its threads share. The player owns it through
// the handle of CtmPlayReadyCreateSession. The objects that Windows calls back own it too, because Windows can release them late.
// It runs once, and several sessions can run at the same time: what they share is locked (see BorrowKeptCdm and DataStoreTurn).
struct PlaybackSession : std::enable_shared_from_this<PlaybackSession>
{
    // ── Read by the player ──
    std::atomic<int>      m_state{0};       // see CtmPlayReadySnapshot; 0 until Run has started
    std::atomic<int>      m_errorHr{0};
    std::atomic<uint64_t> m_publishedSurface{0};
    std::atomic<int>      m_width{0}, m_height{0};
    std::atomic<int64_t>  m_positionMs{0}, m_durationMs{0};
    std::atomic<uint64_t> m_bytesDownloaded{0};
    std::atomic<uint64_t> m_downloadElapsedMs{0};
    std::atomic<int64_t>  m_forwardBufferedMs{0};
    std::atomic<int32_t>  m_activeVideoRepresentation{-1};
    std::atomic<int32_t>  m_decodedWidth{0}, m_decodedHeight{0};
    std::atomic<uint32_t> m_renderedFrames{0};

    // ── Transport requests of the player ──
    // They are separate slots so one never overwrites another (a Play must not clobber a Seek issued in the
    // same tick). Play/pause is a LEVEL the session loop reconciles against the engine's real paused state; seek, volume
    // and rate are latest-wins slots, each with a request sequence that the loop acknowledges once applied.
    std::atomic<int>      m_desiredPlay{1};   // 1 = playing, 0 = paused (managed writes; loop reconciles)
    std::atomic<int64_t>  m_seekMs{0};
    // 0 = exact (SetCurrentTime), 1 = approximate (SetCurrentTimeEx + MF_MEDIA_ENGINE_SEEK_MODE_APPROXIMATE). There is
    // ONE seek slot (latest-wins) because MF queues seeks FIFO and a UI can issue them far faster than the pipeline.
    std::atomic<int32_t>  m_seekMode{0};
    std::atomic<int64_t>  m_volMilli{1000000};
    std::atomic<int64_t>  m_rateMilli{1000000};
    // The app's window that shows the video, as an HWND; 0 until the app gives it
    std::atomic<uint64_t> m_videoWindow{0};
    std::atomic<uint64_t> m_playRequestSeq{0}, m_playAppliedSeq{0};
    std::atomic<uint64_t> m_seekRequestSeq{0}, m_seekAppliedSeq{0};
    // A seek may target a segment the bounded feeder has not downloaded yet. The session loop does not call
    // SetCurrentTime until the target video/audio segment is buffered; otherwise the source could only choose the last
    // buffered keyframe and playback would spend a long time catching up to the requested position.
    std::atomic<uint64_t> m_seekBufferedSeq{0};
    std::atomic<uint64_t> m_volumeRequestSeq{0}, m_volumeAppliedSeq{0};
    std::atomic<uint64_t> m_rateRequestSeq{0}, m_rateAppliedSeq{0};

    std::mutex            m_videoSwitchMx;
    CtmVideoSwitchRequest m_videoSwitch;
    std::atomic<uint64_t> m_videoSwitchRequestSeq{0}, m_videoSwitchAppliedSeq{0};
    std::atomic<bool>     m_videoSwitchKeepsBuffer{false};   // of the newest request
    std::atomic<bool>     m_wasVideoSwitchLost{false};

    std::mutex            m_segmentUpdateMx;
    CtmSegmentUpdate      m_segmentUpdate;
    std::atomic<uint64_t> m_segmentUpdateSeq{0};
    std::atomic<bool>     m_isBehindWindow{false};

    // The player can stop its session before it runs: Run then does nothing
    std::atomic<bool>     m_isStopRequested{false};

    // ── The open descriptor (deep-copied by Run) and the managed license callback ──
    std::wstring       m_openHeaders, m_openLicenseUrl;
    SegmentTimeline    m_openVideoSegments, m_openAudioSegments;   // no audio segments => video only
    bool               m_openPersistentLicense = false;
    bool               m_isLive = false;
    int64_t            m_openDurationMs = 0, m_openStartMs = 0;
    StartedPosition    m_startedPosition{0};   // session thread only
    int                m_openSurfaceWidth = 0, m_openSurfaceHeight = 0;
    CtmLicenseCallback m_licenseCallback = nullptr;
    void*              m_licenseCtx = nullptr;

    // ── What the threads of the session share ──
    // Once a session has failed, nothing it does later may report it as playing again: the transport loop, the surface and
    // the ENDED event all leave state 5 alone.
    std::atomic<bool>     m_isFailed{false};
    // Since when the viewer has waited for media that does not arrive, in the time of AwakeMs; 0 while the media plays or is paused
    std::atomic<uint64_t> m_waitingSinceMs{0};
    // The surface that the session published. This process owns the handle that Windows gave it.
    HANDLE                m_surfaceHandle = nullptr;

    // The license callback runs on a Media Foundation thread while the session thread can release the CDM sessions: they and the
    // keys are only touched under this lock
    std::mutex m_licenseMx;
    std::vector<std::shared_ptr<LicenseRequest>> m_licenseRequests;
    std::set<KeyId> m_usableKeys;
    std::map<KeyId, HRESULT> m_refusedKeys;

    // Set when a license was refused for a reason that hardware DRM can solve. A license server does not say in a standard way that it
    // wants hardware DRM, so every refusal counts.
    std::atomic<bool> m_canHardwareDrmHelp{false};
    std::atomic<bool> m_wasLicenseServerAsked{false};

    // The license callback calls into the managed player, whose callback context is freed once CtmPlayReadyRunEx returns,
    // and its HTTP request can outlast the playback. Run closes the session to license requests and waits for
    // those in flight before it returns, so a license cannot reach a freed context.
    std::atomic<bool> m_isLicenseRelayOpen{false};
    std::atomic<int>  m_licenseRequestsInFlight{0};

    IMFContentDecryptionModule* m_cdm = nullptr;   // the CDM shared by the protection manager + the media engine
    std::wstring m_cdmStorePath;

    PlaybackSession() = default;
    PlaybackSession(const PlaybackSession&) = delete;
    PlaybackSession& operator=(const PlaybackSession&) = delete;
    // The player of a session that failed by itself can still be about to show the surface, so that session leaves it open
    ~PlaybackSession() { CloseSurfaceHandle(); }

    // Plays the media of the descriptor until the player stops the session or it fails
    HRESULT Run(const wchar_t* baseDir, const CtmPlayReadyOpenDesc& desc, CtmLicenseCallback licenseCallback, void* licenseCtx);
    bool RunCustomSourceAttempt(const std::wstring& dataFolder);

    bool StopRequested() const;
    void SurfaceSessionError(HRESULT hr);
    void StoreSessionState(int state);
    void CloseSurfaceHandle();
    void PublishSurface(uint64_t handle, int w, int h, int64_t durationMs);
    void ReconcileTransport(IMFMediaEngine* engine, IMFMediaEngineEx* engineEx, bool isWaiting);

    bool IsKeyUsable(const KeyId& keyId);
    winrt::com_ptr<IMFContentDecryptionModuleSession> SessionOf(const LicenseRequest& request);
    std::string ReadKeyStatuses(LicenseRequest& request, bool* isOnlyForOtherKeys = nullptr);
    void FailLicenseRequest(LicenseRequest& request, HRESULT hr);
    void HandleCdmKeyMessage(LicenseRequest& request, const BYTE* msg, DWORD cb);
    std::shared_ptr<LicenseRequest> RequestLicense(MF_MEDIAKEYSESSION_TYPE sessionType, bool canTryOtherType, const KeyId& keyId,
                                                   const std::vector<uint8_t>& initData, std::chrono::seconds timeout);
    void ForgetLicenseRequest(const std::shared_ptr<LicenseRequest>& request);
    HRESULT EnsureKey(const cenc::InitInfo& format, bool isRequired);
    void ReleaseLicenseSessions();
    void ReleaseCdm(bool canBeUsedAgain);
    void ReleaseCdm();
    void WaitForClosingSessions() const;

    std::vector<uint8_t> HttpGetBytes(const std::wstring& url, int& status, const std::wstring& extraHeaders,
                                      bool mediaSegment, const std::function<bool()>& cancel);
    FetchResult FetchFormat(FetchedTrack& track, int period, const std::function<bool()>& cancel);
    FetchResult FindEncryptedFormat(FetchedTrack& track, const std::function<bool()>& cancel);
    FetchResult FetchSegment(FetchedTrack& track, int segment, const std::function<bool()>& cancel, std::vector<cenc::Sample>& samples);
    FetchResult EnsureKeysOf(FetchedTrack& track, const std::vector<cenc::Sample>& samples, bool areRequired = true);
};

bool PlaybackSession::StopRequested() const
{
    return m_isStopRequested.load(std::memory_order_acquire);
}

void PlaybackSession::SurfaceSessionError(HRESULT hr)
{
    m_errorHr.store((int)hr, std::memory_order_release);
    m_isFailed.store(true, std::memory_order_release);
    m_state.store(5, std::memory_order_release);   // 5 = error
}

void PlaybackSession::StoreSessionState(int state)
{
    if (!m_isFailed.load(std::memory_order_acquire)) m_state.store(state, std::memory_order_release);
}

void PlaybackSession::CloseSurfaceHandle()
{
    m_publishedSurface.store(0, std::memory_order_release);
    if (m_surfaceHandle) CloseHandle(m_surfaceHandle);
    m_surfaceHandle = nullptr;
}

// Publishes the swap-chain surface: the managed side starts showing it as soon as the handle is non-zero, and reports the
// media as opened, so the duration is published first.
void PlaybackSession::PublishSurface(uint64_t handle, int w, int h, int64_t durationMs)
{
    m_durationMs.store(durationMs, std::memory_order_release);
    m_publishedSurface.store(handle, std::memory_order_release);
    m_width.store(w, std::memory_order_release);
    m_height.store(h, std::memory_order_release);
    StoreSessionState(m_desiredPlay.load(std::memory_order_acquire) != 0 ? 2 : 3);
}

// Media engine events: playing/paused/ended/error.
struct MediaEngineNotify : public IMFMediaEngineNotify
{
    std::atomic<long> rc{1};
    std::atomic<bool> metadata{false}, canplay{false}, playing{false}, error{false};
    std::atomic<int> errCode{0}, errHr{0};
    const std::shared_ptr<PlaybackSession> session;
    explicit MediaEngineNotify(std::shared_ptr<PlaybackSession> playbackSession) : session(std::move(playbackSession)) {}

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
                session->StoreSessionState(6);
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
//
// `isWaiting` holds the engine paused until the media that it needs has arrived. Without that, its clock runs on without a picture
// when only the video is missing, and skips what arrives late.
void PlaybackSession::ReconcileTransport(IMFMediaEngine* engine, IMFMediaEngineEx* engineEx, bool isWaiting)
{
    uint64_t seekSeq = m_seekRequestSeq.load(std::memory_order_acquire);
    bool hasAppliedSeek = false;
    if (seekSeq != m_seekAppliedSeq.load(std::memory_order_acquire) &&
        m_seekBufferedSeq.load(std::memory_order_acquire) == seekSeq)
    {
        int64_t seekMs = m_seekMs.load(std::memory_order_acquire);
        // Scrub/preview seeks ask for APPROXIMATE: the engine lands on the nearest keyframe instead of decoding a
        // preroll to the exact frame. The commit seek is exact. The surface is never blanked here: in windowless
        // swap-chain mode UpdateVideoStream(nullptr,nullptr,nullptr) on the session tick repaints the latest frame, so
        // the old picture holds until the new one decodes.
        const bool approximate = m_seekMode.load(std::memory_order_acquire) != 0;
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
    uint64_t playSeq = m_playRequestSeq.load(std::memory_order_acquire);
    bool wantsPlay = m_desiredPlay.load(std::memory_order_acquire) != 0;
    double durSec = engine->GetDuration();
    // A broadcast has no duration, also when it has ended
    const bool hasDuration = std::isfinite(durSec) && durSec > 0.0;
    bool atEnd = hasDuration ? nowSec >= durSec - 0.05 : engine->IsEnded() != FALSE;
    if (wantsPlay)
    {
        if (!atEnd && !isWaiting && engine->IsPaused())
        {
            HRESULT hr = engine->Play();
            if (FAILED(hr)) LogLine("[transport] Play failed hr=" + HrText(hr));
        }
    }
    if (!wantsPlay || isWaiting)
    {
        if (!engine->IsPaused())
        {
            HRESULT hr = engine->Pause();
            if (FAILED(hr)) LogLine("[transport] Pause failed hr=" + HrText(hr));
        }
    }
    bool paused = engine->IsPaused();
    if ((wantsPlay && !paused) || (!wantsPlay && paused))
        m_playAppliedSeq.store(playSeq, std::memory_order_release);
    // After the play level: an engine that opened playing silently, for an app that wants it paused, is paused before
    // the app's volume is applied, so it is never heard
    uint64_t volumeSeq = m_volumeRequestSeq.load(std::memory_order_acquire);
    if (volumeSeq != m_volumeAppliedSeq.load(std::memory_order_acquire))
    {
        int64_t volMilli = m_volMilli.load(std::memory_order_acquire);
        HRESULT hr = engine->SetVolume((double)volMilli / 1000000.0);
        if (FAILED(hr)) LogLine("[transport] SetVolume failed hr=" + HrText(hr));
        else m_volumeAppliedSeq.store(volumeSeq, std::memory_order_release);
    }
    uint64_t rateSeq = m_rateRequestSeq.load(std::memory_order_acquire);
    if (rateSeq != m_rateAppliedSeq.load(std::memory_order_acquire))
    {
        const double rate = (double)m_rateMilli.load(std::memory_order_acquire) / 1000000.0;
        // The engine goes back to its default rate whenever it plays on after a seek or a pause
        HRESULT hr = engine->SetDefaultPlaybackRate(rate);
        if (SUCCEEDED(hr)) hr = engine->SetPlaybackRate(rate);
        if (FAILED(hr)) LogLine("[transport] SetPlaybackRate failed hr=" + HrText(hr));
        else m_rateAppliedSeq.store(rateSeq, std::memory_order_release);
    }
    // 6 = ended: play intent is standing but the clock sits at the end of the presentation. Storing plain paused (3)
    // here would overwrite the ENDED event's state every tick and hide the end from the managed side. The atEnd check
    // also covers a missed ENDED event. A seek to the end while PAUSED keeps reading as paused (no play intent).
    StoreSessionState(wantsPlay && atEnd ? 6 : wantsPlay && isWaiting ? 7 : paused ? 3 : 2);
    m_positionMs.store(m_startedPosition.GetPositionMs((int64_t)(nowSec * 1000.0), hasAppliedSeek), std::memory_order_release);
    // Published after the state and position it produced, and the snapshot reads it first: a snapshot that shows the
    // seek applied never shows the state from before it (the managed player reads that "ended" as a new end of the media)
    if (hasAppliedSeek)
        m_seekAppliedSeq.store(seekSeq, std::memory_order_release);
}

// Used only when the caller passes no base directory: the directory of the host executable.
static std::wstring DefaultDir()
{
    wchar_t buf[MAX_PATH]; DWORD n = GetModuleFileNameW(nullptr, buf, MAX_PATH);
    std::wstring p(buf, n); size_t slash = p.find_last_of(L"\\/");
    return slash == std::wstring::npos ? L"." : p.substr(0, slash);
}

// ── CDM session and license relay ──────────────────────────────────────────────────────────────────────────────────
static KeyId ToKeyId(const uint8_t bigEndian[16])
{
    static constexpr size_t order[16] = { 3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15 };
    KeyId keyId;
    for (size_t i = 0; i < keyId.size(); i++) keyId[i] = bigEndian[order[i]];
    return keyId;
}

// What Update() returns for a license whose persistence does not match its session's type (the TypeError of EME)
static constexpr HRESULT kLicenseTypeError = (HRESULT)0x80704005;
// PlayReady's own error when it has no license for a key
static constexpr HRESULT kLicenseNotFound = (HRESULT)0x80041103;
// MSPR_E_CERTIFICATE_SECURITY_LEVEL_TOO_LOW and DRM_E_DEVICE_SECURITY_LEVEL_TOO_LOW
static constexpr HRESULT kCertificateSecurityLevelTooLow = (HRESULT)0x8004B821;
static constexpr HRESULT kDeviceSecurityLevelTooLow = (HRESULT)0x8004A004;
// MSPR_E_HWDRM_NOT_SUPPORTED
static constexpr HRESULT kHardwareDrmNotSupported = (HRESULT)0x8004B8CE;
static constexpr int32_t kLicenseRefusedByServer = 1;
static constexpr int32_t kLicenseServerNotReached = 2;
// The error of a license request that got no answer: another one can succeed
static constexpr HRESULT kNoAnswerFromLicenseServer = MF_E_NETWORK_RESOURCE_FAILURE;

static std::vector<uint8_t> Base64Decode(const std::wstring& b64)
{
    DWORD n = 0;
    CryptStringToBinaryW(b64.c_str(), (DWORD)b64.size(), CRYPT_STRING_BASE64, nullptr, &n, nullptr, nullptr);
    std::vector<uint8_t> out(n);
    if (n) CryptStringToBinaryW(b64.c_str(), (DWORD)b64.size(), CRYPT_STRING_BASE64, out.data(), &n, nullptr, nullptr);
    return out;
}

bool PlaybackSession::IsKeyUsable(const KeyId& keyId)
{
    std::lock_guard<std::mutex> lock(m_licenseMx);
    return m_usableKeys.count(keyId) > 0;
}

winrt::com_ptr<IMFContentDecryptionModuleSession> PlaybackSession::SessionOf(const LicenseRequest& request)
{
    std::lock_guard<std::mutex> lock(m_licenseMx);
    return request.session;
}

// Notes which keys the license made usable. One license can be for more keys than the one that was asked for, and also only for
// others: `isOnlyForOtherKeys` tells. Returns the status of each key, for the log.
std::string PlaybackSession::ReadKeyStatuses(LicenseRequest& request, bool* isOnlyForOtherKeys)
{
    // The CDM is not called under the lock: it raises KeyStatusChanged, which takes it, from its own threads
    const auto session = SessionOf(request);
    MFMediaKeyStatus* statuses = nullptr; UINT count = 0;
    if (!session || FAILED(session->GetKeyStatuses(&statuses, &count)) || !statuses) return "<none>";
    std::string text;
    if (isOnlyForOtherKeys) *isOnlyForOtherKeys = count > 0;
    {
        std::lock_guard<std::mutex> lock(m_licenseMx);
        for (UINT i = 0; i < count; i++)
        {
            text += (i ? "," : "") + std::to_string((int)statuses[i].eMediaKeyStatus);
            KeyId keyId;
            if (statuses[i].cbKeyId != keyId.size() || !statuses[i].pbKeyId) continue;
            std::copy_n(statuses[i].pbKeyId, keyId.size(), keyId.begin());
            const MF_MEDIAKEY_STATUS status = statuses[i].eMediaKeyStatus;
            // A downscaled key plays, with less detail
            if (status == MF_MEDIAKEY_STATUS_USABLE || status == MF_MEDIAKEY_STATUS_OUTPUT_DOWNSCALED) m_usableKeys.insert(keyId);
            if (keyId == request.keyId)
                request.isOutputRestricted.store(status == MF_MEDIAKEY_STATUS_OUTPUT_RESTRICTED || status == MF_MEDIAKEY_STATUS_OUTPUT_NOT_ALLOWED);
            if (isOnlyForOtherKeys && keyId == request.keyId) *isOnlyForOtherKeys = false;
        }
    }
    for (UINT i = 0; i < count; i++) CoTaskMemFree(statuses[i].pbKeyId);
    CoTaskMemFree(statuses);
    return count ? text : "<empty>";
}

void PlaybackSession::FailLicenseRequest(LicenseRequest& request, HRESULT hr)
{
    request.error.store(hr);
    // Nobody waits any more: the media would stay without a picture and without an error
    if (!request.isAwaited.load() && !IsKeyUsable(request.keyId)) SurfaceSessionError(hr);
}

// Never under m_licenseMx: closing raises KeyStatusChanged, which takes it
static void CloseLicenseSession(const winrt::com_ptr<IMFContentDecryptionModuleSession>& session, bool isPersistent)
{
    if (!session) return;
    if (isPersistent)
    {
        // The player requests a new license each time, so a stored one is never used again. Windows searches all that are stored for each
        // new key: with about a thousand, the media stood still for a second at every key change.
        const HRESULT removed = session->Remove();
        if (FAILED(removed)) LogLine("[cdm] the stored license could not be removed, hr=" + HrText(removed));
    }
    const HRESULT hr = session->Close();
    if (FAILED(hr)) LogLine("[cdm] the license session could not be closed, hr=" + HrText(hr));
}

// PlayReady keeps its data in one store per folder. Processes that open it at the same moment fail in turn: the CDM is not
// created, the license is not requested, or it is not stored. So they take turns from there until the key is usable, which
// takes about a second, and so do the sessions of one process. One that does not get its turn goes on without it: most likely it works.
struct DataStoreTurn
{
    HANDLE mutex = CreateMutexW(nullptr, FALSE, L"Local\\CommunityToolkit.Maui.MediaElement.PlayReady.DataStore");
    bool isOwned = false;
    // The wait ends early when `waitingSession`, which can be null, is stopped
    explicit DataStoreTurn(const PlaybackSession* waitingSession, std::chrono::seconds timeout = std::chrono::seconds(20))
    {
        constexpr DWORD kPollMs = 50;
        const auto deadline = std::chrono::steady_clock::now() + timeout;
        while (mutex && !isOwned && !(waitingSession && waitingSession->StopRequested()) && std::chrono::steady_clock::now() < deadline)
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

// Every exit of the playback session closes the sessions of its licenses: the CDM can outlive it
void PlaybackSession::ReleaseLicenseSessions()
{
    std::vector<std::shared_ptr<LicenseRequest>> requests;
    std::vector<winrt::com_ptr<IMFContentDecryptionModuleSession>> sessions;
    bool hasStoredLicenses = false;
    {
        std::lock_guard<std::mutex> lock(m_licenseMx);
        std::swap(requests, m_licenseRequests);
        for (auto const& request : requests)
        {
            sessions.push_back(std::exchange(request->session, nullptr));
            hasStoredLicenses = hasStoredLicenses || request->isPersistent;
        }
        m_usableKeys.clear();
        m_refusedKeys.clear();
    }
    // Removing a license changes the data store. Stopping must not wait long for the other apps.
    std::optional<DataStoreTurn> dataStoreTurn;
    if (hasStoredLicenses) dataStoreTurn.emplace(nullptr, std::chrono::seconds(2));
    for (size_t i = 0; i < sessions.size(); i++) CloseLicenseSession(sessions[i], requests[i]->isPersistent);
}

// The KeyMessage of a license session: hand the challenge to the managed license callback and Update() the session with the
// license it returns. A renewal, which PlayReady asks for in the same way, takes this path too.
void PlaybackSession::HandleCdmKeyMessage(LicenseRequest& request, const BYTE* msg, DWORD cb)
{
    // Counted before the relay is checked: CtmPlayReadyRunEx closes the relay before it waits, so either this request
    // sees it closed or the wait sees this request
    m_licenseRequestsInFlight.fetch_add(1);
    struct InFlight { std::atomic<int>& count; ~InFlight() { count.fetch_sub(1); } } inFlight{ m_licenseRequestsInFlight };
    if (!m_isLicenseRelayOpen.load() || StopRequested()) return;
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

        CtmLicenseCallback licenseCallback = m_licenseCallback;
        void* licenseCtx = m_licenseCtx;
        if (!licenseCallback)
        {
            LogLine("[cdm] no license callback; the key cannot become usable");
            FailLicenseRequest(request, kLicenseTypeError);
            return;
        }

        std::wstringstream keyIdHex;
        for (uint8_t b : ToKeyId(request.keyId.data())) keyIdHex << std::hex << std::setw(2) << std::setfill(L'0') << (int)b;
        std::vector<uint8_t> license;
        m_wasLicenseServerAsked.store(true);
        int32_t rc = licenseCallback(licenseCtx, challenge.data(), (int32_t)challenge.size(),
                                     keyIdHex.str().c_str(),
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
        const auto session = SessionOf(request);
        if (!session) return;   // EnsureKey gave the request up
        if (rc == 0 && !license.empty())
        {
            // Outside the lock: Update can raise KeyStatusChanged on this thread, which takes it
            HRESULT hu = session->Update(license.data(), (DWORD)license.size());
            LogLine("[cdm] license received (" + std::to_string(license.size()) + " bytes), Update hr=" + HrText(hu));
            if (hu == kCertificateSecurityLevelTooLow || hu == kDeviceSecurityLevelTooLow) m_canHardwareDrmHelp.store(true);
            bool isOnlyForOtherKeys = false;
            const std::string keyStatuses = ReadKeyStatuses(request, &isOnlyForOtherKeys);
            // Surface an error only when Update() itself failed: a rejected license would otherwise leave every layer
            // above waiting in Loading. Do not look at the usable keys here: the key status settles asynchronously
            // (KeyStatusChanged fires a moment later), so right after a successful Update() it is still false.
            if (hu == kLicenseTypeError && request.canTryOtherType.load()) request.isTypeRejected.store(true);
            else if (FAILED(hu)) FailLicenseRequest(request, hu);
            else if (isOnlyForOtherKeys)
            {
                LogLine("[cdm] the license is for other keys (status " + keyStatuses + ")");
                FailLicenseRequest(request, kLicenseNotFound);
            }
        }
        else
        {
            LogLine("[cdm] license callback failed rc=" + HrText((HRESULT)rc) + " (" + std::to_string(license.size()) +
                    " bytes); the key cannot become usable");
            if (rc == kLicenseRefusedByServer) m_canHardwareDrmHelp.store(true);
            FailLicenseRequest(request, rc == kLicenseServerNotReached ? kNoAnswerFromLicenseServer : kLicenseTypeError);
        }
    }
    catch (winrt::hresult_error const& e) { LogLine("[cdm] KeyMessage failed hr=" + HrText(e.code().value)); }
    // Windows calls this: an exception that leaves it ends the app
    catch (std::exception const&) { FailLicenseRequest(request, E_OUTOFMEMORY); }
}

struct CdmSessionCallbacks : public IMFContentDecryptionModuleSessionCallbacks
{
    std::atomic<long> rc{1};
    const std::shared_ptr<LicenseRequest> request;
    explicit CdmSessionCallbacks(std::shared_ptr<LicenseRequest> licenseRequest) : request(std::move(licenseRequest)) {}
    HRESULT __stdcall QueryInterface(REFIID riid, void** ppv) override
    {
        if (!ppv) return E_POINTER;
        if (riid == __uuidof(::IUnknown) || riid == __uuidof(IMFContentDecryptionModuleSessionCallbacks)) { *ppv = this; AddRef(); return S_OK; }
        *ppv = nullptr; return E_NOINTERFACE;
    }
    ULONG __stdcall AddRef() override { return (ULONG)++rc; }
    ULONG __stdcall Release() override { long v = --rc; if (!v) delete this; return (ULONG)v; }
    HRESULT __stdcall KeyMessage(MF_MEDIAKEYSESSION_MESSAGETYPE, const BYTE* msg, DWORD cb, LPCWSTR) override
    { request->playbackSession->HandleCdmKeyMessage(*request, msg, cb); return S_OK; }
    HRESULT __stdcall KeyStatusChanged() override
    {
        try { LogLine("[cdm] key status " + request->playbackSession->ReadKeyStatuses(*request)); return S_OK; }
        catch (std::exception const&) { return E_OUTOFMEMORY; }
    }
};

// ── CDM creation and the Protected Media Path host ─────────────────────────────────────────────────────────────────
// IMFMediaEngine + the MF Content Decryption Module (EME). The legacy IMFMediaEngineClassFactoryEx::CreateMediaKeys path
// returns MF_NOT_SUPPORTED_ERR for PlayReady on current Windows. The working wiring (Microsoft's MediaEngineEMEUWPSample)
// connects the CDM to the engine through MF_MEDIA_ENGINE_ENABLE_PROTECTED_CONTENT and
// IMFMediaEngineProtectedContent::SetContentProtectionManager with a protection manager that exposes the CDM's PMP
// server and routes content-enabler requests to the CDM.

// Windows does not end the protected process (mfpmp.exe) of a CDM that has requested a license before the app ends, also when the app has
// released the CDM and everything made from it: every opening would leave one behind, with about 20 handles in the app. So the app
// keeps the CDMs, and lends each of them to one session at a time. It has as many for a license store as sessions with that store ran
// at the same time. Never destroyed, because COM is gone when the statics of this DLL are.
static auto& g_keptCdms = *new std::multimap<std::wstring, winrt::com_ptr<IMFContentDecryptionModule>>();   // only those that no session uses
static auto& g_sessionsWithCdm = *new std::set<const PlaybackSession*>();
static std::mutex g_keptCdmsMx;

static bool AreWindowsServicesKept()
{
    // The playback session that made a CDM shuts both down when it ends
    static const bool areKept = []()
    {
        CO_MTA_USAGE_COOKIE cookie;
        return SUCCEEDED(CoIncrementMTAUsage(&cookie)) && SUCCEEDED(MFStartup(MF_VERSION, MFSTARTUP_FULL));
    }();
    return areKept;
}

static IMFContentDecryptionModule* BorrowKeptCdm(const std::wstring& storePath)
{
    std::lock_guard<std::mutex> lock(g_keptCdmsMx);
    const auto kept = g_keptCdms.find(storePath);
    if (kept == g_keptCdms.end()) return nullptr;
    IMFContentDecryptionModule* cdm = kept->second.detach();
    g_keptCdms.erase(kept);
    return cdm;
}

// A session that takes the place of another one, such as when the app sets another source, starts while that one is still closing. It
// waits for the CDM of that one: otherwise it would make another, whose protected process stays.
void PlaybackSession::WaitForClosingSessions() const
{
    constexpr auto kLongestWait = std::chrono::seconds(5);
    const auto isAnyClosing = []()
    {
        std::lock_guard<std::mutex> lock(g_keptCdmsMx);
        return std::any_of(g_sessionsWithCdm.begin(), g_sessionsWithCdm.end(), [](auto const* session) { return session->StopRequested(); });
    };
    const auto deadline = std::chrono::steady_clock::now() + kLongestWait;
    while (isAnyClosing() && !StopRequested() && std::chrono::steady_clock::now() < deadline)
        std::this_thread::sleep_for(std::chrono::milliseconds(20));
}

struct FileSearchTraits
{
    using type = HANDLE;
    static void close(type value) noexcept { FindClose(value); }
    static type invalid() noexcept { return INVALID_HANDLE_VALUE; }
};

// An app that ends during playback leaves its stored licenses behind. They are deleted when an app uses the store for the first time and no
// other app has it open: each app keeps a file in it open, which Windows closes with the app, also after a crash.
static void DeleteLeftoverLicenses(const std::wstring& storePath, bool isOurTurn)
{
    static auto& locks = *new std::map<std::wstring, winrt::file_handle>();
    static std::mutex locksMx;
    std::lock_guard<std::mutex> lockOfLocks(locksMx);
    if (locks.contains(storePath)) return;
    const std::wstring lockPath = storePath + L"\\in-use.lock";
    const auto open = [&](DWORD shareMode)
    {
        return winrt::file_handle(CreateFileW(lockPath.c_str(), GENERIC_READ, shareMode, nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr));
    };
    if (const auto onlyUser = isOurTurn ? open(0) : winrt::file_handle())
    {
        // Software DRM keeps the licenses in mspr.hds, hardware DRM in a file whose name starts with an ID
        WIN32_FIND_DATAW file;
        winrt::handle_type<FileSearchTraits> search(FindFirstFileW((storePath + L"\\*.hds").c_str(), &file));
        for (BOOL isFound = search ? TRUE : FALSE; isFound; isFound = FindNextFileW(search.get(), &file))
        {
            if (!DeleteFileW((storePath + L"\\" + file.cFileName).c_str()))
                LogLine("[cdm] the old licenses could not be deleted, hr=" + HrText(HRESULT_FROM_WIN32(GetLastError())));
        }
    }
    if (auto lock = open(FILE_SHARE_READ)) locks.emplace(storePath, std::move(lock));
}

// Ends the use of the CDM, when the media needed one, and the licenses that it holds. After a failure that can come from the CDM, such as
// a reset of hardware DRM or the end of its protected process, the next media gets a new one.
void PlaybackSession::ReleaseCdm(bool canBeUsedAgain)
{
    ReleaseLicenseSessions();
    if (!m_cdm) return;
    winrt::com_ptr<IMFContentDecryptionModule> cdm;
    cdm.attach(std::exchange(m_cdm, nullptr));
    std::lock_guard<std::mutex> lock(g_keptCdmsMx);
    g_sessionsWithCdm.erase(this);
    if (canBeUsedAgain && AreWindowsServicesKept()) g_keptCdms.emplace(m_cdmStorePath, std::move(cdm));
}

void PlaybackSession::ReleaseCdm() { ReleaseCdm(!m_isFailed.load(std::memory_order_acquire)); }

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

// Software: security level 2000. Hardware: 3000, where the graphics device decrypts and decodes the video.
enum class DrmKind { Software, Hardware };

// Creates the CDM (factory4 -> CDM factory -> access -> CDM with an explicit store path) and gives it its PMP host. Returns null, with
// the reason in `error`, when it cannot be created: for hardware DRM, because this PC does not support it.
static IMFContentDecryptionModule* CreateAndPrepareCdm(const wchar_t* keySystem, const std::wstring& storePath, DrmKind drmKind, HRESULT& error)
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
        if (drmKind == DrmKind::Software) setEmptyVec(MF_EME_VIDEOCAPABILITIES);
        else
        {
            // The robustness of the video is what selects hardware DRM, as in Firefox and Chromium. The audio is always decrypted in software.
            winrt::com_ptr<IPropertyStore> capability;
            winrt::check_hresult(PSCreateMemoryPropertyStore(IID_PPV_ARGS(capability.put())));
            PROPVARIANT robustness;
            memset(&robustness, 0, sizeof(robustness));
            robustness.vt = VT_BSTR;
            robustness.bstrVal = SysAllocString(L"3000");
            capability->SetValue(MF_EME_ROBUSTNESS, robustness);
            PropVariantClear(&robustness);
            PROPVARIANT capabilities;
            memset(&capabilities, 0, sizeof(capabilities));
            capabilities.vt = VT_VECTOR | VT_VARIANT;
            capabilities.capropvar.cElems = 1;
            capabilities.capropvar.pElems = (PROPVARIANT*)CoTaskMemAlloc(sizeof(PROPVARIANT));
            winrt::check_pointer(capabilities.capropvar.pElems);
            memset(capabilities.capropvar.pElems, 0, sizeof(PROPVARIANT));
            capabilities.capropvar.pElems[0].vt = VT_UNKNOWN;
            capabilities.capropvar.pElems[0].punkVal = capability.detach();
            cfg->SetValue(MF_EME_VIDEOCAPABILITIES, capabilities);
            PropVariantClear(&capabilities);
        }
        setUI4(MF_EME_DISTINCTIVEID, MF_MEDIAKEYS_REQUIREMENT_OPTIONAL);
        setUI4(MF_EME_PERSISTEDSTATE, MF_MEDIAKEYS_REQUIREMENT_OPTIONAL);
        // Both session types: the license session may be persistent-license (see EnsureKey), and a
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
        if (FAILED(hr) || !cdm) { LogLine("[cdm] CreateContentDecryptionModule failed hr=" + HrText(hr)); cdm = nullptr; break; }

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
                        hr = hrSet;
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
    error = cdm ? S_OK : FAILED(hr) ? hr : E_FAIL;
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

// The engine's NeedKey callback, which the engine needs to have. It has nothing to do: the player requests the license of every
// key itself, before the engine gets media with it (EnsureKey).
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
    void __stdcall NeedKey(const BYTE*, DWORD) override {}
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
static constexpr int kResponseTooLarge = 413;

// Synchronous HTTP GET -> bytes. `mediaSegment` counts the transfer in the adaptive-bitrate telemetry (body bytes and
// body transfer time only: connect, TLS and time-to-first-byte are round-trip time, not throughput), while it runs, so that
// a connection that becomes slow shows before a large segment has arrived. `cancel` is polled while the request is in flight so a
// seek or a shutdown does not wait out a whole segment. `status` is the HTTP status, or a failed HRESULT, which is negative, when no complete answer arrived.
std::vector<uint8_t> PlaybackSession::HttpGetBytes(const std::wstring& url, int& status, const std::wstring& extraHeaders,
                                         bool mediaSegment, const std::function<bool()>& cancel)
{
    // A network that disappears, or a server that hangs, often reports nothing: Windows would wait for minutes
    constexpr uint64_t kLongestSilenceMs = 10'000;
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
        uint64_t lastAnswerMs = AwakeMs();
        while (sendOp.Status() == winrt::Windows::Foundation::AsyncStatus::Started)
        {
            if (cancel()) { sendOp.Cancel(); status = -1; return {}; }
            if (AwakeMs() - lastAnswerMs > kLongestSilenceMs) { sendOp.Cancel(); status = HRESULT_FROM_WIN32(ERROR_TIMEOUT); return {}; }
            std::this_thread::sleep_for(std::chrono::milliseconds(10));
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
            m_bytesDownloaded.fetch_add(bytes - countedBytes, std::memory_order_relaxed);
            m_downloadElapsedMs.fetch_add(elapsedMs - countedMs, std::memory_order_relaxed);
            countedBytes = bytes;
            countedMs = elapsedMs;
        };
        constexpr uint64_t kCountIntervalMs = 250;
        uint64_t answeredBytes = 0;
        lastAnswerMs = AwakeMs();
        while (readOp.Status() == winrt::Windows::Foundation::AsyncStatus::Started)
        {
            const uint64_t elapsedMs = GetTickCount64() - bodyStartMs;
            if (elapsedMs >= countedMs + kCountIntervalMs) countTransfer(receivedBytes->load(std::memory_order_relaxed), elapsedMs);
            if (cancel()) { readOp.Cancel(); status = -1; return {}; }
            if (receivedBytes->load(std::memory_order_relaxed) != answeredBytes)
            {
                answeredBytes = receivedBytes->load(std::memory_order_relaxed);
                lastAnswerMs = AwakeMs();
            }
            if (AwakeMs() - lastAnswerMs > kLongestSilenceMs) { readOp.Cancel(); status = HRESULT_FROM_WIN32(ERROR_TIMEOUT); return {}; }
            if (receivedBytes->load(std::memory_order_relaxed) > kMaxDownloadBytes)
            {
                readOp.Cancel();
                LogLine("[http] a download was stopped at " + std::to_string(kMaxDownloadBytes >> 20) + " MB");
                status = kResponseTooLarge;   // not a problem of the connection: no other attempt helps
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
    catch (winrt::hresult_error const& e) { status = e.code().value; return {}; }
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

// Requests a license in a session of `sessionType` and waits until its key is usable, the license is rejected or the playback
// session stops.
std::shared_ptr<LicenseRequest> PlaybackSession::RequestLicense(MF_MEDIAKEYSESSION_TYPE sessionType, bool canTryOtherType, const KeyId& keyId,
                                                      const std::vector<uint8_t>& initData, std::chrono::seconds timeout)
{
    auto request = std::make_shared<LicenseRequest>(shared_from_this());
    request->keyId = keyId;
    request->isPersistent = sessionType == MF_MEDIAKEYSESSION_TYPE_PERSISTENT_LICENSE;
    request->canTryOtherType.store(canTryOtherType);
    winrt::com_ptr<IMFContentDecryptionModuleSessionCallbacks> callbacks;
    callbacks.attach(new CdmSessionCallbacks(request));
    winrt::com_ptr<IMFContentDecryptionModuleSession> session;
    HRESULT hr = m_cdm->CreateSession(sessionType, callbacks.get(), session.put());
    if (SUCCEEDED(hr) && session)
    {
        {
            std::lock_guard<std::mutex> lock(m_licenseMx);
            request->session = session;
            m_licenseRequests.push_back(request);
        }
        hr = session->GenerateRequest(L"cenc", initData.data(), (DWORD)initData.size());
    }
    if (FAILED(hr))
    {
        // No license will arrive
        LogLine("[cdm] the license could not be requested, hr=" + HrText(hr));
        request->error.store(hr);
        return request;
    }

    // Windows can need a moment to switch the protection of the display on. When it does not, the engine says why it cannot play.
    constexpr auto kOutputProtectionTimeout = std::chrono::seconds(5);
    auto deadline = std::chrono::steady_clock::now() + timeout;
    bool isOutputRestricted = false;
    while (!IsKeyUsable(keyId) && !StopRequested() && !m_isFailed.load(std::memory_order_acquire) && SUCCEEDED(request->error.load()) &&
           !request->isTypeRejected.load() && std::chrono::steady_clock::now() < deadline)
    {
        if (request->isOutputRestricted.load() && !isOutputRestricted)
        {
            isOutputRestricted = true;
            deadline = (std::min)(deadline, std::chrono::steady_clock::now() + kOutputProtectionTimeout);
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(20));
    }
    return request;
}

void PlaybackSession::ForgetLicenseRequest(const std::shared_ptr<LicenseRequest>& request)
{
    winrt::com_ptr<IMFContentDecryptionModuleSession> session;
    {
        std::lock_guard<std::mutex> lock(m_licenseMx);
        session = std::exchange(request->session, nullptr);
        m_licenseRequests.erase(std::remove(m_licenseRequests.begin(), m_licenseRequests.end(), request), m_licenseRequests.end());
    }
    CloseLicenseSession(session, request->isPersistent);
}

// Requests the license for the key of `format`, unless the key is usable already. The engine cannot ask for it itself, because
// the custom source does not surface a PSSH for its NeedKey. Returns the error when the license was refused.
// A required key that does not become usable without an error counts as no error: its status can settle late, and otherwise the
// engine says why it cannot play. The key of a better quality is not required: the media plays on without it.
HRESULT PlaybackSession::EnsureKey(const cenc::InitInfo& format, bool isRequired)
{
    const KeyId keyId = ToKeyId(format.kid);
    {
        std::lock_guard<std::mutex> lock(m_licenseMx);
        if (m_usableKeys.count(keyId) > 0) return S_OK;
        const auto refused = m_refusedKeys.find(keyId);
        if (refused != m_refusedKeys.end()) return refused->second;
        const auto isForKey = [&](auto const& request) { return request->keyId == keyId; };
        if (std::any_of(m_licenseRequests.begin(), m_licenseRequests.end(), isForKey)) return S_OK;
    }

    // A better quality is only tried with 8 s of video in the buffer, which must not run out meanwhile
    const auto timeout = std::chrono::seconds(isRequired ? 30 : 5);
    DataStoreTurn dataStoreTurn(this, std::chrono::seconds(isRequired ? 20 : 2));
    if (StopRequested()) return S_OK;
    if (!isRequired && !dataStoreTurn.isOwned)
    {
        // Other media waits for its license server. As when this one's does not answer, the better quality is tried again later.
        LogLine("[cdm] other media is requesting a license; not waiting for it");
        return kNoAnswerFromLicenseServer;
    }
    const auto initData = ChooseInitData(format, m_openLicenseUrl);

    // The session type must match the license's persistence, which only the license server knows: Update() rejects a
    // persistent license in a TEMPORARY session and the other way round. Browsers always use temporary sessions, so a
    // service that also plays in a browser issues non-persistent licenses. The licenses of one service are of one type, so the
    // type that worked is tried first for the next key.
    const bool isPersistentFirst = m_openPersistentLicense;
    const auto typeOf = [](bool isPersistent) { return isPersistent ? MF_MEDIAKEYSESSION_TYPE_PERSISTENT_LICENSE : MF_MEDIAKEYSESSION_TYPE_TEMPORARY; };
    auto request = RequestLicense(typeOf(isPersistentFirst), true, keyId, initData, timeout);
    if (request->isTypeRejected.load() && !StopRequested())
    {
        LogLine("[cdm] the license is of the other type (persistent or temporary); requesting it again in a session of that type");
        ForgetLicenseRequest(request);
        m_openPersistentLicense = !isPersistentFirst;
        request = RequestLicense(typeOf(!isPersistentFirst), false, keyId, initData, timeout);
    }
    request->canTryOtherType.store(false);
    request->isAwaited.store(false);

    LogLine(std::string("[cdm] key ") + (IsKeyUsable(keyId) ? "usable" : "NOT usable") + " (status " + ReadKeyStatuses(*request) + ")");
    HRESULT error = request->error.load();
    if (IsKeyUsable(keyId) || (SUCCEEDED(error) && isRequired)) return S_OK;
    if (SUCCEEDED(error)) error = HRESULT_FROM_WIN32(ERROR_TIMEOUT);
    ForgetLicenseRequest(request);
    if (error == kNoAnswerFromLicenseServer) return error;
    std::lock_guard<std::mutex> lock(m_licenseMx);
    m_refusedKeys.emplace(keyId, error);
    return error;
}

// ── Fetching a track ────────────────────────────────────────────────────────────────────────────────────────────────

struct FetchedTrack
{
    cenc::TrackKind kind = cenc::TrackKind::Video;
    SegmentTimeline segments;
    std::vector<std::shared_ptr<const cenc::InitInfo>> formats;   // what the init segment of each Period says, null until it is needed
    std::shared_ptr<const cenc::InitInfo> encryptedFormat;        // the first encrypted one: the others must have its scheme
    HRESULT licenseError = S_OK;                                  // why the license for the segment fetched last was refused
    bool isSegmentMissing = false;                                // whether the server does not have the segment fetched last
    std::set<int> missingSegments;                                // the estimated ones that the server does not have

    FetchedTrack() = default;
    FetchedTrack(cenc::TrackKind trackKind, SegmentTimeline timeline)
        : kind(trackKind), segments(std::move(timeline)), formats(segments.periods.size()) {}

    // Goes on with a newer list of the same track, in which `next` is the next segment to fetch
    void UpdateSegments(SegmentTimeline timeline, int next)
    {
        timeline.ContinueNumbersOf(segments, next);
        std::vector<std::shared_ptr<const cenc::InitInfo>> newFormats(timeline.periods.size());
        for (size_t i = 0; i < newFormats.size(); i++)
        {
            const TrackPeriod& period = timeline.periods[i];
            const auto old = std::find_if(segments.periods.begin(), segments.periods.end(),
                                          [&](const TrackPeriod& p) { return p.start == period.start && p.initUrl == period.initUrl; });
            if (old != segments.periods.end()) newFormats[i] = formats[(size_t)(old - segments.periods.begin())];
        }
        missingSegments.erase(missingSegments.begin(), missingSegments.lower_bound(timeline.first));
        segments = std::move(timeline);
        formats = std::move(newFormats);
    }

    const char* Name() const { return kind == cenc::TrackKind::Video ? "video" : "audio"; }
};

// NoConnection: no answer, or one that says that the server is busy or out of order (also when it was cancelled). Failed: the server
// answered that it does not have the file. NeedsDecryption: the media was not encrypted when it opened, and only opening it again helps.
enum class FetchResult { Fetched, NoConnection, Failed, Unsupported, NoLicense, NeedsDecryption };

static HRESULT ErrorOf(const FetchedTrack& track, FetchResult result)
{
    if (FAILED(track.licenseError)) return track.licenseError;
    if (result == FetchResult::NeedsDecryption) return MF_E_LICENSE_REQUIRED;
    return result == FetchResult::Unsupported ? MF_E_UNSUPPORTED_FORMAT : MF_E_NET_READ;
}

static std::string StatusText(int httpStatus)
{
    return httpStatus < 0 ? "no complete answer, hr=" + HrText(httpStatus) : "HTTP " + std::to_string(httpStatus);
}

static FetchResult FailureOf(int httpStatus)
{
    // A live server says "too early" for a segment that is not complete yet
    constexpr int kRequestTimeout = 408, kTooEarly = 425, kTooManyRequests = 429, kServerError = 500;
    const bool canPass = httpStatus < 0 || httpStatus == kRequestTimeout || httpStatus == kTooEarly || httpStatus == kTooManyRequests ||
                         httpStatus >= kServerError;
    return canPass ? FetchResult::NoConnection : FetchResult::Failed;
}

// Repeats `fetch`, after growing pauses, until it succeeds or cannot succeed. A connection that fails is tried again until
// `isOutOfTime`, and a file that the server does not have a few times: a busy CDN also says that for a moment.
static FetchResult FetchWithRetries(const std::function<FetchResult()>& fetch, const std::function<bool()>& cancel,
                                    const std::function<bool()>& isOutOfTime)
{
    constexpr int kRetriesOfAMissingFile = 3;
    constexpr int kLongestPauseSeconds = 3;
    int missingCount = 0;
    for (int attempt = 1; ; attempt++)
    {
        const FetchResult result = fetch();
        if (cancel() || (result != FetchResult::Failed && result != FetchResult::NoConnection)) return result;
        if (result == FetchResult::Failed && ++missingCount > kRetriesOfAMissingFile) return result;
        // At least twice: one request that is never answered can use up the time
        if (result == FetchResult::NoConnection && attempt > 1 && isOutOfTime()) return result;
        for (int waitedMs = 0; waitedMs < (std::min)(attempt, kLongestPauseSeconds) * 1000 && !cancel(); waitedMs += 50)
            std::this_thread::sleep_for(std::chrono::milliseconds(50));
        if (cancel()) return result;
    }
}

// Why the pipeline cannot play a Period with this init segment, or null when it can
static const char* DescribeUnsupported(const FetchedTrack& track, const cenc::InitInfo& format)
{
    if (format.kind != track.kind) return "it is of another kind of track";
    if (format.scheme == cenc::EncryptionScheme::Unsupported) return "it is encrypted with another scheme than cenc and cbcs";
    if (format.kind == cenc::TrackKind::Video && format.nalLenSize != 4) return "its NAL lengths are not of 4 bytes";
    const auto other = std::find_if(track.formats.begin(), track.formats.end(), [](auto const& f) { return f != nullptr; });
    if (format.kind == cenc::TrackKind::Video && other != track.formats.end() && (*other)->videoCodec != format.videoCodec)
        return "it is encoded with another codec than the rest, and Windows does not change the decoder during playback";
    if (format.encrypted && track.encryptedFormat && format.scheme != track.encryptedFormat->scheme) return "it is encrypted with another scheme than the rest";
    return nullptr;
}

FetchResult PlaybackSession::FetchFormat(FetchedTrack& track, int period, const std::function<bool()>& cancel)
{
    if (track.formats[(size_t)period]) return FetchResult::Fetched;
    int status = 0;
    const auto bytes = HttpGetBytes(track.segments.periods[(size_t)period].initUrl, status, m_openHeaders, false, cancel);
    const std::string name = std::string("[cenc] ") + track.Name() + " init segment of Period " + std::to_string(period);
    if (status != 200)
    {
        if (!cancel()) LogLine(name + " failed (" + StatusText(status) + ")");
        return FailureOf(status);
    }
    auto format = std::make_shared<cenc::InitInfo>();
    const char* problem = cenc::ParseInit(bytes, *format) ? DescribeUnsupported(track, *format) : "it has no usable H.264 or AAC sample entry";
    if (problem)
    {
        LogLine(name + " cannot be played: " + problem);
        return FetchResult::Unsupported;
    }
    format->manifestPssh = track.segments.periods[(size_t)period].pssh;
    if (format->encrypted && !track.encryptedFormat) track.encryptedFormat = format;
    track.formats[(size_t)period] = std::move(format);
    return FetchResult::Fetched;
}

// Media can start with a clear Period, such as an ad, and the license is needed before it plays: finds the first encrypted one.
// The track then has no encryptedFormat when no Period is encrypted.
FetchResult PlaybackSession::FindEncryptedFormat(FetchedTrack& track, const std::function<bool()>& cancel)
{
    for (int period = 0; period < (int)track.formats.size() && !track.encryptedFormat; period++)
    {
        const FetchResult result = FetchFormat(track, period, cancel);
        if (result != FetchResult::Fetched) return result;
    }
    return FetchResult::Fetched;
}

// Fetches one segment, and the init segment of its Period when it is the first from there. Gives its samples on the timeline
// of the presentation.
FetchResult PlaybackSession::FetchSegment(FetchedTrack& track, int segment, const std::function<bool()>& cancel, std::vector<cenc::Sample>& samples)
{
    track.licenseError = S_OK;
    track.isSegmentMissing = false;
    if (track.missingSegments.count(segment)) return FetchResult::Fetched;
    const int periodIndex = track.segments.PeriodOf(segment);
    const FetchResult result = FetchFormat(track, periodIndex, cancel);
    if (result != FetchResult::Fetched) return result;
    int status = 0;
    const auto bytes = HttpGetBytes(track.segments.UrlOf(segment), status, m_openHeaders, true, cancel);
    if (status != 200 || bytes.empty())
    {
        if (!cancel()) LogLine(std::string("[cenc] ") + track.Name() + " segment " + std::to_string(segment) + " failed (" + StatusText(status) + ")");
        constexpr int kNotFound = 404, kGone = 410;
        track.isSegmentMissing = status == kNotFound || status == kGone;
        return FailureOf(status);
    }
    const TrackPeriod& period = track.segments.periods[(size_t)periodIndex];
    const auto& format = track.formats[(size_t)periodIndex];
    // Only counts for a segment that doesn't say when it starts
    const int64_t mediaTime = (std::max)(track.segments.StartOf(segment) - period.timeOffset, 0LL);
    uint64_t decodeTicks = (uint64_t)MFllMulDiv(mediaTime, (LONGLONG)format->timescale, 10'000'000, 0);
    if (!cenc::TryParseSegment(bytes, *format, samples, decodeTicks))
    {
        // Such as an error page with the status 200. Taken for media without samples, the rest of the media would count as played.
        LogLine(std::string("[cenc] ") + track.Name() + " segment " + std::to_string(segment) + " is not a readable segment (" + std::to_string(bytes.size()) + " bytes)");
        samples.clear();
        return FetchResult::Failed;
    }
    cenc::PlaceOnTimeline(samples, format, segment, period.start, period.end, period.timeOffset);
    return FetchResult::Fetched;
}

// The result of the last attempt to fetch `segment`. An estimated segment that the server does not have is no failure: the media ends,
// or goes on with the next Period, where the segment before it ends.
static FetchResult AcceptMissingEstimatedSegment(FetchedTrack& track, int segment, FetchResult result)
{
    if (result != FetchResult::Failed || !track.isSegmentMissing || !track.segments.IsEstimated(segment)) return result;
    LogLine(std::string("[cenc] ") + track.Name() + " segment " + std::to_string(segment) + " does not exist: the segment before it is the last one");
    track.missingSegments.insert(segment);
    return FetchResult::Fetched;
}

// Requests the licenses for the keys of these samples that have none yet. Samples whose key is not usable must not reach the engine:
// it would stop at them.
FetchResult PlaybackSession::EnsureKeysOf(FetchedTrack& track, const std::vector<cenc::Sample>& samples, bool areRequired)
{
    const cenc::InitInfo* ensuredFormat = nullptr;
    for (auto const& sample : samples)
    {
        if (!sample.encrypted || sample.format.get() == ensuredFormat) continue;
        ensuredFormat = sample.format.get();
        if (!m_cdm)
        {
            // Every Period of other media is known when it opens, but not of a broadcast
            LogLine("[cdm] the media was not encrypted when it opened, and Windows cannot add the decryption later");
            return FetchResult::NeedsDecryption;
        }
        track.licenseError = EnsureKey(*ensuredFormat, areRequired);
        if (track.licenseError == kNoAnswerFromLicenseServer) return FetchResult::NoConnection;
        if (FAILED(track.licenseError)) return FetchResult::NoLicense;
    }
    return FetchResult::Fetched;
}

// The session: demux the descriptor's CENC representation(s), build the custom IMFMediaSource, wire it to the
// CDM-backed media engine, publish the swap-chain handle and run the transport loop until the session is stopped or fails. Returns true
// if playback started (a usable swap-chain handle was published).
// `dataFolder` is where the CDM keeps its PlayReady data
bool PlaybackSession::RunCustomSourceAttempt(const std::wstring& dataFolder)
{
    // ── 1. Demux: fetch the init segment(s) and a short burst of media segments, parse CENC. ───────────────────────
    // A player disposed while its session opens (the app sets another source, or leaves the page) stops the session
    const std::function<bool()> stopFetch = [this]() { return StopRequested(); };
    // Nothing plays yet: without a network, the app is told soon
    const auto retryWhileOpening = [&](const std::function<FetchResult()>& fetch)
    {
        constexpr uint64_t kLongestWaitMs = 10'000;
        const uint64_t startMs = AwakeMs();
        return FetchWithRetries(fetch, stopFetch, [&]() { return AwakeMs() - startMs >= kLongestWaitMs; });
    };

    FetchedTrack video(cenc::TrackKind::Video, m_openVideoSegments);
    const FetchResult videoResult = retryWhileOpening([&]() { return FindEncryptedFormat(video, stopFetch); });
    if (StopRequested()) return false;
    if (videoResult != FetchResult::Fetched)
    {
        SurfaceSessionError(ErrorOf(video, videoResult));
        return false;
    }

    // The audio: separate single-track files. The session plays video only when the server does not have them, and fails when
    // they cannot be played, or when the connection fails: the media would stay silent after a short failure.
    FetchedTrack audio(cenc::TrackKind::Audio, m_openAudioSegments);
    bool haveAudio = audio.segments.Count() > 0;
    if (haveAudio)
    {
        const FetchResult audioResult = retryWhileOpening([&]() { return FindEncryptedFormat(audio, stopFetch); });
        if (StopRequested()) return false;
        if (audioResult == FetchResult::Unsupported || audioResult == FetchResult::NoConnection)
        {
            SurfaceSessionError(ErrorOf(audio, audioResult));
            return false;
        }
        if (audioResult == FetchResult::Failed)
        {
            LogLine("[cenc] playing video only");
            haveAudio = false;
        }
    }

    // Null when nothing is encrypted: no license is needed then
    const std::shared_ptr<const cenc::InitInfo> licenseFormat = video.encryptedFormat ? video.encryptedFormat : audio.encryptedFormat;

    // Fetch a SHORT initial burst, then let the rest stream in behind playback: downloading the whole track first
    // would keep the first frame waiting for every segment.
    // Four segments: enough buffered headroom for an adaptive-bitrate upshift to be possible from the start. In a broadcast, the viewer is
    // later than live by as long as the opening takes.
    const int kInitialBurstSegments = m_isLive ? 2 : 4;
    constexpr size_t kMaxSamplesAhead   = 900;  // fetch-ahead ceiling per track (~30s of video) so memory stays bounded

    std::vector<cenc::Sample> videoSamples, audioSamples;
    // The first segment of each track that the background feeder must fetch
    const int firstVideoSegment = video.segments.IndexAt(m_openStartMs * 10'000);
    int nextVideoSegment = firstVideoSegment;
    int nextAudioSegment = haveAudio ? audio.segments.IndexAt(m_openStartMs * 10'000) : 0;
    // The newest segments of a broadcast can come late. Without the first one of a track nothing plays, and the feeder gets the others.
    bool isSegmentLate = false;
    const auto fetchForOpening = [&](FetchedTrack& track, int segment, bool isFirst, std::vector<cenc::Sample>& samples)
    {
        if (!m_isLive)
            return AcceptMissingEstimatedSegment(track, segment, retryWhileOpening([&]() { return FetchSegment(track, segment, stopFetch, samples); }));
        const auto fetch = [&]()
        {
            const FetchResult result = FetchSegment(track, segment, stopFetch, samples);
            return track.isSegmentMissing ? FetchResult::NoConnection : result;
        };
        const FetchResult result = isFirst ? retryWhileOpening(fetch) : fetch();
        isSegmentLate = !isFirst && result == FetchResult::NoConnection;
        return result;
    };
    FetchResult burstResult = FetchResult::Fetched;
    while (!isSegmentLate && nextVideoSegment < (std::min)(video.segments.End(), firstVideoSegment + kInitialBurstSegments))
    {
        std::vector<cenc::Sample> more;
        burstResult = fetchForOpening(video, nextVideoSegment, videoSamples.empty(), more);
        if (StopRequested()) return false;
        if (burstResult != FetchResult::Fetched) break;
        std::move(more.begin(), more.end(), std::back_inserter(videoSamples));
        nextVideoSegment++;
        while (haveAudio && IsAudioBehindVideo(video.segments, nextVideoSegment, audio.segments, nextAudioSegment))
        {
            std::vector<cenc::Sample> moreAudio;
            const FetchResult audioResult = fetchForOpening(audio, nextAudioSegment, audioSamples.empty(), moreAudio);
            if (StopRequested()) return false;
            if (isSegmentLate) break;
            if (audioResult == FetchResult::Unsupported || audioResult == FetchResult::NoConnection)
            {
                SurfaceSessionError(ErrorOf(audio, audioResult));
                return false;
            }
            if (audioResult == FetchResult::Fetched)
            {
                std::move(moreAudio.begin(), moreAudio.end(), std::back_inserter(audioSamples));
                nextAudioSegment++;
            }
            else
            {
                LogLine("[cenc] playing video only");
                haveAudio = false;
            }
        }
    }
    if (videoSamples.empty())
    {
        LogLine("[cenc] no video samples demuxed");
        SurfaceSessionError(burstResult == FetchResult::Fetched ? MF_E_UNSUPPORTED_FORMAT : ErrorOf(video, burstResult));
        return false;
    }
    bool streaming = m_isLive || nextVideoSegment < video.segments.End();

    // ── 2. D3D11 + MF DXGI manager (shared, multithread-protected). ─────────────────────────────────────────────────
    HRESULT hr;
    ID3D11Device* d3d = nullptr; ID3D11DeviceContext* ctx = nullptr;
    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
    if (FAILED(hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, flags, nullptr, 0, D3D11_SDK_VERSION, &d3d, nullptr, &ctx)))
    { LogLine("[cenc] D3D11CreateDevice failed hr=" + HrText(hr)); SurfaceSessionError(hr); return false; }
    if (ctx) ctx->Release();
    // ID3D10Multithread::SetMultithreadProtected(TRUE) (vtable slot 5): required when the D3D11 device is shared with
    // Media Foundation, or source resolution can deadlock.
    {   void* mt = nullptr; GUID iidMt = { 0x9b7e4e00, 0x342c, 0x4106, {0xa1,0x9f,0x4f,0x27,0x04,0xf6,0x89,0xf0} };
        if (SUCCEEDED(d3d->QueryInterface(iidMt, &mt)) && mt)
        { auto setProt = (int (STDMETHODCALLTYPE*)(void*, int))(*(void***)mt)[5]; setProt(mt, 1); ((::IUnknown*)mt)->Release(); } }
    UINT resetToken = 0; IMFDXGIDeviceManager* dxgiMgr = nullptr;
    if (FAILED(hr = MFCreateDXGIDeviceManager(&resetToken, &dxgiMgr))) { LogLine("[cenc] MFCreateDXGIDeviceManager failed hr=" + HrText(hr)); SurfaceSessionError(hr); d3d->Release(); return false; }
    if (FAILED(hr = dxgiMgr->ResetDevice((::IUnknown*)d3d, resetToken))) { LogLine("[cenc] IMFDXGIDeviceManager::ResetDevice failed hr=" + HrText(hr)); SurfaceSessionError(hr); dxgiMgr->Release(); d3d->Release(); return false; }

    // ── 3. CDM + license (to USABLE) + protection manager. ─────────────────────────────────────────────────────────
    // Media without any encryption, such as a trailer that the app opens like its movies, plays without them: the decryptor of
    // Windows ends the process when it has no license session.
    winrt::com_ptr<MediaEngineProtectionManager> pm;
    bool isHardwareDrm = false;
    if (licenseFormat)
    {
        // Before the turn: a session that closes can need one to remove its stored licenses
        WaitForClosingSessions();
        DataStoreTurn dataStoreTurn(this);
        if (StopRequested()) { dxgiMgr->Release(); d3d->Release(); return false; }
        // The first encrypted Period can come after a clear one, such as an ad, and is not fetched yet: its key is requested now, so
        // that media without a license fails before the ad plays.
        // A key that is not usable without a reported error still gets its chance with the engine (its status can settle
        // late), but a rejected license, or a stop, ends the session here: publishing a surface would report the media as
        // playing over the error, and show nothing.
        const auto requestLicensesOnce = [&](DrmKind drmKind, bool& isKeptCdm) -> HRESULT
        {
            m_canHardwareDrmHelp.store(false);
            m_wasLicenseServerAsked.store(false);
            // A license that the server marks as persistent stays in the store, and is for one scheme. Services often encrypt the same media
            // with both schemes and one key: in the same store, PlayReady would find the license for the other scheme and refuse to decrypt.
            // The licenses for software and hardware DRM are bound to different devices.
            const std::wstring storePath = dataFolder + (licenseFormat->scheme == cenc::EncryptionScheme::Cbcs ? L"\\PRStoreCbcs" : L"\\PRStore") +
                                           (drmKind == DrmKind::Hardware ? L"Hardware" : L"");
            CreateDirectoryW(storePath.c_str(), nullptr);
            HRESULT error = S_OK;
            m_cdm = BorrowKeptCdm(storePath);
            isKeptCdm = m_cdm != nullptr;
            if (!isKeptCdm)
            {
                DeleteLeftoverLicenses(storePath, dataStoreTurn.isOwned);
                m_cdm = CreateAndPrepareCdm(L"com.microsoft.playready.recommendation", storePath, drmKind, error);
            }
            if (!m_cdm) return error;
            m_cdmStorePath = storePath;
            {
                std::lock_guard<std::mutex> lock(g_keptCdmsMx);
                g_sessionsWithCdm.insert(this);
            }
            retryWhileOpening([&]()
            {
                error = S_OK;
                // With hardware DRM, the audio fails with kCertificateSecurityLevelTooLow when the license of the video came first
                if (drmKind == DrmKind::Hardware && haveAudio && audio.encryptedFormat) error = EnsureKey(*audio.encryptedFormat, true);
                if (SUCCEEDED(error)) error = EnsureKey(*licenseFormat, true);
                if (SUCCEEDED(error) && haveAudio && audio.encryptedFormat) error = EnsureKey(*audio.encryptedFormat, true);
                if (SUCCEEDED(error) && EnsureKeysOf(video, videoSamples) != FetchResult::Fetched) error = video.licenseError;
                if (SUCCEEDED(error) && EnsureKeysOf(audio, audioSamples) != FetchResult::Fetched) error = audio.licenseError;
                return error == kNoAnswerFromLicenseServer ? FetchResult::NoConnection : FAILED(error) ? FetchResult::NoLicense : FetchResult::Fetched;
            });
            return error;
        };
        const auto requestLicenses = [&](DrmKind drmKind) -> HRESULT
        {
            // Ends: each CDM that does not work leaves the kept ones
            for (;;)
            {
                bool isKeptCdm = false;
                const HRESULT error = requestLicensesOnce(drmKind, isKeptCdm);
                if (SUCCEEDED(error) || !isKeptCdm || m_wasLicenseServerAsked.load() || StopRequested()) return error;
                LogLine("[cdm] the CDM of earlier media does not work any more, hr=" + HrText(error) + "; using another one");
                ReleaseCdm(false);
            }
        };
        // Software first: it plays on every display and PC, and most services issue licenses for it
        HRESULT licenseError = requestLicenses(DrmKind::Software);
        if (FAILED(licenseError) && m_canHardwareDrmHelp.load() && !StopRequested())
        {
            LogLine("[cdm] no license for software DRM; trying hardware DRM");
            ReleaseCdm();
            licenseError = requestLicenses(DrmKind::Hardware);
            isHardwareDrm = SUCCEEDED(licenseError);
            // The app gets the refusal of the server, because nothing says that it was about hardware DRM
            if (FAILED(licenseError) && !m_wasLicenseServerAsked.load()) licenseError = kHardwareDrmNotSupported;
        }
        if (FAILED(licenseError)) SurfaceSessionError(licenseError);
        dataStoreTurn.End();
        if (StopRequested() || m_isFailed.load(std::memory_order_acquire))
        {
            // The CDM works when it could ask the license server, also when that refused the license
            ReleaseCdm(StopRequested() || m_wasLicenseServerAsked.load());
            dxgiMgr->Release(); d3d->Release(); return false;
        }

        try { pm = winrt::make_self<MediaEngineProtectionManager>(m_cdm); }
        catch (winrt::hresult_error const& e) { LogLine("[pmp] protection manager failed hr=" + HrText(e.code().value)); SurfaceSessionError(e.code().value); ReleaseCdm(); dxgiMgr->Release(); d3d->Release(); return false; }
    }

    // ── 4. Build the custom source and wire it to the media engine through MF_MEDIA_ENGINE_EXTENSION. ─────────────
    // The WHOLE track's duration: the manifest's, or where the last segment ends. Without either the presentation would claim
    // to be only as long as the burst.
    uint64_t total100ns = m_openDurationMs > 0
        ? (uint64_t)m_openDurationMs * 10000ULL
        : streaming && !m_isLive ? (uint64_t)video.segments.boundaries.back() : 0;
    {
        const cenc::InitInfo& info = *video.formats[0];
        char cc[5] = { (char)(info.codec4cc >> 24), (char)(info.codec4cc >> 16), (char)(info.codec4cc >> 8), (char)info.codec4cc, 0 };
        LogLine("[playready] opened: video " + std::to_string(info.width) + "x" + std::to_string(info.height) + " " + cc +
                " " + (info.scheme == cenc::EncryptionScheme::Cbcs ? "cbcs" : "cenc") + ", audio " +
                (haveAudio ? std::to_string(audio.formats[0]->channels) + "ch/" + std::to_string(audio.formats[0]->sampleRate) + "Hz" : std::string("none")) +
                ", " + std::to_string(video.segments.Count()) + " segments in " + std::to_string(video.segments.periods.size()) + " Period(s)" +
                (total100ns ? ", ~" + std::to_string(total100ns / 10000000ULL) + "s" : std::string()));
    }
    std::vector<CencTrackFeed> feeds;
    feeds.push_back({ video.formats[0], video.encryptedFormat != nullptr, std::move(videoSamples) });
    if (haveAudio) feeds.push_back({ audio.formats[0], audio.encryptedFormat != nullptr, std::move(audioSamples) });
    winrt::com_ptr<CencMediaSource> source = BuildCencSource(std::move(feeds), streaming, total100ns, m_isLive, m_openStartMs * 10'000);
    m_forwardBufferedMs.store(source->m_streams[0]->AheadDurationMs(), std::memory_order_release);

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
        auto feed = [=, this, &feedStop]() mutable
        {
            int hrInit = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            // The next segment to fetch, per track
            int nextVideo = nextVideoSegment;
            int nextAudio = nextAudioSegment;
            auto aborting = [&]() -> bool
            {
                return feedStop.load(std::memory_order_acquire) || StopRequested() || videoStream->IsShutdown();
            };
            uint64_t seenSwitch = m_videoSwitchAppliedSeq.load(std::memory_order_acquire);
            uint64_t seenSeek = m_seekAppliedSeq.load(std::memory_order_acquire);
            uint64_t servingSeek = seenSeek;   // the newest seek this iteration has already retargeted for
            // Polled WHILE an HTTP request is in flight, so a seek or a teardown does not wait out the in-flight segment.
            auto hasNewerSeek = [&]() -> bool
            {
                return m_seekRequestSeq.load(std::memory_order_acquire) > servingSeek;
            };
            auto cancelFetch = [&]() -> bool { return aborting() || hasNewerSeek(); };
            auto isAudioBehind = [&]() -> bool
            {
                return audioStream && IsAudioBehindVideo(video.segments, nextVideo, audio.segments, nextAudio);
            };
            auto areAllSegmentsFed = [&]() -> bool { return nextVideo >= video.segments.End() && !isAudioBehind(); };
            uint64_t seenUpdate = 0;
            // Whether more segments follow the last one of the list
            bool isOnAir = m_isLive;
            const auto hasSegmentUpdate = [&]() -> bool { return m_segmentUpdateSeq.load(std::memory_order_acquire) > seenUpdate; };
            const auto applySegmentUpdate = [&]()
            {
                if (!hasSegmentUpdate()) return;
                CtmSegmentUpdate update;
                {
                    std::lock_guard<std::mutex> lock(m_segmentUpdateMx);
                    seenUpdate = m_segmentUpdateSeq.load(std::memory_order_acquire);
                    update = std::move(m_segmentUpdate);
                }
                // The video has switched since: the player sends the segments of the new representation when it sees that
                if (update.videoRepresentation != m_activeVideoRepresentation.load(std::memory_order_acquire)) return;
                video.UpdateSegments(std::move(update.video), nextVideo);
                if (audioTrack && update.audio.Count() > 0) audio.UpdateSegments(std::move(update.audio), nextAudio);
                isOnAir = !update.isEnded;
            };
            // After a long pause or a long time without a network, the broadcast goes on without the next segments
            const auto isBehindWindow = [&]() -> bool
            {
                return nextVideo < video.segments.first || (audioTrack && nextAudio < audio.segments.first);
            };
            // The connection became too slow for the current representation. Finishing its segment could take longer than the
            // buffer lasts, so the smaller one replaces it.
            auto isDownSwitchPending = [&]() -> bool
            {
                return m_videoSwitchRequestSeq.load(std::memory_order_acquire) > seenSwitch &&
                       m_videoSwitchKeepsBuffer.load(std::memory_order_acquire);
            };
            constexpr uint64_t kLongestWaitMs = 30'000;
            const std::function<bool()> hasViewerWaitedTooLong = [this]()
            {
                const uint64_t waitingSinceMs = m_waitingSinceMs.load(std::memory_order_acquire);
                return waitingSinceMs != 0 && AwakeMs() - waitingSinceMs >= kLongestWaitMs;
            };
            uint64_t failingSinceMs = 0;
            const FetchedTrack* failingTrack = nullptr;
            int failingSegment = 0;
            uint64_t failingSeek = 0;
            bool isNextSegmentDeleted = false;
            // Fetches a segment and the licenses for it. While the network is down, what is buffered plays, and then the media waits.
            auto fetchForPlayback = [&](FetchedTrack& track, int segment, const std::function<bool()>& cancel, std::vector<cenc::Sample>& samples)
            {
                const FetchResult lastResult = FetchWithRetries([&]()
                {
                    const FetchResult result = samples.empty() ? FetchSegment(track, segment, cancel, samples) : FetchResult::Fetched;
                    return result == FetchResult::Fetched ? EnsureKeysOf(track, samples) : result;
                },
                // A newer list tells whether the segment is still there
                [&]() { return cancel() || hasSegmentUpdate(); }, hasViewerWaitedTooLong);
                if (lastResult == FetchResult::Fetched && failingTrack == &track && failingSegment == segment) failingTrack = nullptr;
                return isOnAir ? lastResult : AcceptMissingEstimatedSegment(track, segment, lastResult);
            };
            // A segment of a broadcast that cannot be fetched now: the newest one can come late, and an old one can be deleted earlier than
            // the manifest says. Returns whether the loop goes on, instead of failing the session.
            const auto canGoOnWithout = [&](FetchedTrack& track, int segment, FetchResult result, bool isSeeking) -> bool
            {
                constexpr uint64_t kLatestMs = 6'000;
                if (!m_isLive || (result != FetchResult::Failed && result != FetchResult::NoConnection)) return false;
                // A seek into a part that is deleted moves on with the oldest segment of the list, which can be missing as well
                const uint64_t seek = isSeeking ? servingSeek : 0;
                const bool isSameFailure = failingTrack == &track && failingSeek == seek && (isSeeking || failingSegment == segment);
                if (!isSameFailure) failingSinceMs = AwakeMs();
                failingTrack = &track;
                failingSegment = segment;
                failingSeek = seek;
                const bool isTooLate = track.isSegmentMissing && AwakeMs() - failingSinceMs >= kLatestMs;
                if (isTooLate && AcceptMissingEstimatedSegment(track, segment, result) == FetchResult::Fetched) return true;
                isNextSegmentDeleted = isTooLate && segment + 1 < track.segments.End();
                // The viewer can have waited for a broadcast that paused, and whose first new segment is late
                return isNextSegmentDeleted || !hasViewerWaitedTooLong() || AwakeMs() - failingSinceMs < kLongestWaitMs;
            };
            // The rest of the media cannot be played, which is a failure, not its end: ending the streams would report it as played to
            // the end. What is buffered plays first, and `cancel` tells when a seek or another quality can still help. Returns whether it failed.
            auto failAfterTheBuffer = [&](const FetchedTrack& track, FetchResult result, bool isSeeking, const std::function<bool()>& cancel)
            {
                while (!isSeeking && !cancel() && m_waitingSinceMs.load(std::memory_order_acquire) == 0)
                    std::this_thread::sleep_for(std::chrono::milliseconds(50));
                if (cancel()) return false;
                LogLine("[cenc-feed] the session fails");
                SurfaceSessionError(ErrorOf(track, result));
                return true;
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
            // The player repeats a request with newer segments of a broadcast, also when the first one has just been served. It sends no segments
            // of the new representation before every request is acknowledged.
            const auto acknowledgeRepeatedSwitch = [&]()
            {
                const uint64_t requestedSwitch = m_videoSwitchRequestSeq.load(std::memory_order_acquire);
                if (!m_isLive || requestedSwitch <= seenSwitch) return;
                {
                    std::lock_guard<std::mutex> lock(m_videoSwitchMx);
                    if (m_videoSwitch.index != m_activeVideoRepresentation.load(std::memory_order_acquire)) return;
                }
                seenSwitch = requestedSwitch;
                m_wasVideoSwitchLost.store(false, std::memory_order_release);
                m_videoSwitchAppliedSeq.store(requestedSwitch, std::memory_order_release);
            };
            bool hasFailed = false;
            while (!hasFailed)
            {
                applySegmentUpdate();
                acknowledgeRepeatedSwitch();
                if (isNextSegmentDeleted || (isBehindWindow() && m_seekRequestSeq.load(std::memory_order_acquire) <= seenSeek))
                {
                    // The player decides where the broadcast goes on
                    LogLine("[cenc-feed] the broadcast has deleted the next segment; waiting for a seek");
                    if (isNextSegmentDeleted) seenSeek = servingSeek;
                    isNextSegmentDeleted = false;
                    m_isBehindWindow.store(true, std::memory_order_release);
                    while (!aborting() && m_seekRequestSeq.load(std::memory_order_acquire) <= seenSeek)
                    {
                        applySegmentUpdate();
                        acknowledgeRepeatedSwitch();
                        std::this_thread::sleep_for(std::chrono::milliseconds(50));
                    }
                    if (aborting()) break;
                    applySegmentUpdate();
                }
                if (areAllSegmentsFed())
                {
                    // Every segment is fed. The streams end when they run dry, and the feeder waits for a seek: ended is
                    // a state, not the end of the session, so a seek back into the media must still get its segments.
                    // A broadcast goes on with the segments of the next update instead.
                    if (!hasFedLastSegment && !isOnAir)
                    {
                        hasFedLastSegment = true;
                        videoStream->MarkComplete();
                        if (audioStream) audioStream->MarkComplete();
                        audioStream = nullptr;
                    }
                    while (!aborting() && m_seekRequestSeq.load(std::memory_order_acquire) <= seenSeek && !hasSegmentUpdate())
                    {
                        acknowledgeRepeatedSwitch();
                        std::this_thread::sleep_for(std::chrono::milliseconds(50));
                    }
                    if (aborting()) break;
                    if (m_seekRequestSeq.load(std::memory_order_acquire) <= seenSeek) continue;
                }
                bool switching = false;
                bool seeking = false;
                uint64_t requestedSeek = m_seekRequestSeq.load(std::memory_order_acquire);
                servingSeek = requestedSeek;
                if (requestedSeek > seenSeek)
                {
                    m_isBehindWindow.store(false, std::memory_order_release);
                    int64_t targetMs = m_seekMs.load(std::memory_order_acquire);
                    // A seek is "already buffered" only when BOTH tracks can serve it, with contiguous coverage past it
                    const int videoAfterRun = videoStream->SegmentAfterRun(targetMs, true);
                    const int audioAfterRun = audioTrack ? audioTrack->SegmentAfterRun(targetMs, false) : nextAudio;
                    if (videoAfterRun >= 0 && audioAfterRun >= 0)
                    {
                        // The target is already in memory: open the transport gate now and keep feeding from the end of
                        // the run that holds it. Rewinding the feeder would refetch it and leave the sample buffer duplicated.
                        seenSeek = requestedSeek;
                        m_seekBufferedSeq.store(requestedSeek, std::memory_order_release);

                        // The cursor can point elsewhere: an earlier seek that the buffer could not serve moved it (a seek
                        // far ahead, then one back into the buffer before the far segment arrived), or a run was fed there
                        // since. Fed from there, the far run would play right after this one and skip everything between.
                        if (videoAfterRun != nextVideo || audioAfterRun != nextAudio)
                        {
                            nextVideo = videoAfterRun;
                            nextAudio = audioAfterRun;
                            if (nextVideo < video.segments.End() || nextAudio < audio.segments.End()) reopenFeeds();
                        }
                    }
                    else
                    {
                        nextVideo = video.segments.IndexAt(targetMs * 10000);
                        if (audioTrack) nextAudio = audio.segments.IndexAt(targetMs * 10000);
                        seeking = true;
                        reopenFeeds();
                    }
                }
                // A seek that was already buffered changes nothing at the end of the media: wait for the next one. The buffer can also
                // reach back to where the broadcast has deleted what follows.
                if (areAllSegmentsFed() || isBehindWindow()) continue;
                uint64_t requestedSwitch = m_videoSwitchRequestSeq.load(std::memory_order_acquire);
                CtmVideoSwitchRequest requestedRepresentation;
                FetchedTrack requestedVideo;
                int switchSegment = nextVideo;
                bool mustArriveInTime = false;
                // The connection became too slow for the better video before its first segment arrived. The buffer is worth more, and
                // while this switch is pending no smaller video can be requested.
                const auto isSwitchTooLate = [&]() { return mustArriveInTime && !videoStream->IsNextSampleBefore(switchSegment); };
                const std::function<bool()> cancelSwitch = [&]() { return cancelFetch() || isSwitchTooLate(); };
                const auto acknowledgeSwitch = [&](bool wasLost)
                {
                    seenSwitch = requestedSwitch;
                    m_wasVideoSwitchLost.store(wasLost, std::memory_order_release);
                    m_videoSwitchAppliedSeq.store(requestedSwitch, std::memory_order_release);
                };
                // Whether the representation can still be played later. The newest segment of a broadcast can come late: "not found" says nothing
                // about the next ones then.
                const auto canSwitchLater = [&](FetchResult result)
                {
                    return result == FetchResult::NoConnection || (m_isLive && result == FetchResult::Failed);
                };
                const bool hasMoreVideo = nextVideo < video.segments.End();
                if (!seeking && hasMoreVideo && requestedSwitch > seenSwitch)
                {
                    {
                        std::lock_guard<std::mutex> lock(m_videoSwitchMx);
                        requestedRepresentation = m_videoSwitch;
                    }
                    requestedVideo = FetchedTrack(cenc::TrackKind::Video, std::move(requestedRepresentation.segments));
                    requestedVideo.encryptedFormat = video.encryptedFormat;   // it must have the same scheme
                    requestedVideo.segments.ContinueNumbersOf(video.segments, nextVideo);

                    // THE SWITCH BOUNDARY. A switch that keeps the buffer continues at the feeder's own cursor, where
                    // the buffer ends. Any other one replaces what is buffered, so that the better video shows soon, but
                    // only from a segment some seconds after the next undelivered sample: the video in between plays
                    // while the replacement downloads.
                    constexpr int64_t kKeptMs = 8000;
                    if (!requestedRepresentation.keepsBuffer && videoStream->Ahead() > 0)
                    {
                        switchSegment = (std::min)(nextVideo, video.segments.FirstFrom((videoStream->NextSampleTimeMs() + kKeptMs) * 10000));
                        mustArriveInTime = true;
                    }
                    // Windows is told at the start whether the video is encrypted
                    const auto isDecryptable = [&]() { return !requestedVideo.encryptedFormat || video.encryptedFormat; };
                    const bool hasSameSegments = requestedVideo.segments.HasSameSegments(video.segments) &&
                                                 (m_isLive || requestedVideo.segments.Count() == video.segments.Count());
                    // Not when the player made the request with an older list of a broadcast: it can ask again
                    const bool hasSwitchSegment = requestedVideo.segments.Has(switchSegment);
                    const FetchResult formatResult = !hasSameSegments ? FetchResult::Unsupported
                        : hasSwitchSegment ? FetchFormat(requestedVideo, requestedVideo.segments.PeriodOf(switchSegment), cancelSwitch)
                        : FetchResult::NoConnection;
                    if (formatResult == FetchResult::Fetched && isDecryptable())
                    {
                        switching = true;
                    }
                    else if (hasSameSegments && cancelFetch())
                    {
                        // Cancelled in flight by a newer seek (or teardown): the switch stays PENDING, not rejected.
                        if (aborting()) break;
                        continue;
                    }
                    else
                    {
                        LogLine(std::string("[cenc-feed] representation switch rejected: ") +
                                (isSwitchTooLate() ? "its init segment came too late" :
                                 !hasSameSegments ? "it has other segments" :
                                 hasSwitchSegment ? "its init segment cannot be used" : "its list of segments is too old"));
                        // A broadcast that becomes encrypted opens again, and can play the representation then
                        acknowledgeSwitch(canSwitchLater(formatResult) || (m_isLive && !isDecryptable()));
                    }
                }
                // A newer seek can cancel the audio after its video was appended: only the audio is then still to be fetched
                if (seeking || switching || !isAudioBehind())
                {
                    // Backpressure: stay a bounded distance ahead of the playhead. While paused the playhead stops, so this
                    // stops fetching too instead of racing to download the rest of the track.
                    while (!switching && !seeking && !aborting() && videoStream->Ahead() > kMaxSamplesAhead && !hasSegmentUpdate()
                           && m_seekRequestSeq.load(std::memory_order_acquire) <= seenSeek
                           && m_videoSwitchRequestSeq.load(std::memory_order_acquire) <= seenSwitch)
                        std::this_thread::sleep_for(std::chrono::milliseconds(50));
                    if (aborting()) break;
                    // A seek, a representation switch or newer segments arrived while backpressure was sleeping. Re-enter the top of
                    // the loop so it is handled before the next sequential segment is fetched.
                    if (!seeking && !switching &&
                        (hasSegmentUpdate() || m_seekRequestSeq.load(std::memory_order_acquire) > seenSeek ||
                         m_videoSwitchRequestSeq.load(std::memory_order_acquire) > seenSwitch))
                        continue;

                    const std::function<bool()> cancelVideoFetch = [&]() -> bool
                    {
                        return cancelFetch() || (!seeking && isDownSwitchPending());
                    };
                    std::vector<cenc::Sample> more;
                    if (switching)
                    {
                        FetchResult result = FetchSegment(requestedVideo, switchSegment, cancelSwitch, more);
                        if (result == FetchResult::Fetched) result = EnsureKeysOf(requestedVideo, more, false);
                        if (aborting()) break;
                        // The switch stays pending: the seek comes first
                        if (hasNewerSeek()) continue;
                        if (result != FetchResult::Fetched || more.empty() || !more.front().keyframe)
                        {
                            LogLine("[cenc-feed] representation switch rejected: segment " + std::to_string(switchSegment) +
                                    (result == FetchResult::Fetched ? " does not start with a keyframe" :
                                     result == FetchResult::NoLicense ? " has a key whose license was refused" :
                                     isSwitchTooLate() ? " came too late" : " cannot be used"));
                            acknowledgeSwitch(canSwitchLater(result));
                            continue;
                        }
                        const bool replacesBuffer = switchSegment < nextVideo;
                        if (!videoStream->SwitchVideoRepresentation(std::move(more), replacesBuffer))
                        {
                            LogLine("[cenc-feed] representation switch rejected: segment " + std::to_string(switchSegment) + " came too late");
                            acknowledgeSwitch(true);
                            continue;
                        }
                        video = std::move(requestedVideo);
                        m_activeVideoRepresentation.store(requestedRepresentation.index, std::memory_order_release);
                        nextVideo = switchSegment;
                        acknowledgeSwitch(false);
                    }
                    else
                    {
                        FetchResult result = fetchForPlayback(video, nextVideo, cancelVideoFetch, more);
                        // A seek past the last picture of a Period shows that picture, which is in the segment before the missing one
                        if (seeking && video.missingSegments.count(nextVideo))
                            result = fetchForPlayback(video, nextVideo - 1, cancelVideoFetch, more);
                        if (aborting()) break;
                        // Cancelled mid-flight because a NEWER seek landed: drop this segment and let the loop top retarget.
                        if (hasNewerSeek()) continue;
                        if (result != FetchResult::Fetched)
                        {
                            if (canGoOnWithout(video, nextVideo, result, seeking)) continue;
                            // Not when it was cancelled for a smaller representation, which the loop top now fetches instead
                            hasFailed = failAfterTheBuffer(video, result, seeking, cancelVideoFetch);
                            continue;
                        }
                        videoStream->AppendSamples(std::move(more));
                    }
                    nextVideo++;
                }
                m_forwardBufferedMs.store(videoStream->AheadDurationMs(), std::memory_order_release);

                bool isAudioLate = false;
                while (isAudioBehind() && !cancelFetch() && !isAudioLate)
                {
                    std::vector<cenc::Sample> moreAudio;
                    const FetchResult audioResult = fetchForPlayback(audio, nextAudio, cancelFetch, moreAudio);
                    if (audioResult == FetchResult::Fetched)
                    {
                        audioStream->AppendSamples(std::move(moreAudio));
                        nextAudio++;
                    }
                    else if (cancelFetch()) break;
                    else if (canGoOnWithout(audio, nextAudio, audioResult, seeking)) isAudioLate = true;
                    else if (audioResult == FetchResult::Failed)
                    {
                        // The server does not have the rest of the audio: end the audio stream cleanly so the
                        // presentation still ends on the video, rather than leaving a stream that can never satisfy
                        // another request. A later seek that needs audio fetches it again.
                        LogLine("[cenc-feed] ending the audio feed");
                        audioStream->MarkComplete();
                        audioStream = nullptr;
                    }
                    else
                    {
                        hasFailed = failAfterTheBuffer(audio, audioResult, seeking, cancelFetch);
                        break;
                    }
                }
                if (aborting() || hasFailed) break;
                // The newer seek decides what comes next, for both tracks
                if (hasNewerSeek() || isAudioLate) continue;
                if (audioStream && nextAudio >= audio.segments.End() && !isOnAir)
                {
                    audioStream->MarkComplete();
                    audioStream = nullptr;
                }
                if (seeking)
                {
                    seenSeek = requestedSeek;
                    m_seekBufferedSeq.store(requestedSeek, std::memory_order_release);
                }
            }
            // Whatever the reason the feed stopped, both streams must be told: a stream left incomplete would park
            // requests forever instead of reporting end-of-stream.
            videoStream->MarkComplete();
            if (audioStream) audioStream->MarkComplete();
            if (SUCCEEDED(hrInit)) CoUninitialize();
        };
        feeder = std::thread([this, feed]() mutable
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

    // Leaves the CDM alone: the feeder can still request a license from it, and is joined when this function returns. Run releases it then.
    const auto failBeforePlayback = [&](HRESULT error)
    {
        SurfaceSessionError(FAILED(error) ? error : E_FAIL);
        dxgiMgr->Release(); d3d->Release();
    };

    // The protected source exposes the CDM's trusted input so Media Foundation can obtain the per-stream Input Trust
    // Authority (decrypter + output policy) inside Windows' protected process.
    if (m_cdm)
    {
        IMFTrustedInput* trustedInput = nullptr;
        // The license session above already supplied the PSSH. Let the CDM associate that session with the trusted input
        // (as Firefox's desktop MFCDM path does): passing the same PSSH again creates a second content binding whose ITA
        // proxy some PlayReady implementations reject during protected-topology negotiation.
        hr = m_cdm->CreateTrustedInput(nullptr, 0, &trustedInput);
        if (FAILED(hr) || !trustedInput)
        {
            LogLine("[cenc] CreateTrustedInput failed hr=" + HrText(hr));
            failBeforePlayback(hr); return false;
        }
        source->m_trustedInput.attach(trustedInput);
    }

    IMFMediaEngineClassFactory* factory = nullptr;
    if (FAILED(hr = CoCreateInstance(CLSID_MFMediaEngineClassFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory))))
    { LogLine("[cenc] CoCreateInstance(MFMediaEngineClassFactory) failed hr=" + HrText(hr)); failBeforePlayback(hr); return false; }

    CustomSourceEngineExtension* ext = new CustomSourceEngineExtension();
    source->QueryInterface(__uuidof(::IUnknown), (void**)&ext->m_source);   // the engine resolves SetSource to it

    MediaEngineNotify* notify = new MediaEngineNotify(shared_from_this());
    EmeNeedKeyNotify* needKey = new EmeNeedKeyNotify();
    IMFAttributes* attrs = nullptr; MFCreateAttributes(&attrs, 10);
    attrs->SetUnknown(MF_MEDIA_ENGINE_CALLBACK, (::IUnknown*)notify);
    attrs->SetUnknown(MF_MEDIA_ENGINE_DXGI_MANAGER, (::IUnknown*)dxgiMgr);
    attrs->SetUnknown(MF_MEDIA_ENGINE_EXTENSION, (::IUnknown*)ext);
    attrs->SetUnknown(MF_MEDIA_ENGINE_NEEDKEY_CALLBACK, (::IUnknown*)needKey);
    // As in Firefox's desktop MFCDM path: the creation attributes carry ONLY MF_MEDIA_ENGINE_ENABLE_PROTECTED_CONTENT;
    // the protection manager is attached after creation through IMFMediaEngineProtectedContent (below).
    if (m_cdm) attrs->SetUINT32(MF_MEDIA_ENGINE_CONTENT_PROTECTION_FLAGS, MF_MEDIA_ENGINE_ENABLE_PROTECTED_CONTENT);
    attrs->SetUINT32(MF_MEDIA_ENGINE_VIDEO_OUTPUT_FORMAT, DXGI_FORMAT_B8G8R8A8_UNORM);
    // The engine has no window of its own (windowless swap chain), so Windows cannot tell which display to protect when a license asks
    // for HDCP. The app's window shows it, and moves between displays with the video. Chromium and fluent-gpu (OpmWindow.h) keep a hidden
    // window over the video for this instead. Only here: the engine answers E_NOTIMPL to IMFMediaEngineProtectedContent::SetOPMWindow.
    if (const uint64_t window = m_videoWindow.load(std::memory_order_acquire)) attrs->SetUINT64(MF_MEDIA_ENGINE_OPM_HWND, window);
    else LogLine("[playready] the window of the video is not known, so output protection has no window");
    IMFMediaEngine* engine = nullptr;
    hr = factory->CreateInstance(0, attrs, &engine);
    attrs->Release();
    if (FAILED(hr) || !engine)
    {
        LogLine("[cenc] IMFMediaEngine CreateInstance failed hr=" + HrText(hr));
        needKey->Release(); notify->Release(); ext->Release(); factory->Release(); failBeforePlayback(hr); return false;
    }

    IMFMediaEngineProtectedContent* prot = nullptr;
    if (pm && SUCCEEDED(engine->QueryInterface(IID_PPV_ARGS(&prot))) && prot)
    {
        auto cpm = pm.as<IMFContentProtectionManager>();
        HRESULT hs = prot->SetContentProtectionManager(cpm.get());
        if (FAILED(hs)) LogLine("[cenc] SetContentProtectionManager failed hr=" + HrText(hs));
    }
    else if (pm) LogLine("[cenc] the media engine has no IMFMediaEngineProtectedContent");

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
    engine->SetVolume(m_desiredPlay.load(std::memory_order_acquire) != 0
        ? (double)m_volMilli.load(std::memory_order_acquire) / 1000000.0
        : 0.0);
    m_volumeAppliedSeq.store(m_volumeRequestSeq.load(std::memory_order_acquire) - 1, std::memory_order_release);
    engine->Play();

    bool ok = false; HANDLE swHandle = nullptr; DWORD nvw = 0, nvh = 0;
    auto metaDl = std::chrono::steady_clock::now() + std::chrono::seconds(45);
    while (!notify->canplay && !notify->metadata && !notify->error && !StopRequested() &&
           std::chrono::steady_clock::now() < metaDl)
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
    // The engine reports a lost graphics device in different ways, or not at all
    const auto getEngineError = [&]() -> HRESULT
    {
        const HRESULT deviceError = d3d->GetDeviceRemovedReason();
        if (FAILED(deviceError)) return deviceError;
        if (!notify->error) return S_OK;
        return FAILED(notify->errHr) ? (HRESULT)notify->errHr : MF_E_UNEXPECTED;
    };
    if (FAILED(getEngineError())) SurfaceSessionError(getEngineError());

    if ((notify->metadata || notify->canplay) && engineEx && !StopRequested() && !m_isFailed.load(std::memory_order_acquire))
    {
        engineEx->GetNativeVideoSize(&nvw, &nvh); if (!nvw) { nvw = video.formats[0]->width ? video.formats[0]->width : 1280; nvh = video.formats[0]->height ? video.formats[0]->height : 720; }
        // Media Foundation scales the video to this size, also after a switch to another representation
        if (m_openSurfaceWidth > 0 && m_openSurfaceHeight > 0) { nvw = (DWORD)m_openSurfaceWidth; nvh = (DWORD)m_openSurfaceHeight; }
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
    // The engine can also fail while its swap chain is awaited. The managed side needs its error: it goes back to the lowest quality for
    // some, and opens the media again for others.
    if (!ok && !StopRequested() && !m_isFailed.load(std::memory_order_acquire))
    {
        const HRESULT engineError = getEngineError();
        SurfaceSessionError(FAILED(engineError) ? engineError : FAILED(hr) ? hr : E_FAIL);
    }

    if (ok)
    {
        RECT dst = { 0, 0, (LONG)nvw, (LONG)nvh }; MFARGB border = { 0, 0, 0, 255 };
        engineEx->UpdateVideoStream(nullptr, &dst, &border);
        std::stringstream hs; hs << "0x" << std::hex << (uint64_t)(uintptr_t)swHandle;
        LogLine("[playready] first frame: swap-chain handle " + hs.str() + " " + std::to_string(nvw) + "x" + std::to_string(nvh));
        double startDurSec = engine->GetDuration();
        m_surfaceHandle = swHandle;
        PublishSurface((uint64_t)(uintptr_t)swHandle, (int)nvw, (int)nvh,
                       std::isfinite(startDurSec) && startDurSec > 0.0 ? (int64_t)(startDurSec * 1000.0) : 0);
        winrt::com_ptr<IMFMediaEngineOPMInfo> outputProtection;
        engine->QueryInterface(IID_PPV_ARGS(outputProtection.put()));
        BOOL isConstricted = FALSE;
        // With hardware DRM, Windows can accept every license and then never show a picture, without an error: seen with audio encrypted
        // with cenc, also in Edge
        PictureStall pictureStall(AwakeMs());
        bool hasShownPicture = false;
        // Until the media that the engine needs next has arrived: after the network was too slow or gone, and for a seek
        bool isWaiting = false;
        uint64_t missingSinceMs = 0;
        // Media that Windows never starts with hardware DRM reads all of its audio. That must not look like a slow network, which
        // would hold the media paused and hide that there is no picture: until the first one, only the video counts.
        const auto getEndOfNeededStreams = [&]()
        {
            return isHardwareDrm && !hasShownPicture ? source->m_streams.begin() + 1 : source->m_streams.end();
        };
        const auto isEveryStreamReady = [&]()
        {
            constexpr int64_t kEnoughToPlayOnMs = 2000;
            return std::all_of(source->m_streams.begin(), getEndOfNeededStreams(),
                               [](auto const& stream) { return stream->IsComplete() || stream->AheadDurationMs() >= kEnoughToPlayOnMs; });
        };
        // Until the player stops the session, or the session fails: an engine error after the first frame (a lost
        // device, an output protection failure), a rejected license renewal, or a segment the feeder could not get
        while (!StopRequested() && !m_isFailed.load(std::memory_order_acquire))
        {
            std::this_thread::sleep_for(std::chrono::milliseconds(80));
            const HRESULT engineError = getEngineError();
            if (FAILED(engineError))
            {
                LogLine("[playready] failed during playback, hr=" + HrText(engineError) + ", media engine error code=" + std::to_string((int)notify->errCode));
                SurfaceSessionError(engineError);
                break;
            }
            LONGLONG pts; engine->OnVideoStreamTick(&pts);
            engineEx->UpdateVideoStream(nullptr, nullptr, nullptr);
            DWORD decodedWidth = 0, decodedHeight = 0;
            if (SUCCEEDED(engineEx->GetNativeVideoSize(&decodedWidth, &decodedHeight)))
            {
                m_decodedWidth.store((int32_t)decodedWidth, std::memory_order_release);
                m_decodedHeight.store((int32_t)decodedHeight, std::memory_order_release);
            }
            MF_MEDIA_ENGINE_OPM_STATUS protectionStatus;
            const BOOL wasConstricted = isConstricted;
            if (outputProtection && SUCCEEDED(outputProtection->GetOPMInfo(&protectionStatus, &isConstricted)) && isConstricted != wasConstricted)
                LogLine(isConstricted ? "[playready] the license allows only less detail on this display, because it is not protected"
                                      : "[playready] the video has its full detail");
            PROPVARIANT renderedFrames;
            PropVariantInit(&renderedFrames);
            if (SUCCEEDED(engineEx->GetStatistics(MF_MEDIA_ENGINE_STATISTIC_FRAMES_RENDERED, &renderedFrames)) && renderedFrames.vt == VT_UI4)
                m_renderedFrames.store(renderedFrames.ulVal, std::memory_order_release);
            // The seek gate, re-evaluated against the CURRENT buffer every tick. If the target already lies in both
            // tracks' buffers the gate opens here with no download, so SetCurrentTime fires on this tick instead of
            // waiting for the feeder. The feeder opens the same gate for a target it had to fetch. Media that the startup
            // burst loaded whole has no feeder: nothing more will arrive, so the gate opens for every target, also one at
            // or past the end of a track (Start() repositions to the last keyframe before it, and the streams then end).
            {
                uint64_t pendingSeek = m_seekRequestSeq.load(std::memory_order_acquire);
                if (pendingSeek != m_seekBufferedSeq.load(std::memory_order_acquire) &&
                    pendingSeek != m_seekAppliedSeq.load(std::memory_order_acquire))
                {
                    int64_t targetMs = m_seekMs.load(std::memory_order_acquire);
                    bool videoReady = !streaming || source->m_streams[0]->SegmentAfterRun(targetMs, true) >= 0;
                    bool audioReady = !streaming || source->m_streams.size() < 2 ||
                                      source->m_streams[1]->SegmentAfterRun(targetMs, false) >= 0;
                    if (videoReady && audioReady)
                        m_seekBufferedSeq.store(pendingSeek, std::memory_order_release);
                }
            }
            const uint64_t requestedSeek = m_seekRequestSeq.load(std::memory_order_acquire);
            const bool isSeekTargetMissing = requestedSeek != m_seekAppliedSeq.load(std::memory_order_acquire) &&
                                             requestedSeek != m_seekBufferedSeq.load(std::memory_order_acquire);
            const bool isMissing = isSeekTargetMissing || std::any_of(source->m_streams.begin(), getEndOfNeededStreams(),
                                                                      [](auto const& stream) { return stream->IsStarved(); });
            if (!isMissing) missingSinceMs = 0;
            else if (missingSinceMs == 0) missingSinceMs = AwakeMs();
            // Windows still holds some decoded media, and most requests take less than this
            constexpr uint64_t kUnnoticedMs = 300;
            isWaiting = isMissing ? isWaiting || AwakeMs() - missingSinceMs >= kUnnoticedMs : isWaiting && !isEveryStreamReady();
            const bool isViewerWaiting = isWaiting && m_desiredPlay.load(std::memory_order_acquire) != 0;
            if (!isViewerWaiting) m_waitingSinceMs.store(0, std::memory_order_release);
            else if (m_waitingSinceMs.load(std::memory_order_acquire) == 0) m_waitingSinceMs.store(AwakeMs(), std::memory_order_release);
            ReconcileTransport(engine, engineEx, isWaiting);
            double durSec = engine->GetDuration();
            if (std::isfinite(durSec) && durSec > 0.0)
                m_durationMs.store((int64_t)(durSec * 1000.0), std::memory_order_release);
            const int64_t aheadMs = source->m_streams[0]->AheadDurationMs();
            m_forwardBufferedMs.store(aheadMs, std::memory_order_release);

            const uint32_t frames = m_renderedFrames.load(std::memory_order_acquire);
            hasShownPicture = hasShownPicture || frames > 0;
            // Later on, a slow download of the audio also stops the picture. The first segments of both tracks are here from the start, and
            // media that never starts reads all of its audio.
            const bool isAudioMissing = hasShownPicture && source->m_streams.size() > 1 && source->m_streams[1]->AheadDurationMs() <= 0;
            const bool shouldProgress = m_desiredPlay.load(std::memory_order_acquire) != 0 && aheadMs > 0 && !isAudioMissing && !isWaiting && !engine->IsEnded();
            if (pictureStall.HasStalled(AwakeMs(), isHardwareDrm && shouldProgress, frames))
            {
                LogLine("[playready] hardware DRM shows no picture");
                SurfaceSessionError(HRESULT_FROM_WIN32(ERROR_TIMEOUT));
            }
        }
    }

    // Stop and join the feeder BEFORE tearing the source down. Its streams hold a weak back-pointer to this source, so
    // an append (or an end-of-stream notification) racing with the releases below would touch freed memory. The RAII
    // joiner above remains the backstop for the early-return paths; here it becomes a no-op.
    feedStop.store(true, std::memory_order_release);
    if (feeder.joinable()) feeder.join();

    engine->Shutdown();
    // The player of a session that failed by itself can still be about to show the surface; the next session closes it then
    if (StopRequested()) CloseSurfaceHandle();
    ReleaseLicenseSessions();
    if (engineEx) engineEx->Release();
    if (prot) prot->Release();
    engine->Release();
    needKey->Release(); notify->Release();
    ext->Release();
    factory->Release();
    source = nullptr;
    pm = nullptr;
    ReleaseCdm();
    dxgiMgr->Release(); d3d->Release();
    return ok;
}

HRESULT PlaybackSession::Run(const wchar_t* baseDir, const CtmPlayReadyOpenDesc& desc, CtmLicenseCallback licenseCallback, void* licenseCtx)
{
    // One-shot requests from before the session started are acknowledged, so that they are not applied. Play/pause, the volume and the
    // rate are levels: the latest of each is applied to the new engine.
    m_seekAppliedSeq.store(m_seekRequestSeq.load(std::memory_order_acquire), std::memory_order_release);
    m_seekBufferedSeq.store(m_seekRequestSeq.load(std::memory_order_acquire), std::memory_order_release);
    m_activeVideoRepresentation.store(desc.videoRepresentation);
    m_state.store(1, std::memory_order_release);

    if (desc.mode != 0 || !SegmentTimeline::TryCreate(desc.video, m_openVideoSegments) ||
        (desc.audio.periods && !SegmentTimeline::TryCreate(desc.audio, m_openAudioSegments)))
    {
        LogLine("[playready] invalid open descriptor (unsupported mode, or without segments)");
        SurfaceSessionError(E_INVALIDARG);
        return E_INVALIDARG;
    }

    // Deep-copied: the caller's pointers may not outlive this call
    m_openDurationMs = (std::max)(desc.durationMs, (int64_t)0);
    m_openSurfaceWidth = desc.surfaceWidth;
    m_openSurfaceHeight = desc.surfaceHeight;
    m_openPersistentLicense = desc.persistentLicense != 0;
    m_isLive = desc.isLive != 0;
    m_openStartMs = (std::max)(desc.startMs, (int64_t)0);
    m_startedPosition = StartedPosition(m_openStartMs);
    m_positionMs.store(m_openStartMs, std::memory_order_release);
    if (desc.httpHeaders)      m_openHeaders     = desc.httpHeaders;
    if (desc.licenseServerUrl) m_openLicenseUrl  = desc.licenseServerUrl;
    m_licenseCallback = licenseCallback;
    m_licenseCtx = licenseCtx;
    m_isLicenseRelayOpen.store(true);

    std::wstring root = (baseDir && *baseDir) ? baseDir : DefaultDir();
    CreateDirectoryW(root.c_str(), nullptr);

    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    bool uninit = SUCCEEDED(hr);
    if (FAILED(hr) && hr != RPC_E_CHANGED_MODE)
    {
        LogLine("[playready] CoInitializeEx failed hr=" + HrText(hr));
        SurfaceSessionError(hr);
        return hr;
    }
    hr = MFStartup(MF_VERSION, MFSTARTUP_FULL);
    if (FAILED(hr))
    {
        LogLine("[playready] MFStartup failed hr=" + HrText(hr));
        SurfaceSessionError(hr);
        if (uninit) CoUninitialize();
        return hr;
    }

    bool ok = false;
    // An exception must not leave this DLL: the caller is managed code, and the app would end
    try { ok = RunCustomSourceAttempt(root); }
    catch (winrt::hresult_error const& e) { LogLine("[playready] failed hr=" + HrText(e.code().value)); SurfaceSessionError(e.code().value); }
    catch (std::exception const& e) { LogLine(std::string("[playready] failed: ") + e.what()); SurfaceSessionError(E_OUTOFMEMORY); }
    // An exception skips it
    ReleaseCdm();

    // The managed callback must not be invoked after this call returns (the managed context is freed then): no license
    // request starts from here on, and the ones in flight are waited for. The player cancels its request when it stops
    // the session, so this wait is short unless the session ended on its own during a slow license request.
    m_isLicenseRelayOpen.store(false);
    if (m_licenseRequestsInFlight.load() > 0)
    {
        LogLine("[cdm] waiting for the license request in flight");
        while (m_licenseRequestsInFlight.load() > 0) std::this_thread::sleep_for(std::chrono::milliseconds(20));
    }
    m_licenseCallback = nullptr; m_licenseCtx = nullptr;

    MFShutdown();
    if (uninit) CoUninitialize();
    // A session that failed, or that could not start without being asked to stop, ends in error; a stopped one in Stopped.
    // A failure is stored again: a state stored while the failure was being reported on another thread can have replaced it.
    if (m_isFailed.load(std::memory_order_acquire)) m_state.store(5, std::memory_order_release);
    else if (!ok && !StopRequested()) SurfaceSessionError(E_FAIL);
    else m_state.store(4, std::memory_order_release);
    // A session stopped before its playback started did not fail
    if (ok || (!m_isFailed.load(std::memory_order_acquire) && StopRequested()))
    {
        LogLine("[playready] stopped");
        return S_OK;
    }
    HRESULT failure = (HRESULT)m_errorHr.load(std::memory_order_acquire);
    LogLine("[playready] session failed hr=" + HrText(FAILED(failure) ? failure : E_FAIL));
    return FAILED(failure) ? failure : E_FAIL;
}

// ── Exports ────────────────────────────────────────────────────────────────────────────────────────────────────────
// A session handle owns a reference to its session. CtmPlayReadyRunEx is blocking and runs on one managed MTA background thread. The
// control and snapshot exports are lock-free (but CtmPlayReadySelectVideoRepresentation and CtmPlayReadyUpdateSegments) and safe to call from the UI thread, also before
// CtmPlayReadyRunEx. The caller keeps the handle open until every call with it has returned. A null handle is allowed and does nothing.
using CtmPlayReadySession = std::shared_ptr<PlaybackSession>;

extern "C" __declspec(dllexport) CtmPlayReadySession* __stdcall CtmPlayReadyCreateSession()
{
    // An exception must not leave this DLL
    try { return new CtmPlayReadySession(std::make_shared<PlaybackSession>()); }
    catch (std::exception const&) { return nullptr; }
}

extern "C" __declspec(dllexport) void __stdcall CtmPlayReadyCloseSession(CtmPlayReadySession* session)
{
    delete session;
}

// Returns S_FALSE when the session was stopped before it got here. Call it once for each session.
extern "C" __declspec(dllexport) int __stdcall CtmPlayReadyRunEx(CtmPlayReadySession* session, const wchar_t* baseDir,
                                                                 const CtmPlayReadyOpenDesc* desc,
                                                                 CtmLicenseCallback licenseCallback, void* licenseCtx)
{
    if (!session) return E_INVALIDARG;
    if (!desc || desc->structSize != sizeof(CtmPlayReadyOpenDesc))
    {
        LogLine("[playready] invalid open descriptor (null, or of another version)");
        (*session)->SurfaceSessionError(E_INVALIDARG);
        return E_INVALIDARG;
    }
    // An exception must not leave this DLL. Run catches those of the playback itself, and this one those of what comes before it.
    try { return (*session)->StopRequested() ? S_FALSE : (*session)->Run(baseDir, *desc, licenseCallback, licenseCtx); }
    catch (std::exception const&)
    {
        (*session)->SurfaceSessionError(E_OUTOFMEMORY);
        return E_OUTOFMEMORY;
    }
}

extern "C" __declspec(dllexport) int __stdcall CtmPlayReadyGetSnapshot(CtmPlayReadySession* handle, CtmPlayReadySnapshot* value)
{
    if (!handle || !value) return E_POINTER;
    const PlaybackSession& session = **handle;
    // Read first: ReconcileTransport publishes it after the state and position of the seek (see there)
    value->seekAppliedSeq = session.m_seekAppliedSeq.load(std::memory_order_acquire);
    value->state = session.m_state.load(std::memory_order_acquire);
    value->errorHr = session.m_errorHr.load(std::memory_order_acquire);
    value->handle = session.m_publishedSurface.load(std::memory_order_acquire);
    value->width = session.m_width.load(std::memory_order_acquire);
    value->height = session.m_height.load(std::memory_order_acquire);
    value->positionMs = session.m_positionMs.load(std::memory_order_acquire);
    value->durationMs = session.m_durationMs.load(std::memory_order_acquire);
    value->playAppliedSeq = session.m_playAppliedSeq.load(std::memory_order_acquire);
    value->volumeAppliedSeq = session.m_volumeAppliedSeq.load(std::memory_order_acquire);
    value->rateAppliedSeq = session.m_rateAppliedSeq.load(std::memory_order_acquire);
    return S_OK;
}

static uint64_t NextTransportSeq(std::atomic<uint64_t>& seq)
{
    return seq.fetch_add(1, std::memory_order_acq_rel) + 1;
}

// Adaptive bitrate: the snapshot plus download telemetry, and the representation switch request.
extern "C" __declspec(dllexport) int __stdcall CtmPlayReadyGetSnapshotV2(CtmPlayReadySession* handle, CtmPlayReadySnapshotV2* value, uint32_t size)
{
    if (!handle || !value || size < sizeof(uint32_t)) return E_POINTER;
    const PlaybackSession& session = **handle;
    value->structSize = size;
    if (CTM_SNAPSHOT_HAS(value, size, legacy)) CtmPlayReadyGetSnapshot(handle, &value->legacy);
    if (CTM_SNAPSHOT_HAS(value, size, bytesDownloaded))
        value->bytesDownloaded = session.m_bytesDownloaded.load(std::memory_order_acquire);
    if (CTM_SNAPSHOT_HAS(value, size, forwardBufferedMs))
        value->forwardBufferedMs = session.m_forwardBufferedMs.load(std::memory_order_acquire);
    if (CTM_SNAPSHOT_HAS(value, size, activeVideoRepresentation))
        value->activeVideoRepresentation = session.m_activeVideoRepresentation.load(std::memory_order_acquire);
    if (CTM_SNAPSHOT_HAS(value, size, representationAppliedSeq))
        value->representationAppliedSeq = session.m_videoSwitchAppliedSeq.load(std::memory_order_acquire);
    if (CTM_SNAPSHOT_HAS(value, size, downloadElapsedMs))
        value->downloadElapsedMs = session.m_downloadElapsedMs.load(std::memory_order_acquire);
    if (CTM_SNAPSHOT_HAS(value, size, decodedHeight))
    {
        value->decodedWidth = session.m_decodedWidth.load(std::memory_order_acquire);
        value->decodedHeight = session.m_decodedHeight.load(std::memory_order_acquire);
    }
    if (CTM_SNAPSHOT_HAS(value, size, renderedFrames))
        value->renderedFrames = session.m_renderedFrames.load(std::memory_order_acquire);
    if (CTM_SNAPSHOT_HAS(value, size, wasSwitchLost))
        value->wasSwitchLost = session.m_wasVideoSwitchLost.load(std::memory_order_acquire) ? 1 : 0;
    if (CTM_SNAPSHOT_HAS(value, size, isBehindWindow))
        value->isBehindWindow = session.m_isBehindWindow.load(std::memory_order_acquire) ? 1 : 0;
    return S_OK;
}

// Asks for another representation of the video, with as many segments that start at the same times in the same Periods.
// It can have another key. `keepsBuffer` plays what is buffered first (the connection became too slow); otherwise the new representation replaces it from a few seconds ahead. The returned
// sequence appears in representationAppliedSeq when the switch was made or refused: activeVideoRepresentation tells which.
extern "C" __declspec(dllexport) uint64_t __stdcall CtmPlayReadySelectVideoRepresentation(
    CtmPlayReadySession* handle, int32_t index, const CtmPlayReadyTrack* track, int32_t keepsBuffer)
{
    SegmentTimeline segments;
    // An exception must not leave this DLL. The video then plays on as it is.
    try { if (!handle || index < 0 || !track || !SegmentTimeline::TryCreate(*track, segments)) return 0; }
    catch (std::exception const&) { return 0; }
    PlaybackSession& session = **handle;
    {
        std::lock_guard<std::mutex> lock(session.m_videoSwitchMx);
        session.m_videoSwitch.index = index;
        session.m_videoSwitch.segments = std::move(segments);
        session.m_videoSwitch.keepsBuffer = keepsBuffer != 0;
        session.m_videoSwitchKeepsBuffer.store(keepsBuffer != 0, std::memory_order_release);
    }
    return NextTransportSeq(session.m_videoSwitchRequestSeq);
}

// Gives the session of a broadcast what the server offers now, instead of what it knew: the segments of the video representation
// `videoRepresentation`, which must be the active one, and those of the audio. `isEnded` says that no more follow. Returns 0 when a list
// cannot be used.
extern "C" __declspec(dllexport) int __stdcall CtmPlayReadyUpdateSegments(CtmPlayReadySession* handle, int32_t videoRepresentation,
    const CtmPlayReadyTrack* video, const CtmPlayReadyTrack* audio, int32_t isEnded)
{
    CtmSegmentUpdate update;
    update.videoRepresentation = videoRepresentation;
    update.isEnded = isEnded != 0;
    // An exception must not leave this DLL. The next update brings the segments.
    try
    {
        if (!handle || !video || !SegmentTimeline::TryCreate(*video, update.video)) return 0;
        if (audio && audio->periods && !SegmentTimeline::TryCreate(*audio, update.audio)) return 0;
    }
    catch (std::exception const&) { return 0; }
    PlaybackSession& session = **handle;
    std::lock_guard<std::mutex> lock(session.m_segmentUpdateMx);
    session.m_segmentUpdate = std::move(update);
    NextTransportSeq(session.m_segmentUpdateSeq);
    return 1;
}

// Independent sequence-numbered transport slots. The returned sequence appears in CtmPlayReadySnapshot only after the
// session thread has applied (or, for play/pause, actually reached) the requested state.
extern "C" __declspec(dllexport) uint64_t __stdcall CtmPlayReadyPlay(CtmPlayReadySession* handle)
{
    if (!handle) return 0;
    (*handle)->m_desiredPlay.store(1, std::memory_order_release);
    return NextTransportSeq((*handle)->m_playRequestSeq);
}
extern "C" __declspec(dllexport) uint64_t __stdcall CtmPlayReadyPause(CtmPlayReadySession* handle)
{
    if (!handle) return 0;
    (*handle)->m_desiredPlay.store(0, std::memory_order_release);
    return NextTransportSeq((*handle)->m_playRequestSeq);
}
// Stops the session, whether it is running, still opening, or not started yet
extern "C" __declspec(dllexport) void __stdcall CtmPlayReadyStopSession(CtmPlayReadySession* handle)
{
    if (handle) (*handle)->m_isStopRequested.store(true, std::memory_order_release);
}
// mode: 0 = exact (frame-accurate; the commit of a scrub, or a direct jump), 1 = approximate (nearest keyframe; what a
// scrub/preview wants, with no preroll decode). ONE latest-wins slot either way: seeks are never queued, because MF
// applies queued seeks FIFO and a dragging thumb would leave the pipeline chasing positions the user has already left.
extern "C" __declspec(dllexport) uint64_t __stdcall CtmPlayReadySeekEx(CtmPlayReadySession* handle, int64_t positionMs, int32_t mode)
{
    if (!handle) return 0;
    (*handle)->m_seekMs.store(positionMs < 0 ? 0 : positionMs, std::memory_order_release);
    (*handle)->m_seekMode.store(mode != 0 ? 1 : 0, std::memory_order_release);
    const uint64_t seq = NextTransportSeq((*handle)->m_seekRequestSeq);
    // It says something about the seek before this one: the player must not answer it with another seek
    (*handle)->m_isBehindWindow.store(false, std::memory_order_release);
    return seq;
}
extern "C" __declspec(dllexport) uint64_t __stdcall CtmPlayReadySetVolume(CtmPlayReadySession* handle, double volume)
{
    if (!handle) return 0;
    if (volume < 0.0) volume = 0.0; else if (volume > 1.0) volume = 1.0;
    (*handle)->m_volMilli.store((int64_t)(volume * 1000000.0), std::memory_order_release);
    return NextTransportSeq((*handle)->m_volumeRequestSeq);
}
extern "C" __declspec(dllexport) uint64_t __stdcall CtmPlayReadySetRate(CtmPlayReadySession* handle, double rate)
{
    if (!handle) return 0;
    if (!std::isfinite(rate) || rate <= 0.0) rate = 1.0;
    (*handle)->m_rateMilli.store((int64_t)(rate * 1000000.0), std::memory_order_release);
    return NextTransportSeq((*handle)->m_rateRequestSeq);
}
extern "C" __declspec(dllexport) void __stdcall CtmPlayReadySetVideoWindow(CtmPlayReadySession* handle, void* window)
{
    if (handle) (*handle)->m_videoWindow.store((uint64_t)(uintptr_t)window, std::memory_order_release);
}
