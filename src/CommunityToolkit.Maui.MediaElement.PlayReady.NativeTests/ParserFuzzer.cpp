// Fuzzes the media parser of CommunityToolkit.Maui.MediaElement.PlayReady's native component (CencMediaSource.h) with libFuzzer and
// AddressSanitizer: run.ps1 -FuzzSeconds. An input is a byte of options, the length of the init segment (2 bytes, big-endian), the
// init segment, and a media segment.
#include "PlayReadyNative.cpp"
#include "Mp4Builder.h"

#include <filesystem>
#include <fstream>

namespace
{
    constexpr uint8_t isAudioOption = 1;
    constexpr uint8_t isEncryptedOption = 2;
    constexpr size_t inputHeaderSize = 3;

    // A failed check ends the process, which libFuzzer reports with the input that caused it
    void Check(bool condition, const char* what)
    {
        if (!condition)
        {
            std::fprintf(stderr, "CHECK FAILED: %s\n", what);
            std::abort();
        }
    }

    void CheckSamples(const std::vector<cenc::Sample>& samples, const cenc::InitInfo& info, size_t segmentSize)
    {
        Check(samples.size() <= cenc::kMaxSamplesPerSegment, "the number of samples stays within its limit");
        size_t totalBytes = 0;
        for (auto& sample : samples)
        {
            Check(!sample.data.empty(), "no sample is empty");
            totalBytes += sample.data.size();

            uint64_t mappedBytes = 0;
            for (auto& subsample : sample.subsamples)
            {
                mappedBytes += (uint64_t)subsample.clearBytes + subsample.encBytes;
            }
            Check(mappedBytes <= sample.data.size(), "the encryption map stays inside the sample");
            Check(sample.iv.size() <= 16 || !info.encrypted, "an IV has at most 16 bytes");
        }

        const size_t copiedBytes = info.kind == cenc::TrackKind::Audio ? 0 : cenc::kMaxParameterSetBytesPerSegment;
        Check(totalBytes <= segmentSize + copiedBytes, "the samples stay within the segment and the parameter sets of video");
    }

    cenc::InitInfo CreateTrack(uint8_t options)
    {
        auto info = (options & isAudioOption) != 0 ? CreateAudioTrack() : CreateVideoTrack();
        if ((options & isEncryptedOption) != 0)
        {
            info.encrypted = true;
            info.perSampleIvSize = 8;
        }
        if (info.kind == cenc::TrackKind::Video)
        {
            info.parameterSets = { 0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x68, 0xCE };
        }
        return info;
    }

    void ParseAndCheck(const Bytes& segment, const cenc::InitInfo& info)
    {
        std::vector<cenc::Sample> samples;
        uint64_t decodeTicks = 0;
        cenc::TryParseSegment(segment, info, samples, decodeTicks);
        CheckSamples(samples, info, segment.size());

        cenc::PlaceOnTimeline(samples, std::make_shared<cenc::InitInfo>(info), 0, 20'000'000, 40'000'000, -10'000'000);
        for (auto& sample : samples)
        {
            // A time that wrapped would be far past the limit of the times that the parser accepts
            if (sample.timeTicks < 20'000'000 || sample.timeTicks > cenc::kMaxMediaTicks || sample.durTicks > cenc::kMaxMediaTicks)
            {
                std::abort();
            }
        }
    }

    Bytes CreateInput(uint8_t options, const Bytes& init, const Bytes& segment)
    {
        return Join({ Bytes{ options, (uint8_t)(init.size() >> 8), (uint8_t)init.size() }, init, segment });
    }

    // Inputs with the boxes the parser reads: random bytes would almost never form one
    std::vector<Bytes> CreateSeeds()
    {
        auto tfdt = CreateBox("tfdt", CreateUInt32s({ 0x01000000, 0, 96000 }));
        auto audio = CreateFragment(Join({ CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 }), tfdt }), trunHasSizes, 2, { 3, 4 }, { 1, 2, 3, 4, 5, 6, 7 });
        auto senc = CreateBox("senc", Join({ CreateUInt32s({ sencHasSubsamples, 1 }), Bytes{ 1, 2, 3, 4, 5, 6, 7, 8, 0, 1, 0, 5, 0, 0, 0, 4 } }));
        auto video = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 3000 }), trunHasSizes | trunHasFlags | trunHasCompositionOffsets, 1,
            { 9, 0, 3000 }, { 0, 0, 0, 5, 0x65, 0xAA, 0xBB, 0xCC, 0xDD }, senc);
        auto cbcsSenc = CreateBox("senc", Join({ CreateUInt32s({ sencHasSubsamples, 1 }), Bytes{ 0, 1, 0, 5, 0, 0, 0, 4 } }));
        auto cbcsVideo = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 3000 }), trunHasSizes, 1, { 9 }, { 0, 0, 0, 5, 0x65, 0xAA, 0xBB, 0xCC, 0xDD }, cbcsSenc);
        auto groups = Join({ CreateSgpd(2, Join({ CreateEncryptionGroup(true, 8, 0x77), CreateEncryptionGroup(false, 0, 0) })),
            CreateSbgp(3, { 1, 1, 1, firstGroupOfTheFragment, 1, firstGroupOfTheFragment + 1 }) });
        auto withGroups = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 3000 }), trunHasSizes, 3, { 5, 5, 5 },
            Join({ smallestVideoSample, smallestVideoSample, smallestVideoSample }), Join({ groups, CreateBox("senc", Join({ CreateUInt32s({ sencHasSubsamples, 3 }), CreateSmallestSencEntry(1), CreateSmallestSencEntry(2), Bytes{ 0, 0 } })) }));
        auto initWithGroup = CreateEncryptedVideoInit("avc1", CreateAvcC(), {}, CreateTencWithSampleIvs(), CreateSgpd(1, CreateEncryptionGroup(true, 8, 0x66)));
        auto withOffsets = CreateFragment(CreateTfhd(tfhdHasBaseDataOffset | tfhdHasDuration | tfhdHasSize | tfhdHasFlags, { 0, 0, 1024, 1, sampleIsNotSync }),
            trunHasDurations | trunHasSizes, 2, { 500, 1, 700, 1 }, { 7, 8 });
        auto withSeveralRuns = CreateFragment(CreateTfhd(defaultBaseIsMoof | tfhdHasDuration, { 1024 }), trunHasSizes, 1, { 3 }, { 1, 2, 3, 4, 5, 6 },
            CreateBox("trun", CreateUInt32s({ trunHasSizes, 2, 1, 2 })));
        auto elst = CreateBox("elst", CreateUInt32s({ 0, 2, 1000, 0xFFFFFFFF, 0x00010000, 1000, 1024, 0x00010000 }));
        auto init = CreateInit(CreateTkhdVersion1(7), CreateBox("edts", elst), CreateBox("mvex", Join({ CreateTrex(3, 100, 10, 1), CreateTrex(7, 200, 20, 0) })));
        return {
            CreateInput(isAudioOption, {}, audio),
            CreateInput(isAudioOption | isEncryptedOption, CreateEncryptedAudioInit(8), video),
            CreateInput(isEncryptedOption, {}, video),
            CreateInput(isAudioOption | isEncryptedOption, CreateAudioInitWithClearEntry(false, 2), audio),
            CreateInput(isEncryptedOption, CreateEncryptedVideoInit(), video),
            CreateInput(isEncryptedOption, CreateCbcsVideoInit(), cbcsVideo),
            CreateInput(isEncryptedOption, CreateEncryptedHevcInit(), video),
            CreateInput(isEncryptedOption, initWithGroup, withGroups),
            CreateInput(0, init, withOffsets),
            CreateInput(isEncryptedOption, CreateEncryptedVideoInit(), Join({ video, video })),
            CreateInput(isAudioOption, {}, withSeveralRuns),
        };
    }
}

extern "C" int LLVMFuzzerInitialize(int*, char***)
{
    wchar_t corpus[1024]{};
    if (GetEnvironmentVariableW(L"CTM_FUZZ_CORPUS", corpus, (DWORD)std::size(corpus)) > 0)
    {
        std::filesystem::create_directories(corpus);
        int number = 0;
        for (auto& seed : CreateSeeds())
        {
            std::ofstream file(std::filesystem::path(corpus) / ("seed" + std::to_string(number++)), std::ios::binary);
            file.write((const char*)seed.data(), (std::streamsize)seed.size());
        }
    }
    return 0;
}

extern "C" int LLVMFuzzerTestOneInput(const uint8_t* data, size_t size)
{
    if (size < inputHeaderSize)
    {
        return 0;
    }

    const size_t initSize = (std::min)((size_t)cenc::rd16(data + 1), size - inputHeaderSize);
    const Bytes init(data + inputHeaderSize, data + inputHeaderSize + initSize);
    const Bytes segment(data + inputHeaderSize + initSize, data + size);

    cenc::InitInfo parsedInfo;
    const bool isInitUsable = cenc::ParseInit(init, parsedInfo);
    ParseAndCheck(segment, CreateTrack(data[0]));
    if (isInitUsable)
    {
        ParseAndCheck(segment, parsedInfo);
    }
    return 0;
}
