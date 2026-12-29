namespace CommunityToolkit.Maui.PlayReady;

/// <summary>Keeps the video of a <see cref="PlayReadyNativePlayer"/> at the quality that the connection can carry.</summary>
sealed class AdaptiveVideoQuality(IReadOnlyList<DashTrack> videoTracks)
{
	// The sizes at which services change the key or the rights of their video, in descending order
	static readonly int[] pixelCountsOfTheTiers = [1920 * 1080, 1280 * 720, 1024 * 576];

	// The buffer plays meanwhile, and each attempt interrupts the download of the segment that comes next
	static readonly TimeSpan pauseAfterALostSwitch = TimeSpan.FromSeconds(5);

	readonly VideoQualitySelector selector = new([.. videoTracks.Select(t => t.Bandwidth)]);
	ulong requestSequence;
	int requestedIndex;
	long earliestRequestTickCount;

	// Since the lowest quality played: a frame of any of them can still be in the buffer
	int highestRequestedIndex;

	/// <summary>The quality that plays, as an index of the video tracks.</summary>
	public int CurrentIndex { get; private set; }

	/// <summary>Switches <paramref name="player"/> to another quality when its connection asks for it. Call it regularly while the media plays.</summary>
	public void Update(PlayReadyNativePlayer player)
	{
		if (videoTracks.Count < 2 || !player.TryGetQualitySnapshot(out var snapshot) || snapshot.Snapshot.Handle is 0)
		{
			return;
		}

		if (snapshot.VideoTrackAppliedSeq < requestSequence)
		{
			return;
		}

		CurrentIndex = snapshot.VideoTrackIndex;
		if (requestSequence is not 0 && CurrentIndex != requestedIndex)
		{
			if (snapshot.WasSwitchLost is 0)
			{
				selector.Refuse(requestedIndex);
			}
			else
			{
				earliestRequestTickCount = Environment.TickCount64 + (long)pauseAfterALostSwitch.TotalMilliseconds;
			}
		}

		requestSequence = 0;
		if (Environment.TickCount64 < earliestRequestTickCount)
		{
			return;
		}

		if (selector.TryGetNextIndex(CurrentIndex, snapshot.DownloadedBytes, snapshot.DownloadMs, TimeSpan.FromMilliseconds(snapshot.BufferedMs), out var nextIndex))
		{
			requestedIndex = nextIndex;
			highestRequestedIndex = Math.Max(highestRequestedIndex, nextIndex);
			requestSequence = player.SelectVideoTrack(nextIndex, keepsBuffer: nextIndex < CurrentIndex);
		}
	}

	/// <summary>
	/// Goes back to the lowest quality after a better one failed, and never again chooses one that will most likely fail too.
	/// Returns <see langword="false"/> when no better quality was requested: another quality does not help then.
	/// </summary>
	public bool TryGoBackToTheLowest()
	{
		if (highestRequestedIndex is 0)
		{
			return false;
		}

		foreach (var index in GetIndicesToAvoid([.. videoTracks.Select(t => (t.Width, t.Height))], highestRequestedIndex))
		{
			selector.Refuse(index);
		}

		CurrentIndex = 0;
		highestRequestedIndex = 0;
		ForgetRequest();
		return true;
	}

	/// <summary>
	/// The qualities to avoid after the license did not allow the one at <paramref name="failedIndex"/>: everything above the next lower tier.
	/// Trying each quality in turn would interrupt the media every time.
	/// </summary>
	internal static IEnumerable<int> GetIndicesToAvoid(IReadOnlyList<(int Width, int Height)> sizes, int failedIndex)
	{
		var allowedPixelCount = pixelCountsOfTheTiers.FirstOrDefault(count => count < GetPixelCount(failedIndex));
		return Enumerable.Range(1, sizes.Count - 1).Where(index => index >= failedIndex || GetPixelCount(index) > allowedPixelCount);

		int GetPixelCount(int index) => sizes[index].Width * sizes[index].Height;
	}

	/// <summary>Forgets a switch that the session of a disposed player did not get to.</summary>
	public void ForgetRequest() => requestSequence = 0;
}
