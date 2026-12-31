using System.Diagnostics;
using CommunityToolkit.Maui.Media.Services;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// Reads the manifest of a broadcast again and again, and gives a <see cref="PlayReadyNativePlayer"/> the segments that the server offers.
/// </summary>
/// <param name="manifest">The manifest of the broadcast, which it disposes.</param>
sealed partial class BroadcastFollower(LiveDashManifest manifest) : IDisposable
{
	// A broadcast can pause, so longer than for other media
	static readonly TimeSpan longestWait = TimeSpan.FromMinutes(1);

	// The time between two calls of Update is longer when the PC sleeps, which is no wait for the server
	static readonly TimeSpan longestTimeBetweenUpdates = TimeSpan.FromSeconds(1);

	readonly CancellationTokenSource disposalSource = new();

	// Written by the thread that reads the manifest
	volatile DashManifest current = manifest.Current;
	long currentTimestamp = Stopwatch.GetTimestamp();

	DashManifest? sentManifest;
	int sentVideoTrackIndex;
	long updateTimestamp = Stopwatch.GetTimestamp();
	TimeSpan waitingTime;
	bool isPlayerWaiting;
	bool isDisposed;

	/// <summary>What the server offers. Its tracks stay the same ones, in the same order.</summary>
	public DashManifest Current => current;

	/// <summary>Whether the server has deleted what the player needs next, for example after a long pause: it plays on only after a seek.</summary>
	public bool IsNextSegmentDeleted { get; private set; }

	/// <summary>Whether the player has played all it has, and only a seek to <see cref="LivePosition"/> brings more.</summary>
	public bool MustGoToLive => IsNextSegmentDeleted && isPlayerWaiting;

	/// <summary>Whether the viewer has waited so long for more of the broadcast that none can be expected.</summary>
	public bool HasWaitedTooLong => waitingTime >= longestWait;

	/// <summary>Where a viewer sees the broadcast live.</summary>
	public TimeSpan LivePosition => GetWindow(current).LivePosition;

	/// <summary>What the viewer can watch now. Its end moves on evenly, while <see cref="LivePosition"/> only moves when the manifest was read again.</summary>
	public BroadcastRange Range
	{
		get
		{
			var window = GetWindow(current);
			return window.IsEnded
				? new(window.Start, window.End, false)
				: new(window.Start, window.LivePosition + Stopwatch.GetElapsedTime(Volatile.Read(ref currentTimestamp)), true);
		}
	}

	/// <summary>How far behind the newest segments a viewer sees the broadcast live: no more than this can be buffered then.</summary>
	public TimeSpan LiveDelay => GetWindow(current).End - LivePosition;

	/// <summary>Starts to read the manifest regularly, until the broadcast is over.</summary>
	public void Start() => UpdateManifestAsync(disposalSource.Token).SafeFireAndForget(static ex => Trace.WriteLine(ex));

	/// <summary>
	/// Gives <paramref name="player"/> the segments that are new, and reads what it does. Call it about ten times a second while the media is open.
	/// </summary>
	/// <param name="player">The player of the broadcast.</param>
	/// <param name="videoQuality">The quality of its video.</param>
	/// <param name="audioTrackIndex">The audio track that plays.</param>
	public void Update(PlayReadyNativePlayer player, AdaptiveVideoQuality videoQuality, int audioTrackIndex)
	{
		if (!player.TryGetQualitySnapshot(out var snapshot))
		{
			return;
		}

		var newest = current;
		if (newest != sentManifest)
		{
			videoQuality.UpdateTracks(player, newest.VideoTracks);
		}

		// The native player ignores the segments of a quality that it no longer plays, so they are sent again after a switch
		var videoTrackIndex = videoQuality.CurrentIndex;
		if (newest != sentManifest || videoTrackIndex != sentVideoTrackIndex)
		{
			player.UpdateSegments(videoTrackIndex, newest.VideoTracks[videoTrackIndex], newest.AudioTracks.ElementAtOrDefault(audioTrackIndex), GetWindow(newest).IsEnded);
			(sentManifest, sentVideoTrackIndex) = (newest, videoTrackIndex);
		}

		IsNextSegmentDeleted = snapshot.IsBehindWindow is not 0;
		isPlayerWaiting = (PlayReadyNativeState)snapshot.Snapshot.State is PlayReadyNativeState.Buffering;
		var elapsedTime = Stopwatch.GetElapsedTime(updateTimestamp);
		updateTimestamp = Stopwatch.GetTimestamp();
		waitingTime = isPlayerWaiting
			? waitingTime + (elapsedTime < longestTimeBetweenUpdates ? elapsedTime : longestTimeBetweenUpdates)
			: TimeSpan.Zero;
	}

	/// <summary>Sends all segments again with the next <see cref="Update"/>, which another player gets.</summary>
	public void ForgetSentSegments() => sentManifest = null;

	/// <summary>Keeps a seek to <paramref name="position"/> within what the server offers.</summary>
	/// <param name="position">The position to seek to.</param>
	/// <param name="currentPosition">Where the media is. It can be a little nearer to the end than <see cref="LivePosition"/>.</param>
	public TimeSpan ClampToTheWindow(TimeSpan position, TimeSpan currentPosition) => ClampToTheWindow(position, currentPosition, GetWindow(current));

	internal static TimeSpan ClampToTheWindow(TimeSpan position, TimeSpan currentPosition, DashLiveWindow window)
	{
		if (position < window.Start)
		{
			return window.Start;
		}

		// A skip forward from the live position must not go back
		var livePosition = currentPosition > window.LivePosition && currentPosition < window.End ? currentPosition : window.LivePosition;
		var end = window.IsEnded ? window.End : livePosition;
		return position < end ? position : end;
	}

	public void Dispose()
	{
		if (isDisposed)
		{
			return;
		}

		isDisposed = true;
		disposalSource.Cancel();
		disposalSource.Dispose();
		manifest.Dispose();
	}

	static DashLiveWindow GetWindow(DashManifest manifest) => manifest.Live ?? throw new InvalidOperationException("It is not the manifest of a broadcast.");

	async Task UpdateManifestAsync(CancellationToken token)
	{
		try
		{
			while (!GetWindow(current).IsEnded)
			{
				// Not on the UI thread: the manifest of a long window is large
				await Task.Delay(manifest.UpdateInterval, token).ConfigureAwait(false);
				await manifest.UpdateAsync(token).ConfigureAwait(false);
				current = manifest.Current;
				Volatile.Write(ref currentTimestamp, Stopwatch.GetTimestamp());
			}
		}
		catch (Exception ex) when (token.IsCancellationRequested && ex is (OperationCanceledException or ObjectDisposedException))
		{
			// The media was closed
		}
	}
}
