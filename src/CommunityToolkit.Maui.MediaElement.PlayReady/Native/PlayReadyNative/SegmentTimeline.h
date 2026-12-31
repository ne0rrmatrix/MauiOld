// The segments of one track, which the managed side takes from the manifest: where each one is, and when it starts. Every track
// has its own, because the audio is usually cut at other times than the video.
#pragma once

#include <algorithm>
#include <cstdint>
#include <string>
#include <vector>

// ── Open ABI: one track. The managed side reads the manifest and expands its URL templates, so native needs no knowledge of either. ──

// The part of a track in one Period of the manifest. Times are in units of 100 ns.
struct CtmPlayReadyPeriod
{
    const wchar_t* initUrl;             // init-segment URL
    int64_t        start;               // when the Period starts in the presentation
    int64_t        timeOffset;          // what to add to a time in its segments to get the time in the presentation
    int32_t        firstSegment;        // the index in the track of its first segment
    int32_t        psshLength;
    const uint8_t* pssh;                // the PlayReady header that the manifest has for it, in a pssh box, or null
    int32_t        isLastSegmentEstimated;   // 1 when the manifest does not list the segments, so that the last one can be missing
};

struct CtmPlayReadyTrack
{
    const CtmPlayReadyPeriod* periods;  // in the order in which they play
    const wchar_t* segmentUrls;         // the URL of every media segment, one on each line
    const int64_t* segmentBoundaries;   // the start of every segment, and the end of the last one, in units of 100 ns
    int32_t        periodCount;
    int32_t        segmentCount;
};

// The part of a track in one Period of the manifest, which has its own init segment and its own time in the segments
struct TrackPeriod
{
    std::wstring initUrl;
    // In units of 100 ns: when the Period starts in the presentation, and what to add to a time in its segments to get the
    // time in the presentation
    int64_t start = 0;
    int64_t timeOffset = 0;
    int firstSegment = 0;
    std::vector<uint8_t> pssh;          // the PlayReady header that the manifest has for it, in a pssh box, or empty
    int64_t end = INT64_MAX;            // where the next Period starts; the last one plays its segments to their end
    bool isLastSegmentEstimated = false;   // the manifest does not list the segments, so the last one can be missing
};

// Segments have a number, which they keep: the buffer, the seeks and the quality switch all use it. In a broadcast, new segments come at
// the end and old ones leave at the start, so that the first one has a number other than 0.
struct SegmentTimeline
{
    std::vector<std::wstring> urls;
    // In units of 100 ns: the start of every segment, and the end of the last one
    std::vector<int64_t> boundaries;
    std::vector<TrackPeriod> periods;
    int first = 0;

    int Count() const { return (int)urls.size(); }

    // The number after the last segment
    int End() const { return first + Count(); }

    bool Has(int segment) const { return segment >= first && segment < End(); }

    const std::wstring& UrlOf(int segment) const { return urls[(size_t)(segment - first)]; }

    // The start of a segment, or the end of the media for End()
    int64_t StartOf(int segment) const { return boundaries[(size_t)(segment - first)]; }

    // The segment that contains `time`: the first or the last one for a time outside the media
    int IndexAt(int64_t time) const
    {
        const auto next = std::upper_bound(boundaries.begin(), boundaries.end(), time);
        return first + std::clamp((int)(next - boundaries.begin()) - 1, 0, Count() - 1);
    }

    // The first segment that starts at `time` or later, or End() when none does
    int FirstFrom(int64_t time) const
    {
        const auto next = std::lower_bound(boundaries.begin(), boundaries.end(), time);
        return first + (std::min)((int)(next - boundaries.begin()), Count());
    }

    // The segment that starts nearest to `time`, or End() when the end of the media is nearer
    int NearestTo(int64_t time) const
    {
        const int segment = IndexAt(time);
        return time - StartOf(segment) > StartOf(segment + 1) - time ? segment + 1 : segment;
    }

    // Numbers the segments of a newer list as `previous` does, up to `next`, the next one to fetch. What follows can change: a broadcast can
    // still cut a segment short for an advertisement.
    void ContinueNumbersOf(const SegmentTimeline& previous, int next)
    {
        // The start of a segment that both lists have, as near to `next` as possible
        const int64_t nextTime = previous.StartOf(std::clamp(next, previous.first, previous.End()));
        const int64_t time = std::clamp(nextTime, StartOf(first), StartOf(End() - 1));
        const bool isAfterAGap = time - previous.StartOf(previous.End()) > (StartOf(first + 1) - StartOf(first)) / 2;
        // A number is left out for the gap: the buffer counts as unbroken where the numbers are
        const int newFirst = isAfterAGap ? previous.End() + 1 : previous.NearestTo(time) - (NearestTo(time) - first);
        for (TrackPeriod& period : periods) period.firstSegment += newFirst - first;
        first = newFirst;
    }

    // Whether the segments that both lists have start at the same times, in the same Periods. One of two qualities of a broadcast can have
    // a newer segment than the other.
    bool HasSameSegments(const SegmentTimeline& other) const
    {
        const int from = (std::max)(first, other.first), to = (std::min)(End(), other.End());
        for (int segment = from; segment < to; segment++)
        {
            if (StartOf(segment) != other.StartOf(segment) || StartOfPeriodOf(segment) != other.StartOfPeriodOf(segment)) return false;
        }
        return from < to;
    }

    int64_t StartOfPeriodOf(int segment) const { return periods[(size_t)PeriodOf(segment)].start; }

    int PeriodOf(int segment) const
    {
        int period = 0;
        while (period + 1 < (int)periods.size() && periods[(size_t)period + 1].firstSegment <= segment) period++;
        return period;
    }

    // Whether the segment can be missing on the server: the managed side counted the segments of the Period from its duration, which
    // packagers round. The only segment of a Period is not: without it there is nothing to play.
    bool IsEstimated(int segment) const
    {
        const int period = PeriodOf(segment);
        const bool isLast = segment + 1 == End() || PeriodOf(segment + 1) != period;
        return periods[(size_t)period].isLastSegmentEstimated && isLast && segment > periods[(size_t)period].firstSegment;
    }

    static bool TryCreate(const CtmPlayReadyTrack& track, SegmentTimeline& timeline)
    {
        timeline = {};
        if (!track.periods || !track.segmentUrls || !track.segmentBoundaries || track.periodCount <= 0 || track.segmentCount <= 0) return false;
        timeline.urls = SplitUrls(track.segmentUrls);
        timeline.boundaries.assign(track.segmentBoundaries, track.segmentBoundaries + track.segmentCount + 1);
        for (int32_t i = 0; i < track.periodCount; i++)
        {
            const CtmPlayReadyPeriod& period = track.periods[i];
            const bool isInOrder = i == 0 ? period.firstSegment == 0
                                          : period.firstSegment > timeline.periods.back().firstSegment && period.start > timeline.periods.back().start;
            if (!period.initUrl || !*period.initUrl || !isInOrder || period.firstSegment >= track.segmentCount) return false;
            if (period.psshLength < 0 || (period.psshLength > 0 && !period.pssh)) return false;
            if (i > 0) timeline.periods.back().end = period.start;
            timeline.periods.push_back({ period.initUrl, period.start, period.timeOffset, period.firstSegment, { period.pssh, period.pssh + period.psshLength } });
            timeline.periods.back().isLastSegmentEstimated = period.isLastSegmentEstimated != 0;
        }
        return timeline.Count() == track.segmentCount && std::is_sorted(timeline.boundaries.begin(), timeline.boundaries.end());
    }

    static std::vector<std::wstring> SplitUrls(const std::wstring& segmentUrls)
    {
        std::vector<std::wstring> urls;
        for (size_t start = 0; start < segmentUrls.size();)
        {
            const size_t end = (std::min)(segmentUrls.find(L'\n', start), segmentUrls.size());
            urls.push_back(segmentUrls.substr(start, end - start));
            start = end + 1;
        }
        return urls;
    }
};

// Whether the audio ends before the video does, when the segments before `nextVideo` and `nextAudio` are fetched. Audio follows
// video: it is fetched up to where the video ends, and to its own end once the video is complete.
static bool IsAudioBehindVideo(const SegmentTimeline& video, int nextVideo, const SegmentTimeline& audio, int nextAudio)
{
    return nextAudio < audio.End() && (nextVideo >= video.End() || audio.StartOf(nextAudio) < video.StartOf(nextVideo));
}
