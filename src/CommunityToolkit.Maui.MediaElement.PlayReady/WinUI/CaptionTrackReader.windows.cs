using System.Diagnostics;
using CommunityToolkit.Maui.Media.Services;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// Loads the captions of a <see cref="DashTrack"/> around the playback position. Use it on the UI thread.
/// </summary>
sealed partial class CaptionTrackReader(DashTrack track, HttpClient httpClient) : IDisposable
{
	static readonly TimeSpan retryDelay = TimeSpan.FromSeconds(2);

	readonly CancellationTokenSource disposalSource = new();

	// By the time at which the segment starts: its index changes when the server of a broadcast deletes older ones
	readonly Dictionary<TimeSpan, List<CaptionCue>> cuesBySegmentStart = [];
	readonly Dictionary<Uri, CaptionTrackTiming> timingsByInitUrl = [];

	DashTrack track = track;
	bool isLoading;
	long earliestLoadTime;

	/// <summary>
	/// Gets the text to show at <paramref name="position"/>, empty when there is none, and loads the segment there and the next one
	/// when they are missing. The player asks at every position it reports, so a segment that has just loaded shows at the next one.
	/// </summary>
	public string GetText(TimeSpan position)
	{
		// The captions of a broadcast can have no segments at the moment
		if (track.SegmentCount is 0)
		{
			return string.Empty;
		}

		var index = track.GetSegmentIndex(position);
		LoadMissingSegment(index);

		return cuesBySegmentStart.TryGetValue(track.SegmentStarts[index], out var cues)
			? string.Join('\n', cues.Where(c => c.Start <= position && position < c.End).Select(c => c.Text))
			: string.Empty;
	}

	/// <summary>Goes on with the segments that the server of a broadcast offers now.</summary>
	public void UpdateTrack(DashTrack newestTrack)
	{
		if (newestTrack == track)
		{
			return;
		}

		track = newestTrack;

		// A broadcast can go on for days
		var oldestStart = track.SegmentStarts.FirstOrDefault();
		foreach (var start in cuesBySegmentStart.Keys.Where(s => s < oldestStart).ToList())
		{
			cuesBySegmentStart.Remove(start);
		}
	}

	public void Dispose()
	{
		disposalSource.Cancel();
		disposalSource.Dispose();
	}

	void LoadMissingSegment(int index)
	{
		if (isLoading || Environment.TickCount64 < earliestLoadTime)
		{
			return;
		}

		if (IsLoaded(index))
		{
			index++;
		}

		if (index < track.SegmentCount && !IsLoaded(index))
		{
			LoadSegmentAsync(track, index, disposalSource.Token).SafeFireAndForget(static ex => Trace.WriteLine(ex));
		}
	}

	bool IsLoaded(int index) => cuesBySegmentStart.ContainsKey(track.SegmentStarts[index]);

	async Task LoadSegmentAsync(DashTrack track, int index, CancellationToken token)
	{
		isLoading = true;
		try
		{
			var (period, indexInPeriod) = track.FindSegment(index);
			if (!timingsByInitUrl.TryGetValue(period.InitUrl, out var timing))
			{
				timing = WebVttSegmentReader.ReadTiming(await httpClient.GetByteArrayAsync(period.InitUrl, token));
				timingsByInitUrl[period.InitUrl] = timing;
			}

			var cues = WebVttSegmentReader.ReadCues(await httpClient.GetByteArrayAsync(period.GetSegmentUrl(indexInPeriod), token), timing);
			cuesBySegmentStart[track.SegmentStarts[index]] = cues.ConvertAll(c => c with { Start = c.Start + period.TimeOffset, End = GetEndInPeriod(c, period) });
		}
		catch (OperationCanceledException) when (token.IsCancellationRequested)
		{
			// Another track was selected, or the player was disposed
		}
		catch (Exception ex)
		{
			// The media plays on without the captions that can't be loaded
			Trace.WriteLine($"The captions '{track.Label}' could not be loaded: {ex}");
			earliestLoadTime = Environment.TickCount64 + (long)retryDelay.TotalMilliseconds;
		}
		finally
		{
			isLoading = false;
		}
	}

	// The segment that a Period ends in can have a caption that goes on, which must not show over an advertisement that follows
	static TimeSpan GetEndInPeriod(CaptionCue cue, DashTrackPeriod period)
	{
		var end = cue.End + period.TimeOffset;
		return end < period.SegmentsEnd ? end : period.SegmentsEnd;
	}
}
