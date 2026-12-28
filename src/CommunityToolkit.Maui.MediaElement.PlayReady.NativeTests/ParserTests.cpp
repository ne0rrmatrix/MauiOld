// Tests of the media parser of CommunityToolkit.Maui.MediaElement.PlayReady's native component (CencMediaSource.h) and of the segment
// lists that its feeder follows (SegmentTimeline.h). The init and media segments are built byte by byte, so they run without the network, a license or a GPU. Exit code: the number of failed tests.
// The parser is static code that PlayReadyNative.cpp includes after the helpers and headers it uses, so the tests include that file.
#include "PlayReadyNative.cpp"
#include "Mp4Builder.h"

#include <psapi.h>
#include <iostream>

namespace
{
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

    void MoreSamplesThanARealSegmentHasRejectsTheSegment()
    {
        // Arrange
        const uint32_t sampleCount = cenc::kMaxSamplesPerSegment + 1;
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration | tfhdHasSize, { 1024, 1 }), 0, sampleCount, {}, Bytes(sampleCount, 0x55));

        // Act
        auto parsed = ParseSegment(segment, CreateAudioTrack());

        // Assert
        ExpectEqual(0, parsed.samples.size(), "samples");
    }

    void ParameterSetsCopiedIntoEveryKeyframeStayWithinTheirLimit()
    {
        // Arrange
        constexpr uint32_t sampleCount = 1000;
        auto info = CreateVideoTrack();
        info.spspps = Bytes(1024 * 1024, 0x67);
        Bytes nals;
        for (uint32_t i = 0; i < sampleCount; i++)
        {
            nals.insert(nals.end(), { 0, 0, 0, 1, 0x65 });
        }
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration | tfhdHasSize, { 1, 5 }), 0, sampleCount, {}, nals);

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        ExpectEqual(cenc::kMaxParameterSetBytesPerSegment / info.spspps.size(), parsed.samples.size(), "samples");
    }

    void AnEncryptionMapPastTheSampleEndsTheSegmentBeforeIt()
    {
        // Arrange
        auto info = CreateAudioTrack();
        info.encrypted = true;
        info.perSampleIvSize = 8;
        // Two entries, each an 8-byte IV and one subsample: 0 clear and 4 encrypted bytes, then 0 clear and 5 encrypted ones
        Bytes firstEntry = { 1, 2, 3, 4, 5, 6, 7, 8, 0, 1, 0, 0, 0, 0, 0, 4 };
        Bytes secondEntry = { 1, 2, 3, 4, 5, 6, 7, 9, 0, 1, 0, 0, 0, 0, 0, 5 };
        auto senc = CreateBox("senc", Join({ CreateUInt32s({ sencHasSubsamples, 2 }), firstEntry, secondEntry }));
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 }), trunHasSizes, 2, { 4, 4 }, Bytes(8, 0x55), senc);

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        ExpectEqual(1, parsed.samples.size(), "samples");
    }

    void ADecodeTimeThatWouldOverflowRejectsTheSegment()
    {
        // Arrange
        auto tfdt = CreateBox("tfdt", CreateUInt32s({ 0x01000000, 0xFFFFFFFF, 0xFFFFFFFF }));
        auto segment = CreateFragment(Join({ CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 }), tfdt }), trunHasSizes, 1, { 1 }, { 9 });

        // Act
        auto parsed = ParseSegment(segment, CreateAudioTrack(), 500);

        // Assert
        ExpectEqual(0, parsed.samples.size(), "samples");
        ExpectEqual(500, parsed.nextDecodeTicks, "next segment's decode time");
    }

    void ParseInitAcceptsAnEncryptedTrackWithAnIvSizeOfCenc()
    {
        // Arrange
        auto init = CreateEncryptedAudioInit(8);
        cenc::InitInfo info;

        // Act
        auto isUsable = cenc::ParseInit(init, info);

        // Assert
        ExpectTrue(isUsable, "the init segment is usable");
        ExpectEqual(8, info.perSampleIvSize, "IV size");
    }

    void ParseInitRejectsAnEncryptedTrackWithAnotherIvSize()
    {
        // Arrange
        auto init = CreateEncryptedAudioInit(255);
        cenc::InitInfo info;

        // Act
        auto isUsable = cenc::ParseInit(init, info);

        // Assert
        ExpectTrue(!isUsable, "the init segment is not usable");
    }

    constexpr int64_t second = 10'000'000;

    // Video segments of 2 s, and audio ones that are a little longer, as an encoder cuts them on whole audio frames
    SegmentTimeline NewVideoTimeline() { return { { L"v0", L"v1", L"v2" }, { 0, 2 * second, 4 * second, 5 * second } }; }
    SegmentTimeline NewAudioTimeline() { return { { L"a0", L"a1", L"a2" }, { 0, 20053333, 40106666, 5 * second } }; }

    void ATimeIsInTheSegmentThatStartsAtOrBeforeIt()
    {
        // Arrange
        const auto audio = NewAudioTimeline();

        // Act & Assert
        ExpectEqual(0, (uint64_t)audio.IndexAt(0), "the start");
        ExpectEqual(0, (uint64_t)audio.IndexAt(20053332), "just before the second segment");
        ExpectEqual(1, (uint64_t)audio.IndexAt(20053333), "the start of the second segment");
        ExpectEqual(2, (uint64_t)audio.IndexAt(5 * second), "the end of the media");
        ExpectEqual(2, (uint64_t)audio.IndexAt(60 * second), "past the end of the media");
        ExpectEqual(0, (uint64_t)audio.IndexAt(-second), "before the media");
    }

    void TheFirstSegmentFromATimeStartsAtOrAfterIt()
    {
        // Arrange
        const auto video = NewVideoTimeline();

        // Act & Assert
        ExpectEqual(1, (uint64_t)video.FirstFrom(2 * second), "the start of the second segment");
        ExpectEqual(2, (uint64_t)video.FirstFrom(2 * second + 1), "just after it");
        ExpectEqual(3, (uint64_t)video.FirstFrom(4 * second + 1), "in the last segment");
        ExpectEqual(3, (uint64_t)video.FirstFrom(60 * second), "past the end of the media");
    }

    void ARunEndBelongsToTheNearestBoundary()
    {
        // Arrange
        const auto video = NewVideoTimeline();

        // Act & Assert
        ExpectEqual(0, (uint64_t)video.NearestTo(0), "the start");
        ExpectEqual(1, (uint64_t)video.NearestTo(2 * second - 10'000), "1 ms before the second segment");
        ExpectEqual(1, (uint64_t)video.NearestTo(2 * second + 10'000), "1 ms after its start");
        ExpectEqual(3, (uint64_t)video.NearestTo(5 * second - 10'000), "1 ms before the end of the short last segment");
        ExpectEqual(3, (uint64_t)video.NearestTo(60 * second), "past the end of the media");
    }

    void AudioFollowsVideoUpToWhereTheVideoEnds()
    {
        // Arrange
        const auto video = NewVideoTimeline();
        const SegmentTimeline shortAudio{ { L"a0", L"a1", L"a2", L"a3" }, { 0, second, 2 * second, 3 * second, 5 * second } };

        // Act & Assert
        ExpectTrue(!IsAudioBehindVideo(video, 0, shortAudio, 0), "nothing is fetched before the video");
        ExpectTrue(IsAudioBehindVideo(video, 1, shortAudio, 0), "the first audio segment belongs to the first video segment");
        ExpectTrue(IsAudioBehindVideo(video, 1, shortAudio, 1), "so does the second one, which starts at 1 s");
        ExpectTrue(!IsAudioBehindVideo(video, 1, shortAudio, 2), "the third one starts where the first video segment ends");
    }

    void AudioIsBehindUntilItsEndOnceTheVideoIsComplete()
    {
        // Arrange
        const auto video = NewVideoTimeline();
        const SegmentTimeline longAudio{ { L"a0", L"a1" }, { 0, 6 * second, 8 * second } };

        // Act & Assert
        ExpectTrue(!IsAudioBehindVideo(video, 2, longAudio, 1), "audio that starts after the video so far waits");
        ExpectTrue(IsAudioBehindVideo(video, 3, longAudio, 1), "audio that starts after the end of the video is still fetched");
        ExpectTrue(!IsAudioBehindVideo(video, 3, longAudio, 2), "complete audio is not behind");
    }

    void ATimelineNeedsAUrlForEverySegmentAndAscendingTimes()
    {
        // Arrange
        const int64_t boundaries[]{ 0, second, 2 * second };
        const int64_t descending[]{ 0, 2 * second, second };
        SegmentTimeline timeline;

        // Act
        const bool wasCreated = SegmentTimeline::TryCreate(L"https://cdn/a\nhttps://cdn/b", boundaries, 2, timeline);

        // Assert
        ExpectTrue(wasCreated && timeline.Count() == 2 && timeline.urls[1] == L"https://cdn/b", "a URL on each line");
        ExpectTrue(!SegmentTimeline::TryCreate(L"https://cdn/a", boundaries, 2, timeline), "fewer URLs than segments");
        ExpectTrue(!SegmentTimeline::TryCreate(L"a\nb", descending, 2, timeline), "times that go back");
        ExpectTrue(!SegmentTimeline::TryCreate(nullptr, boundaries, 2, timeline), "no URLs");
        ExpectTrue(!SegmentTimeline::TryCreate(L"", boundaries, 0, timeline), "no segments");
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
        { "MoreSamplesThanARealSegmentHasRejectsTheSegment", MoreSamplesThanARealSegmentHasRejectsTheSegment },
        { "ParameterSetsCopiedIntoEveryKeyframeStayWithinTheirLimit", ParameterSetsCopiedIntoEveryKeyframeStayWithinTheirLimit },
        { "AnEncryptionMapPastTheSampleEndsTheSegmentBeforeIt", AnEncryptionMapPastTheSampleEndsTheSegmentBeforeIt },
        { "ADecodeTimeThatWouldOverflowRejectsTheSegment", ADecodeTimeThatWouldOverflowRejectsTheSegment },
        { "ParseInitAcceptsAnEncryptedTrackWithAnIvSizeOfCenc", ParseInitAcceptsAnEncryptedTrackWithAnIvSizeOfCenc },
        { "ParseInitRejectsAnEncryptedTrackWithAnotherIvSize", ParseInitRejectsAnEncryptedTrackWithAnotherIvSize },
        { "ATimeIsInTheSegmentThatStartsAtOrBeforeIt", ATimeIsInTheSegmentThatStartsAtOrBeforeIt },
        { "TheFirstSegmentFromATimeStartsAtOrAfterIt", TheFirstSegmentFromATimeStartsAtOrAfterIt },
        { "ARunEndBelongsToTheNearestBoundary", ARunEndBelongsToTheNearestBoundary },
        { "AudioFollowsVideoUpToWhereTheVideoEnds", AudioFollowsVideoUpToWhereTheVideoEnds },
        { "AudioIsBehindUntilItsEndOnceTheVideoIsComplete", AudioIsBehindUntilItsEndOnceTheVideoIsComplete },
        { "ATimelineNeedsAUrlForEverySegmentAndAscendingTimes", ATimelineNeedsAUrlForEverySegmentAndAscendingTimes },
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

    std::cout << std::size(tests) - failedTests << " of " << std::size(tests) << " native tests passed" << std::endl;
    return failedTests;
}
