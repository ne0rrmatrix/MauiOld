// Builds init and media segments byte by byte, for the parser tests and the parser fuzzer. Included after PlayReadyNative.cpp.
#pragma once

#include <optional>

namespace
{
    using Bytes = std::vector<uint8_t>;

    void AppendUInt32(Bytes& bytes, uint32_t value)
    {
        for (int shift = 24; shift >= 0; shift -= 8)
        {
            bytes.push_back((uint8_t)(value >> shift));
        }
    }

    Bytes CreateBox(const char* type, const Bytes& payload)
    {
        Bytes bytes;
        AppendUInt32(bytes, (uint32_t)payload.size() + 8);
        bytes.insert(bytes.end(), type, type + 4);
        bytes.insert(bytes.end(), payload.begin(), payload.end());
        return bytes;
    }

    Bytes Join(std::initializer_list<Bytes> parts)
    {
        Bytes bytes;
        for (auto& part : parts)
        {
            bytes.insert(bytes.end(), part.begin(), part.end());
        }
        return bytes;
    }

    Bytes CreateUInt32s(std::initializer_list<uint32_t> values, size_t paddedSize = 0)
    {
        Bytes bytes;
        for (auto value : values)
        {
            AppendUInt32(bytes, value);
        }
        if (bytes.size() < paddedSize)
        {
            bytes.resize(paddedSize, 0);
        }
        return bytes;
    }

    constexpr uint32_t defaultBaseIsMoof = 0x020000;
    constexpr uint32_t tfhdHasBaseDataOffset = 0x000001;
    constexpr uint32_t tfhdHasSampleEntry = 0x000002;
    constexpr uint32_t tfhdHasDuration = 0x000008;
    constexpr uint32_t tfhdHasSize = 0x000010;
    constexpr uint32_t tfhdHasFlags = 0x000020;
    constexpr uint32_t trunHasDurations = 0x000100;
    constexpr uint32_t trunHasSizes = 0x000200;
    constexpr uint32_t trunHasFlags = 0x000400;
    constexpr uint32_t trunHasCompositionOffsets = 0x000800;
    constexpr uint32_t sampleIsNotSync = 0x00010000;
    constexpr uint32_t sencHasSubsamples = 0x000002;

    Bytes CreateTfhd(uint32_t flags, std::initializer_list<uint32_t> fields = {})
    {
        auto payload = CreateUInt32s({ flags, 1 });
        auto fieldBytes = CreateUInt32s(fields);
        payload.insert(payload.end(), fieldBytes.begin(), fieldBytes.end());
        return CreateBox("tfhd", payload);
    }

    // A moof with one traf, then the mdat. The trun's data offset points at the mdat's payload unless dataOffset gives another.
    // sampleFields are the trun's fields after its data offset, for each sample in turn.
    Bytes CreateFragment(const Bytes& boxesBeforeTrun, uint32_t trunFlags, uint32_t sampleCount, std::initializer_list<uint32_t> sampleFields,
        const Bytes& mdatPayload, const Bytes& boxesAfterTrun = {}, std::optional<int32_t> dataOffset = std::nullopt)
    {
        auto createMoof = [&](uint32_t offset) {
            auto trun = CreateUInt32s({ trunFlags | 0x000001, sampleCount, offset });
            auto fields = CreateUInt32s(sampleFields);
            trun.insert(trun.end(), fields.begin(), fields.end());
            return CreateBox("moof", CreateBox("traf", Join({ boxesBeforeTrun, CreateBox("trun", trun), boxesAfterTrun })));
        };
        auto mdatPayloadOffset = (uint32_t)createMoof(0).size() + 8;
        auto offset = dataOffset.has_value() ? (uint32_t)*dataOffset : mdatPayloadOffset;
        return Join({ createMoof(offset), CreateBox("mdat", mdatPayload) });
    }

    // An init segment with one track: its tkhd, an empty mdia and the trak's other boxes, then the moov's other boxes
    Bytes CreateInit(const Bytes& tkhd, const Bytes& trakBoxes, const Bytes& moovBoxes)
    {
        auto trak = CreateBox("trak", Join({ tkhd, CreateBox("mdia", {}), trakBoxes }));
        return CreateBox("moov", Join({ trak, moovBoxes }));
    }

    // version 0: version/flags, creation time, modification time, track_ID, then fields the parser does not read
    Bytes CreateTkhdVersion0(uint32_t trackId) { return CreateBox("tkhd", CreateUInt32s({ 0, 0, 0, trackId }, 84)); }

    // version 1: 64-bit creation and modification times before the track_ID
    Bytes CreateTkhdVersion1(uint32_t trackId) { return CreateBox("tkhd", CreateUInt32s({ 0x01000000, 0, 0, 0, 0, trackId }, 96)); }

    Bytes CreateTrex(uint32_t trackId, uint32_t duration, uint32_t size, uint32_t flags)
    {
        return CreateBox("trex", CreateUInt32s({ 0, trackId, 1, duration, size, flags }));
    }

    Bytes CreateSchm(const std::string& scheme)
    {
        return CreateBox("schm", Join({ CreateUInt32s({ 0 }), Bytes(scheme.begin(), scheme.end()), CreateUInt32s({ 0x00010000 }) }));
    }

    // An init segment with an encrypted AAC track: moov/trak/mdia/minf/stbl/stsd/enca with its esds, and sinf/schi/tenc
    Bytes CreateEncryptedAudioInit(uint8_t perSampleIvSize, const std::string& scheme = "cenc")
    {
        // ES_Descriptor (3 bytes of fields) > DecoderConfigDescriptor (13 bytes of fields) > AudioSpecificConfig: AAC-LC, 48 kHz, stereo
        auto esds = CreateBox("esds", Join({ Bytes{ 0, 0, 0, 0, 0x03, 22, 0, 1, 0, 0x04, 17 }, Bytes(13, 0), Bytes{ 0x05, 2, 0x11, 0x90 } }));
        auto tenc = CreateBox("tenc", Join({ Bytes{ 0, 0, 0, 0, 0, 0, 1, perSampleIvSize }, Bytes(16, 0x42) }));
        auto schm = CreateSchm(scheme);
        auto sinf = CreateBox("sinf", Join({ CreateBox("frma", { 'm', 'p', '4', 'a' }), schm, CreateBox("schi", tenc) }));
        // AudioSampleEntry: 16 bytes the parser skips, 2 channels, 16 bits, 4 bytes it skips, 48000 Hz as 16.16
        auto entryFields = Join({ Bytes(16, 0), Bytes{ 0, 2, 0, 16, 0, 0, 0, 0, 0xBB, 0x80, 0, 0 } });
        auto stsd = CreateBox("stsd", Join({ CreateUInt32s({ 0, 1 }), CreateBox("enca", Join({ entryFields, esds, sinf })) }));
        auto mdia = CreateBox("mdia", Join({ CreateBox("mdhd", CreateUInt32s({ 0, 0, 0, 48000, 0, 0 })), CreateBox("minf", CreateBox("stbl", stsd)) }));
        return CreateBox("moov", CreateBox("trak", Join({ CreateTkhdVersion0(1), mdia })));
    }

    // An init segment with an encrypted video track of 640 x 360: moov/trak/mdia/minf/stbl/stsd/encv with its avcC or hvcC, and sinf with `schm`
    // and schi/tenc, then the stbl's other boxes
    Bytes CreateEncryptedVideoInit(const std::string& sampleEntry, const Bytes& decoderConfig, const Bytes& schm, const Bytes& tenc, const Bytes& stblBoxes = {})
    {
        auto sinf = CreateBox("sinf", Join({ CreateBox("frma", Bytes(sampleEntry.begin(), sampleEntry.end())), schm, CreateBox("schi", tenc) }));
        // VisualSampleEntry: 24 bytes the parser skips, the width and the height, then 50 bytes it skips
        auto entryFields = Join({ Bytes(24, 0), Bytes{ 2, 0x80, 1, 0x68 }, Bytes(50, 0) });
        auto stsd = CreateBox("stsd", Join({ CreateUInt32s({ 0, 1 }), CreateBox("encv", Join({ entryFields, decoderConfig, sinf })) }));
        auto stbl = CreateBox("stbl", Join({ stsd, stblBoxes }));
        auto mdia = CreateBox("mdia", Join({ CreateBox("mdhd", CreateUInt32s({ 0, 0, 0, 90000, 0, 0 })), CreateBox("minf", stbl) }));
        return CreateBox("moov", CreateBox("trak", Join({ CreateTkhdVersion0(1), mdia })));
    }

    Bytes CreateAvcC()
    {
        // Version, profile, compatibility, level, 4-byte lengths, one SPS and one PPS of 2 bytes each
        return CreateBox("avcC", { 1, 0x42, 0, 30, 0xFF, 0xE1, 0, 2, 0x67, 0x42, 1, 0, 2, 0x68, 0xCE });
    }

    // 21 bytes about the profile and the pictures, 4-byte lengths, then `arrays`: each a NAL type, a 16-bit count, and the NAL units after
    // their 16-bit lengths
    Bytes CreateHvcC(uint8_t arrayCount, const Bytes& arrays)
    {
        return CreateBox("hvcC", Join({ Bytes{ 1 }, Bytes(20, 0), Bytes{ 0xFF, arrayCount }, arrays }));
    }

    // 8-byte IVs per sample
    Bytes CreateTencWithSampleIvs()
    {
        return CreateBox("tenc", Join({ Bytes{ 0, 0, 0, 0, 0, 0, 1, 8 }, Bytes(16, 0x42) }));
    }

    // H.264, and no box that names the scheme
    Bytes CreateEncryptedVideoInit()
    {
        return CreateEncryptedVideoInit("avc1", CreateAvcC(), {}, CreateTencWithSampleIvs());
    }

    // A VPS (NAL type 32), an SPS (33), a PPS (34) and, as x265 writes it, an SEI message (39)
    Bytes CreateEncryptedHevcInit()
    {
        const Bytes arrays{ 0xA0, 0, 1, 0, 2, 0x40, 1, 0xA1, 0, 1, 0, 3, 0x42, 1, 2, 0xA2, 0, 1, 0, 2, 0x44, 1, 0xA7, 0, 1, 0, 4, 0x4E, 1, 5, 6 };
        return CreateEncryptedVideoInit("hvc1", CreateHvcC(4, arrays), CreateSchm("cenc"), CreateTencWithSampleIvs());
    }

    // cbcs as services use it for video: 1 encrypted block of 10, and one 16-byte IV for all samples
    Bytes CreateCbcsVideoInit()
    {
        return CreateEncryptedVideoInit("avc1", CreateAvcC(), CreateSchm("cbcs"), CreateBox("tenc", Join({ Bytes{ 1, 0, 0, 0, 0, 0x19, 1, 0 }, Bytes(16, 0x42), Bytes{ 16 }, Bytes(16, 0x24) })));
    }

    // An encrypted AAC track that also has an unencrypted sample entry, as packagers write it that leave the start of the media
    // unencrypted. Its trex says which entry its fragments use.
    Bytes CreateAudioInitWithClearEntry(bool isClearEntryFirst, uint32_t defaultSampleEntry)
    {
        auto esds = CreateBox("esds", Join({ Bytes{ 0, 0, 0, 0, 0x03, 22, 0, 1, 0, 0x04, 17 }, Bytes(13, 0), Bytes{ 0x05, 2, 0x11, 0x90 } }));
        auto sinf = CreateBox("sinf", Join({ CreateBox("frma", { 'm', 'p', '4', 'a' }), CreateSchm("cenc"), CreateBox("schi", CreateTencWithSampleIvs()) }));
        auto entryFields = Join({ Bytes(16, 0), Bytes{ 0, 2, 0, 16, 0, 0, 0, 0, 0xBB, 0x80, 0, 0 } });
        auto clearEntry = CreateBox("mp4a", Join({ entryFields, esds }));
        auto encryptedEntry = CreateBox("enca", Join({ entryFields, esds, sinf }));
        auto entries = isClearEntryFirst ? Join({ clearEntry, encryptedEntry }) : Join({ encryptedEntry, clearEntry });
        auto stbl = CreateBox("stbl", CreateBox("stsd", Join({ CreateUInt32s({ 0, 2 }), entries })));
        auto mdia = CreateBox("mdia", Join({ CreateBox("mdhd", CreateUInt32s({ 0, 0, 0, 48000, 0, 0 })), CreateBox("minf", stbl) }));
        auto trex = CreateBox("trex", CreateUInt32s({ 0, 1, defaultSampleEntry, 1024, 0, 0 }));
        return CreateBox("moov", Join({ CreateBox("trak", Join({ CreateTkhdVersion0(1), mdia })), CreateBox("mvex", trex) }));
    }

    constexpr uint32_t firstGroupOfTheFragment = 0x10001;

    // The encryption of a group of samples: no pattern, and a key ID that repeats one byte
    Bytes CreateEncryptionGroup(bool isProtected, uint8_t perSampleIvSize, uint8_t keyIdByte)
    {
        return Join({ Bytes{ 0, 0, isProtected, perSampleIvSize }, Bytes(16, keyIdByte) });
    }

    // The smallest video sample that the parser takes: the length of its NAL unit, and the unit
    const Bytes smallestVideoSample{ 0, 0, 0, 1, 0x65 };

    // The entry of that sample in a senc with subsamples: the IV, and one range with the length clear and the unit encrypted
    Bytes CreateSmallestSencEntry(uint8_t ivByte) { return Join({ Bytes(8, ivByte), Bytes{ 0, 1, 0, 4, 0, 0, 0, 1 } }); }

    // version 1: the length of every group, their count, then the groups
    Bytes CreateSgpd(uint32_t count, const Bytes& groups)
    {
        return CreateBox("sgpd", Join({ CreateUInt32s({ 0x01000000, cenc::fourcc("seig"), 20, count }), groups }));
    }

    // Runs of samples: for each one its number of samples and the index of their group, or 0 for the default of the track
    Bytes CreateSbgp(uint32_t runCount, std::initializer_list<uint32_t> runs)
    {
        return CreateBox("sbgp", Join({ CreateUInt32s({ 0, cenc::fourcc("seig"), runCount }), CreateUInt32s(runs) }));
    }

    cenc::InitInfo CreateAudioTrack()
    {
        cenc::InitInfo info;
        info.kind = cenc::TrackKind::Audio;
        info.timescale = 48000;
        info.perSampleIvSize = 0;
        return info;
    }

    cenc::InitInfo CreateVideoTrack()
    {
        cenc::InitInfo info;
        info.kind = cenc::TrackKind::Video;
        info.timescale = 90000;
        info.perSampleIvSize = 0;
        return info;
    }
}
