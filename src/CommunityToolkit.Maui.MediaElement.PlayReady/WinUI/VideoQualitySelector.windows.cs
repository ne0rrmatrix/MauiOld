namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// Chooses which of a video's qualities plays next, from how fast its segments download and how much of it is buffered.
/// </summary>
/// <param name="bandwidths">The bits per second of each quality, in ascending order.</param>
/// <param name="largestBuffer">The most that can be buffered, or <see langword="null"/> when nothing limits it.</param>
sealed class VideoQualitySelector(IReadOnlyList<int> bandwidths, TimeSpan? largestBuffer = null)
{
	// A quality needs less than the whole measured bandwidth: the audio shares it, a segment can be larger than the average
	// that the manifest states, and the buffer has to grow
	const double usableShare = 0.7;

	// A small download says little about the connection: most of it arrives with the response headers
	const ulong minimumMeasuredBytes = 128 * 1024;
	const ulong minimumMeasuredMilliseconds = 1000;

	const double newestMeasurementWeight = 0.3;

	// A better quality first shows after a segment of it has downloaded, and what is buffered plays until then
	static readonly TimeSpan usualBufferForABetterQuality = TimeSpan.FromSeconds(8);

	// With more than this buffered, a short dip of the connection passes without being seen
	static readonly TimeSpan bufferThatOutlastsADip = TimeSpan.FromSeconds(15);

	// A broadcast that plays a few seconds behind live would stay at a low quality otherwise. Half of its buffer comes and goes with each segment.
	readonly TimeSpan minimumBufferForABetterQuality = largestBuffer is TimeSpan buffer && buffer / 2 < usualBufferForABetterQuality ? buffer / 2 : usualBufferForABetterQuality;

	readonly HashSet<int> refusedIndices = [];
	ulong measuredBytes;
	ulong measuredMilliseconds;
	double? averageBitsPerSecond;
	double newestBitsPerSecond;

	/// <summary>Never chooses the quality at <paramref name="index"/> again: the native player could not switch to it.</summary>
	public void Refuse(int index) => refusedIndices.Add(index);

	/// <summary>Returns whether another quality than <paramref name="currentIndex"/> should play, and which.</summary>
	/// <param name="currentIndex">The quality that plays.</param>
	/// <param name="downloadedBytes">The bytes of all segments downloaded so far.</param>
	/// <param name="downloadMilliseconds">How long those downloads took.</param>
	/// <param name="buffered">How much of the video is buffered.</param>
	/// <param name="nextIndex">The quality to switch to.</param>
	public bool TryGetNextIndex(int currentIndex, ulong downloadedBytes, ulong downloadMilliseconds, TimeSpan buffered, out int nextIndex)
	{
		Measure(downloadedBytes, downloadMilliseconds);

		nextIndex = currentIndex;
		if (averageBitsPerSecond is not double average)
		{
			return false;
		}

		// The lower of the two: a connection that becomes slow counts at once, one that becomes fast has to stay so
		var bitsPerSecond = Math.Min(average, newestBitsPerSecond);
		var bestIndex = GetBestIndex(bitsPerSecond * usableShare, currentIndex);

		if (bestIndex > currentIndex && buffered >= minimumBufferForABetterQuality
			|| bestIndex < currentIndex && buffered < bufferThatOutlastsADip && bandwidths[currentIndex] > bitsPerSecond)
		{
			nextIndex = bestIndex;
			return true;
		}

		return false;
	}

	void Measure(ulong downloadedBytes, ulong downloadMilliseconds)
	{
		// The media was opened again: a new native session counts from 0
		if (downloadedBytes < measuredBytes || downloadMilliseconds < measuredMilliseconds)
		{
			measuredBytes = measuredMilliseconds = 0;
		}

		var bytes = downloadedBytes - measuredBytes;
		var milliseconds = downloadMilliseconds - measuredMilliseconds;
		if (milliseconds is 0 || (bytes < minimumMeasuredBytes && milliseconds < minimumMeasuredMilliseconds))
		{
			return;
		}

		measuredBytes = downloadedBytes;
		measuredMilliseconds = downloadMilliseconds;
		newestBitsPerSecond = bytes * 8000d / milliseconds;
		averageBitsPerSecond = averageBitsPerSecond is double average
			? average + newestMeasurementWeight * (newestBitsPerSecond - average)
			: newestBitsPerSecond;
	}

	int GetBestIndex(double availableBitsPerSecond, int currentIndex)
	{
		var bestIndex = currentIndex;
		var isFirst = true;
		for (var index = 0; index < bandwidths.Count; index++)
		{
			if (refusedIndices.Contains(index))
			{
				continue;
			}

			// The lowest quality plays even when the connection is too slow for it
			if (isFirst || bandwidths[index] <= availableBitsPerSecond)
			{
				bestIndex = index;
			}

			isFirst = false;
		}

		return bestIndex;
	}
}
