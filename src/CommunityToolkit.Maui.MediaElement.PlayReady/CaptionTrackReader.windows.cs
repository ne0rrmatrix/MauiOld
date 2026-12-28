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
	readonly Dictionary<int, List<CaptionCue>> cuesBySegment = [];

	CaptionTrackTiming? timing;
	bool isLoading;
	long earliestLoadTime;

	/// <summary>
	/// Gets the text to show at <paramref name="position"/>, empty when there is none, and loads the segment there and the next one
	/// when they are missing. The player asks at every position it reports, so a segment that has just loaded shows at the next one.
	/// </summary>
	public string GetText(TimeSpan position)
	{
		var index = track.GetSegmentIndex(position);
		LoadMissingSegment(index);

		return cuesBySegment.TryGetValue(index, out var cues)
			? string.Join('\n', cues.Where(c => c.Start <= position && position < c.End).Select(c => c.Text))
			: string.Empty;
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

		if (cuesBySegment.ContainsKey(index))
		{
			index++;
		}

		if (index < track.SegmentCount && !cuesBySegment.ContainsKey(index))
		{
			LoadSegmentAsync(index, disposalSource.Token).SafeFireAndForget(static ex => Trace.WriteLine(ex));
		}
	}

	async Task LoadSegmentAsync(int index, CancellationToken token)
	{
		isLoading = true;
		try
		{
			var trackTiming = timing ??= WebVttSegmentReader.ReadTiming(await httpClient.GetByteArrayAsync(track.InitUrl, token));
			cuesBySegment[index] = WebVttSegmentReader.ReadCues(await httpClient.GetByteArrayAsync(track.GetSegmentUrl(index), token), trackTiming);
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
}
