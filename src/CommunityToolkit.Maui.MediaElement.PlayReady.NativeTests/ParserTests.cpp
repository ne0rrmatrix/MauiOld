// Tests of the media parser of CommunityToolkit.Maui.MediaElement.PlayReady's native component (CencMediaSource.h) and of the segment
// lists that its feeder follows (SegmentTimeline.h), and of the buffer of its streams. The init and media segments are built byte by byte, so they run without the network, a license or a GPU. Exit code: the number of failed tests.
// The parser is static code that PlayReadyNative.cpp includes after the helpers and headers it uses, so the tests include that file.
#include "PlayReadyNative.cpp"
#include "Mp4Builder.h"

#include <psapi.h>
#include <iostream>

namespace
{
    struct ParsedSegment
    {
        bool isReadable = false;
        int sampleCount = 0;
        std::vector<cenc::Sample> samples;
        uint64_t nextDecodeTicks = 0;
    };

    ParsedSegment ParseSegment(const Bytes& segment, const cenc::InitInfo& info, uint64_t decodeTicks = 0)
    {
        ParsedSegment parsed;
        parsed.nextDecodeTicks = decodeTicks;
        parsed.isReadable = cenc::TryParseSegment(segment, info, parsed.samples, parsed.nextDecodeTicks);
        parsed.sampleCount = (int)parsed.samples.size();
        return parsed;
    }

    bool ContainsUtf16(const Bytes& bytes, const std::wstring& text)
    {
        auto textBytes = reinterpret_cast<const uint8_t*>(text.data());
        return std::search(bytes.begin(), bytes.end(), textBytes, textBytes + text.size() * sizeof(wchar_t)) != bytes.end();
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

    // ── Video and encryption ─────────────────────────────────────────────────────────────────────────────────────────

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
        info.parameterSets = { 0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x68, 0xCE };
        // One entry: an 8-byte IV, one subsample of 5 clear bytes (the length prefix and the NAL header) and 4 encrypted ones
        auto senc = CreateBox("senc", Join({ CreateUInt32s({ sencHasSubsamples, 1 }), Bytes{ 1, 2, 3, 4, 5, 6, 7, 8, 0, 1, 0, 5, 0, 0, 0, 4 } }));
        Bytes sample = { 0, 0, 0, 5, 0x65, 0xAA, 0xBB, 0xCC, 0xDD };
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 3000 }), trunHasSizes, 1, { (uint32_t)sample.size() }, sample, senc);

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        auto& parsedSample = parsed.samples.at(0);
        ExpectBytes(Join({ info.parameterSets, Bytes{ 0, 0, 0, 1, 0x65, 0xAA, 0xBB, 0xCC, 0xDD } }), parsedSample.data, "keyframe");
        ExpectEqual(1, parsedSample.subsamples.size(), "subsamples");
        ExpectEqual(5 + info.parameterSets.size(), parsedSample.subsamples.at(0).clearBytes, "clear bytes");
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

    void AFragmentIsEncryptedAsItsSampleEntrySays()
    {
        for (bool isClearEntryFirst : { false, true })
        {
            const uint32_t clearEntry = isClearEntryFirst ? 1 : 2, encryptedEntry = isClearEntryFirst ? 2 : 1;
            for (uint32_t defaultEntry : { clearEntry, encryptedEntry })
            {
                // Arrange: each fragment names the entry that the trex does not
                auto info = CreateAudioTrack();
                auto isUsable = cenc::ParseInit(CreateAudioInitWithClearEntry(isClearEntryFirst, defaultEntry), info);
                auto senc = CreateBox("senc", Join({ CreateUInt32s({ 0, 1 }), Bytes(8, 1) }));
                auto otherEntry = defaultEntry == clearEntry ? encryptedEntry : clearEntry;
                auto byDefault = CreateFragment(CreateTfhd(defaultBaseIsMoof), trunHasSizes, 1, { 3 }, { 1, 2, 3 },
                    defaultEntry == clearEntry ? Bytes{} : senc);
                auto byItself = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasSampleEntry, { otherEntry }), trunHasSizes, 1, { 3 }, { 4, 5, 6 },
                    otherEntry == clearEntry ? Bytes{} : senc);

                // Act
                auto parsed = ParseSegment(Join({ byDefault, byItself }), info);

                // Assert
                ExpectTrue(isUsable && info.encrypted, "the track is encrypted");
                ExpectBytes(Bytes(16, 0x42), Bytes(std::begin(info.kid), std::end(info.kid)), "key of the track");
                ExpectEqual(2, parsed.sampleCount, "samples");
                auto& clear = parsed.samples.at(defaultEntry == clearEntry ? 0 : 1);
                auto& encrypted = parsed.samples.at(defaultEntry == clearEntry ? 1 : 0);
                ExpectTrue(!clear.encrypted && clear.iv.empty(), "the sample of the unencrypted entry is not encrypted");
                ExpectTrue(clear.format != nullptr && !clear.format->encrypted, "the format of that sample says so too");
                ExpectTrue(encrypted.encrypted, "the sample of the encrypted entry is encrypted");
                ExpectBytes(Bytes(8, 1), encrypted.iv, "IV of the encrypted sample");
            }
        }
    }

    void TheSamplesOfAGroupHaveItsEncryption()
    {
        // Arrange: one sample as the track says, one with another key, and one that is not encrypted and so has no IV
        cenc::InitInfo info;
        cenc::ParseInit(CreateEncryptedVideoInit(), info);
        auto sgpd = CreateSgpd(2, Join({ CreateEncryptionGroup(true, 8, 0x77), CreateEncryptionGroup(false, 0, 0) }));
        auto sbgp = CreateSbgp(3, { 1, 0, 1, firstGroupOfTheFragment, 1, firstGroupOfTheFragment + 1 });
        auto senc = CreateBox("senc", Join({ CreateUInt32s({ sencHasSubsamples, 3 }), CreateSmallestSencEntry(1), CreateSmallestSencEntry(2), Bytes{ 0, 0 } }));
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 3000 }), trunHasSizes, 3, { 5, 5, 5 },
            Join({ smallestVideoSample, smallestVideoSample, smallestVideoSample }), Join({ sgpd, sbgp, senc }));

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        ExpectEqual(3, parsed.sampleCount, "samples");
        ExpectTrue(parsed.samples.at(0).format == nullptr && parsed.samples.at(0).encrypted, "the first sample is encrypted as the track says");
        ExpectBytes(Bytes(8, 1), parsed.samples.at(0).iv, "IV of the first sample");
        auto& otherKey = parsed.samples.at(1);
        ExpectTrue(otherKey.encrypted && otherKey.format != nullptr, "the second sample is encrypted in its own way");
        ExpectBytes(Bytes(8, 2), otherKey.iv, "IV of the second sample");
        if (otherKey.format) ExpectBytes(Bytes(16, 0x77), Bytes(std::begin(otherKey.format->kid), std::end(otherKey.format->kid)), "key of the second sample");
        ExpectTrue(!parsed.samples.at(2).encrypted, "the third sample is not encrypted");
        ExpectBytes({}, parsed.samples.at(2).iv, "IV of the third sample");
    }

    void AGroupOfTheInitSegmentIsUsedByItsFragments()
    {
        // Arrange
        auto init = CreateEncryptedVideoInit("avc1", CreateAvcC(), {}, CreateTencWithSampleIvs(), CreateSgpd(1, CreateEncryptionGroup(true, 8, 0x77)));
        cenc::InitInfo info;
        cenc::ParseInit(init, info);
        auto senc = CreateBox("senc", Join({ CreateUInt32s({ sencHasSubsamples, 1 }), CreateSmallestSencEntry(1) }));
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 3000 }), trunHasSizes, 1, { 5 }, smallestVideoSample,
            Join({ CreateSbgp(1, { 1, 1 }), senc }));

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        auto format = parsed.samples.at(0).format;
        ExpectTrue(format != nullptr, "the sample has the encryption of its group");
        if (format) ExpectBytes(Bytes(16, 0x77), Bytes(std::begin(format->kid), std::end(format->kid)), "key of the sample");
    }

    void ASampleWhoseGroupIsMissingRejectsTheSegment()
    {
        // Arrange
        cenc::InitInfo info;
        cenc::ParseInit(CreateEncryptedVideoInit(), info);
        auto sgpd = CreateSgpd(1, CreateEncryptionGroup(true, 8, 0x77));
        auto senc = CreateBox("senc", Join({ CreateUInt32s({ sencHasSubsamples, 1 }), CreateSmallestSencEntry(1) }));
        for (uint32_t missingGroup : { 1u, firstGroupOfTheFragment + 1, 0xFFFFFFFFu })
        {
            auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 3000 }), trunHasSizes, 1, { 5 }, smallestVideoSample,
                Join({ sgpd, CreateSbgp(1, { 1, missingGroup }), senc }));

            // Act
            auto parsed = ParseSegment(segment, info);

            // Assert
            ExpectEqual(0, parsed.samples.size(), "samples");
        }
    }

    // ── Several fragments and runs ───────────────────────────────────────────────────────────────────────────────────

    void EveryFragmentOfASegmentIsRead()
    {
        // Arrange
        auto tfhd = CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 });
        auto firstFragment = CreateFragment(Join({ tfhd, CreateBox("tfdt", CreateUInt32s({ 0, 96000 })) }), trunHasSizes, 2, { 1, 2 }, { 1, 2, 3 });
        auto fragmentWithoutATime = CreateFragment(tfhd, trunHasSizes, 1, { 2 }, { 4, 5 });
        auto lastFragment = CreateFragment(Join({ tfhd, CreateBox("tfdt", CreateUInt32s({ 0, 100000 })) }), trunHasSizes, 1, { 1 }, { 6 });
        auto segment = Join({ firstFragment, CreateBox("prft", Bytes(16, 0)), fragmentWithoutATime, lastFragment });

        // Act
        auto parsed = ParseSegment(segment, CreateAudioTrack());

        // Assert
        ExpectEqual(4, parsed.sampleCount, "samples");
        ExpectBytes({ 2, 3 }, parsed.samples.at(1).data, "last sample of the first fragment");
        ExpectBytes({ 4, 5 }, parsed.samples.at(2).data, "sample of the fragment without a time");
        ExpectEqual(98048, parsed.samples.at(2).decodeTicks, "decode time in the fragment without a time");
        ExpectBytes({ 6 }, parsed.samples.at(3).data, "sample of the last fragment");
        ExpectEqual(100000, parsed.samples.at(3).decodeTicks, "decode time in the last fragment");
        ExpectEqual(101024, parsed.nextDecodeTicks, "next segment's decode time");
    }

    void EveryRunOfAFragmentIsReadWithItsIvs()
    {
        // Arrange
        auto info = CreateAudioTrack();
        info.encrypted = true;
        info.perSampleIvSize = 8;
        // Has no data offset: its data follows that of the first run
        auto secondRun = CreateBox("trun", CreateUInt32s({ trunHasSizes, 2, 1, 2 }));
        auto senc = CreateBox("senc", Join({ CreateUInt32s({ 0, 3 }), Bytes(8, 1), Bytes(8, 2), Bytes(8, 3) }));
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 }), trunHasSizes, 1, { 3 }, { 1, 2, 3, 4, 5, 6 }, Join({ secondRun, senc }));

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        ExpectEqual(3, parsed.sampleCount, "samples");
        ExpectBytes({ 1, 2, 3 }, parsed.samples.at(0).data, "sample of the first run");
        ExpectBytes({ 4 }, parsed.samples.at(1).data, "first sample of the second run");
        ExpectBytes({ 5, 6 }, parsed.samples.at(2).data, "second sample of the second run");
        ExpectEqual(1024, parsed.samples.at(1).decodeTicks, "decode time of the second run");
        ExpectBytes(Bytes(8, 1), parsed.samples.at(0).iv, "IV in the first run");
        ExpectBytes(Bytes(8, 3), parsed.samples.at(2).iv, "IV of the last sample");
    }

    void AFragmentThatCannotBeReadEndsTheSegmentBeforeIt()
    {
        // Arrange
        auto tfhd = CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 });
        auto readableFragment = CreateFragment(tfhd, trunHasSizes, 1, { 1 }, { 9 });
        auto fragmentWithMissingRecords = CreateFragment(tfhd, trunHasSizes, 10, { 1, 1 }, { 9, 9 });

        // Act
        auto parsed = ParseSegment(Join({ readableFragment, fragmentWithMissingRecords, readableFragment }), CreateAudioTrack());

        // Assert
        ExpectEqual(1, parsed.samples.size(), "samples");
    }

    void OnlyASegmentWithAFragmentThatCanBeReadIsReadable()
    {
        // Arrange
        auto tfhd = CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 });
        auto fragment = CreateFragment(tfhd, trunHasSizes, 2, { 2, 2 }, { 9, 9, 9, 9 });
        const std::string errorPage = "<html><body>The session has expired</body></html>";

        // Act
        const auto isReadable = [&](const Bytes& segment) { return ParseSegment(segment, CreateAudioTrack()).isReadable; };

        // Assert
        ExpectTrue(isReadable(fragment), "a fragment");
        ExpectTrue(isReadable(CreateFragment(tfhd, trunHasSizes, 0, {}, {})), "a fragment without samples");
        ExpectTrue(isReadable(Join({ fragment, Bytes(fragment.begin(), fragment.end() - 1) })), "a whole fragment before one that was cut off");
        ExpectTrue(!isReadable(Bytes(fragment.begin(), fragment.end() - 1)), "a fragment that was cut off");
        ExpectTrue(!isReadable(Bytes(errorPage.begin(), errorPage.end())), "an error page");
        ExpectTrue(!isReadable(CreateBox("styp", Bytes(8, 0))), "a segment without a fragment");
    }

    // ── Segments from the network that would read past their bytes or exhaust memory ─────────────────────────────────

    void RunsThatRepeatTheSameBytesAreNotCopiedAgainAndAgain()
    {
        // Arrange
        constexpr uint32_t sampleSize = 2000;
        Bytes runs;
        for (int i = 0; i < 100; i++)
        {
            auto run = CreateBox("trun", CreateUInt32s({ trunHasSizes | 0x000001, 1, 0, sampleSize }));
            runs.insert(runs.end(), run.begin(), run.end());
        }
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 }), trunHasSizes, 1, { sampleSize }, Bytes(sampleSize, 0x55), runs, 0);

        // Act
        auto parsed = ParseSegment(segment, CreateAudioTrack());

        // Assert
        ExpectTrue(parsed.samples.size() * sampleSize <= segment.size(), "the samples are not larger than the segment");
    }

    void TheSampleLimitCountsTheFragmentsOfASegmentTogether()
    {
        // Arrange
        const uint32_t sampleCount = cenc::kMaxSamplesPerSegment / 2 + 1;
        auto fragment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration | tfhdHasSize, { 1024, 1 }), 0, sampleCount, {}, Bytes(sampleCount, 0x55));

        // Act
        auto parsed = ParseSegment(Join({ fragment, fragment }), CreateAudioTrack());

        // Assert
        ExpectEqual(sampleCount, parsed.samples.size(), "samples");
    }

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
        info.parameterSets = Bytes(1024 * 1024, 0x67);
        Bytes nals;
        for (uint32_t i = 0; i < sampleCount; i++)
        {
            nals.insert(nals.end(), { 0, 0, 0, 1, 0x65 });
        }
        auto segment = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration | tfhdHasSize, { 1, 5 }), 0, sampleCount, {}, nals);

        // Act
        auto parsed = ParseSegment(segment, info);

        // Assert
        ExpectEqual(cenc::kMaxParameterSetBytesPerSegment / info.parameterSets.size(), parsed.samples.size(), "samples");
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

    void ParseInitReadsTheEncryptionScheme()
    {
        const std::pair<const char*, cenc::EncryptionScheme> expectedSchemes[] = {
            { "cenc", cenc::EncryptionScheme::Cenc },
            { "cbcs", cenc::EncryptionScheme::Cbcs },
            { "cens", cenc::EncryptionScheme::Unsupported },
            { "cbc1", cenc::EncryptionScheme::Unsupported },
        };
        for (auto& [name, expectedScheme] : expectedSchemes)
        {
            // Arrange
            auto init = CreateEncryptedAudioInit(8, name);
            cenc::InitInfo info;

            // Act
            cenc::ParseInit(init, info);

            // Assert
            ExpectTrue(info.scheme == expectedScheme, name);
        }
    }

    void ParseInitReadsThePatternAndTheConstantIvOfCbcs()
    {
        // Arrange
        auto init = CreateCbcsVideoInit();
        cenc::InitInfo info;

        // Act
        auto isUsable = cenc::ParseInit(init, info);

        // Assert
        ExpectTrue(isUsable, "the init segment is usable");
        ExpectTrue(info.scheme == cenc::EncryptionScheme::Cbcs, "the scheme is cbcs");
        ExpectEqual(1, info.cryptByteBlock, "encrypted blocks of the pattern");
        ExpectEqual(9, info.skipByteBlock, "clear blocks of the pattern");
        ExpectBytes(Bytes(16, 0x24), info.constIv, "constant IV");
    }

    void ParseInitReadsTheParameterSetsOfHevcWithoutItsMessages()
    {
        // Arrange
        auto init = CreateEncryptedHevcInit();
        cenc::InitInfo info;

        // Act
        auto isUsable = cenc::ParseInit(init, info);

        // Assert
        ExpectTrue(isUsable, "the init segment is usable");
        ExpectTrue(info.videoCodec == cenc::VideoCodec::Hevc, "the codec is HEVC");
        ExpectEqual(cenc::fourcc("hvc1"), info.codec4cc, "sample entry");
        ExpectEqual(4, info.nalLenSize, "size of the NAL lengths");
        ExpectBytes({ 0, 0, 0, 1, 0x40, 1, 0, 0, 0, 1, 0x42, 1, 2, 0, 0, 0, 1, 0x44, 1 }, info.parameterSets, "VPS, SPS and PPS");
        ExpectTrue(SubtypeOf(info) == MFVideoFormat_HEVC, "the type for Windows is HEVC");
    }

    void AnHevcConfigurationThatIsCutOffIsReadUpToTheCut()
    {
        // Arrange: the second array announces an SPS of 200 bytes, and has 2
        const Bytes arrays{ 0xA0, 0, 1, 0, 2, 0x40, 1, 0xA1, 0, 1, 0, 200, 0x42, 1 };
        auto init = CreateEncryptedVideoInit("hev1", CreateHvcC(2, arrays), CreateSchm("cenc"), CreateTencWithSampleIvs());
        cenc::InitInfo info;

        // Act
        cenc::ParseInit(init, info);

        // Assert
        ExpectBytes({ 0, 0, 0, 1, 0x40, 1 }, info.parameterSets, "parameter sets");
    }

    void APeriodInAnotherCodecCannotPlay()
    {
        // Arrange
        FetchedTrack track;
        track.kind = cenc::TrackKind::Video;
        track.formats.resize(2);
        track.formats[0] = std::make_shared<cenc::InitInfo>(CreateVideoTrack());
        auto h264 = CreateVideoTrack(), hevc = CreateVideoTrack();
        hevc.videoCodec = cenc::VideoCodec::Hevc;

        // Act & Assert
        ExpectTrue(DescribeUnsupported(track, h264) == nullptr, "the same codec plays");
        ExpectTrue(DescribeUnsupported(track, hevc) != nullptr, "another codec does not");
    }

    void TheLicenseIsRequestedForTheAlgorithmOfTheScheme()
    {
        // Arrange
        const uint8_t keyId[16] = { 1, 2, 3 };

        // Act
        auto cencPssh = BuildPlayReadyPssh(keyId, cenc::EncryptionScheme::Cenc, L"https://license.example/");
        auto cbcsPssh = BuildPlayReadyPssh(keyId, cenc::EncryptionScheme::Cbcs, L"https://license.example/");

        // Assert
        ExpectTrue(ContainsUtf16(cencPssh, L"ALGID=\"AESCTR\""), "cenc is AES-CTR");
        ExpectTrue(ContainsUtf16(cbcsPssh, L"ALGID=\"AESCBC\""), "cbcs is AES-CBC");
    }

    void APlayReadyHeaderIsOnlyForTheKeyThatItNames()
    {
        // Arrange
        const uint8_t keyId[16] = { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 };
        const uint8_t otherKeyId[16] = { 15 };
        auto pssh = BuildPlayReadyPssh(keyId, cenc::EncryptionScheme::Cenc, L"https://license.example/");

        // Act
        auto isForItsKey = IsPlayReadyPsshFor(pssh, keyId);
        auto isForAnotherKey = IsPlayReadyPsshFor(pssh, otherKeyId);

        // Assert
        ExpectTrue(isForItsKey, "the header is for its key");
        ExpectTrue(!isForAnotherKey, "the header is not for another key");
    }

    void TheLicenseIsRequestedWithTheHeaderOfTheMediaOrTheManifestThatNamesTheKey()
    {
        // Arrange
        const std::wstring appServer = L"https://app.example/";
        cenc::InitInfo format, nextFormat;
        format.kid[0] = 1;
        nextFormat.kid[0] = 2;
        const auto mediaPssh = BuildPlayReadyPssh(format.kid, format.scheme, L"https://media.example/");
        const auto manifestPssh = BuildPlayReadyPssh(format.kid, format.scheme, L"https://manifest.example/");
        const auto otherSystemPssh = std::vector<uint8_t>(40, 7);
        const auto choose = [&](cenc::InitInfo info, const std::vector<uint8_t>& ofMedia, const std::vector<uint8_t>& ofManifest)
        {
            info.pssh = ofMedia;
            info.manifestPssh = ofManifest;
            return ChooseInitData(info, appServer);
        };

        // Act & Assert
        ExpectTrue(choose(format, mediaPssh, manifestPssh) == mediaPssh, "the header of the media comes first");
        ExpectTrue(choose(format, {}, manifestPssh) == manifestPssh, "without one, the header of the manifest");
        ExpectTrue(choose(format, otherSystemPssh, manifestPssh) == manifestPssh, "the media only has a header for another DRM system");
        ExpectTrue(ContainsUtf16(choose(format, {}, {}), appServer.c_str()), "without any, one is built");
        for (auto scheme : { cenc::EncryptionScheme::Cenc, cenc::EncryptionScheme::Cbcs })
        {
            auto encrypted = format;
            encrypted.scheme = scheme;
            const auto otherScheme = scheme == cenc::EncryptionScheme::Cbcs ? cenc::EncryptionScheme::Cenc : cenc::EncryptionScheme::Cbcs;
            const auto fitting = BuildPlayReadyPssh(format.kid, scheme, L"https://manifest.example/");
            const auto wrong = BuildPlayReadyPssh(format.kid, otherScheme, L"https://manifest.example/");
            ExpectTrue(choose(encrypted, {}, fitting) == fitting, "the header of the manifest is for the algorithm of the media");
            ExpectTrue(ContainsUtf16(choose(encrypted, {}, wrong), appServer.c_str()), "the header of the manifest is for the algorithm of the other scheme");
        }
        ExpectTrue(ContainsUtf16(choose(nextFormat, {}, manifestPssh), appServer.c_str()), "the header of the manifest is for another key");
        nextFormat.isFromEncryptionGroup = true;
        ExpectTrue(ContainsUtf16(choose(nextFormat, mediaPssh, manifestPssh), appServer.c_str()), "both headers are for the key before a key change");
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

    CtmPlayReadyTrack NewNativeTrack(const std::vector<CtmPlayReadyPeriod>& periods, const wchar_t* urls, const std::vector<int64_t>& boundaries)
    {
        return { periods.data(), urls, boundaries.data(), (int32_t)periods.size(), (int32_t)boundaries.size() - 1 };
    }

    void ATimelineNeedsAUrlForEverySegmentAndAscendingTimes()
    {
        // Arrange
        const std::vector<CtmPlayReadyPeriod> periods{ { L"init", 0, 0, 0 } };
        const std::vector<int64_t> boundaries{ 0, second, 2 * second };
        SegmentTimeline timeline;

        // Act
        const bool wasCreated = SegmentTimeline::TryCreate(NewNativeTrack(periods, L"https://cdn/a\nhttps://cdn/b", boundaries), timeline);

        // Assert
        ExpectTrue(wasCreated && timeline.Count() == 2 && timeline.urls[1] == L"https://cdn/b", "a URL on each line");
        ExpectTrue(!SegmentTimeline::TryCreate(NewNativeTrack(periods, L"https://cdn/a", boundaries), timeline), "fewer URLs than segments");
        ExpectTrue(!SegmentTimeline::TryCreate(NewNativeTrack(periods, L"a\nb", { 0, 2 * second, second }), timeline), "times that go back");
        ExpectTrue(!SegmentTimeline::TryCreate(NewNativeTrack(periods, nullptr, boundaries), timeline), "no URLs");
        ExpectTrue(!SegmentTimeline::TryCreate(NewNativeTrack(periods, L"", { 0 }), timeline), "no segments");
    }

    void APeriodKeepsTheHeaderThatTheManifestHasForIt()
    {
        // Arrange
        const uint8_t pssh[] = { 1, 2, 3 };
        const std::vector<int64_t> boundaries{ 0, second, 2 * second };
        SegmentTimeline timeline, refused;

        // Act
        const bool wasCreated = SegmentTimeline::TryCreate(NewNativeTrack({ { L"i0", 0, 0, 0, 3, pssh }, { L"i1", second, 0, 1 } }, L"a\nb", boundaries), timeline);

        // Assert
        ExpectTrue(wasCreated, "a header is optional");
        ExpectBytes({ 1, 2, 3 }, timeline.periods[0].pssh, "the header of the first Period");
        ExpectTrue(timeline.periods[1].pssh.empty(), "the second Period has none");
        ExpectTrue(timeline.periods[0].end == second, "the first Period ends where the second one starts");
        ExpectTrue(!SegmentTimeline::TryCreate(NewNativeTrack({ { L"i0", 0, 0, 0, 3, nullptr } }, L"a\nb", boundaries), refused), "a length without a header");
    }

    void EveryPeriodOfATimelineHasAnInitSegmentAndSegments()
    {
        // Arrange
        const std::vector<int64_t> boundaries{ 0, second, 2 * second, 3 * second };
        const auto canCreate = [&](const std::vector<CtmPlayReadyPeriod>& periods, SegmentTimeline& timeline)
        {
            return SegmentTimeline::TryCreate(NewNativeTrack(periods, L"a\nb\nc", boundaries), timeline);
        };
        SegmentTimeline timeline, refused;

        // Act
        const bool wasCreated = canCreate({ { L"i0", 0, 0, 0 }, { L"i1", second, second, 1 } }, timeline);

        // Assert
        ExpectTrue(wasCreated && timeline.PeriodOf(0) == 0 && timeline.PeriodOf(1) == 1 && timeline.PeriodOf(2) == 1, "the Period of a segment");
        ExpectTrue(!canCreate({}, refused), "no Periods");
        ExpectTrue(!canCreate({ { nullptr, 0, 0, 0 } }, refused), "no init segment");
        ExpectTrue(!canCreate({ { L"i0", 0, 0, 1 } }, refused), "segments before the first Period");
        ExpectTrue(!canCreate({ { L"i0", 0, 0, 0 }, { L"i1", second, 0, 0 } }, refused), "a Period without segments");
        ExpectTrue(!canCreate({ { L"i0", 0, 0, 0 }, { L"i1", second, 0, 3 } }, refused), "a Period past the last segment");
        ExpectTrue(!canCreate({ { L"i0", second, 0, 0 }, { L"i1", second, 0, 1 } }, refused), "Periods that start at the same time");
    }

    void OnlyTheLastSegmentOfAPeriodWithoutATimelineIsEstimated()
    {
        // Arrange
        const std::vector<int64_t> boundaries{ 0, second, 2 * second, 3 * second, 4 * second, 5 * second, 6 * second };
        SegmentTimeline timeline;

        // Act
        const bool wasCreated = SegmentTimeline::TryCreate(NewNativeTrack({ { L"i0", 0, 0, 0, 0, nullptr, 1 }, { L"i1", 2 * second, 0, 2, 0, nullptr, 0 },
            { L"i2", 4 * second, 0, 4, 0, nullptr, 1 }, { L"i3", 5 * second, 0, 5, 0, nullptr, 1 } }, L"a\nb\nc\nd\ne\nf", boundaries), timeline);

        // Assert
        ExpectTrue(wasCreated, "the timeline");
        ExpectTrue(!timeline.IsEstimated(0) && timeline.IsEstimated(1), "the last segment of the first Period");
        ExpectTrue(!timeline.IsEstimated(2) && !timeline.IsEstimated(3), "the manifest lists the segments of the second Period");
        ExpectTrue(!timeline.IsEstimated(4) && !timeline.IsEstimated(5), "the only segment of a Period");
    }

    // The segments of a broadcast, of 2 s, from the one that starts at `firstStart` seconds. One Period starts every 10 s.
    SegmentTimeline NewBroadcastTimeline(int firstStart, int count)
    {
        SegmentTimeline timeline;
        for (int i = 0; i <= count; i++)
        {
            const int start = firstStart + 2 * i;
            timeline.boundaries.push_back(start * second);
            if (i == count) break;
            timeline.urls.push_back(L"at" + std::to_wstring(start));
            if (i == 0 || start % 10 == 0)
            {
                TrackPeriod period;
                period.start = start / 10 * 10 * second;
                period.initUrl = L"init" + std::to_wstring(start / 10);
                period.firstSegment = i;
                timeline.periods.push_back(period);
            }
        }
        return timeline;
    }

    void ANewerListOfABroadcastKeepsTheNumbersOfItsSegments()
    {
        // Arrange: the segments from 0 to 12 s have the numbers 0 to 5, and the next one to fetch is not there yet
        const auto opened = NewBroadcastTimeline(0, 6);
        auto newer = NewBroadcastTimeline(4, 6);

        // Act
        newer.ContinueNumbersOf(opened, 6);

        // Assert
        ExpectTrue(newer.first == 2 && newer.End() == 8, "the numbers of the first and the last segment");
        ExpectTrue(newer.UrlOf(2) == opened.UrlOf(2) && newer.UrlOf(5) == opened.UrlOf(5) && newer.UrlOf(6) == L"at12", "the same segments");
        ExpectTrue(newer.StartOf(6) == 12 * second && newer.StartOf(8) == 16 * second, "the times");
        ExpectTrue(newer.IndexAt(13 * second) == 6 && newer.FirstFrom(5 * second) == 3, "a segment for a time");
        ExpectTrue(newer.IndexAt(0) == 2 && newer.FirstFrom(60 * second) == 8, "times outside the list");
        ExpectTrue(newer.PeriodOf(4) == 0 && newer.PeriodOf(5) == 1, "the Periods");
        ExpectTrue(!newer.Has(1) && newer.Has(2) && newer.Has(7) && !newer.Has(8), "the segments that it has");
    }

    void AListWithoutTheNextSegmentStartsAfterIt()
    {
        // Arrange
        auto newer = NewBroadcastTimeline(8, 6);

        // Act: the viewer paused, and the feeder still has to fetch the segment at 2 s
        newer.ContinueNumbersOf(NewBroadcastTimeline(0, 6), 1);

        // Assert
        ExpectTrue(newer.first == 4 && newer.UrlOf(4) == L"at8", "the numbers of the segments that both lists have");
    }

    void AListAfterAGapLeavesANumberOut()
    {
        // Arrange
        auto adjacent = NewBroadcastTimeline(12, 3), later = NewBroadcastTimeline(60, 3);

        // Act
        adjacent.ContinueNumbersOf(NewBroadcastTimeline(0, 6), 6);
        later.ContinueNumbersOf(NewBroadcastTimeline(0, 6), 6);

        // Assert
        ExpectTrue(adjacent.first == 6, "a list that starts where the older one ends");
        ExpectTrue(later.first == 7, "a list that starts later");
    }

    void AListThatEndsEarlierKeepsItsNumbers()
    {
        // Arrange: a server that is behind, and a broadcast whose last segment is shorter than announced
        auto behind = NewBroadcastTimeline(2, 4), shorter = NewBroadcastTimeline(4, 4);
        shorter.boundaries.back() = 10 * second + second / 2;

        // Act
        behind.ContinueNumbersOf(NewBroadcastTimeline(0, 6), 6);
        shorter.ContinueNumbersOf(NewBroadcastTimeline(0, 6), 6);

        // Assert
        ExpectTrue(behind.first == 1 && behind.End() == 5, "the list of a server that is behind");
        ExpectTrue(shorter.first == 2 && shorter.End() == 6, "the list with a short last segment");
    }

    void QualitiesOfABroadcastAreComparedByTheTimesOfTheirCommonSegments()
    {
        // Arrange
        const auto playing = NewBroadcastTimeline(0, 6);
        auto newer = NewBroadcastTimeline(4, 6), otherTimes = NewBroadcastTimeline(0, 6), otherPeriods = NewBroadcastTimeline(0, 6);
        newer.ContinueNumbersOf(playing, 6);
        otherTimes.boundaries[3] += second;
        otherPeriods.periods[1].firstSegment = 4;
        auto withoutCommonSegments = NewBroadcastTimeline(60, 6);
        withoutCommonSegments.ContinueNumbersOf(playing, 6);

        // Act & Assert
        ExpectTrue(newer.HasSameSegments(playing) && playing.HasSameSegments(newer), "a list that is newer");
        ExpectTrue(!otherTimes.HasSameSegments(playing), "a segment that starts at another time");
        ExpectTrue(!otherPeriods.HasSameSegments(playing), "a segment that is in another Period");
        ExpectTrue(!withoutCommonSegments.HasSameSegments(playing), "no segment in common");
    }

    void AnUpdateKeepsWhatIsKnownOfThePeriodsThatAreLeft()
    {
        // Arrange
        FetchedTrack track(cenc::TrackKind::Video, NewBroadcastTimeline(0, 12));
        const auto secondFormat = std::make_shared<const cenc::InitInfo>();
        track.formats[0] = std::make_shared<const cenc::InitInfo>();
        track.formats[1] = secondFormat;
        track.missingSegments = { 4, 9 };

        // Act
        track.UpdateSegments(NewBroadcastTimeline(10, 12), 12);

        // Assert
        ExpectTrue(track.segments.first == 5 && track.formats.size() == 3, "the new list");
        ExpectTrue(track.formats[0] == secondFormat, "the init segment of the Period that is left is not fetched again");
        ExpectTrue(!track.formats[1] && !track.formats[2], "the others are fetched when they are needed");
        ExpectTrue(track.missingSegments == std::set<int>{ 9 }, "the missing segments that are left");
    }

    // ── The timeline of the presentation ─────────────────────────────────────────────────────────────────────────────

    std::shared_ptr<const cenc::InitInfo> NewFormat(cenc::TrackKind kind, uint64_t timescale)
    {
        auto format = std::make_shared<cenc::InitInfo>();
        format->kind = kind;
        format->timescale = timescale;
        return format;
    }

    cenc::Sample NewSample(uint64_t time, uint64_t decodeTime, uint64_t duration, bool isKeyframe = true)
    {
        cenc::Sample sample;
        sample.data = { 1 };
        sample.timeTicks = time;
        sample.decodeTicks = decodeTime;
        sample.durTicks = duration;
        sample.keyframe = isKeyframe;
        return sample;
    }

    void SamplesMoveToWhereTheirPeriodPlays()
    {
        // Arrange: the Period plays from 10 s what its segments have from 100 s
        std::vector<cenc::Sample> samples{ NewSample(100 * 24 + 2, 100 * 24, 1), NewSample(100 * 24 + 6, 100 * 24 + 1, 1, false) };
        const auto format = NewFormat(cenc::TrackKind::Video, 24);

        // Act
        cenc::PlaceOnTimeline(samples, format, 7, 10 * second, INT64_MAX, -90 * second);

        // Assert
        ExpectEqual(10 * second + 833333, samples.at(0).timeTicks, "presentation time");
        ExpectEqual(10 * second, samples.at(0).decodeTicks, "decode time");
        ExpectEqual(416667, samples.at(0).durTicks, "duration, up to where the next frame starts");
        ExpectEqual(10 * second + 416666, samples.at(1).decodeTicks, "decode time of the second sample");
        ExpectTrue(samples.at(0).startsSegment && !samples.at(1).startsSegment, "only the first sample starts the segment");
        ExpectTrue(samples.at(1).segment == 7 && samples.at(1).format == format, "every sample knows its segment and format");
    }

    void MediaFromBeforeItsPeriodIsCutFromAudioAndOnlyDecodedAsVideo()
    {
        // Arrange: the Period starts 1 s into the segment
        const std::vector<cenc::Sample> segment{ NewSample(0, 0, 500), NewSample(500, 500, 500), NewSample(1000, 1000, 500) };
        std::vector<cenc::Sample> audio = segment, video = segment;

        // Act
        cenc::PlaceOnTimeline(audio, NewFormat(cenc::TrackKind::Audio, 1000), 0, 5 * second, INT64_MAX, 4 * second);
        cenc::PlaceOnTimeline(video, NewFormat(cenc::TrackKind::Video, 1000), 0, 5 * second, INT64_MAX, 4 * second);

        // Assert
        ExpectEqual(1, audio.size(), "audio samples");
        ExpectEqual(5 * second, audio.at(0).timeTicks, "time of the audio");
        ExpectTrue(audio.at(0).startsSegment, "the first audio sample that is left starts the segment");
        ExpectEqual(3, video.size(), "video samples");
        ExpectEqual(5 * second, video.at(0).timeTicks, "time of the keyframe, where a seek to the start of the Period finds it");
        ExpectEqual(4 * second, video.at(0).decodeTicks, "decode time of the keyframe");
        ExpectTrue(video.at(1).timeTicks > video.at(0).timeTicks && video.at(2).timeTicks > video.at(1).timeTicks, "every frame has its own time");
        ExpectEqual(5 * second + 10'000, video.at(2).timeTicks, "time of the first frame of the Period, 1 ms after its start");
    }

    void MediaFromAfterItsPeriodIsCut()
    {
        // Arrange: the Period ends at 7 s, and its segment, which starts at 5 s, at 8 s
        std::vector<cenc::Sample> audio{ NewSample(0, 0, 1000), NewSample(1000, 1000, 1000), NewSample(2000, 2000, 1000) };
        // In decoding order: a frame that is shown after the end, one before it that is decoded from it, and another one after the end
        std::vector<cenc::Sample> video{ NewSample(0, 0, 1000), NewSample(2000, 1000, 1000, false), NewSample(1000, 2000, 1000, false), NewSample(3000, 3000, 1000, false) };

        // Act
        cenc::PlaceOnTimeline(audio, NewFormat(cenc::TrackKind::Audio, 1000), 0, 5 * second, 7 * second, 5 * second);
        cenc::PlaceOnTimeline(video, NewFormat(cenc::TrackKind::Video, 1000), 0, 5 * second, 7 * second, 5 * second);

        // Assert
        ExpectEqual(2, audio.size(), "audio samples");
        ExpectEqual(6 * second, audio.at(1).timeTicks, "time of the last audio");
        ExpectEqual(3, video.size(), "video samples");
        ExpectEqual(7 * second - 10'000, video.at(1).timeTicks, "time of the frame that another one needs, 1 ms before the end of the Period");
        ExpectEqual(6 * second, video.at(2).timeTicks, "time of the last frame");
    }

    void ATimeThatWouldWrapIsLimited()
    {
        // Arrange
        std::vector<cenc::Sample> samples{ NewSample(cenc::kMaxMediaTicks, cenc::kMaxMediaTicks, 1) };

        // Act
        cenc::PlaceOnTimeline(samples, NewFormat(cenc::TrackKind::Audio, 1), 0, 0, INT64_MAX, 10 * second);

        // Assert
        ExpectEqual(cenc::kMaxMediaTicks + 10 * second, samples.at(0).timeTicks, "presentation time");
    }

    // ── The buffer of a stream ───────────────────────────────────────────────────────────────────────────────────────

    // A segment of 2 s with a keyframe at its start and one frame after it
    std::vector<cenc::Sample> NewBufferedSegment(int segment, int64_t start)
    {
        std::vector<cenc::Sample> samples{ NewSample(0, 0, 1), NewSample(1, 1, 1, false) };
        cenc::PlaceOnTimeline(samples, NewFormat(cenc::TrackKind::Video, 1), segment, start, INT64_MAX, start);
        return samples;
    }

    void ASeekIntoTheBufferContinuesAfterTheRunThatServesIt()
    {
        // Arrange: segments 0 to 2, and segment 6 from an earlier seek
        auto stream = winrt::make_self<CencMediaStream>();
        for (int segment : { 0, 1, 2, 6 }) stream->AppendSamples(NewBufferedSegment(segment, segment * 2 * second));

        // Act & Assert
        ExpectTrue(stream->SegmentAfterRun(3'000, true) == 3, "a seek into the first run");
        ExpectTrue(stream->SegmentAfterRun(12'500, true) == 7, "a seek into the second run");
        ExpectTrue(stream->SegmentAfterRun(9'000, true) == -1, "a seek between the runs");
        ExpectTrue(stream->SegmentAfterRun(20'000, true) == -1, "a seek past the buffer");
    }

    void ARunContinuesAcrossPeriodsThatLeaveAGapOrOverlap()
    {
        // Arrange: segment 1 ends 0.5 s before the Period of segment 2 starts, whose last segment runs 1 s into the next Period
        auto stream = winrt::make_self<CencMediaStream>();
        stream->AppendSamples(NewBufferedSegment(0, 0));
        stream->AppendSamples(NewBufferedSegment(1, 2 * second));
        stream->AppendSamples(NewBufferedSegment(2, 4 * second + second / 2));
        stream->AppendSamples(NewBufferedSegment(3, 5 * second + second / 2));

        // Act
        const int next = stream->SegmentAfterRun(1'000, true);

        // Assert
        ExpectTrue(next == 4, "the run has every segment");
        ExpectEqual(7, stream->m_samples.size(), "the frame that the next Period replaces is gone");
    }

    void APeriodWithOtherAudioAnnouncesItsFormatBeforeItsFirstSample()
    {
        // Arrange: a Period of 44.1 kHz, then one of 48 kHz
        auto stream = winrt::make_self<CencMediaStream>();
        auto format = [](uint32_t sampleRate)
        {
            auto info = std::make_shared<cenc::InitInfo>(*NewFormat(cenc::TrackKind::Audio, 1));
            info->channels = 2;
            info->sampleRate = sampleRate;
            info->asc = { (uint8_t)(sampleRate >> 8), 1 };
            return info;
        };
        const auto before = format(44100), after = format(48000);
        stream->m_sd = BuildStreamDescriptor(2, { before, true, {} });
        stream->m_isProtected = true;
        stream->m_deliveredFormat = before;
        for (int segment : { 0, 1 })
        {
            std::vector<cenc::Sample> samples{ NewSample(0, 0, 1) };
            cenc::PlaceOnTimeline(samples, segment == 0 ? before : after, segment, segment * second, INT64_MAX, segment * second);
            stream->AppendSamples(std::move(samples));
        }
        PROPVARIANT start;
        PropVariantInit(&start);

        // Act
        stream->Start(&start, false, true);
        winrt::check_hresult(stream->RequestSample(nullptr));
        winrt::check_hresult(stream->RequestSample(nullptr));

        // Assert
        std::vector<MediaEventType> types;
        winrt::com_ptr<IMFMediaEvent> event;
        PROPVARIANT value;
        PropVariantInit(&value);
        while (SUCCEEDED(stream->GetEvent(MF_EVENT_FLAG_NO_WAIT, event.put())))
        {
            MediaEventType type = MEUnknown;
            event->GetType(&type);
            types.push_back(type);
            if (type == MEStreamFormatChanged) event->GetValue(&value);
            event = nullptr;
        }
        const std::vector<MediaEventType> expected{ MEStreamStarted, MEMediaSample, MEStreamFormatChanged, MEMediaSample };
        ExpectTrue(types == expected, "the format change is between the samples");
        winrt::com_ptr<IMFMediaType> inner;
        if (value.vt == VT_UNKNOWN) MFUnwrapMediaType(winrt::com_ptr<::IUnknown>{ value.punkVal, winrt::take_ownership_from_abi }.as<IMFMediaType>().get(), inner.put());
        UINT32 sampleRate = 0;
        if (inner) inner->GetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, &sampleRate);
        ExpectEqual(48000, sampleRate, "the sample rate in the protected type");
    }

    void OnlyAFailureThatCanPassIsAConnectionFailure()
    {
        // Act & Assert
        for (int status : { (int)HRESULT_FROM_WIN32(ERROR_TIMEOUT), (int)0x80072EFD, 408, 425, 429, 500, 503 })
            ExpectTrue(FailureOf(status) == FetchResult::NoConnection, StatusText(status).c_str());
        for (int status : { 200, 401, 403, 404, 410, kResponseTooLarge })
            ExpectTrue(FailureOf(status) == FetchResult::Failed, StatusText(status).c_str());
    }

    void AConnectionThatFailsIsTriedAgainUntilTheTimeIsUp()
    {
        // Arrange
        int count = 0;
        const auto fail = [&]() { count++; return FetchResult::NoConnection; };
        const auto failOnce = [&]() { return ++count == 1 ? FetchResult::NoConnection : FetchResult::Fetched; };
        const auto neverCancel = []() { return false; };

        // Act
        const FetchResult succeeded = FetchWithRetries(failOnce, neverCancel, []() { return true; });
        const int countUntilItSucceeded = std::exchange(count, 0);
        const FetchResult failed = FetchWithRetries(fail, neverCancel, []() { return true; });

        // Assert
        ExpectTrue(succeeded == FetchResult::Fetched, "the second attempt counts, also when the time is up");
        ExpectEqual(2, countUntilItSucceeded, "attempts until it succeeded");
        ExpectTrue(failed == FetchResult::NoConnection, "it fails in the end");
        ExpectEqual(2, count, "attempts until the time was up");
    }

    void AFileThatTheServerDoesNotHaveIsAskedForFourTimes()
    {
        // Arrange
        int count = 0;

        // Act
        const FetchResult result = FetchWithRetries([&]() { count++; return FetchResult::Failed; }, []() { return false; }, []() { return false; });

        // Assert
        ExpectTrue(result == FetchResult::Failed, "it fails although there is time left");
        ExpectEqual(4, count, "attempts");
    }

    void AResultThatNoOtherAttemptChangesIsNotRepeated()
    {
        for (FetchResult expected : { FetchResult::Fetched, FetchResult::Unsupported, FetchResult::NoLicense })
        {
            // Arrange
            int count = 0;

            // Act
            const FetchResult result = FetchWithRetries([&]() { count++; return expected; }, []() { return false; }, []() { return false; });

            // Assert
            ExpectTrue(result == expected, "the result");
            ExpectEqual(1, count, "attempts");
        }
    }

    void AStreamIsStarvedOnlyWhileMoreIsToCome()
    {
        // Arrange
        auto stream = winrt::make_self<CencMediaStream>();
        PROPVARIANT start;
        PropVariantInit(&start);
        stream->Start(&start, false, true);

        // Act & Assert
        ExpectTrue(stream->IsStarved(), "nothing has arrived");
        stream->AppendSamples(NewBufferedSegment(0, 0));
        ExpectTrue(!stream->IsStarved(), "a segment has arrived");
        stream->m_next = stream->m_samples.size();
        ExpectTrue(stream->IsStarved(), "all of it is delivered");
        stream->MarkComplete();
        ExpectTrue(!stream->IsStarved(), "the media has ended");
    }

    void ABetterVideoReplacesTheBufferOnlyWhilePlaybackIsBeforeItsSegment()
    {
        for (const bool isInTime : { true, false })
        {
            // Arrange: segments 0 to 3 of two samples each, of which segment 1 or segment 2 plays
            auto stream = winrt::make_self<CencMediaStream>();
            for (int segment : { 0, 1, 2, 3 }) stream->AppendSamples(NewBufferedSegment(segment, segment * 2 * second));
            stream->m_next = isInTime ? 3 : 4;

            // Act
            const bool isBefore = stream->IsNextSampleBefore(2);
            const bool hasSwitched = stream->SwitchVideoRepresentation(NewBufferedSegment(2, 4 * second), true);

            // Assert
            ExpectTrue(isBefore == isInTime, "whether playback is before the segment");
            ExpectTrue(hasSwitched == isInTime, "whether it switched");
            ExpectEqual(isInTime ? 6 : 8, stream->m_samples.size(), "samples in the buffer");
            ExpectEqual(isInTime ? 3 : 4, stream->m_next, "the next sample");
        }
    }

    void AnEmptyBufferTakesAnotherVideoAtItsEnd()
    {
        // Arrange
        auto stream = winrt::make_self<CencMediaStream>();
        stream->AppendSamples(NewBufferedSegment(0, 0));
        stream->m_next = stream->m_samples.size();

        // Act
        const bool isBefore = stream->IsNextSampleBefore(1);
        const bool hasSwitched = stream->SwitchVideoRepresentation(NewBufferedSegment(1, 2 * second), false);

        // Assert
        ExpectTrue(!isBefore, "nothing is buffered before the segment");
        ExpectTrue(hasSwitched, "whether it switched");
        ExpectEqual(4, stream->m_samples.size(), "samples in the buffer");
    }

    void MediaThatHasNotStartedIsWhereItWillStart()
    {
        // Arrange
        StartedPosition broadcast(26'000);
        StartedPosition soughtBroadcast(26'000);

        // Act & Assert
        ExpectTrue(broadcast.GetPositionMs(0, false) == 26'000, "Windows has not started it");
        ExpectTrue(broadcast.GetPositionMs(26'012, false) == 26'012, "it plays");
        ExpectTrue(broadcast.GetPositionMs(0, false) == 0, "a seek to its oldest point was applied earlier");
        ExpectTrue(soughtBroadcast.GetPositionMs(0, true) == 0, "a seek is where the viewer wants to be, also before the start");
    }

    void APictureStallsOnlyWhenItShouldMoveForLongerThanTheTimeout()
    {
        const auto runFor = [](PictureStall& stall, uint64_t& nowMs, uint64_t durationMs, bool shouldMove, uint32_t frames)
        {
            bool hasStalled = false;
            for (const uint64_t endMs = nowMs + durationMs; nowMs < endMs;) hasStalled = stall.HasStalled(nowMs += 100, shouldMove, frames);
            return hasStalled;
        };

        // Arrange
        uint64_t nowMs = 1'000;
        PictureStall stall(nowMs);

        // Act & Assert
        ExpectTrue(!runFor(stall, nowMs, 60'000, false, 0), "paused media does not stall");
        ExpectTrue(!runFor(stall, nowMs, 14'000, true, 0), "it still has time");
        ExpectTrue(!runFor(stall, nowMs, 14'000, true, 1), "a new frame is progress");
        nowMs += 60'000;
        ExpectTrue(!stall.HasStalled(nowMs, true, 1), "the PC slept");
        ExpectTrue(!runFor(stall, nowMs, 14'000, true, 1), "it has the whole time again after the sleep");
        ExpectTrue(runFor(stall, nowMs, 2'000, true, 1), "the picture stands still for too long");
    }

    void VideoOfAnotherSizeIsDeliveredWithoutAFormatChange()
    {
        // Arrange: Windows can lose the first keyframe after a format change event, and the keyframe says its format itself
        auto stream = winrt::make_self<CencMediaStream>();
        auto format = [](uint32_t height, uint8_t parameterSet)
        {
            auto info = std::make_shared<cenc::InitInfo>(*NewFormat(cenc::TrackKind::Video, 1));
            info->width = height * 16 / 9;
            info->height = height;
            info->parameterSets = { 0, 0, 0, 1, parameterSet };
            return info;
        };
        const auto before = format(288, 1), after = format(1080, 2);
        stream->m_sd = BuildStreamDescriptor(1, { before, true, {} });
        stream->m_isProtected = true;
        stream->m_deliveredFormat = before;
        for (int segment : { 0, 1 })
        {
            std::vector<cenc::Sample> samples{ NewSample(0, 0, 1) };
            cenc::PlaceOnTimeline(samples, segment == 0 ? before : after, segment, segment * second, INT64_MAX, segment * second);
            stream->AppendSamples(std::move(samples));
        }
        PROPVARIANT start;
        PropVariantInit(&start);

        // Act
        stream->Start(&start, false, true);
        winrt::check_hresult(stream->RequestSample(nullptr));
        winrt::check_hresult(stream->RequestSample(nullptr));

        // Assert
        std::vector<MediaEventType> types;
        winrt::com_ptr<IMFMediaEvent> event;
        while (SUCCEEDED(stream->GetEvent(MF_EVENT_FLAG_NO_WAIT, event.put())))
        {
            MediaEventType type = MEUnknown;
            event->GetType(&type);
            types.push_back(type);
            event = nullptr;
        }
        const std::vector<MediaEventType> expected{ MEStreamStarted, MEMediaSample, MEMediaSample };
        ExpectTrue(types == expected, "only the samples follow the start");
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
        { "AFragmentIsEncryptedAsItsSampleEntrySays", AFragmentIsEncryptedAsItsSampleEntrySays },
        { "TheSamplesOfAGroupHaveItsEncryption", TheSamplesOfAGroupHaveItsEncryption },
        { "AGroupOfTheInitSegmentIsUsedByItsFragments", AGroupOfTheInitSegmentIsUsedByItsFragments },
        { "ASampleWhoseGroupIsMissingRejectsTheSegment", ASampleWhoseGroupIsMissingRejectsTheSegment },
        { "EveryFragmentOfASegmentIsRead", EveryFragmentOfASegmentIsRead },
        { "EveryRunOfAFragmentIsReadWithItsIvs", EveryRunOfAFragmentIsReadWithItsIvs },
        { "AFragmentThatCannotBeReadEndsTheSegmentBeforeIt", AFragmentThatCannotBeReadEndsTheSegmentBeforeIt },
        { "OnlyASegmentWithAFragmentThatCanBeReadIsReadable", OnlyASegmentWithAFragmentThatCanBeReadIsReadable },
        { "RunsThatRepeatTheSameBytesAreNotCopiedAgainAndAgain", RunsThatRepeatTheSameBytesAreNotCopiedAgainAndAgain },
        { "TheSampleLimitCountsTheFragmentsOfASegmentTogether", TheSampleLimitCountsTheFragmentsOfASegmentTogether },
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
        { "ParseInitReadsTheEncryptionScheme", ParseInitReadsTheEncryptionScheme },
        { "ParseInitReadsThePatternAndTheConstantIvOfCbcs", ParseInitReadsThePatternAndTheConstantIvOfCbcs },
        { "ParseInitReadsTheParameterSetsOfHevcWithoutItsMessages", ParseInitReadsTheParameterSetsOfHevcWithoutItsMessages },
        { "AnHevcConfigurationThatIsCutOffIsReadUpToTheCut", AnHevcConfigurationThatIsCutOffIsReadUpToTheCut },
        { "APeriodInAnotherCodecCannotPlay", APeriodInAnotherCodecCannotPlay },
        { "TheLicenseIsRequestedForTheAlgorithmOfTheScheme", TheLicenseIsRequestedForTheAlgorithmOfTheScheme },
        { "APlayReadyHeaderIsOnlyForTheKeyThatItNames", APlayReadyHeaderIsOnlyForTheKeyThatItNames },
        { "TheLicenseIsRequestedWithTheHeaderOfTheMediaOrTheManifestThatNamesTheKey", TheLicenseIsRequestedWithTheHeaderOfTheMediaOrTheManifestThatNamesTheKey },
        { "ATimeIsInTheSegmentThatStartsAtOrBeforeIt", ATimeIsInTheSegmentThatStartsAtOrBeforeIt },
        { "TheFirstSegmentFromATimeStartsAtOrAfterIt", TheFirstSegmentFromATimeStartsAtOrAfterIt },
        { "AudioFollowsVideoUpToWhereTheVideoEnds", AudioFollowsVideoUpToWhereTheVideoEnds },
        { "AudioIsBehindUntilItsEndOnceTheVideoIsComplete", AudioIsBehindUntilItsEndOnceTheVideoIsComplete },
        { "ATimelineNeedsAUrlForEverySegmentAndAscendingTimes", ATimelineNeedsAUrlForEverySegmentAndAscendingTimes },
        { "APeriodKeepsTheHeaderThatTheManifestHasForIt", APeriodKeepsTheHeaderThatTheManifestHasForIt },
        { "EveryPeriodOfATimelineHasAnInitSegmentAndSegments", EveryPeriodOfATimelineHasAnInitSegmentAndSegments },
        { "OnlyTheLastSegmentOfAPeriodWithoutATimelineIsEstimated", OnlyTheLastSegmentOfAPeriodWithoutATimelineIsEstimated },
        { "ANewerListOfABroadcastKeepsTheNumbersOfItsSegments", ANewerListOfABroadcastKeepsTheNumbersOfItsSegments },
        { "AListWithoutTheNextSegmentStartsAfterIt", AListWithoutTheNextSegmentStartsAfterIt },
        { "AListAfterAGapLeavesANumberOut", AListAfterAGapLeavesANumberOut },
        { "AListThatEndsEarlierKeepsItsNumbers", AListThatEndsEarlierKeepsItsNumbers },
        { "QualitiesOfABroadcastAreComparedByTheTimesOfTheirCommonSegments", QualitiesOfABroadcastAreComparedByTheTimesOfTheirCommonSegments },
        { "AnUpdateKeepsWhatIsKnownOfThePeriodsThatAreLeft", AnUpdateKeepsWhatIsKnownOfThePeriodsThatAreLeft },
        { "SamplesMoveToWhereTheirPeriodPlays", SamplesMoveToWhereTheirPeriodPlays },
        { "MediaFromBeforeItsPeriodIsCutFromAudioAndOnlyDecodedAsVideo", MediaFromBeforeItsPeriodIsCutFromAudioAndOnlyDecodedAsVideo },
        { "MediaFromAfterItsPeriodIsCut", MediaFromAfterItsPeriodIsCut },
        { "ATimeThatWouldWrapIsLimited", ATimeThatWouldWrapIsLimited },
        { "ASeekIntoTheBufferContinuesAfterTheRunThatServesIt", ASeekIntoTheBufferContinuesAfterTheRunThatServesIt },
        { "ARunContinuesAcrossPeriodsThatLeaveAGapOrOverlap", ARunContinuesAcrossPeriodsThatLeaveAGapOrOverlap },
        { "APeriodWithOtherAudioAnnouncesItsFormatBeforeItsFirstSample", APeriodWithOtherAudioAnnouncesItsFormatBeforeItsFirstSample },
        { "VideoOfAnotherSizeIsDeliveredWithoutAFormatChange", VideoOfAnotherSizeIsDeliveredWithoutAFormatChange },
        { "OnlyAFailureThatCanPassIsAConnectionFailure", OnlyAFailureThatCanPassIsAConnectionFailure },
        { "AConnectionThatFailsIsTriedAgainUntilTheTimeIsUp", AConnectionThatFailsIsTriedAgainUntilTheTimeIsUp },
        { "AFileThatTheServerDoesNotHaveIsAskedForFourTimes", AFileThatTheServerDoesNotHaveIsAskedForFourTimes },
        { "AResultThatNoOtherAttemptChangesIsNotRepeated", AResultThatNoOtherAttemptChangesIsNotRepeated },
        { "AStreamIsStarvedOnlyWhileMoreIsToCome", AStreamIsStarvedOnlyWhileMoreIsToCome },
        { "ABetterVideoReplacesTheBufferOnlyWhilePlaybackIsBeforeItsSegment", ABetterVideoReplacesTheBufferOnlyWhilePlaybackIsBeforeItsSegment },
        { "AnEmptyBufferTakesAnotherVideoAtItsEnd", AnEmptyBufferTakesAnotherVideoAtItsEnd },
        { "MediaThatHasNotStartedIsWhereItWillStart", MediaThatHasNotStartedIsWhereItWillStart },
        { "APictureStallsOnlyWhenItShouldMoveForLongerThanTheTimeout", APictureStallsOnlyWhenItShouldMoveForLongerThanTheTimeout },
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
