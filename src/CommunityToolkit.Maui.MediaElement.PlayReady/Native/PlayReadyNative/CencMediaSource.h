// Part of CommunityToolkit.Maui.MediaElement.PlayReady.Native.dll (CommunityToolkit.Maui.MediaElement.PlayReady).
// Adapted from christosk92/fluent-gpu (ops/tools/playready-native/CencMediaSource.h), MIT licensed (see
// LICENSE-fluent-gpu.txt).
//
// A fragmented-MP4 / CENC demuxer and a custom IMFMediaSource/IMFMediaStream that emits ENCRYPTED IMFSamples (carrying
// the CENC per-sample attributes) to the media engine's protected pipeline and CDM, like Microsoft's
// MediaEngineEMEUWPSample `CdmMediaSource`. The built-in IMFMediaSourceExtension (MSE) rejects protected byte streams
// (MF_E_UNSUPPORTED_BYTESTREAM_TYPE / MF_E_DRM_UNSUPPORTED), so the content is demuxed in-app instead.
//
// PlayReadyNative.cpp #includes this header after the helpers it uses (LogLine, HrText) and the Media Foundation,
// crypt32 and C++/WinRT headers.
//
// Scope of the demuxer: one track per init segment, H.264 or HEVC video or AAC audio: moov{trak/mdia(mdhd)/minf/stbl/
// stsd(encv|avc1|avc3|hvc1|hev1 → avcC|hvcC, enca|mp4a → esds, + sinf → frma/schm(cenc/cbcs)/schi/tenc)}, pssh (PlayReady
// init data), and per media segment moof{traf/tfhd/tfdt/trun/senc}+mdat.

#pragma once

#include <cstdint>
#include <cstring>
#include <vector>
#include <string>
#include <mutex>
#include <functional>
#include <algorithm>
#include <map>        // per-stream ITA cache (a single slot thrashes once there are two streams)
#include <set>        // announced / ended stream ids
#include <iterator>   // make_move_iterator — appending fetched samples without copying them

// ════════════════════════════════════════════════════════════════════════════════════════════════════════════════
//  Big-endian box reader helpers.
// ════════════════════════════════════════════════════════════════════════════════════════════════════════════════
namespace cenc {

// Media from the network must not exhaust the app's memory: a sample costs far more memory than the one byte it can have in
// a segment, and a keyframe gets a copy of the parameter sets. Real segments stay far below these limits.
static constexpr uint32_t kMaxSamplesPerSegment = 100'000;
static constexpr size_t kMaxParameterSetBytesPerSegment = 16 * 1024 * 1024;
// A key change needs one, so that a real fragment has one or two
static constexpr size_t kMaxKeysPerFragment = 64;
// Times are added, compared and scaled as signed and unsigned 64-bit numbers
static constexpr uint64_t kMaxMediaTicks = 1ULL << 62;

static inline uint32_t rd32(const uint8_t* p) { return ((uint32_t)p[0] << 24) | ((uint32_t)p[1] << 16) | ((uint32_t)p[2] << 8) | p[3]; }
static inline uint16_t rd16(const uint8_t* p) { return (uint16_t)(((uint16_t)p[0] << 8) | p[1]); }
static inline uint64_t rd64(const uint8_t* p) { return ((uint64_t)rd32(p) << 32) | rd32(p + 4); }
static inline uint32_t fourcc(const char* s) { return ((uint32_t)(uint8_t)s[0] << 24) | ((uint32_t)(uint8_t)s[1] << 16) | ((uint32_t)(uint8_t)s[2] << 8) | (uint8_t)s[3]; }

struct Box { uint32_t type; const uint8_t* payload; size_t payloadLen; const uint8_t* boxStart; size_t boxLen; };

// Iterate the top-level boxes within [data,data+len). Full-box version/flags are NOT stripped (payload starts right
// after the 8-byte (or 16-byte for 64-bit size) header); callers strip version/flags themselves where needed.
static void ForEachBox(const uint8_t* data, size_t len, const std::function<void(const Box&)>& fn)
{
    size_t off = 0;
    while (off + 8 <= len)
    {
        uint64_t size = rd32(data + off);
        uint32_t type = rd32(data + off + 4);
        size_t hdr = 8;
        if (size == 1) { if (off + 16 > len) break; size = rd64(data + off + 8); hdr = 16; }
        else if (size == 0) { size = len - off; }
        // size > len - off, not off + size > len: a 64-bit size from the network can wrap the sum past the check
        if (size < hdr || size > len - off) break;
        Box b{ type, data + off + hdr, (size_t)(size - hdr), data + off, (size_t)size };
        fn(b);
        off += (size_t)size;
    }
}

// Find the first child box of a given type inside a parent payload; returns false if absent.
static bool FindBox(const uint8_t* data, size_t len, uint32_t type, Box& out)
{
    bool found = false; Box hit{};
    ForEachBox(data, len, [&](const Box& b) { if (!found && b.type == type) { found = true; hit = b; } });
    if (found) out = hit;
    return found;
}

// ════════════════════════════════════════════════════════════════════════════════════════════════════════════════
//  Parsed init-segment info.
// ════════════════════════════════════════════════════════════════════════════════════════════════════════════════
// Which kind of track an init segment described. DASH addresses every representation as its own single-track file,
// so one InitInfo == one track and there is no multi-track-per-file case to handle.
enum class TrackKind { Video, Audio };

enum class VideoCodec { H264, Hevc };

// The protection schemes of ISO/IEC 23001-7: cenc is AES-CTR, and cbcs AES-CBC of a part of the blocks. Unsupported is for the
// two that hardly any service uses, cens and cbc1.
enum class EncryptionScheme { Cenc, Cbcs, Unsupported };

struct InitInfo
{
    TrackKind kind = TrackKind::Video;
    uint32_t codec4cc = 0;             // original sample format (e.g. 'avc1'/'hvc1'/'mp4a') from frma, else stsd entry type
    VideoCodec videoCodec = VideoCodec::H264;
    std::vector<uint8_t> decoderConfig;   // the AVC or HEVCDecoderConfigurationRecord (from the 'avcC' or 'hvcC' box)
    std::vector<uint8_t> parameterSets;   // SPS+PPS, for HEVC VPS+SPS+PPS, as Annex-B (for MF_MT_MPEG_SEQUENCE_HEADER)
    uint32_t width = 0, height = 0;
    // ── audio (mp4a/enca) ───────────────────────────────────────────────────────────────────────────────────────────
    uint32_t channels = 0;             // AudioSampleEntry channelcount
    uint32_t sampleRate = 0;           // AudioSampleEntry samplerate (integer part of the 16.16 fixed-point field)
    uint32_t bitsPerSample = 16;       // AudioSampleEntry samplesize
    uint32_t avgBitrate = 0;           // esds DecoderConfigDescriptor avgBitrate (bits/s), 0 when absent
    std::vector<uint8_t> asc;          // AudioSpecificConfig (esds → DecoderSpecificInfo) — AAC's real configuration
    uint64_t timescale = 90000;        // media timescale (mdhd)
    EncryptionScheme scheme = EncryptionScheme::Cenc;
    bool encrypted = false;
    uint8_t kid[16] = {};              // tenc default_KID
    uint8_t perSampleIvSize = 8;       // tenc default_Per_Sample_IV_Size (0 => constant IV)
    uint8_t cryptByteBlock = 0, skipByteBlock = 0; // cbcs pattern
    std::vector<uint8_t> constIv;      // tenc default constant IV (when perSampleIvSize == 0)
    std::vector<uint8_t> pssh;         // concatenated pssh box(es) — the "cenc" init data for GenerateRequest
    std::vector<uint8_t> manifestPssh; // the PlayReady header of the manifest in a pssh box, see ChooseInitData
    std::vector<std::vector<uint8_t>> encryptionGroups;   // the 'seig' entries of stbl, which the fragments can refer to
    bool isFromEncryptionGroup = false;                   // see ReadEncryptionGroup: pssh can then be for another key
    uint8_t nalLenSize = 4;            // NAL length prefix size (from decoderConfig)
    int64_t editMediaTime = 0;         // media time that presentation time 0 shows (edts/elst), in media timescale ticks
    uint32_t trackId = 0;              // tkhd track_ID, to pick this track's trex
    // trex (moov/mvex): the sample defaults of every fragment whose tfhd and trun leave them out
    uint32_t defaultSampleDuration = 0, defaultSampleSize = 0, defaultSampleFlags = 0;
    uint32_t defaultSampleEntry = 0;
    std::vector<bool> areEntriesEncrypted;   // of each sample entry of stsd, which the fragments refer to from 1
    std::shared_ptr<const InitInfo> clearFormat;   // of the samples of an unencrypted entry, when the track has an encrypted one too
};

// Appends the NAL units at `p` of a decoder configuration record, each after its 16-bit length, to the parameter sets of `info`,
// or skips them. Returns false when one is not inside the record.
static bool TryReadNalUnits(const std::vector<uint8_t>& record, size_t& p, int count, bool isParameterSet, InitInfo& info)
{
    static const uint8_t startCode[4] = { 0, 0, 0, 1 };
    for (int i = 0; i < count; i++)
    {
        if (p + 2 > record.size()) return false;
        const size_t length = rd16(&record[p]);
        p += 2;
        if (length > record.size() - p) return false;
        if (isParameterSet && length > 0)
        {
            info.parameterSets.insert(info.parameterSets.end(), startCode, startCode + sizeof(startCode));
            info.parameterSets.insert(info.parameterSets.end(), record.begin() + p, record.begin() + p + length);
        }
        p += length;
    }
    return true;
}

// Reads an AVCDecoderConfigurationRecord (ISO/IEC 14496-15 5.3.3)
static void ReadAvcConfig(InitInfo& info)
{
    const auto& record = info.decoderConfig;
    if (record.size() < 7) return;
    info.nalLenSize = (uint8_t)((record[4] & 0x03) + 1);
    size_t p = 6;
    if (!TryReadNalUnits(record, p, record[5] & 0x1F, true, info) || p >= record.size()) return;
    const int ppsCount = record[p++];
    TryReadNalUnits(record, p, ppsCount, true, info);
}

// Reads an HEVCDecoderConfigurationRecord (ISO/IEC 14496-15 8.3.3)
static void ReadHevcConfig(InitInfo& info)
{
    constexpr uint8_t firstParameterSetType = 32, lastParameterSetType = 34;   // VPS, SPS and PPS
    const auto& record = info.decoderConfig;
    if (record.size() < 23) return;
    info.nalLenSize = (uint8_t)((record[21] & 0x03) + 1);
    const int arrayCount = record[22];
    size_t p = 23;
    for (int i = 0; i < arrayCount && p + 3 <= record.size(); i++)
    {
        const uint8_t type = record[p] & 0x3F;
        const int count = rd16(&record[p + 1]);
        p += 3;
        // Encoders also store SEI messages here, such as x265 its 2 KB of settings, which each keyframe would repeat
        const bool isParameterSet = type >= firstParameterSetType && type <= lastParameterSetType;
        if (!TryReadNalUnits(record, p, count, isParameterSet, info)) return;
    }
}

// Parse tenc (Track Encryption box) — the CENC defaults.
static void ParseTenc(const Box& tenc, InitInfo& info)
{
    const uint8_t* p = tenc.payload; size_t n = tenc.payloadLen;
    if (n < 8) return;
    uint8_t version = p[0];
    // p[1..3] flags. p[4] reserved. p[5]: (v0) reserved | (v>0) crypt<<4|skip. p[6] default_isProtected. p[7] iv size.
    if (version > 0) { info.cryptByteBlock = p[5] >> 4; info.skipByteBlock = p[5] & 0x0F; }
    info.encrypted = p[6] != 0;
    info.perSampleIvSize = p[7];
    if (n >= 8 + 16) memcpy(info.kid, p + 8, 16);
    size_t off = 8 + 16;
    if (info.perSampleIvSize == 0 && off < n)
    {
        uint8_t civLen = p[off++];
        if (off + civLen <= n) info.constIv.assign(p + off, p + off + civLen);
    }
}

// The scheme that a schm box names
static EncryptionScheme ReadScheme(const Box& schm)
{
    if (schm.payloadLen < 8) return EncryptionScheme::Cenc;
    const uint32_t schemeType = rd32(schm.payload + 4);   // after version and flags
    return schemeType == fourcc("cenc") ? EncryptionScheme::Cenc
         : schemeType == fourcc("cbcs") ? EncryptionScheme::Cbcs
         : EncryptionScheme::Unsupported;
}

// Parse a VisualSampleEntry (encv/avc1/avc3/hvc1/hev1): width/height + walk child boxes for avcC or hvcC + sinf.
static void ParseVisualSampleEntry(const Box& entry, InitInfo& info)
{
    const uint8_t* p = entry.payload; size_t n = entry.payloadLen;
    if (n < 78) return;
    info.width = rd16(p + 24);
    info.height = rd16(p + 26);
    // Child boxes begin at offset 78 of the VisualSampleEntry payload.
    const uint8_t* kids = p + 78; size_t klen = n - 78;
    ForEachBox(kids, klen, [&](const Box& b) {
        if (b.type == fourcc("avcC") || b.type == fourcc("hvcC"))
        {
            info.videoCodec = b.type == fourcc("hvcC") ? VideoCodec::Hevc : VideoCodec::H264;
            info.decoderConfig.assign(b.payload, b.payload + b.payloadLen);
        }
        else if (b.type == fourcc("sinf"))
        {
            Box frma, schm, schi, tenc;
            if (FindBox(b.payload, b.payloadLen, fourcc("frma"), frma) && frma.payloadLen >= 4)
                info.codec4cc = rd32(frma.payload);
            if (FindBox(b.payload, b.payloadLen, fourcc("schm"), schm)) info.scheme = ReadScheme(schm);
            if (FindBox(b.payload, b.payloadLen, fourcc("schi"), schi))
                if (FindBox(schi.payload, schi.payloadLen, fourcc("tenc"), tenc)) ParseTenc(tenc, info);
        }
    });
}

// Walk an MPEG-4 ES_Descriptor (the 'esds' box payload) down to the DecoderSpecificInfo, which for AAC IS the
// AudioSpecificConfig — the two bytes that tell the decoder the real object type, sample rate and channel configuration.
// Descriptor lengths use the 7-bit continuation encoding (top bit = "another length byte follows"), and getting that
// wrong yields a silently empty config rather than an error, which is why the walk is explicit here.
static void ParseEsds(const Box& esds, InitInfo& info)
{
    const uint8_t* p = esds.payload; size_t n = esds.payloadLen;
    if (n < 5) return;
    size_t o = 4;   // version + flags

    auto readTag = [&](uint8_t& tag, size_t& len) -> bool {
        if (o >= n) return false;
        tag = p[o++];
        len = 0;
        for (int i = 0; i < 4 && o < n; i++)
        {
            uint8_t b = p[o++];
            len = (len << 7) | (b & 0x7F);
            if ((b & 0x80) == 0) break;
        }
        return o + len <= n || o <= n;   // tolerate a slightly over-declared length
    };

    uint8_t tag = 0; size_t len = 0;
    if (!readTag(tag, len) || tag != 0x03 /*ES_DescrTag*/) return;
    if (o + 3 > n) return;
    uint8_t esFlags = p[o + 2];
    o += 3;                                        // ES_ID(2) + flags(1)
    if (esFlags & 0x80) o += 2;                    // streamDependenceFlag → dependsOn_ES_ID
    if (esFlags & 0x40) { if (o >= n) return; o += 1 + p[o]; }   // URL_Flag → length-prefixed URL
    if (esFlags & 0x20) o += 2;                    // OCRstreamFlag → OCR_ES_Id

    if (!readTag(tag, len) || tag != 0x04 /*DecoderConfigDescrTag*/) return;
    if (o + 13 > n) return;
    info.avgBitrate = rd32(p + o + 9);
    o += 13;                                       // objectType(1) + streamType/bufferSize(4) + max(4) + avg(4)

    if (!readTag(tag, len) || tag != 0x05 /*DecSpecificInfoTag*/) return;
    if (len == 0 || o + len > n) return;
    info.asc.assign(p + o, p + o + len);
}

// Parse an AudioSampleEntry (mp4a/enca). Its fixed header is 28 bytes — HALF the VisualSampleEntry's 78 — and child
// boxes (esds, sinf) begin there; using the visual offset silently reads past the entry and finds nothing.
static void ParseAudioSampleEntry(const Box& entry, InitInfo& info)
{
    const uint8_t* p = entry.payload; size_t n = entry.payloadLen;
    if (n < 28) return;
    // 0..5 reserved, 6..7 data_reference_index, 8..15 reserved,
    // 16..17 channelcount, 18..19 samplesize, 20..21 pre_defined, 22..23 reserved, 24..27 samplerate (16.16 fixed).
    info.channels = rd16(p + 16);
    info.bitsPerSample = rd16(p + 18);
    info.sampleRate = rd16(p + 24);   // integer part; fractional part is always 0 in practice
    const uint8_t* kids = p + 28; size_t klen = n - 28;
    ForEachBox(kids, klen, [&](const Box& b) {
        if (b.type == fourcc("esds")) ParseEsds(b, info);
        else if (b.type == fourcc("wave"))   // QuickTime nesting: esds one level deeper
            ForEachBox(b.payload, b.payloadLen, [&](const Box& w) { if (w.type == fourcc("esds")) ParseEsds(w, info); });
        else if (b.type == fourcc("sinf"))
        {
            Box frma, schm, schi, tenc;
            if (FindBox(b.payload, b.payloadLen, fourcc("frma"), frma) && frma.payloadLen >= 4)
                info.codec4cc = rd32(frma.payload);
            if (FindBox(b.payload, b.payloadLen, fourcc("schm"), schm)) info.scheme = ReadScheme(schm);
            if (FindBox(b.payload, b.payloadLen, fourcc("schi"), schi))
                if (FindBox(schi.payload, schi.payloadLen, fourcc("tenc"), tenc)) ParseTenc(tenc, info);
        }
    });
}

static void ParseStsd(const Box& stsd, InitInfo& info)
{
    // stsd: version/flags(4) + entry_count(4) + entries.
    if (stsd.payloadLen < 8) return;
    const uint8_t* entries = stsd.payload + 8; size_t elen = stsd.payloadLen - 8;
    // Packagers that leave the start of the media unencrypted write two entries, which differ only in that. The track is described
    // by the encrypted one: the license is for its key.
    ForEachBox(entries, elen, [&](const Box& b) { info.areEntriesEncrypted.push_back(b.type == fourcc("encv") || b.type == fourcc("enca")); });
    const auto firstEncrypted = std::find(info.areEntriesEncrypted.begin(), info.areEntriesEncrypted.end(), true);
    size_t skippedEntries = firstEncrypted == info.areEntriesEncrypted.end() ? 0 : (size_t)(firstEncrypted - info.areEntriesEncrypted.begin());
    bool done = false;
    ForEachBox(entries, elen, [&](const Box& b) {
        if (done) return;
        if (skippedEntries > 0) { skippedEntries--; return; }
        if (b.type == fourcc("encv") || b.type == fourcc("avc1") || b.type == fourcc("avc3") || b.type == fourcc("hvc1") || b.type == fourcc("hev1"))
        {
            info.kind = TrackKind::Video;
            if (info.codec4cc == 0 && b.type != fourcc("encv")) info.codec4cc = b.type;
            ParseVisualSampleEntry(b, info);
            done = true;
        }
        else if (b.type == fourcc("enca") || b.type == fourcc("mp4a"))
        {
            // The audio track. 'enca' is the CENC-protected wrapper whose sinf/frma names the real format.
            info.kind = TrackKind::Audio;
            if (info.codec4cc == 0 && b.type != fourcc("enca")) info.codec4cc = b.type;
            ParseAudioSampleEntry(b, info);
            done = true;
        }
    });
}

// Appends the entries for the encryption ('seig') of the sgpd boxes in `parent` (ISO/IEC 14496-12 8.9.3)
static void ReadEncryptionGroups(const Box& parent, std::vector<std::vector<uint8_t>>& groups)
{
    constexpr size_t shortestEntry = 20;
    ForEachBox(parent.payload, parent.payloadLen, [&](const Box& b) {
        if (b.type != fourcc("sgpd") || b.payloadLen < 12 || rd32(b.payload + 4) != fourcc("seig")) return;
        const uint8_t version = b.payload[0];
        const uint8_t* const end = b.payload + b.payloadLen;
        const uint8_t* p = b.payload + 8;
        uint32_t defaultLength = version == 0 ? (uint32_t)shortestEntry : 0;
        if (version >= 1) { defaultLength = rd32(p); p += 4; }
        if (version >= 2 && end - p >= 4) p += 4;   // default_group_description_index
        if (end - p < 4) return;
        const uint32_t count = rd32(p); p += 4;
        for (uint32_t i = 0; i < count; i++)
        {
            size_t length = defaultLength;
            if (length == 0)
            {
                if (end - p < 4) return;
                length = rd32(p); p += 4;
            }
            // Version 0 does not say how long an entry is: a constant IV can follow
            if (version == 0 && (size_t)(end - p) > length && p[2] != 0 && p[3] == 0) length += 1 + p[length];
            if (length < shortestEntry || length > (size_t)(end - p)) return;
            groups.emplace_back(p, p + length);
            p += length;
        }
    });
}

// The format of samples that an entry of ReadEncryptionGroups gives another encryption than the default of their track (ISO/IEC
// 23001-7 6): this is how a service changes the key during a program. Null when the entry is not usable.
static std::shared_ptr<const InitInfo> ReadEncryptionGroup(const std::vector<uint8_t>& entry, const InitInfo& info, const std::vector<uint8_t>& pssh)
{
    auto format = std::make_shared<InitInfo>(info);
    // reserved(1), crypt and skip byte block(1), isProtected(1), Per_Sample_IV_Size(1), KID(16), and maybe the size of a constant IV(1) and the IV
    format->cryptByteBlock = entry[1] >> 4;
    format->skipByteBlock = entry[1] & 0x0F;
    format->encrypted = entry[2] != 0;
    format->perSampleIvSize = entry[3];
    memcpy(format->kid, entry.data() + 4, sizeof(format->kid));
    format->constIv.clear();
    if (format->encrypted && format->perSampleIvSize == 0 && entry.size() > 20 && entry.size() - 21 >= entry[20])
        format->constIv.assign(entry.begin() + 21, entry.begin() + 21 + entry[20]);
    format->pssh = pssh;
    format->isFromEncryptionGroup = true;
    const size_t ivSize = format->perSampleIvSize != 0 ? format->perSampleIvSize : format->constIv.size();
    return !format->encrypted || ivSize == 8 || ivSize == 16 ? format : nullptr;
}

// Parse the whole init segment (moov + any pssh).
static bool ParseInit(const std::vector<uint8_t>& data, InitInfo& info)
{
    Box moov;
    if (!FindBox(data.data(), data.size(), fourcc("moov"), moov)) return false;
    // Collect pssh boxes at moov level (PlayReady init data for GenerateRequest).
    ForEachBox(moov.payload, moov.payloadLen, [&](const Box& b) {
        if (b.type == fourcc("pssh")) info.pssh.insert(info.pssh.end(), b.boxStart, b.boxStart + b.boxLen);
    });
    // trak → mdia → (mdhd timescale) + minf → stbl → stsd.
    bool ok = false;
    ForEachBox(moov.payload, moov.payloadLen, [&](const Box& trak) {
        if (trak.type != fourcc("trak")) return;
        Box mdia;
        if (!FindBox(trak.payload, trak.payloadLen, fourcc("mdia"), mdia)) return;
        Box tkhd;
        if (FindBox(trak.payload, trak.payloadLen, fourcc("tkhd"), tkhd) && tkhd.payloadLen >= 24)
        {
            // version/flags(4), then 64-bit (v1) or 32-bit (v0) creation and modification times, then the track_ID
            info.trackId = rd32(tkhd.payload + (tkhd.payload[0] == 1 ? 20 : 12));
        }
        Box mdhd;
        if (FindBox(mdia.payload, mdia.payloadLen, fourcc("mdhd"), mdhd) && mdhd.payloadLen >= 16)
        {
            // version/flags(4), then 64-bit (v1) or 32-bit (v0) creation and modification times, then the timescale
            uint8_t v = mdhd.payload[0];
            if (v == 1 && mdhd.payloadLen >= 24) info.timescale = rd32(mdhd.payload + 4 + 16);
            else if (v != 1) info.timescale = rd32(mdhd.payload + 4 + 8);
        }
        // The edit list says which media time is presented at 0: the composition offset of the first frame with B-frames, the
        // priming of AAC. Presenting the media times as they are would shift each track by its own amount, the picture behind
        // the sound (83 ms of video against 23 ms of audio on the Axinom vectors), and leave no frame at 0 for a seek to it.
        // Only the first edit that is not empty (media_time -1) is applied: an empty edit delays the whole track, which DASH
        // content does not do.
        Box edts, elst;
        if (FindBox(trak.payload, trak.payloadLen, fourcc("edts"), edts) &&
            FindBox(edts.payload, edts.payloadLen, fourcc("elst"), elst) && elst.payloadLen >= 8)
        {
            const uint8_t v = elst.payload[0];
            const uint32_t entries = rd32(elst.payload + 4);
            const size_t entrySize = v == 1 ? 20 : 12;
            const uint8_t* entry = elst.payload + 8;
            for (uint32_t e = 0; e < entries && (size_t)(entry - elst.payload) + entrySize <= elst.payloadLen; e++, entry += entrySize)
            {
                const int64_t mediaTime = v == 1 ? (int64_t)rd64(entry + 8) : (int64_t)(int32_t)rd32(entry + 4);
                if (mediaTime < 0 || (uint64_t)mediaTime > kMaxMediaTicks) continue;
                info.editMediaTime = mediaTime;
                break;
            }
        }
        Box minf, stbl, stsd;
        if (FindBox(mdia.payload, mdia.payloadLen, fourcc("minf"), minf) &&
            FindBox(minf.payload, minf.payloadLen, fourcc("stbl"), stbl) &&
            FindBox(stbl.payload, stbl.payloadLen, fourcc("stsd"), stsd))
        {
            ParseStsd(stsd, info);
            ReadEncryptionGroups(stbl, info.encryptionGroups);
            // Validate against the kind actually found: a video track needs its avcC or hvcC, an audio track its
            // AudioSpecificConfig + sample rate. Validating audio against the VIDEO rule is how an audio init segment
            // gets reported as "no usable sample entry" even when it parsed perfectly.
            ok = info.kind == TrackKind::Video
                     ? (info.width > 0 && !info.decoderConfig.empty())
                     : (info.sampleRate > 0 && !info.asc.empty());
        }
    });
    // Packagers may write a fragment's constant sample duration only here and leave it out of tfhd and trun (GPAC does by
    // default; ISO/IEC 14496-12 8.8.3, 8.8.7). Without it every sample of such a segment would get duration 0 and one time.
    Box mvex;
    if (FindBox(moov.payload, moov.payloadLen, fourcc("mvex"), mvex))
    {
        // This track's trex, else the first: a DASH init segment has one track
        bool haveAnyTrex = false, haveTrackTrex = false;
        ForEachBox(mvex.payload, mvex.payloadLen, [&](const Box& trex) {
            // version/flags(4), track_ID(4), default_sample_description_index(4), duration(4), size(4), flags(4)
            if (haveTrackTrex || trex.type != fourcc("trex") || trex.payloadLen < 24) return;
            const uint32_t trexTrackId = rd32(trex.payload + 4);
            if (haveAnyTrex && trexTrackId != info.trackId) return;
            info.defaultSampleEntry = rd32(trex.payload + 8);
            info.defaultSampleDuration = rd32(trex.payload + 12);
            info.defaultSampleSize = rd32(trex.payload + 16);
            info.defaultSampleFlags = rd32(trex.payload + 20);
            haveAnyTrex = true;
            haveTrackTrex = trexTrackId == info.trackId;
        });
    }
    if (ok && info.editMediaTime != 0)
        LogLine(std::string("[cenc] ") + (info.kind == TrackKind::Video ? "video" : "audio") + " edit list starts at media time " +
                std::to_string(info.editMediaTime) + "/" + std::to_string(info.timescale));
    if (ok && info.kind == TrackKind::Video) info.videoCodec == VideoCodec::Hevc ? ReadHevcConfig(info) : ReadAvcConfig(info);
    // Windows' decryptor is given the IVs as they are, and CENC has IVs of 8 and 16 bytes only (ISO/IEC 23001-7)
    const size_t ivSize = info.perSampleIvSize != 0 ? info.perSampleIvSize : info.constIv.size();
    if (ok && info.encrypted && ivSize != 8 && ivSize != 16)
    {
        LogLine("[cenc] unusable IV size " + std::to_string(ivSize));
        ok = false;
    }
    if (info.timescale == 0) info.timescale = info.kind == TrackKind::Audio ? 48000 : 90000;
    if (info.encrypted && std::find(info.areEntriesEncrypted.begin(), info.areEntriesEncrypted.end(), false) != info.areEntriesEncrypted.end())
    {
        auto clear = std::make_shared<InitInfo>(info);
        clear->encrypted = false;
        clear->perSampleIvSize = 0;
        clear->constIv.clear();
        info.clearFormat = clear;
    }
    return ok;
}

// ════════════════════════════════════════════════════════════════════════════════════════════════════════════════
//  Parsed sample (one access unit) with its CENC metadata.
// ════════════════════════════════════════════════════════════════════════════════════════════════════════════════
struct Subsample { uint32_t clearBytes; uint32_t encBytes; };
struct Sample
{
    std::vector<uint8_t> data;                 // for video Annex-B, converted byte-for-byte from the length-prefixed NALs of MP4
    std::vector<uint8_t> iv;                   // CENC IV, preserved at the tenc-declared size (normally 8 bytes)
    std::vector<Subsample> subsamples;         // clear/encrypted byte runs (empty => whole-sample encrypted)
    // In ticks of the media timescale, as ParseSegment reads them, until PlaceOnTimeline turns them into units of 100 ns
    // of the presentation: the streams hold samples of several Periods, which can differ in timescale.
    uint64_t timeTicks = 0;                    // presentation time
    uint64_t decodeTicks = 0;                  // decode time (DTS; differs for B frames)
    uint64_t durTicks = 0;
    bool keyframe = false;
    bool encrypted = false;
    // From PlaceOnTimeline
    int segment = 0;                           // the index in the track of the segment that has the sample
    bool startsSegment = false;
    // Of the Period and the representation that the sample is from. ParseSegment only sets it when the sample has its own encryption.
    std::shared_ptr<const InitInfo> format;
};

// Media Foundation's H.264 and HEVC decoders consume Annex-B access units (start-code-prefixed NALs), while ISO BMFF stores
// length-prefixed NALs (AVCC and HVCC). For the common four-byte MP4 NAL length field the conversion is exactly
// size preserving: replace each big-endian length with 00 00 00 01. That is crucial for CENC because the IV and the
// clear/encrypted subsample mapping describe byte offsets in this same buffer; inserting/removing bytes would corrupt
// those ranges. CENC video leaves the NAL length fields clear, so they remain readable before decryption.
static bool ConvertToAnnexBInPlace(Sample& sample, uint8_t nalLenSize)
{
    if (nalLenSize != 4) return false; // Only four-byte NAL lengths (the common case) are supported.

    auto rangeIsClear = [&](size_t begin, size_t len) {
        if (!sample.encrypted) return true;
        size_t cursor = 0;
        for (auto const& ss : sample.subsamples)
        {
            if (begin >= cursor && begin + len <= cursor + ss.clearBytes) return true;
            cursor += (size_t)ss.clearBytes + ss.encBytes;
        }
        return false;
    };

    size_t off = 0;
    while (off + 4 <= sample.data.size())
    {
        if (!rangeIsClear(off, 4)) return false;
        uint32_t nalBytes = rd32(sample.data.data() + off);
        if (nalBytes == 0 || (uint64_t)off + 4 + nalBytes > sample.data.size()) return false;
        sample.data[off + 0] = 0;
        sample.data[off + 1] = 0;
        sample.data[off + 2] = 0;
        sample.data[off + 3] = 1;
        off += 4 + nalBytes;
    }
    return off == sample.data.size();
}

// What the fragments of one segment have used of its limits
struct SegmentUsage
{
    size_t samples = 0;
    size_t sampleBytes = 0;
    size_t parameterSetBytes = 0;
};

// One trun box: samples whose data follows each other
struct TrackRun
{
    uint32_t flags = 0;
    uint32_t sampleCount = 0;
    const uint8_t* records = nullptr;          // the fields of each sample that the flags announce
    bool haveDataOffset = false;
    int32_t dataOffset = 0;
    bool haveFirstSampleFlags = false;
    uint32_t firstSampleFlags = 0;
};

// Returns false when a field that the trun announces is not inside the box.
static bool TryReadTrackRun(const Box& trun, TrackRun& run)
{
    if (trun.payloadLen < 8) return false;
    run.flags = rd32(trun.payload) & 0x00FFFFFF;
    run.sampleCount = rd32(trun.payload + 4);
    run.haveDataOffset = (run.flags & 0x000001) != 0;
    run.haveFirstSampleFlags = (run.flags & 0x000004) != 0;
    const size_t header = 8 + (run.haveDataOffset ? 4 : 0) + (run.haveFirstSampleFlags ? 4 : 0);
    const size_t recordSize = ((run.flags & 0x000100) ? 4 : 0) + ((run.flags & 0x000200) ? 4 : 0) +
                              ((run.flags & 0x000400) ? 4 : 0) + ((run.flags & 0x000800) ? 4 : 0);
    if (trun.payloadLen < header || (uint64_t)run.sampleCount * recordSize > trun.payloadLen - header) return false;
    const uint8_t* p = trun.payload + 8;
    if (run.haveDataOffset) { run.dataOffset = (int32_t)rd32(p); p += 4; }
    if (run.haveFirstSampleFlags) { run.firstSampleFlags = rd32(p); p += 4; }
    run.records = p;
    return true;
}

// Finds the format of the samples in `traf` that have another encryption than the default of their track, by their index in the
// fragment. Returns false when a sample refers to an encryption that is not there: it would be decrypted with the wrong key.
static bool TryReadSampleFormats(const Box& moof, const Box& traf, const InitInfo& info, size_t sampleCount,
                                 std::vector<std::shared_ptr<const InitInfo>>& formats)
{
    constexpr uint32_t firstLocalIndex = 0x10001;   // an index from here on counts the entries of this fragment, and a lower one those of stbl
    Box sbgp{};
    ForEachBox(traf.payload, traf.payloadLen, [&](const Box& b) {
        if (b.type == fourcc("sbgp") && b.payloadLen >= 12 && rd32(b.payload + 4) == fourcc("seig")) sbgp = b;
    });
    if (!sbgp.payload) return true;

    std::vector<std::vector<uint8_t>> localGroups;
    ReadEncryptionGroups(traf, localGroups);
    std::vector<uint8_t> pssh;
    ForEachBox(moof.payload, moof.payloadLen, [&](const Box& b) {
        if (b.type == fourcc("pssh")) pssh.insert(pssh.end(), b.boxStart, b.boxStart + b.boxLen);
    });

    const uint8_t* const end = sbgp.payload + sbgp.payloadLen;
    const uint8_t* p = sbgp.payload + (sbgp.payload[0] == 1 ? 12 : 8);   // version 1 has a grouping_type_parameter
    if (end - p < 4) return false;
    const uint32_t count = rd32(p); p += 4;
    if (count > (size_t)(end - p) / 8) return false;
    std::map<uint32_t, std::shared_ptr<const InitInfo>> formatOfIndex;
    for (uint32_t i = 0; i < count; i++, p += 8)
    {
        const size_t groupSampleCount = (std::min)((size_t)rd32(p), sampleCount - formats.size());
        const uint32_t index = rd32(p + 4);
        if (index != 0 && formatOfIndex.count(index) == 0)
        {
            const bool isLocal = index >= firstLocalIndex;
            const auto& groups = isLocal ? localGroups : info.encryptionGroups;
            const size_t position = index - (isLocal ? firstLocalIndex : 1);
            const auto format = position < groups.size() ? ReadEncryptionGroup(groups[position], info, pssh) : nullptr;
            if (!format || formatOfIndex.size() >= kMaxKeysPerFragment)
            {
                LogLine("[cenc] the encryption of a sample group is missing or not usable");
                return false;
            }
            formatOfIndex.emplace(index, format);
        }
        formats.insert(formats.end(), groupSampleCount, index != 0 ? formatOfIndex[index] : nullptr);
    }
    return true;
}

// Append the samples of one fragment, given its moof. Returns false when it cannot be read to its end: the segment ends there,
// because what follows a gap could play at the wrong time.
static bool TryParseFragment(const std::vector<uint8_t>& seg, const Box& moof, const InitInfo& info, std::vector<Sample>& out,
                             uint64_t& runningDecodeTicks, SegmentUsage& usage)
{
    const size_t moofAbs = (size_t)(moof.boxStart - seg.data());
    Box traf;
    if (!FindBox(moof.payload, moof.payloadLen, fourcc("traf"), traf)) return false;

    // tfhd — defaults + base offset flags.
    uint32_t defSampleDur = info.defaultSampleDuration, defSampleSize = info.defaultSampleSize, defSampleFlags = info.defaultSampleFlags;
    uint32_t sampleEntry = info.defaultSampleEntry;
    bool defaultBaseIsMoof = false; uint64_t baseDataOffset = 0; bool haveBaseDataOffset = false;
    Box tfhd;
    if (FindBox(traf.payload, traf.payloadLen, fourcc("tfhd"), tfhd) && tfhd.payloadLen >= 8)
    {
        uint32_t flags = rd32(tfhd.payload) & 0x00FFFFFF;
        // Every optional field the flags announce must be inside the box: segments come from the network
        size_t need = 8 + ((flags & 0x000001) ? 8 : 0) + ((flags & 0x000002) ? 4 : 0) + ((flags & 0x000008) ? 4 : 0) +
                      ((flags & 0x000010) ? 4 : 0) + ((flags & 0x000020) ? 4 : 0);
        if (tfhd.payloadLen < need) return false;
        const uint8_t* p = tfhd.payload + 8; // skip version/flags(4) + track_ID(4)
        if (flags & 0x000001) { baseDataOffset = rd64(p); haveBaseDataOffset = true; p += 8; }
        if (flags & 0x000002) { sampleEntry = rd32(p); p += 4; }
        if (flags & 0x000008) { defSampleDur = rd32(p); p += 4; }
        if (flags & 0x000010) { defSampleSize = rd32(p); p += 4; }
        if (flags & 0x000020) { defSampleFlags = rd32(p); p += 4; }
        defaultBaseIsMoof = (flags & 0x020000) != 0;
    }

    // tfdt — base media decode time (optional).
    Box tfdt;
    if (FindBox(traf.payload, traf.payloadLen, fourcc("tfdt"), tfdt) && tfdt.payloadLen >= 8)
    {
        if (tfdt.payload[0] != 1) runningDecodeTicks = rd32(tfdt.payload + 4);
        else if (tfdt.payloadLen >= 12)
        {
            const uint64_t decodeTime = rd64(tfdt.payload + 4);
            if (decodeTime > kMaxMediaTicks) return false;
            runningDecodeTicks = decodeTime;
        }
    }

    // trun — per-sample sizes/durations/flags/composition offsets.
    std::vector<TrackRun> runs;
    bool areRunsReadable = true;
    size_t sampleCount = 0;
    ForEachBox(traf.payload, traf.payloadLen, [&](const Box& b) {
        if (b.type != fourcc("trun") || !areRunsReadable) return;
        TrackRun run;
        // Without per-sample fields nothing in the box limits the count. Each sample has at least one byte: the sample loop stops at an empty one
        areRunsReadable = TryReadTrackRun(b, run) && run.sampleCount <= (std::min)(seg.size(), (size_t)kMaxSamplesPerSegment) - usage.samples;
        if (!areRunsReadable) return;
        usage.samples += run.sampleCount;
        sampleCount += run.sampleCount;
        runs.push_back(run);
    });
    if (!areRunsReadable) return false;

    std::vector<std::shared_ptr<const InitInfo>> sampleFormats;
    if (!TryReadSampleFormats(moof, traf, info, sampleCount, sampleFormats)) return false;
    if (info.clearFormat && sampleEntry >= 1 && sampleEntry <= info.areEntriesEncrypted.size() && !info.areEntriesEncrypted[sampleEntry - 1])
    {
        sampleFormats.resize(sampleCount);
        std::replace(sampleFormats.begin(), sampleFormats.end(), std::shared_ptr<const InitInfo>(), info.clearFormat);
    }
    const auto encryptionOf = [&](size_t index) -> const InitInfo&
    {
        return index < sampleFormats.size() && sampleFormats[index] ? *sampleFormats[index] : info;
    };

    // senc — per-sample IVs + subsample mapping (inline aux info), one list for the samples of all runs.
    struct SencEntry { std::vector<uint8_t> iv; std::vector<Subsample> subs; };
    std::vector<SencEntry> senc;
    Box sencBox;
    bool haveSenc = FindBox(traf.payload, traf.payloadLen, fourcc("senc"), sencBox);
    if (haveSenc && sencBox.payloadLen >= 8)
    {
        uint32_t sflags = rd32(sencBox.payload) & 0x00FFFFFF;
        uint32_t count = rd32(sencBox.payload + 4);
        const uint8_t* sp = sencBox.payload + 8;
        const uint8_t* send = sencBox.payload + sencBox.payloadLen;
        for (uint32_t i = 0; i < count && i < sampleCount && sp <= send; i++)
        {
            const uint8_t ivSize = encryptionOf(i).perSampleIvSize;
            SencEntry e;
            if (ivSize > 0) { if (sp + ivSize > send) break; e.iv.assign(sp, sp + ivSize); sp += ivSize; }
            if (sflags & 0x000002)
            {
                if (sp + 2 > send) break;
                uint16_t subCount = rd16(sp); sp += 2;
                for (uint16_t s = 0; s < subCount && sp + 6 <= send; s++)
                {
                    Subsample ss; ss.clearBytes = rd16(sp); ss.encBytes = rd32(sp + 2); sp += 6;
                    e.subs.push_back(ss);
                }
            }
            senc.push_back(std::move(e));
        }
    }

    // Sample data base: default-base-is-moof => moof start; else explicit base-data-offset; else 0 (segment-relative).
    // Both offsets come from the network: a base past the segment, or a negative data offset before it, must not wrap
    if (!defaultBaseIsMoof && haveBaseDataOffset && baseDataOffset > seg.size()) return false;
    size_t base = defaultBaseIsMoof ? moofAbs : (haveBaseDataOffset ? (size_t)baseDataOffset : moofAbs);
    size_t cursor = base;
    size_t sampleIndex = 0;                    // in the fragment, as senc counts them
    for (const TrackRun& run : runs)
    {
        // Without an offset, the data of a run follows that of the run before it
        if (run.haveDataOffset)
        {
            const int64_t start = (int64_t)base + run.dataOffset;
            if (start < 0 || (uint64_t)start > seg.size()) return false;
            cursor = (size_t)start;
        }

        const uint8_t* tp = run.records;
        for (uint32_t i = 0; i < run.sampleCount; i++, sampleIndex++)
        {
            uint32_t sz = defSampleSize, dur = defSampleDur, flags = defSampleFlags;
            // Per-sample fields in order: duration, size, flags, composition-offset.
            if (run.flags & 0x000100) { dur = rd32(tp); tp += 4; }
            if (run.flags & 0x000200) { sz = rd32(tp); tp += 4; }
            if (run.flags & 0x000400) { flags = rd32(tp); tp += 4; }
            int64_t cto = 0;
            if (run.flags & 0x000800) { cto = (int32_t)rd32(tp); tp += 4; }
            if (i == 0 && run.haveFirstSampleFlags) flags = run.firstSampleFlags;

            // An empty sample carries nothing to decode, and allowing it would let the count above outgrow the segment
            if (sz == 0 || sz > seg.size() - cursor) return false;
            // Runs whose data overlaps would make many copies of the same bytes
            if (sz > seg.size() - usage.sampleBytes) return false;
            usage.sampleBytes += sz;
            Sample s;
            s.data.assign(seg.data() + cursor, seg.data() + cursor + sz);
            s.durTicks = dur;
            s.decodeTicks = runningDecodeTicks;
            int64_t t = (int64_t)s.decodeTicks + cto - info.editMediaTime;
            // An audio sample that ends before 0 is priming that the edit list cuts: presenting it at 0 would put the sound
            // ahead of the picture. Video is never dropped, since later frames are decoded from it.
            if (info.kind == TrackKind::Audio && t + (int64_t)dur <= 0)
            {
                cursor += sz;
                runningDecodeTicks += dur;
                continue;
            }
            s.timeTicks = t < 0 ? 0 : (uint64_t)t;
            // Every AAC access unit is independently decodable, so an audio track is all sync samples regardless of what the
            // trun flags happen to say (some muxers set the non-sync bit on audio, which would leave a seek with no
            // reposition target and — worse — make the first delivered sample look like a non-clean point).
            s.keyframe = info.kind == TrackKind::Audio || (flags & 0x00010000) == 0;
            const InitInfo& encryption = encryptionOf(sampleIndex);
            s.encrypted = encryption.encrypted;
            if (sampleIndex < sampleFormats.size()) s.format = sampleFormats[sampleIndex];

            // IV: per-sample from senc, else constant IV (cbcs). Preserve the declared byte length exactly.
            // MFSampleExtension_Encryption_SampleID expects m_bIVSize bytes; padding an 8-byte CENC IV to 16 changes
            // the counter block interpreted by the PlayReady decryptor and leaves the decoder with ciphertext.
            std::vector<uint8_t> iv;
            const std::vector<uint8_t>* src = nullptr;
            if (sampleIndex < senc.size() && !senc[sampleIndex].iv.empty()) src = &senc[sampleIndex].iv;
            else if (!encryption.constIv.empty()) src = &encryption.constIv;
            if (src) iv = *src;
            s.iv = std::move(iv);
            if (sampleIndex < senc.size()) s.subsamples = senc[sampleIndex].subs;

            // Windows' decryptor is given this map as it is: it must not describe bytes past the sample
            uint64_t mappedBytes = 0;
            for (auto const& ss : s.subsamples) mappedBytes += (uint64_t)ss.clearBytes + ss.encBytes;
            if (mappedBytes > sz)
            {
                LogLine("[cenc] the encryption map of sample " + std::to_string(sampleIndex) + " describes " + std::to_string(mappedBytes) +
                        " of " + std::to_string(sz) + " bytes");
                return false;
            }

            // ── Video-only transforms. An AAC access unit is already exactly what the decoder wants: no length prefixes to
            // rewrite and no parameter sets to prepend (its configuration travels out-of-band in the media type's
            // AudioSpecificConfig). Running either transform over audio would corrupt the payload AND desynchronise the CENC
            // subsample mapping, so both are gated on the track kind rather than on "did it happen to parse".
            if (info.kind == TrackKind::Audio)
            {
                out.push_back(std::move(s));
                cursor += sz;
                runningDecodeTicks += dur;
                continue;
            }

            // The decoder accepts Annex-B, not the length-prefixed payload stored in mdat. Four-byte replacement preserves every
            // CENC byte offset. Refuse malformed/unsupported samples rather than delivering a packet the decoder can only
            // report later as the opaque MF_E_INVALIDREQUEST (0xC00D36B2).
            if (!ConvertToAnnexBInPlace(s, info.nalLenSize))
            {
                LogLine("[cenc] conversion to Annex-B failed sample=" + std::to_string(sampleIndex) +
                        " nalLenSize=" + std::to_string(info.nalLenSize) +
                        " bytes=" + std::to_string(s.data.size()) +
                        " subs=" + std::to_string(s.subsamples.size()));
                return false;
            }

            // Annex-B keyframes must carry their parameter sets IN-BAND: avc1 and hvc1 samples reference them only via the
            // container's avcC or hvcC, and after the byte-stream conversion the decoder never sees them (the first NAL here is
            // typically an SEI) — MF_MT_MPEG_SEQUENCE_HEADER alone does not save the protected pipeline, which fails the
            // very first sample with MF_E_INVALIDREQUEST. Firefox's proven desktop MFCDM path prepends the Annex-B
            // SPS/PPS to every keyframe and widens the FIRST CLEAR subsample by the prepended length so the CENC byte
            // mapping still describes the same ciphertext (gecko AnnexB::ConvertAVCCSampleToAnnexB, aAddSPS).
            if (s.keyframe && !info.parameterSets.empty())
            {
                usage.parameterSetBytes += info.parameterSets.size();
                if (usage.parameterSetBytes > kMaxParameterSetBytesPerSegment) return false;
                s.data.insert(s.data.begin(), info.parameterSets.begin(), info.parameterSets.end());
                if (s.encrypted)
                {
                    if (s.subsamples.empty())
                    {
                        Subsample ss;
                        ss.clearBytes = (uint32_t)info.parameterSets.size();
                        ss.encBytes = (uint32_t)(s.data.size() - info.parameterSets.size());
                        s.subsamples.push_back(ss);
                    }
                    else
                    {
                        s.subsamples[0].clearBytes += (uint32_t)info.parameterSets.size();
                    }
                }
            }

            out.push_back(std::move(s));
            cursor += sz;
            runningDecodeTicks += dur;
        }
    }
    return true;
}

// Parse one media segment and append its samples; returns whether it has any fragment that can be read, which can be without samples.
// A segment has one fragment (moof + mdat) or several, as low-latency encoders write them. runningDecodeTicks tracks decode time across
// fragments and segments.
static bool TryParseSegment(const std::vector<uint8_t>& seg, const InitInfo& info, std::vector<Sample>& out, uint64_t& runningDecodeTicks)
{
    bool hasReadableFragment = false;
    SegmentUsage usage;
    Box moof{};
    bool haveMoof = false, isReadable = true;
    ForEachBox(seg.data(), seg.size(), [&](const Box& b) {
        if (b.type == fourcc("moof")) { moof = b; haveMoof = true; }
        // The mdat of a segment that was cut off is not inside it, and then its moof is not used either
        else if (b.type == fourcc("mdat") && haveMoof && isReadable)
        {
            isReadable = TryParseFragment(seg, moof, info, out, runningDecodeTicks, usage);
            hasReadableFragment = hasReadableFragment || isReadable;
            haveMoof = false;
        }
    });
    return hasReadableFragment;
}

// `ticks` of the media timescale in units of 100 ns, at most kMaxMediaTicks: the time comes from the network, and it must not wrap
static int64_t To100ns(uint64_t ticks, uint64_t timescale)
{
    const uint64_t seconds = ticks / timescale;
    if (seconds >= kMaxMediaTicks / 10'000'000) return (int64_t)kMaxMediaTicks;
    return (int64_t)(seconds * 10'000'000 + ticks % timescale * 10'000'000 / timescale);
}

// When a frame of a Period is shown. A frame from outside the Period that others are decoded from gets a time in the first or the last
// millisecond of the Period, and each its own: Windows' decoder gives out no pictures for seconds after many frames with the same time.
// `firstStart` is the time of the first frame of the segment, the keyframe: a seek to the start of the Period must find it there.
static int64_t PlaceFrame(int64_t start, int64_t firstStart, int64_t periodStart, int64_t periodEnd)
{
    constexpr int64_t edge = 10'000;       // 1 ms
    constexpr int64_t scale = 10'000;      // so that the frames of 10 s fit
    if (start < periodStart) return periodStart + std::clamp((start - firstStart) / scale, 0LL, edge - 1);
    if (start >= periodEnd) return periodEnd - edge + (std::min)((start - periodEnd) / scale, edge - 1);
    const int64_t earliest = firstStart < periodStart ? periodStart + edge : periodStart;
    return (std::max)((std::min)(start, periodEnd - edge - 1), earliest);
}

// Moves the samples of one segment, as ParseSegment gives them, onto the timeline of the presentation. A segment can start
// before its Period does and end after it. What is not needed to decode the Period is dropped: it would play over the Period
// next to it, and the clock would go back.
static void PlaceOnTimeline(std::vector<Sample>& samples, const std::shared_ptr<const InitInfo>& format, int segment,
                            int64_t periodStart, int64_t periodEnd, int64_t timeOffset)
{
    // From the back, because the samples are in decoding order: a frame from after the end can come before the frames that need it
    while (!samples.empty() && To100ns(samples.back().timeTicks, format->timescale) + timeOffset >= periodEnd) samples.pop_back();

    const int64_t firstStart = samples.empty() ? 0 : To100ns(samples.front().timeTicks, format->timescale) + timeOffset;
    std::vector<Sample> placed;
    placed.reserve(samples.size());
    for (Sample& s : samples)
    {
        const int64_t start = To100ns(s.timeTicks, format->timescale) + timeOffset;
        const int64_t end = To100ns(s.timeTicks + s.durTicks, format->timescale) + timeOffset;
        if (format->kind == TrackKind::Audio && end <= periodStart) continue;
        s.durTicks = (uint64_t)(end - start);
        s.timeTicks = (uint64_t)(format->kind == TrackKind::Audio ? (std::max)(start, periodStart) : PlaceFrame(start, firstStart, periodStart, periodEnd));
        s.decodeTicks = (uint64_t)(std::max)(To100ns(s.decodeTicks, format->timescale) + timeOffset, 0LL);
        s.segment = segment;
        s.startsSegment = placed.empty();
        if (!s.format) s.format = format;
        placed.push_back(std::move(s));
    }
    samples = std::move(placed);
}

} // namespace cenc

static GUID SubtypeOf(const cenc::InitInfo& info)
{
    if (info.kind == cenc::TrackKind::Audio) return MFAudioFormat_AAC;
    return info.videoCodec == cenc::VideoCodec::Hevc ? MFVideoFormat_HEVC : MFVideoFormat_H264;
}

static winrt::com_ptr<IMFMediaType> BuildVideoMediaType(const cenc::InitInfo& info)
{
    winrt::com_ptr<IMFMediaType> mt;
    winrt::check_hresult(MFCreateMediaType(mt.put()));
    mt->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    mt->SetGUID(MF_MT_SUBTYPE, SubtypeOf(info));
    MFSetAttributeSize(mt.get(), MF_MT_FRAME_SIZE, info.width, info.height);
    mt->SetUINT32(MF_MT_INTERLACE_MODE, 2 /*MFVideoInterlace_Progressive*/);
    if (!info.parameterSets.empty()) mt->SetBlob(MF_MT_MPEG_SEQUENCE_HEADER, info.parameterSets.data(), (UINT32)info.parameterSets.size());
    if (info.codec4cc) mt->SetUINT32(MF_MT_ORIGINAL_4CC, info.codec4cc);
    return mt;
}

/// Build the AAC media type for the protected pipeline. Two things here are easy to get silently wrong:
///  • MF wants the AAC configuration as MF_MT_USER_DATA in the HEAACWAVEINFO layout — the 12 bytes that FOLLOW the
///    WAVEFORMATEX part (payload type, profile-level, struct type, two reserved fields) and THEN the raw
///    AudioSpecificConfig. Handing it the bare ASC produces a type MF accepts and then fails to decode.
///  • payload type 0 means "raw AAC access units" (what fMP4 stores). Anything else describes ADTS/ADIF framing that
///    our samples do not have.
static winrt::com_ptr<IMFMediaType> BuildAacMediaType(const cenc::InitInfo& a)
{
    winrt::com_ptr<IMFMediaType> mt;
    winrt::check_hresult(MFCreateMediaType(mt.put()));
    mt->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio);
    mt->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_AAC);
    mt->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, a.sampleRate ? a.sampleRate : 44100);
    mt->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, a.channels ? a.channels : 2);
    mt->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
    mt->SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, 1);
    mt->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, TRUE);
    if (a.avgBitrate) mt->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, a.avgBitrate / 8);
    // AAC-LC unless the AudioSpecificConfig says otherwise; 0x29 is the AAC-LC profile-level indication MF expects.
    const uint16_t profileLevel = 0x29;
    mt->SetUINT32(MF_MT_AAC_PAYLOAD_TYPE, 0);
    mt->SetUINT32(MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, profileLevel);

    std::vector<uint8_t> userData(12, 0);
    userData[0] = 0; userData[1] = 0;                                   // wPayloadType = 0 (raw AAC)
    userData[2] = (uint8_t)(profileLevel & 0xFF); userData[3] = (uint8_t)(profileLevel >> 8);
    userData[4] = 0; userData[5] = 0;                                   // wStructType = 0 (AudioSpecificConfig follows)
    userData.insert(userData.end(), a.asc.begin(), a.asc.end());
    mt->SetBlob(MF_MT_USER_DATA, userData.data(), (UINT32)userData.size());
    return mt;
}

/// The type that a stream descriptor announces: of the samples themselves, or a protected envelope around it.
static winrt::com_ptr<IMFMediaType> BuildStreamType(const cenc::InitInfo& info, bool isProtected)
{
    const bool isAudio = info.kind == cenc::TrackKind::Audio;
    const auto type = isAudio ? BuildAacMediaType(info) : BuildVideoMediaType(info);
    if (!isProtected) return type;
    // Protected-stream advertisement, the Firefox desktop-MFCDM way (gecko MFMediaEngineVideoStream::CreateMediaType +
    // MFMediaEngineStream::GenerateStreamDescriptor): WRAP the fully-populated clear type into a
    // MFMediaType_Protected envelope with MFWrapMediaType and set MF_SD_PROTECTED=1 on the stream descriptor. That is
    // what tells the media engine's modern EME pipeline "insert the CDM's decryptor before the decoder for this
    // stream"; without it the engine wires our encrypted samples STRAIGHT into the decoder, which rejects the
    // first ciphertext-bearing sample as MF_E_INVALIDREQUEST (decode error 3). (Stamping the raw MF_MT_PROTECTED
    // attribute on an UNWRAPPED clear type instead selects the legacy ITA/OTA topology, whose trust verification fails
    // with 0xC00D715B.) The pipeline unwraps the type (MFUnwrapMediaType) after the decryptor, so the decoder still
    // sees the real type.
    winrt::com_ptr<IMFMediaType> wrapped;
    HRESULT hr = MFWrapMediaType(type.get(), MFMediaType_Protected, SubtypeOf(info), wrapped.put());
    if (FAILED(hr)) LogLine("[cenc-src] MFWrapMediaType(Protected) failed hr=" + HrText(hr));
    return SUCCEEDED(hr) ? wrapped : type;
}

// ════════════════════════════════════════════════════════════════════════════════════════════════════════════════
//  Custom IMFMediaStream — serves the demuxed encrypted samples with CENC per-sample attributes.
// ════════════════════════════════════════════════════════════════════════════════════════════════════════════════
struct CencMediaSource;   // fwd

struct CencMediaStream : winrt::implements<CencMediaStream, IMFMediaStream>
{
    winrt::com_ptr<IMFMediaEventQueue> m_queue;
    winrt::com_ptr<IMFStreamDescriptor> m_sd;
    IMFMediaSource* m_source = nullptr;   // weak (the source owns this stream)
    std::vector<cenc::Sample> m_samples;
    bool m_isProtected = false;           // whether the stream descriptor announces encrypted samples
    std::shared_ptr<const cenc::InitInfo> m_deliveredFormat;   // what Media Foundation was last told the samples are
    size_t m_next = 0;
    DWORD m_streamId = 1;                 // 1 = video, 2 = audio (matches the stream descriptors in BuildCencSource)
    bool m_started = false, m_paused = false, m_eos = false, m_discontinuity = true, m_shutdown = false;
    // Incremental feeding: the fetcher appends segments while playback runs, so the first frame does not wait for the
    // whole track to download. Until m_complete is set, running out of samples is STARVATION (park the request and
    // satisfy it when more arrive), not end-of-stream — reporting EOS there would truncate the track to its prefix.
    bool m_complete = false;
    std::vector<winrt::com_ptr<::IUnknown>> m_pausedRequests;
    std::vector<winrt::com_ptr<::IUnknown>> m_starvedRequests;
    std::mutex m_mx;

    CencMediaStream() { winrt::check_hresult(MFCreateEventQueue(m_queue.put())); }

    // IMFMediaEventGenerator (delegate to the queue).
    IFACEMETHODIMP BeginGetEvent(IMFAsyncCallback* c, ::IUnknown* s) noexcept override { std::lock_guard<std::mutex> g(m_mx); if (m_shutdown) return MF_E_SHUTDOWN; return m_queue->BeginGetEvent(c, s); }
    IFACEMETHODIMP EndGetEvent(IMFAsyncResult* r, IMFMediaEvent** e) noexcept override { std::lock_guard<std::mutex> g(m_mx); if (m_shutdown) return MF_E_SHUTDOWN; return m_queue->EndGetEvent(r, e); }
    IFACEMETHODIMP GetEvent(DWORD f, IMFMediaEvent** e) noexcept override { winrt::com_ptr<IMFMediaEventQueue> q; { std::lock_guard<std::mutex> g(m_mx); if (m_shutdown) return MF_E_SHUTDOWN; q = m_queue; } return q->GetEvent(f, e); }
    IFACEMETHODIMP QueueEvent(MediaEventType t, REFGUID g, HRESULT s, const PROPVARIANT* v) noexcept override { std::lock_guard<std::mutex> gd(m_mx); if (m_shutdown) return MF_E_SHUTDOWN; return m_queue->QueueEventParamVar(t, g, s, v); }

    // IMFMediaStream
    IFACEMETHODIMP GetMediaSource(IMFMediaSource** ppSource) noexcept override
    {
        std::lock_guard<std::mutex> g(m_mx);
        if (m_shutdown) return MF_E_SHUTDOWN;
        if (!ppSource) return E_POINTER;
        if (!m_source) return MF_E_NOT_INITIALIZED;
        m_source->AddRef(); *ppSource = m_source; return S_OK;
    }
    IFACEMETHODIMP GetStreamDescriptor(IMFStreamDescriptor** ppSD) noexcept override
    {
        std::lock_guard<std::mutex> g(m_mx);
        if (m_shutdown) return MF_E_SHUTDOWN;
        if (!ppSD) return E_POINTER;
        m_sd.copy_to(ppSD); return S_OK;
    }
    IFACEMETHODIMP RequestSample(::IUnknown* pToken) noexcept override
    {
        std::lock_guard<std::mutex> g(m_mx);
        if (m_shutdown) return MF_E_SHUTDOWN;
        if (!m_started) return MF_E_MEDIA_SOURCE_WRONGSTATE;
        // A paused source must ACCEPT sample requests but deliver nothing until the next Start (IMFMediaSource::Pause
        // contract). Retain the token so resume can satisfy the exact request instead of depending on a re-request.
        if (m_paused)
        {
            winrt::com_ptr<::IUnknown> token;
            if (pToken) token.copy_from(pToken);
            m_pausedRequests.push_back(std::move(token));
            return S_OK;
        }
        return DeliverSampleLocked(pToken);
    }

    HRESULT DeliverSampleLocked(::IUnknown* pToken)
    {
        if (m_next >= m_samples.size())
        {
            if (!m_complete)
            {
                // Starved, not finished: park the request. AppendSamples releases it the moment the next segment lands.
                winrt::com_ptr<::IUnknown> token;
                if (pToken) token.copy_from(pToken);
                m_starvedRequests.push_back(std::move(token));
                return S_OK;
            }
            if (!m_eos) { m_eos = true; m_queue->QueueEventParamVar(MEEndOfStream, GUID_NULL, S_OK, nullptr); NotifySourceEnded(); }
            return S_OK;
        }
        AnnounceFormatLocked(m_samples[m_next].format);
        winrt::com_ptr<IMFSample> sample;
        HRESULT hr = MakeSample(m_samples[m_next], sample.put());
        if (FAILED(hr)) return hr;
        if (pToken) sample->SetUnknown(MFSampleExtension_Token, pToken);
        if (m_discontinuity)
        {
            sample->SetUINT32(MFSampleExtension_Discontinuity, TRUE);
            m_discontinuity = false;
        }
        m_next++;
        return m_queue->QueueEventParamUnk(MEMediaSample, GUID_NULL, S_OK, sample.get());
    }

    // Complete one Start operation on the stream. An explicit position repositions to the nearest keyframe at or
    // before the requested presentation time; Media Foundation discards the decoded preroll before the exact target.
    // A resume passes VT_EMPTY and deliberately preserves m_next/decoder history.
    void Start(const PROPVARIANT* startPos, bool seeking, bool reposition)
    {
        std::lock_guard<std::mutex> g(m_mx);
        if (reposition)
        {
            LONGLONG requested100ns = startPos && startPos->vt == VT_I8
                ? std::max<LONGLONG>(0, startPos->hVal.QuadPart)
                : 0;
            const uint64_t targetTicks = (uint64_t)requested100ns;

            size_t best = 0;
            uint64_t bestTime = 0;
            bool found = false;
            for (size_t i = 0; i < m_samples.size(); i++)
            {
                auto const& sample = m_samples[i];
                if (!sample.keyframe || sample.timeTicks > targetTicks) continue;
                if (!found || sample.timeTicks >= bestTime)
                {
                    best = i;
                    bestTime = sample.timeTicks;
                    found = true;
                }
            }
            m_next = found ? best : 0;
            m_discontinuity = true;
        }
        m_started = true; m_paused = false; m_eos = false;
        m_queue->QueueEventParamVar(seeking ? MEStreamSeeked : MEStreamStarted, GUID_NULL, S_OK, startPos);
        // Requests accepted during Pause are released only AFTER MEStreamStarted, which is the exact boundary after
        // which the stream may resume data delivery. Deliver under the same stream lock to preserve request order.
        for (auto const& token : m_pausedRequests) DeliverSampleLocked(token.get());
        m_pausedRequests.clear();
        ReleaseStarvedLocked();   // a request parked while stopped/paused becomes deliverable again here
    }
    void Pause()
    {
        std::lock_guard<std::mutex> g(m_mx);
        if (!m_started || m_paused) return;
        m_paused = true;
        m_queue->QueueEventParamVar(MEStreamPaused, GUID_NULL, S_OK, nullptr);
    }
    void Stop()
    {
        std::lock_guard<std::mutex> g(m_mx);
        m_started = false; m_paused = false;
        m_next = 0; m_eos = false; m_discontinuity = true;
        m_pausedRequests.clear();
        m_starvedRequests.clear();
        m_queue->QueueEventParamVar(MEStreamStopped, GUID_NULL, S_OK, nullptr);
    }

    /// How much already-delivered history stays resident behind the playhead. Without a bound the vector grows for the
    /// whole track AND for every seek (the memory half of the feeder wedge). What is retained is also exactly what a
    /// short backward scrub can be served from without a refetch.
    static constexpr size_t kRetainBehind = 300;

    /// Insert a freshly demuxed run so the buffer stays MONOTONIC in presentation time.
    ///
    /// The feeder rewinds its cursor on a seek and on a representation switch, so an incoming run can overlap what is
    /// already buffered. Appending it at the tail (what this used to do) left the vector non-monotonic and duplicated:
    /// Ahead()/AheadDurationMs() then over-reported and the feeder parked in its backpressure sleep. Instead, drop
    /// everything at or after the incoming start time first. Returns the index the run landed at.
    ///
    /// That includes the history behind the playhead: a backward seek past what the audio retains rewinds the feeder
    /// into time the video still holds, and keeping both copies would put a later time in front of an earlier one.
    /// Start() could then reposition into the old copy, play it to its end and jump back into the new run, and CanSeekTo
    /// would stop at the old copy and report the new run as missing. History is only kept for seeks: MakeSample copies
    /// each sample into its own buffer, so what Media Foundation already holds does not depend on it. The cursor moves
    /// to where the run lands, which is where it pointed before (the run replaced everything from it on).
    size_t SpliceLocked(std::vector<cenc::Sample>&& incoming)
    {
        const uint64_t startTicks = incoming.front().timeTicks;
        size_t cut = m_samples.size();
        for (size_t i = m_next; i < m_samples.size(); i++)
            if (m_samples[i].timeTicks >= startTicks) { cut = i; break; }
        if (cut < m_samples.size())
            m_samples.erase(m_samples.begin() + (ptrdiff_t)cut, m_samples.end());
        size_t staleHistory = m_next;
        for (size_t i = 0; i < m_next && i < m_samples.size(); i++)
            if (m_samples[i].timeTicks >= startTicks) { staleHistory = i; break; }
        if (staleHistory < m_next)
        {
            m_samples.erase(m_samples.begin() + (ptrdiff_t)staleHistory, m_samples.begin() + (ptrdiff_t)m_next);
            m_next = staleHistory;
        }
        const size_t at = m_samples.size();
        m_samples.insert(m_samples.end(), std::make_move_iterator(incoming.begin()),
                         std::make_move_iterator(incoming.end()));
        return at;
    }

    /// Drop history beyond the retention window, keeping m_next pointing at the same sample.
    void TrimBehindLocked()
    {
        if (m_next <= kRetainBehind) return;
        const size_t drop = m_next - kRetainBehind;
        m_samples.erase(m_samples.begin(), m_samples.begin() + (ptrdiff_t)drop);
        m_next -= drop;
    }

    /// Append freshly demuxed samples (the background fetcher) and release any request that was parked on starvation.
    /// Called from the fetch thread; the stream lock serialises it against RequestSample.
    void AppendSamples(std::vector<cenc::Sample>&& more)
    {
        std::lock_guard<std::mutex> g(m_mx);
        if (m_shutdown || more.empty()) return;
        SpliceLocked(std::move(more));
        TrimBehindLocked();
        ReleaseStarvedLocked();
    }

    /// Publishes the standard format-change event right before the first sound that is encoded differently than the sound before it.
    ///
    /// Video needs none: the first frame of every representation and Period carries its own parameter sets, and the decoder takes
    /// its format from them. The event would even do harm: a frame that is not encrypted can reach the decoder before the event
    /// does. The decoder then forgets that keyframe, and the picture stands still until the next one.
    void AnnounceFormatLocked(const std::shared_ptr<const cenc::InitInfo>& format)
    {
        const auto previous = std::exchange(m_deliveredFormat, format);
        if (format == previous || !previous || format->kind == cenc::TrackKind::Video) return;
        if (format->asc == previous->asc && format->sampleRate == previous->sampleRate && format->channels == previous->channels) return;
        winrt::com_ptr<IMFMediaTypeHandler> handler;
        if (!m_sd || FAILED(m_sd->GetMediaTypeHandler(handler.put()))) return;
        const auto type = BuildStreamType(*format, m_isProtected);
        handler->SetCurrentMediaType(type.get());
        m_queue->QueueEventParamUnk(MEStreamFormatChanged, GUID_NULL, S_OK, type.get());
    }

    /// Splice the target representation's segment into the timeline at ITS OWN presentation time. The feeder calls this at a segment boundary at-or-after the playhead, so everything between the
    /// playhead and the splice point stays in the OLD representation and the timeline remains contiguous. (Erasing from
    /// m_next unconditionally — what this used to do — deleted every buffered sample under the playhead and refilled
    /// from the feeder's stale cursor, which is what punched a multi-second hole in the video while audio kept running:
    /// the frozen frame.) Already delivered samples remain owned by Media Foundation.
    ///
    /// Returns false, and changes nothing, when `mustBeAhead` is set and playback has reached the segment meanwhile: the splice
    /// would throw away the video that is still buffered after it.
    bool SwitchVideoRepresentation(std::vector<cenc::Sample>&& replacement, bool mustBeAhead)
    {
        std::lock_guard<std::mutex> g(m_mx);
        if (m_shutdown || replacement.empty()) return true;
        if (mustBeAhead && !IsNextSampleBeforeLocked(replacement.front().segment)) return false;
        const size_t at = SpliceLocked(std::move(replacement));
        // Only the sample delivered NEXT may be flagged discontinuous. When the splice lands ahead of the playhead the
        // next sample is still old-representation continuous video; flagging it would make the decoder drop frames all
        // the way to the new keyframe.
        if (at <= m_next) m_discontinuity = true;
        m_complete = false;

        ReleaseStarvedLocked();
        return true;
    }

    /// Whether something that plays before segment `segment` is still to be delivered.
    bool IsNextSampleBefore(int segment)
    {
        std::lock_guard<std::mutex> g(m_mx);
        return IsNextSampleBeforeLocked(segment);
    }

    // Segment numbers, not times: the first frames of a segment can be presented before its keyframe
    bool IsNextSampleBeforeLocked(int segment) const
    {
        return m_next < m_samples.size() && m_samples[m_next].segment < segment;
    }

    /// No more samples are coming (the fetcher finished, or gave up). After this, running dry is a real end of stream —
    /// including for requests parked while starved, which must not hang forever if the fetch failed.
    void MarkComplete()
    {
        std::lock_guard<std::mutex> g(m_mx);
        if (m_complete) return;
        m_complete = true;
        ReleaseStarvedLocked();
    }

    /// More samples are coming after all: a seek after the end of the media made the fetcher fetch again. Requests that
    /// run dry from here on wait for them instead of ending the stream. Start() clears the end of stream already sent.
    void Reopen()
    {
        std::lock_guard<std::mutex> g(m_mx);
        m_complete = false;
    }

    /// How many demuxed samples are buffered ahead of the playhead — the fetcher's backpressure signal, so it stays a
    /// bounded distance in front of playback instead of pulling the whole track into memory.
    size_t Ahead()
    {
        std::lock_guard<std::mutex> g(m_mx);
        return m_samples.size() > m_next ? m_samples.size() - m_next : 0;
    }
    int64_t AheadDurationMs()
    {
        std::lock_guard<std::mutex> g(m_mx);
        if (m_next >= m_samples.size()) return 0;
        uint64_t start = m_samples[m_next].timeTicks;
        auto const& last = m_samples.back();
        uint64_t end = last.timeTicks + last.durTicks;
        return end > start ? (int64_t)((end - start) / 10'000) : 0;
    }
    int64_t NextSampleTimeMs()
    {
        std::lock_guard<std::mutex> g(m_mx);
        return m_next < m_samples.size() ? (int64_t)(m_samples[m_next].timeTicks / 10'000) : 0;
    }

    /// The segment to fetch after a seek to `targetMs` that what is ALREADY buffered can serve, or -1 when it cannot. Serving it
    /// turns a backward scrub into an instant reposition instead of three serial TLS-handshaking GETs. Video needs a KEYFRAME at
    /// or before the target (that is what Start() repositions to); audio only needs coverage.
    ///
    /// The segment is the one after the CONTIGUOUS run that the seek plays from: the buffer can hold another run further on (fed
    /// for an earlier forward seek), which would otherwise play right after this one.
    int SegmentAfterRun(int64_t targetMs, bool requireKeyframe)
    {
        std::lock_guard<std::mutex> g(m_mx);
        if (m_shutdown || m_samples.empty()) return -1;
        const uint64_t target = (uint64_t)(std::max)(targetMs, 0LL) * 10'000;
        size_t anchor = m_samples.size();
        for (size_t i = 0; i < m_samples.size(); i++)
        {
            if (m_samples[i].timeTicks > target) break;
            if (!requireKeyframe || m_samples[i].keyframe) anchor = i;
        }
        // A target before the first frame: with B-frames and no edit list the first keyframe is presented after 0 (its
        // composition offset), so a seek to 0 (Stop, a replay) finds no keyframe at or before it. While the buffer still holds
        // the media's first sample, the media plays from there, which is where Start() repositions to.
        const cenc::Sample& first = m_samples.front();
        if (anchor == m_samples.size() && first.segment == 0 && first.startsSegment && (!requireKeyframe || first.keyframe))
            anchor = 0;
        if (anchor == m_samples.size()) return -1;
        // Every segment is appended whole, so the buffer is contiguous where segment numbers are. Times cannot tell: with
        // B-frames they jump ahead right after every keyframe, and a Period can end before or after its last segment does.
        uint64_t reach = 0;
        int segment = m_samples[anchor].segment;
        for (size_t i = anchor; i < m_samples.size(); i++)
        {
            if (m_samples[i].segment > segment + 1 || m_samples[i].segment < segment) break;
            segment = m_samples[i].segment;
            reach = (std::max)(reach, m_samples[i].timeTicks + m_samples[i].durTicks);
        }
        return reach > target ? segment + 1 : -1;
    }

    /// Whether everything that was fetched is delivered while more is to come: the media stands still soon.
    bool IsStarved()
    {
        std::lock_guard<std::mutex> g(m_mx);
        return m_started && !m_complete && m_next >= m_samples.size();
    }

    bool IsComplete() { std::lock_guard<std::mutex> g(m_mx); return m_complete; }

    bool IsShutdown() { std::lock_guard<std::mutex> g(m_mx); return m_shutdown; }

    void ReleaseStarvedLocked()
    {
        if (m_starvedRequests.empty() || !m_started || m_paused) return;
        auto parked = std::move(m_starvedRequests);
        m_starvedRequests.clear();
        for (auto const& token : parked) DeliverSampleLocked(token.get());
    }
    void Shutdown() { std::lock_guard<std::mutex> g(m_mx); if (m_shutdown) return; m_shutdown = true; if (m_queue) m_queue->Shutdown(); }

    void NotifySourceEnded();   // defined after CencMediaSource

    // Build one encrypted IMFSample with its CENC attributes.
    HRESULT MakeSample(const cenc::Sample& s, IMFSample** ppSample)
    {
        winrt::com_ptr<IMFSample> sample;
        winrt::com_ptr<IMFMediaBuffer> buf;
        HRESULT hr = MFCreateSample(sample.put());
        if (FAILED(hr)) return hr;
        hr = MFCreateMemoryBuffer((DWORD)s.data.size(), buf.put());
        if (FAILED(hr)) return hr;
        BYTE* dst = nullptr; DWORD maxLen = 0;
        hr = buf->Lock(&dst, &maxLen, nullptr);
        if (FAILED(hr)) return hr;
        memcpy(dst, s.data.data(), s.data.size());
        buf->Unlock();
        buf->SetCurrentLength((DWORD)s.data.size());
        sample->AddBuffer(buf.get());

        sample->SetSampleTime((LONGLONG)s.timeTicks);
        sample->SetSampleDuration((LONGLONG)s.durTicks);
        sample->SetUINT64(MFSampleExtension_DecodeTimestamp, s.decodeTicks);
        if (s.keyframe) sample->SetUINT32(MFSampleExtension_CleanPoint, 1);

        if (s.encrypted)
        {
            const cenc::InitInfo& format = *s.format;
            sample->SetUINT32(MFSampleExtension_Encryption_ProtectionScheme,
                              format.scheme == cenc::EncryptionScheme::Cbcs ? MF_SAMPLE_ENCRYPTION_PROTECTION_SCHEME_AES_CBC
                                                                            : MF_SAMPLE_ENCRYPTION_PROTECTION_SCHEME_AES_CTR);
            // ISO BMFF tenc stores default_KID as a 16-byte big-endian UUID. MFSampleExtension_Content_KeyID is a
            // Windows GUID, whose Data1/Data2/Data3 fields have little-endian in-memory representation. A raw memcpy
            // asks the CDM for a different key even though the proactively licensed key reports USABLE.
            GUID kid{};
            kid.Data1 = cenc::rd32(format.kid);
            kid.Data2 = cenc::rd16(format.kid + 4);
            kid.Data3 = cenc::rd16(format.kid + 6);
            memcpy(kid.Data4, format.kid + 8, 8);
            sample->SetGUID(MFSampleExtension_Content_KeyID, kid);
            sample->SetBlob(MFSampleExtension_Encryption_SampleID, s.iv.data(), (UINT32)s.iv.size());
            if (!s.subsamples.empty())
            {
                // The modern protected/CDM path consumes SubSample_Mapping (the attribute Chromium uses). Do not also
                // publish legacy SubSampleMappingSplit: the PlayReady transform treats two maps as an ambiguous,
                // non-empty duplicate property and fails the sample with MF_E_PROPERTY_NOT_EMPTY.
                std::vector<uint32_t> map; map.reserve(s.subsamples.size() * 2);
                for (auto const& ss : s.subsamples) { map.push_back(ss.clearBytes); map.push_back(ss.encBytes); }
                sample->SetBlob(MFSampleExtension_Encryption_SubSample_Mapping,
                                (const UINT8*)map.data(), (UINT32)(map.size() * sizeof(uint32_t)));
            }
            if (format.scheme == cenc::EncryptionScheme::Cbcs)
            {
                sample->SetUINT32(MFSampleExtension_Encryption_CryptByteBlock, format.cryptByteBlock);
                sample->SetUINT32(MFSampleExtension_Encryption_SkipByteBlock, format.skipByteBlock);
            }
        }
        *ppSample = sample.detach();
        return S_OK;
    }
};

// ════════════════════════════════════════════════════════════════════════════════════════════════════════════════
//  Custom IMFMediaSource — a video stream and an optional audio stream of demuxed encrypted samples.
// ════════════════════════════════════════════════════════════════════════════════════════════════════════════════
struct CencMediaSource : winrt::implements<CencMediaSource, IMFMediaSource, IMFTrustedInput, IMFGetService, IMFRateSupport, IMFRateControl>
{
    winrt::com_ptr<IMFMediaEventQueue> m_queue;
    winrt::com_ptr<IMFPresentationDescriptor> m_pd;
    // Every stream this source can serve: video (id 1) and, when the descriptor has one, audio (id 2). A vector
    // rather than a single member because the topology loader selects and starts them independently.
    std::vector<winrt::com_ptr<CencMediaStream>> m_streams;
    winrt::com_ptr<IMFTrustedInput> m_trustedInput;
    // One STABLE Input Trust Authority per stream id. Re-creating an authority for a stream the loader already asked
    // about resets PlayReady's policy/decrypter state and is rejected as DRM_E_LOGICERR — and with two streams the
    // loader alternates between them, so a single-slot cache would thrash on every other query. The cached value is the
    // exact IUnknown proxy the CDM handed back: re-querying another interface into this output can produce a
    // proxy/vtable mismatch across the PMP boundary (mirrors Firefox's MFCDMProxy cache).
    std::map<DWORD, winrt::com_ptr<::IUnknown>> m_itaByStream;
    std::set<DWORD> m_announcedStreams;   // MENewStream is sent once per stream; later Starts send MEUpdatedStream
    std::set<DWORD> m_endedStreams;       // MEEndOfPresentation waits for ALL streams (see NotifyStreamEnded)
    bool m_started = false, m_paused = false, m_shutdown = false;
    int64_t m_start100ns = 0;             // where the media starts to play, which the media engine does not know
    float m_rate = 1;
    std::mutex m_mx;

    CencMediaSource() { winrt::check_hresult(MFCreateEventQueue(m_queue.put())); }

    // IMFMediaEventGenerator
    IFACEMETHODIMP BeginGetEvent(IMFAsyncCallback* c, ::IUnknown* s) noexcept override { std::lock_guard<std::mutex> g(m_mx); if (m_shutdown) return MF_E_SHUTDOWN; return m_queue->BeginGetEvent(c, s); }
    IFACEMETHODIMP EndGetEvent(IMFAsyncResult* r, IMFMediaEvent** e) noexcept override { std::lock_guard<std::mutex> g(m_mx); if (m_shutdown) return MF_E_SHUTDOWN; return m_queue->EndGetEvent(r, e); }
    IFACEMETHODIMP GetEvent(DWORD f, IMFMediaEvent** e) noexcept override { winrt::com_ptr<IMFMediaEventQueue> q; { std::lock_guard<std::mutex> g(m_mx); if (m_shutdown) return MF_E_SHUTDOWN; q = m_queue; } return q->GetEvent(f, e); }
    IFACEMETHODIMP QueueEvent(MediaEventType t, REFGUID g, HRESULT s, const PROPVARIANT* v) noexcept override { std::lock_guard<std::mutex> gd(m_mx); if (m_shutdown) return MF_E_SHUTDOWN; return m_queue->QueueEventParamVar(t, g, s, v); }

    // IMFMediaSource
    IFACEMETHODIMP GetCharacteristics(DWORD* pdw) noexcept override
    {
        std::lock_guard<std::mutex> g(m_mx);
        if (m_shutdown) return MF_E_SHUTDOWN;
        if (!pdw) return E_POINTER;
        *pdw = MFMEDIASOURCE_CAN_PAUSE | MFMEDIASOURCE_CAN_SEEK;
        return S_OK;
    }
    IFACEMETHODIMP CreatePresentationDescriptor(IMFPresentationDescriptor** ppPD) noexcept override
    {
        std::lock_guard<std::mutex> g(m_mx);
        if (m_shutdown) return MF_E_SHUTDOWN;
        if (!ppPD) return E_POINTER;
        if (!m_pd) return MF_E_NOT_INITIALIZED;
        return m_pd->Clone(ppPD);
    }
    IFACEMETHODIMP Start(IMFPresentationDescriptor* pd, const GUID* timeFormat, const PROPVARIANT* startPos) noexcept override
    {
        PROPVARIANT startVar; PropVariantInit(&startVar);
        std::vector<winrt::com_ptr<CencMediaStream>> starting;
        bool wasActive = false, seeking = false, explicitPosition = false;
        {
            std::lock_guard<std::mutex> g(m_mx);
            if (m_shutdown) return MF_E_SHUTDOWN;
            if (timeFormat && *timeFormat != GUID_NULL) return MF_E_UNSUPPORTED_TIME_FORMAT;
            if (!pd || !startPos || (startPos->vt != VT_I8 && startPos->vt != VT_EMPTY)) return E_INVALIDARG;
            if (FAILED(PropVariantCopy(&startVar, startPos))) return E_OUTOFMEMORY;

            wasActive = m_started;
            // The media engine asks for 0 first. The event below tells it where the media starts instead. A seek to there would come while the
            // engine still starts, and then the picture can stand still.
            const int64_t start100ns = std::exchange(m_start100ns, 0);
            const bool startsLater = start100ns > 0 && (startVar.vt == VT_EMPTY || startVar.hVal.QuadPart == 0);
            if (startsLater)
            {
                startVar.vt = VT_I8;
                startVar.hVal.QuadPart = start100ns;
            }
            explicitPosition = startVar.vt == VT_I8;
            seeking = wasActive && explicitPosition;

            // Honour the SELECTION the topology loader made: walk every descriptor in the presentation descriptor it
            // handed us and start exactly the streams marked selected. Assuming index 0 is the only stream is what makes
            // a second (audio) stream impossible — it would never be announced, so nothing would ever request from it.
            DWORD count = 0;
            if (FAILED(pd->GetStreamDescriptorCount(&count)) || count == 0)
            {
                PropVariantClear(&startVar);
                return MF_E_INVALIDREQUEST;
            }
            for (DWORD i = 0; i < count; i++)
            {
                BOOL selected = FALSE; winrt::com_ptr<IMFStreamDescriptor> sd;
                if (FAILED(pd->GetStreamDescriptorByIndex(i, &selected, sd.put())) || !sd) continue;
                DWORD id = 0;
                if (FAILED(sd->GetStreamIdentifier(&id))) continue;
                auto stream = FindStreamLocked(id);
                if (!stream || !selected) continue;

                bool isNew = m_announcedStreams.insert(id).second;
                m_queue->QueueEventParamUnk(isNew ? MENewStream : MEUpdatedStream, GUID_NULL, S_OK,
                                            (::IUnknown*)(IMFMediaStream*)stream.get());
                starting.push_back(stream);
            }
            if (starting.empty())
            {
                PropVariantClear(&startVar);
                return MF_E_INVALIDREQUEST;
            }

            m_started = true;
            m_paused = false;
            if (explicitPosition || !wasActive) m_endedStreams.clear();   // a reposition un-ends the presentation
            // The source event precedes the corresponding stream events (the documented custom-source sequence).
            winrt::com_ptr<IMFMediaEvent> started;
            if (FAILED(MFCreateMediaEvent(seeking ? MESourceSeeked : MESourceStarted, GUID_NULL, S_OK, &startVar, started.put()))) return E_OUTOFMEMORY;
            if (startsLater) started->SetUINT64(MF_EVENT_SOURCE_ACTUAL_START, (UINT64)start100ns);
            m_queue->QueueEvent(started.get());
        }

        // A non-empty position also repositions a previously stopped source, but that operation is still a Start
        // (MESourceStarted/MEStreamStarted), not a seek. VT_EMPTY is pause-resume and preserves the sample cursor.
        for (auto const& stream : starting)
            stream->Start(&startVar, seeking, explicitPosition || !wasActive);
        PropVariantClear(&startVar);
        return S_OK;
    }

    winrt::com_ptr<CencMediaStream> FindStreamLocked(DWORD id)
    {
        for (auto const& s : m_streams) if (s && s->m_streamId == id) return s;
        return nullptr;
    }
    IFACEMETHODIMP Stop() noexcept override
    {
        std::vector<winrt::com_ptr<CencMediaStream>> streams;
        HRESULT hr;
        {
            std::lock_guard<std::mutex> g(m_mx);
            if (m_shutdown) return MF_E_SHUTDOWN;
            m_started = false; m_paused = false;
            m_endedStreams.clear();
            streams = m_streams;
            hr = m_queue->QueueEventParamVar(MESourceStopped, GUID_NULL, S_OK, nullptr);
        }
        for (auto const& s : streams) if (s) s->Stop();
        return hr;
    }
    IFACEMETHODIMP Pause() noexcept override
    {
        std::vector<winrt::com_ptr<CencMediaStream>> streams;
        HRESULT hr;
        {
            std::lock_guard<std::mutex> g(m_mx);
            if (m_shutdown) return MF_E_SHUTDOWN;
            if (!m_started || m_paused) return MF_E_INVALID_STATE_TRANSITION;
            m_paused = true;
            streams = m_streams;
            hr = m_queue->QueueEventParamVar(MESourcePaused, GUID_NULL, S_OK, nullptr);
        }
        for (auto const& s : streams) if (s) s->Pause();
        return hr;
    }
    IFACEMETHODIMP Shutdown() noexcept override
    {
        // Shut the streams down OUTSIDE this lock. A stream that is mid-delivery holds its own lock and then reaches for
        // the source lock (end-of-stream notification); taking them in the opposite order here — source first, then
        // stream — is a textbook lock inversion, and with two streams delivering concurrently it is reachable.
        // Setting m_shutdown first makes the notification a no-op, so nothing is lost by releasing the lock.
        std::vector<winrt::com_ptr<CencMediaStream>> streams;
        {
            std::lock_guard<std::mutex> g(m_mx);
            if (m_shutdown) return MF_E_SHUTDOWN;
            m_shutdown = true;
            streams = m_streams;
        }
        for (auto const& s : streams) if (s) s->Shutdown();
        std::lock_guard<std::mutex> g(m_mx);
        if (m_queue) m_queue->Shutdown();
        return S_OK;
    }

    // IMFGetService. Windows asks for the rate interfaces here. Without them it plays at the normal speed, whatever rate the engine
    // is given, and reports no error.
    IFACEMETHODIMP GetService(REFGUID service, REFIID riid, void** value) noexcept override
    {
        if (!value) return E_POINTER;
        *value = nullptr;
        return service == MF_RATE_CONTROL_SERVICE ? QueryInterface(riid, value) : MF_E_UNSUPPORTED_SERVICE;
    }

    // IMFRateSupport. The source delivers samples as fast as they are requested, so the rate only has to be one that the feeder can
    // keep up with. The slowest is 0: that is how Windows shows the frame of a seek while the media is paused.
    static constexpr float kFastestRate = 8;
    IFACEMETHODIMP GetSlowestRate(MFRATE_DIRECTION direction, BOOL, float* rate) noexcept override
    {
        if (!rate) return E_POINTER;
        *rate = 0;
        return direction == MFRATE_REVERSE ? MF_E_REVERSE_UNSUPPORTED : S_OK;
    }
    IFACEMETHODIMP GetFastestRate(MFRATE_DIRECTION direction, BOOL, float* rate) noexcept override
    {
        if (!rate) return E_POINTER;
        *rate = direction == MFRATE_REVERSE ? 0 : kFastestRate;
        return direction == MFRATE_REVERSE ? MF_E_REVERSE_UNSUPPORTED : S_OK;
    }
    IFACEMETHODIMP IsRateSupported(BOOL isThinned, float rate, float* nearestRate) noexcept override
    {
        const float nearest = (std::clamp)(rate, 0.0f, kFastestRate);
        if (nearestRate) *nearestRate = nearest;
        if (rate < 0) return MF_E_REVERSE_UNSUPPORTED;
        if (isThinned) return MF_E_THINNING_UNSUPPORTED;
        return nearest == rate ? S_OK : MF_E_UNSUPPORTED_RATE;
    }

    // IMFRateControl
    IFACEMETHODIMP SetRate(BOOL isThinned, float rate) noexcept override
    {
        const HRESULT hr = IsRateSupported(isThinned, rate, nullptr);
        if (FAILED(hr)) return hr;
        std::lock_guard<std::mutex> g(m_mx);
        if (m_shutdown) return MF_E_SHUTDOWN;
        m_rate = rate;
        PROPVARIANT value; PropVariantInit(&value);
        value.vt = VT_R4;
        value.fltVal = rate;
        return m_queue->QueueEventParamVar(MESourceRateChanged, GUID_NULL, S_OK, &value);
    }
    IFACEMETHODIMP GetRate(BOOL* isThinned, float* rate) noexcept override
    {
        std::lock_guard<std::mutex> g(m_mx);
        if (m_shutdown) return MF_E_SHUTDOWN;
        if (isThinned) *isThinned = FALSE;
        if (rate) *rate = m_rate;
        return S_OK;
    }

    // IMFTrustedInput. A normal desktop protected topology asks the source for the CDM's Input Trust Authority, which
    // supplies the PMP decrypter and output policy for this stream.
    IFACEMETHODIMP GetInputTrustAuthority(DWORD streamId, REFIID riid, IUnknown** value) noexcept override
    {
        if (!value) return E_POINTER;
        *value = nullptr;
        if (!m_trustedInput) return MF_E_NOT_PROTECTED;   // no Period is encrypted
        std::lock_guard<std::mutex> g(m_mx);

        // The topology loader asks repeatedly while resolving each protected branch, and with two streams it ALTERNATES
        // between them — so the cache must be keyed by stream id. A single slot would evict the video's authority when
        // the audio branch resolves (and vice versa), and the re-created authority is rejected as DRM_E_LOGICERR.
        HRESULT hr;
        auto it = m_itaByStream.find(streamId);
        if (it != m_itaByStream.end() && it->second)
        {
            // Hand back the EXACT proxy pointer the CDM returned the first time. GetInputTrustAuthority's output is
            // IUnknown** even though riid normally requests IMFInputTrustAuthority; re-querying another interface into
            // this output can produce a proxy/vtable mismatch across the PMP boundary. Mirrors Firefox's MFCDMProxy.
            *value = it->second.get();
            (*value)->AddRef();
            hr = S_OK;
        }
        else
        {
            winrt::com_ptr<::IUnknown> unknown;
            hr = m_trustedInput->GetInputTrustAuthority(streamId, riid, unknown.put());
            if (SUCCEEDED(hr) && unknown)
            {
                m_itaByStream[streamId] = unknown;      // keep the proxy identity itself, not a re-queried interface
                *value = unknown.detach();
                hr = S_OK;
            }
        }
        if (FAILED(hr))
            LogLine("[cenc-src] GetInputTrustAuthority(stream " + std::to_string(streamId) + ") failed hr=" + HrText(hr));
        return hr;
    }

    /// One stream drained. The PRESENTATION only ends when EVERY selected stream has: video and audio never hold the
    /// same number of samples, so a first-stream-wins MEEndOfPresentation truncates playback at whichever track runs out
    /// first — the shorter one, always, and usually well before the real end.
    void NotifyStreamEnded(DWORD streamId)
    {
        std::lock_guard<std::mutex> g(m_mx);
        if (m_shutdown) return;
        m_endedStreams.insert(streamId);
        // The denominator is the streams the topology actually SELECTED, not every stream we offered. If MF declined the
        // audio branch, that stream is never started and can never end — waiting for it would hold the presentation open
        // forever and playback would never report its end.
        size_t total = m_announcedStreams.empty() ? m_streams.size() : m_announcedStreams.size();
        if (m_endedStreams.size() < total) return;
        m_queue->QueueEventParamVar(MEEndOfPresentation, GUID_NULL, S_OK, nullptr);
    }
};

inline void CencMediaStream::NotifySourceEnded()
{
    if (m_source) static_cast<CencMediaSource*>(m_source)->NotifyStreamEnded(m_streamId);
}

// ════════════════════════════════════════════════════════════════════════════════════════════════════════════════
//  Factory: build the media type / stream descriptor / presentation descriptor and wire the demuxed samples.
// ════════════════════════════════════════════════════════════════════════════════════════════════════════════════
/// One track of the source: what is fetched of it so far.
struct CencTrackFeed
{
    std::shared_ptr<const cenc::InitInfo> format;   // of the first Period
    bool isProtected = false;                       // whether any Period is encrypted: only then does the pipeline get a decryptor
    std::vector<cenc::Sample> samples;
};

static winrt::com_ptr<IMFStreamDescriptor> BuildStreamDescriptor(DWORD streamId, const CencTrackFeed& track)
{
    const auto type = BuildStreamType(*track.format, track.isProtected);
    IMFMediaType* types[1] = { type.get() };
    winrt::com_ptr<IMFStreamDescriptor> descriptor;
    winrt::check_hresult(MFCreateStreamDescriptor(streamId, 1, types, descriptor.put()));
    if (track.isProtected) descriptor->SetUINT32(MF_SD_PROTECTED, 1);
    winrt::com_ptr<IMFMediaTypeHandler> handler;
    winrt::check_hresult(descriptor->GetMediaTypeHandler(handler.put()));
    winrt::check_hresult(handler->SetCurrentMediaType(type.get()));
    return descriptor;
}

/// <param name="tracks">The video, and the audio when there is one.</param>
/// <param name="totalDuration100ns">The WHOLE track's duration when only a prefix has been demuxed so far. Required for a
/// streaming build: deriving the presentation duration from the samples in hand would declare the track to be as long as
/// the initial burst (~16s), and the media engine then treats every later position as past the end — the seek bar pins,
/// the clock overshoots ("0:36 / 0:08"), and Play() after a Pause does nothing because the presentation already ended.</param>
/// <param name="isLive">Whether it is a broadcast, which has no duration.</param>
/// <param name="start100ns">Where the media starts to play.</param>
static winrt::com_ptr<CencMediaSource> BuildCencSource(std::vector<CencTrackFeed>&& tracks, bool streaming, uint64_t totalDuration100ns, bool isLive = false,
                                                        int64_t start100ns = 0)
{
    auto source = winrt::make_self<CencMediaSource>();
    source->m_start100ns = start100ns;
    std::vector<winrt::com_ptr<IMFStreamDescriptor>> descriptors;
    // Presentation duration = the longer of the two tracks. Reporting only the video's would cut the last audio samples
    // off (they routinely extend past the final frame), and reporting a partial prefix would make the seek bar lie while
    // the rest of the track is still being fetched — so a STREAMING build reports the caller-supplied total instead.
    uint64_t duration = totalDuration100ns;
    for (CencTrackFeed& track : tracks)
    {
        for (auto const& s : track.samples) duration = (std::max)(duration, s.timeTicks + s.durTicks);
        auto stream = winrt::make_self<CencMediaStream>();
        stream->m_streamId = (DWORD)descriptors.size() + 1;
        stream->m_sd = BuildStreamDescriptor(stream->m_streamId, track);
        stream->m_source = (IMFMediaSource*)source.get();   // weak — source holds the strong ref
        stream->m_isProtected = track.isProtected;
        stream->m_deliveredFormat = track.format;
        stream->m_samples = std::move(track.samples);
        stream->m_complete = !streaming;
        descriptors.push_back(stream->m_sd);
        source->m_streams.push_back(stream);
    }

    std::vector<IMFStreamDescriptor*> descriptorPointers;
    for (auto const& descriptor : descriptors) descriptorPointers.push_back(descriptor.get());
    winrt::check_hresult(MFCreatePresentationDescriptor((DWORD)descriptorPointers.size(), descriptorPointers.data(), source->m_pd.put()));
    for (DWORD i = 0; i < (DWORD)descriptorPointers.size(); i++) source->m_pd->SelectStream(i);
    if (duration && !isLive) source->m_pd->SetUINT64(MF_PD_DURATION, duration);
    return source;
}

// Base64-encode raw bytes (crypt32).
static std::string CencBase64(const uint8_t* data, size_t n)
{
    DWORD cch = 0;
    CryptBinaryToStringA(data, (DWORD)n, CRYPT_STRING_BASE64 | CRYPT_STRING_NOCRLF, nullptr, &cch);
    std::string out(cch, '\0');
    if (cch) CryptBinaryToStringA(data, (DWORD)n, CRYPT_STRING_BASE64 | CRYPT_STRING_NOCRLF, out.data(), &cch);
    while (!out.empty() && out.back() == '\0') out.pop_back();
    return out;
}

// A key ID as a PlayReady header has it: the big-endian ID of the media in the byte order of a GUID, as base64
static std::string KeyIdText(const uint8_t kidBE[16])
{
    uint8_t g[16];
    g[0] = kidBE[3]; g[1] = kidBE[2]; g[2] = kidBE[1]; g[3] = kidBE[0];
    g[4] = kidBE[5]; g[5] = kidBE[4];
    g[6] = kidBE[7]; g[7] = kidBE[6];
    memcpy(g + 8, kidBE + 8, 8);
    return CencBase64(g, 16);
}

// Whether a PlayReady header in these pssh boxes, which is in UTF-16, contains this ASCII text
static bool HasTextInPssh(const std::vector<uint8_t>& pssh, const std::string& text)
{
    std::vector<uint8_t> utf16;
    for (char c : text) { utf16.push_back((uint8_t)c); utf16.push_back(0); }
    return std::search(pssh.begin(), pssh.end(), utf16.begin(), utf16.end()) != pssh.end();
}

// Whether a PlayReady header in these pssh boxes names the key
static bool IsPlayReadyPsshFor(const std::vector<uint8_t>& pssh, const uint8_t kidBE[16])
{
    return HasTextInPssh(pssh, KeyIdText(kidBE));
}

// Whether a PlayReady header in these pssh boxes names the algorithm of the other scheme
static bool IsPlayReadyPsshForOtherScheme(const std::vector<uint8_t>& pssh, cenc::EncryptionScheme scheme)
{
    return HasTextInPssh(pssh, scheme == cenc::EncryptionScheme::Cbcs ? "AESCTR" : "AESCBC");
}

// Build a PlayReady 'pssh' box (system id 9A04F079-9840-4286-AB92-E65BE0885F95) wrapping a WRMHEADER for the given KID
// + license URL. Fallback init data for GenerateRequest when the media carries no pssh box.
static std::vector<uint8_t> BuildPlayReadyPssh(const uint8_t kidBE[16], cenc::EncryptionScheme scheme, const std::wstring& laUrl)
{
    const std::string kidB64 = KeyIdText(kidBE);

    std::wstring xml = std::wstring(L"<WRMHEADER xmlns=\"http://schemas.microsoft.com/DRM/2007/03/PlayReadyHeader\" version=\"4.3.0.0\">")
                       + L"<DATA><PROTECTINFO><KIDS><KID ALGID=\"" + (scheme == cenc::EncryptionScheme::Cbcs ? L"AESCBC" : L"AESCTR") + L"\" VALUE=\"" +
                       std::wstring(kidB64.begin(), kidB64.end()) + L"\"></KID></KIDS></PROTECTINFO>";
    if (!laUrl.empty())
    {
        // A license URL with a query string carries '&', which would make the header malformed XML
        std::wstring escaped;
        for (wchar_t c : laUrl)
        {
            switch (c)
            {
                case L'&': escaped += L"&amp;"; break;
                case L'<': escaped += L"&lt;"; break;
                case L'>': escaped += L"&gt;"; break;
                case L'"': escaped += L"&quot;"; break;
                case L'\'': escaped += L"&apos;"; break;
                default: escaped += c; break;
            }
        }
        xml += L"<LA_URL>" + escaped + L"</LA_URL>";
    }
    xml += L"</DATA></WRMHEADER>";

    // WRMHEADER stored UTF-16LE.
    const uint8_t* xmlBytes = (const uint8_t*)xml.data();
    uint32_t xmlLen = (uint32_t)(xml.size() * sizeof(wchar_t));

    // PlayReady Object: [u32 size][u16 count=1][u16 type=1][u16 length][WRMHEADER].
    std::vector<uint8_t> pro;
    auto put16le = [&](uint16_t v) { pro.push_back((uint8_t)(v & 0xFF)); pro.push_back((uint8_t)(v >> 8)); };
    auto put32le = [&](uint32_t v) { for (int i = 0; i < 4; i++) pro.push_back((uint8_t)((v >> (8 * i)) & 0xFF)); };
    uint32_t proSize = 4 + 2 + 2 + 2 + xmlLen;
    put32le(proSize); put16le(1); put16le(1); put16le((uint16_t)xmlLen);
    pro.insert(pro.end(), xmlBytes, xmlBytes + xmlLen);

    // pssh box (version 0): [u32 size]['pssh'][u32 version+flags=0][SystemID 16][u32 dataSize][PRO].
    static const uint8_t prSystemId[16] = { 0x9A,0x04,0xF0,0x79,0x98,0x40,0x42,0x86,0xAB,0x92,0xE6,0x5B,0xE0,0x88,0x5F,0x95 };
    std::vector<uint8_t> box;
    uint32_t boxSize = 8 + 4 + 16 + 4 + (uint32_t)pro.size();
    auto putBE32 = [&](uint32_t v) { box.push_back((uint8_t)(v >> 24)); box.push_back((uint8_t)(v >> 16)); box.push_back((uint8_t)(v >> 8)); box.push_back((uint8_t)v); };
    putBE32(boxSize);
    box.push_back('p'); box.push_back('s'); box.push_back('s'); box.push_back('h');
    putBE32(0);   // version+flags
    box.insert(box.end(), prSystemId, prSystemId + 16);
    putBE32((uint32_t)pro.size());
    box.insert(box.end(), pro.begin(), pro.end());
    return box;
}

// The init data that asks for the license of the key of `format`. A header of the service is better than one that is built here: a service
// can put its own ID and address in it, and issue a license that doesn't fit when it finds the address of the app's own server there.
static std::vector<uint8_t> ChooseInitData(const cenc::InitInfo& format, const std::wstring& laUrl)
{
    if (IsPlayReadyPsshFor(format.pssh, format.kid)) return format.pssh;
    // Some packagers write the algorithm of cenc into the manifest of media in cbcs, and Windows refuses the license for it
    if (IsPlayReadyPsshFor(format.manifestPssh, format.kid) && !IsPlayReadyPsshForOtherScheme(format.manifestPssh, format.scheme)) return format.manifestPssh;
    // The PSSH of a segment can announce the next key instead
    if (!format.pssh.empty() && !format.isFromEncryptionGroup) return format.pssh;
    return BuildPlayReadyPssh(format.kid, format.scheme, laUrl);
}
