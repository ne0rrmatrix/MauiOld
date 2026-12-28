// The segments of one track, which the managed side takes from the manifest: where each one is, and when it starts. Every track
// has its own, because the audio is usually cut at other times than the video.
#pragma once

#include <algorithm>
#include <cstdint>
#include <string>
#include <vector>

struct SegmentTimeline
{
    std::vector<std::wstring> urls;
    // In units of 100 ns: the start of every segment, and the end of the last one
    std::vector<int64_t> boundaries;

    int Count() const { return (int)urls.size(); }

    // The start of segment `index`, or the end of the media for the index after the last one
    int64_t StartOf(int index) const { return boundaries[(size_t)index]; }

    // The segment that contains `time`: the first or the last one for a time outside the media
    int IndexAt(int64_t time) const
    {
        const auto next = std::upper_bound(boundaries.begin(), boundaries.end(), time);
        return std::clamp((int)(next - boundaries.begin()) - 1, 0, Count() - 1);
    }

    // The first segment that starts at `time` or later, or Count() when none does
    int FirstFrom(int64_t time) const
    {
        const auto next = std::lower_bound(boundaries.begin(), boundaries.end(), time);
        return (std::min)((int)(next - boundaries.begin()), Count());
    }

    // The segment that starts nearest to `time`, or Count() when the end of the media is nearer
    int NearestTo(int64_t time) const
    {
        const int next = FirstFrom(time);
        return next > 0 && time - StartOf(next - 1) < StartOf(next) - time ? next - 1 : next;
    }

    // `segmentUrls` has one URL on each line, and `segmentBoundaries` one time more than there are segments
    static bool TryCreate(const wchar_t* segmentUrls, const int64_t* segmentBoundaries, int32_t segmentCount, SegmentTimeline& timeline)
    {
        if (!segmentUrls || !segmentBoundaries || segmentCount <= 0) return false;
        timeline.urls = SplitUrls(segmentUrls);
        timeline.boundaries.assign(segmentBoundaries, segmentBoundaries + segmentCount + 1);
        return timeline.Count() == segmentCount && std::is_sorted(timeline.boundaries.begin(), timeline.boundaries.end());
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
    return nextAudio < audio.Count() && (nextVideo >= video.Count() || audio.StartOf(nextAudio) < video.StartOf(nextVideo));
}
