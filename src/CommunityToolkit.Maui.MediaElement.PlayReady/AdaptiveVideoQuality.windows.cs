namespace CommunityToolkit.Maui.PlayReady;

/// <summary>Keeps the video of a <see cref="PlayReadyNativePlayer"/> at the quality that the connection can carry.</summary>
sealed class AdaptiveVideoQuality(IReadOnlyList<DashTrack> videoTracks)
{
	readonly VideoQualitySelector selector = new([.. videoTracks.Select(t => t.Bandwidth)]);
	ulong requestSequence;
	int requestedIndex;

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
			selector.Refuse(requestedIndex);
		}

		requestSequence = 0;
		if (selector.TryGetNextIndex(CurrentIndex, snapshot.DownloadedBytes, snapshot.DownloadMs, TimeSpan.FromMilliseconds(snapshot.BufferedMs), out var nextIndex))
		{
			requestedIndex = nextIndex;
			requestSequence = player.SelectVideoTrack(nextIndex, keepsBuffer: nextIndex < CurrentIndex);
		}
	}

	/// <summary>Forgets a switch that the session of a disposed player did not get to.</summary>
	public void ForgetRequest() => requestSequence = 0;
}
