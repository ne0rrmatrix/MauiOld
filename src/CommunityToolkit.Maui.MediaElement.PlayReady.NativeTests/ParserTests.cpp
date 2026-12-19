// Tests of the media parser of CommunityToolkit.Maui.MediaElement.PlayReady's native component (CencMediaSource.h): init and media
// segments built byte by byte, so they run without the network, a license or a GPU. Exit code: the number of failed tests.
// The parser is static code that PlayReadyNative.cpp includes after the helpers and headers it uses, so the tests include that file.
#include "PlayReadyNative.cpp"

#include <psapi.h>
#include <iostream>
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

    struct ParsedSegment
    {
        int sampleCount = 0;
        std::vector<cenc::Sample> samples;
        uint64_t nextDecodeTicks = 0;
    };

    ParsedSegment ParseSegment(const Bytes& segment, const cenc::InitInfo& info, uint64_t decodeTicks = 0)
    {
        ParsedSegment parsed;
        parsed.nextDecodeTicks = decodeTicks;
        parsed.sampleCount = cenc::ParseSegment(segment, info, parsed.samples, parsed.nextDecodeTicks);
        return parsed;
    }

    size_t GetPeakWorkingSetMegabytes()
    {
        PROCESS_MEMORY_COUNTERS counters{};
        K32GetProcessMemoryInfo(GetCurrentProcess(), &counters, sizeof counters);
        return counters.PeakWorkingSetSize >> 20;
    }

    std::vector<std::string> failures;

    void ExpectEqual(uint64_t expected, uint64_t actual, const char* what)
    {
        if (expected != actual)
        {
            failures.push_back(std::string(what) + ": expected " + std::to_string(expected) + ", actual " + std::to_string(actual));
        }
    }

    void ExpectBytes(const Bytes& expected, const Bytes& actual, const char* what)
    {
        if (expected != actual)
        {
            std::string text;
            for (auto byte : actual)
            {
                char hex[4];
                std::snprintf(hex, sizeof hex, "%02X ", byte);
                text += hex;
            }
            failures.push_back(std::string(what) + ": unexpected bytes " + text);
        }
    }

    void ExpectTrue(bool condition, const char* what)
    {
        if (!condition)
        {
            failures.push_back(what);
        }
    }

    // ── Times and bytes ──────────────────────────────────────────────────────────────────────────────────────────────

    void ANormalFragmentGivesEverySampleWithItsBytesAndTimes()
    {
        // Arrange
        auto info = CreateAudioTrack();
        auto tfdt = CreateBox("tfdt", CreateUInt32s({ 0x01000000, 0, 96000 }));
        auto segment = CreateFragment(Join({ CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 }), tfdt }), trunHasSizes, 2, { 3, 4 },
            { 1, 2, 3, 4, 5, 6, 7 });

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        ExpectEqual(2, parsed.sampleCount, "samples");
        ExpectBytes({ 1, 2, 3 }, parsed.samples.at(0).data, "first sample");
        ExpectBytes({ 4, 5, 6, 7 }, parsed.samples.at(1).data, "second sample");
        ExpectEqual(96000, parsed.samples.at(0).decodeTicks, "first decode time");
        ExpectEqual(97024, parsed.samples.at(1).decodeTicks, "second decode time");
        ExpectEqual(97024, parsed.samples.at(1).timeTicks, "second presentation time");
        ExpectEqual(1024, parsed.samples.at(1).durTicks, "duration");
        ExpectEqual(98048, parsed.nextDecodeTicks, "next segment's decode time");
    }

    void AFragmentWithoutDurationsTakesThemFromItsTracksTrex()
    {
        // Arrange
        auto init = CreateInit(CreateTkhdVersion0(2), {},
            CreateBox("mvex", Join({ CreateTrex(1, 512, 0, 0), CreateTrex(2, 1024, 0, sampleIsNotSync) })));
        auto info = CreateAudioTrack();
        cenc::ParseInit(init, info);
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof), trunHasSizes, 3, { 5, 5, 5 }, Bytes(15, 0x55));

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        ExpectEqual(3, parsed.sampleCount, "samples");
        ExpectEqual(0, parsed.samples.at(0).decodeTicks, "first decode time");
        ExpectEqual(1024, parsed.samples.at(1).decodeTicks, "second decode time");
        ExpectEqual(2048, parsed.samples.at(2).decodeTicks, "third decode time");
        ExpectEqual(1024, parsed.samples.at(2).durTicks, "duration");
        ExpectEqual(3072, parsed.nextDecodeTicks, "next segment's decode time");
    }

    void ATfhdDefaultOverridesTheTrexDefault()
    {
        // Arrange
        auto info = CreateAudioTrack();
        info.defaultSampleDuration = 1024;
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 2000 }), trunHasSizes, 2, { 1, 1 }, { 7, 8 });

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        ExpectEqual(2000, parsed.samples.at(1).decodeTicks, "second decode time");
        ExpectEqual(4000, parsed.nextDecodeTicks, "next segment's decode time");
    }

    void ATrunDurationOverridesTheTfhdDefault()
    {
        // Arrange
        auto info = CreateAudioTrack();
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 }), trunHasDurations | trunHasSizes, 2,
            { 500, 1, 700, 1 }, { 7, 8 });

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        ExpectEqual(500, parsed.samples.at(0).durTicks, "first duration");
        ExpectEqual(500, parsed.samples.at(1).decodeTicks, "second decode time");
        ExpectEqual(1200, parsed.nextDecodeTicks, "next segment's decode time");
    }

    // ── Init segment ─────────────────────────────────────────────────────────────────────────────────────────────────

    void ParseInitTakesTheTrexOfItsTrackFromAVersion1Tkhd()
    {
        // Arrange
        auto init = CreateInit(CreateTkhdVersion1(7), {},
            CreateBox("mvex", Join({ CreateTrex(3, 100, 10, 1), CreateTrex(7, 200, 20, sampleIsNotSync) })));
        cenc::InitInfo info;

        // Act
        cenc::ParseInit(init, info);

        // Assert
        ExpectEqual(7, info.trackId, "track ID");
        ExpectEqual(200, info.defaultSampleDuration, "duration");
        ExpectEqual(20, info.defaultSampleSize, "size");
        ExpectEqual(sampleIsNotSync, info.defaultSampleFlags, "flags");
    }

    void ParseInitTakesTheFirstTrexWhenNoneIsForItsTrack()
    {
        // Arrange
        auto init = CreateInit(CreateTkhdVersion0(1), {}, CreateBox("mvex", Join({ CreateTrex(9, 300, 0, 0), CreateTrex(8, 400, 0, 0) })));
        cenc::InitInfo info;

        // Act
        cenc::ParseInit(init, info);

        // Assert
        ExpectEqual(300, info.defaultSampleDuration, "duration");
    }

    void ParseInitTakesTheFirstEditThatIsNotEmpty()
    {
        // Arrange
        // Version 0 entries: segment duration, media time (-1 = empty), media rate 1.0
        auto elst = CreateBox("elst", CreateUInt32s({ 0, 2, 1000, 0xFFFFFFFF, 0x00010000, 1000, 1024, 0x00010000 }));
        auto init = CreateInit(CreateTkhdVersion0(1), CreateBox("edts", elst), {});
        cenc::InitInfo info;

        // Act
        cenc::ParseInit(init, info);

        // Assert
        ExpectEqual(1024, info.editMediaTime, "edit media time");
    }

    // ── Edit lists ───────────────────────────────────────────────────────────────────────────────────────────────────

    void AudioPrimingThatEndsBefore0IsDroppedAndTheRestStartsAt0()
    {
        // Arrange
        auto info = CreateAudioTrack();
        info.editMediaTime = 1024;
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 }), trunHasSizes, 3, { 1, 1, 1 }, { 1, 2, 3 });

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        ExpectEqual(2, parsed.sampleCount, "samples");
        ExpectBytes({ 2 }, parsed.samples.at(0).data, "first kept sample");
        ExpectEqual(0, parsed.samples.at(0).timeTicks, "first presentation time");
        ExpectEqual(1024, parsed.samples.at(1).timeTicks, "second presentation time");
        ExpectEqual(3072, parsed.nextDecodeTicks, "next segment's decode time");
    }

    void VideoBeforeTheEditIsKeptAt0()
    {
        // Arrange
        auto info = CreateVideoTrack();
        info.editMediaTime = 2;
        Bytes nal = { 0, 0, 0, 1, 0x65 };
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1 }), trunHasSizes | trunHasCompositionOffsets, 2,
            { 5, 0, 5, 3 }, Join({ nal, nal }));

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        ExpectEqual(2, parsed.sampleCount, "samples");
        ExpectEqual(0, parsed.samples.at(0).timeTicks, "first presentation time");
        ExpectEqual(2, parsed.samples.at(1).timeTicks, "second presentation time");
    }

    // ── H.264 and encryption ─────────────────────────────────────────────────────────────────────────────────────────

    void AvccLengthPrefixesBecomeAnnexBStartCodes()
    {
        // Arrange
        auto info = CreateVideoTrack();
        Bytes sample = { 0, 0, 0, 2, 0x09, 0x10, 0, 0, 0, 1, 0x65 };
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 3000 }), trunHasSizes, 1, { (uint32_t)sample.size() }, sample);

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        ExpectBytes({ 0, 0, 0, 1, 0x09, 0x10, 0, 0, 0, 1, 0x65 }, parsed.samples.at(0).data, "Annex-B sample");
    }

    void AnEncryptedKeyframeCarriesItsParameterSetsInItsFirstClearRange()
    {
        // Arrange
        auto info = CreateVideoTrack();
        info.encrypted = true;
        info.perSampleIvSize = 8;
        info.spspps = { 0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x68, 0xCE };
        // One entry: an 8-byte IV, one subsample of 5 clear bytes (the length prefix and the NAL header) and 4 encrypted ones
        auto senc = CreateBox("senc", Join({ CreateUInt32s({ sencHasSubsamples, 1 }), Bytes{ 1, 2, 3, 4, 5, 6, 7, 8, 0, 1, 0, 5, 0, 0, 0, 4 } }));
        Bytes sample = { 0, 0, 0, 5, 0x65, 0xAA, 0xBB, 0xCC, 0xDD };
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 3000 }), trunHasSizes, 1, { (uint32_t)sample.size() }, sample, senc);

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        auto& parsedSample = parsed.samples.at(0);
        ExpectBytes(Join({ info.spspps, Bytes{ 0, 0, 0, 1, 0x65, 0xAA, 0xBB, 0xCC, 0xDD } }), parsedSample.data, "keyframe");
        ExpectEqual(1, parsedSample.subsamples.size(), "subsamples");
        ExpectEqual(5 + info.spspps.size(), parsedSample.subsamples.at(0).clearBytes, "clear bytes");
        ExpectEqual(4, parsedSample.subsamples.at(0).encBytes, "encrypted bytes");
        ExpectBytes({ 1, 2, 3, 4, 5, 6, 7, 8 }, parsedSample.iv, "IV");
    }

    void ATrackWithoutPerSampleIvsUsesItsConstantIv()
    {
        // Arrange
        auto info = CreateAudioTrack();
        info.encrypted = true;
        info.constIv = Bytes(16, 0x42);
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 }), trunHasSizes, 1, { 1 }, { 9 });

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        ExpectBytes(info.constIv, parsed.samples.at(0).iv, "IV");
    }

    void OnlyVideoTakesTheNonSyncFlag()
    {
        // Arrange
        Bytes nal = { 0, 0, 0, 1, 0x41 };
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration | tfhdHasFlags, { 1, sampleIsNotSync }), trunHasSizes, 1, { 5 }, nal);

        // Act
        auto video = ParseSegment(segment, CreateVideoTrack());
        auto audio = ParseSegment(segment, CreateAudioTrack());

        // Assert
        ExpectTrue(!video.samples.at(0).keyframe, "a non-sync video sample is not a keyframe");
        ExpectTrue(audio.samples.at(0).keyframe, "every audio sample is a keyframe");
    }

    // ── Segments from the network that would read past their bytes or exhaust memory ─────────────────────────────────

    void ATfhdThatAnnouncesFieldsPastItsEndRejectsTheSegment()
    {
        // Arrange
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration | tfhdHasSize | tfhdHasFlags), trunHasSizes, 1, { 1 }, { 9 });

        // Act
        auto parsed = ParseSegment(segment, CreateAudioTrack());

        // Assert
        ExpectEqual(0, parsed.samples.size(), "samples");
    }

    void ATrunWhoseRecordsDoNotFitRejectsTheSegment()
    {
        // Arrange
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 }), trunHasSizes, 10, { 1, 1 }, { 9, 9 });

        // Act
        auto parsed = ParseSegment(segment, CreateAudioTrack());

        // Assert
        ExpectEqual(0, parsed.samples.size(), "samples");
    }

    void ASampleCountPastTheSegmentsBytesRejectsTheSegment()
    {
        // Arrange
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration | tfhdHasSize, { 1024, 1 }), 0, 400000000, {}, Bytes(20, 0x55));

        // Act
        auto parsed = ParseSegment(segment, CreateAudioTrack());

        // Assert
        ExpectEqual(0, parsed.sampleCount, "samples");
    }

    void EmptySamplesAreNotKept()
    {
        // Arrange
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 }), 0, 1000, {}, Bytes(1000, 0x55));

        // Act
        auto parsed = ParseSegment(segment, CreateAudioTrack());

        // Assert
        ExpectEqual(0, parsed.samples.size(), "samples");
    }

    void ASencCountPastTheSamplesAllocatesNothingForIt()
    {
        // Arrange
        auto senc = CreateBox("senc", CreateUInt32s({ 0, 8000000 }));
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration | tfhdHasSize, { 1024, 10 }), 0, 2, {}, Bytes(20, 0x55), senc);
        auto peakBefore = GetPeakWorkingSetMegabytes();

        // Act
        auto parsed = ParseSegment(segment, CreateAudioTrack());

        // Assert
        ExpectEqual(2, parsed.sampleCount, "samples");
        ExpectTrue(GetPeakWorkingSetMegabytes() - peakBefore < 50, "the senc count allocates at most 50 MB");
    }

    void ABaseDataOffsetPastTheSegmentRejectsIt()
    {
        // Arrange
        auto segment = CreateFragment(CreateTfhd(tfhdHasBaseDataOffset | tfhdHasDuration, { 0, 1000000, 1024 }), trunHasSizes, 1, { 1 }, { 9 });

        // Act
        auto parsed = ParseSegment(segment, CreateAudioTrack());

        // Assert
        ExpectEqual(0, parsed.samples.size(), "samples");
    }

    void ADataOffsetBeforeTheSegmentRejectsIt()
    {
        // Arrange
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 }), trunHasSizes, 1, { 1 }, { 9 }, {}, -1000);

        // Act
        auto parsed = ParseSegment(segment, CreateAudioTrack());

        // Assert
        ExpectEqual(0, parsed.samples.size(), "samples");
    }

    struct Test
    {
        const char* name;
        void (*run)();
    };

    const Test tests[] = {
        { "ANormalFragmentGivesEverySampleWithItsBytesAndTimes", ANormalFragmentGivesEverySampleWithItsBytesAndTimes },
        { "AFragmentWithoutDurationsTakesThemFromItsTracksTrex", AFragmentWithoutDurationsTakesThemFromItsTracksTrex },
        { "ATfhdDefaultOverridesTheTrexDefault", ATfhdDefaultOverridesTheTrexDefault },
        { "ATrunDurationOverridesTheTfhdDefault", ATrunDurationOverridesTheTfhdDefault },
        { "ParseInitTakesTheTrexOfItsTrackFromAVersion1Tkhd", ParseInitTakesTheTrexOfItsTrackFromAVersion1Tkhd },
        { "ParseInitTakesTheFirstTrexWhenNoneIsForItsTrack", ParseInitTakesTheFirstTrexWhenNoneIsForItsTrack },
        { "ParseInitTakesTheFirstEditThatIsNotEmpty", ParseInitTakesTheFirstEditThatIsNotEmpty },
        { "AudioPrimingThatEndsBefore0IsDroppedAndTheRestStartsAt0", AudioPrimingThatEndsBefore0IsDroppedAndTheRestStartsAt0 },
        { "VideoBeforeTheEditIsKeptAt0", VideoBeforeTheEditIsKeptAt0 },
        { "AvccLengthPrefixesBecomeAnnexBStartCodes", AvccLengthPrefixesBecomeAnnexBStartCodes },
        { "AnEncryptedKeyframeCarriesItsParameterSetsInItsFirstClearRange", AnEncryptedKeyframeCarriesItsParameterSetsInItsFirstClearRange },
        { "ATrackWithoutPerSampleIvsUsesItsConstantIv", ATrackWithoutPerSampleIvsUsesItsConstantIv },
        { "OnlyVideoTakesTheNonSyncFlag", OnlyVideoTakesTheNonSyncFlag },
        { "ATfhdThatAnnouncesFieldsPastItsEndRejectsTheSegment", ATfhdThatAnnouncesFieldsPastItsEndRejectsTheSegment },
        { "ATrunWhoseRecordsDoNotFitRejectsTheSegment", ATrunWhoseRecordsDoNotFitRejectsTheSegment },
        { "ASampleCountPastTheSegmentsBytesRejectsTheSegment", ASampleCountPastTheSegmentsBytesRejectsTheSegment },
        { "EmptySamplesAreNotKept", EmptySamplesAreNotKept },
        { "ASencCountPastTheSamplesAllocatesNothingForIt", ASencCountPastTheSamplesAllocatesNothingForIt },
        { "ABaseDataOffsetPastTheSegmentRejectsIt", ABaseDataOffsetPastTheSegmentRejectsIt },
        { "ADataOffsetBeforeTheSegmentRejectsIt", ADataOffsetBeforeTheSegmentRejectsIt },
    };
}

int main()
{
    int failedTests = 0;
    for (auto& test : tests)
    {
        failures.clear();
        try
        {
            test.run();
        }
        catch (const std::exception& exception)
        {
            // at() on a sample the parser did not produce
            failures.push_back(std::string("threw ") + exception.what());
        }

        std::cout << (failures.empty() ? "PASS " : "FAIL ") << test.name << std::endl;
        for (auto& failure : failures)
        {
            std::cout << "    " << failure << std::endl;
        }
        failedTests += failures.empty() ? 0 : 1;
    }

    std::cout << std::size(tests) - failedTests << " of " << std::size(tests) << " parser tests passed" << std::endl;
    return failedTests;
}
