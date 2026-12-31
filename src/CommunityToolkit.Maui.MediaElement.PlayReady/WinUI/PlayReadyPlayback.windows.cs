using Microsoft.UI.Xaml;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// One media of a <see cref="PlayReadyPlayerElement"/>, played by the native PlayReady component (<see cref="PlayReadyNativePlayer"/>). The
/// native component publishes its state in snapshots, which a timer reads on the UI thread and reports to the element.
/// </summary>
sealed partial class PlayReadyPlayback : IDisposable
{
	readonly PlayReadyOpenRequest openRequest;
	readonly IReadOnlyList<DashTrack> openAudioTracks;
	readonly IReadOnlyList<DashTrack> openCaptionTracks;

	// Null for media that is complete
	readonly BroadcastFollower? broadcast;
	readonly AdaptiveVideoQuality videoQuality;
	readonly PlayReadyPlayerElement element;
	readonly HttpClient captionHttpClient = DownloadClient.Create(TimeSpan.FromSeconds(30));
	readonly DrmTransportOverlay transportControls;
	readonly DispatcherTimer snapshotTimer;
	readonly GraphicsDeviceRecovery graphicsDeviceRecovery = new();

	PlayReadyNativePlayer nativePlayer = new();
	CaptionTrackReader? captionTrackReader;

	int captionTrackIndex;
	int audioTrackIndex;

	// Where playback continues after the media was opened again, until the new native session can seek there
	TimeSpan? positionAfterReopening;
	bool isReopening;

	PlayReadyNativeState lastState = PlayReadyNativeState.Idle;
	TimeSpan lastPosition;
	TimeSpan lastDuration;

	// The newest seek asked of the native player and the newest one it applied: until it applies a seek, its snapshot
	// still shows the position the seek leaves
	ulong requestedSeekSequence;
	TimeSpan requestedSeekPosition;
	ulong appliedSeekSequence;
	double volume = 1;
	bool isMuted;
	bool hasReportedMediaOpened;
	bool isDisposed;

	// A broadcast has no duration that tells
	bool hasReachedEnd;

	// The native player has no stopped state: Stop pauses it at the start, and its pause is reported as Stopped until Play
	bool isStopped;

	IReadOnlyList<DashTrack> AudioTracks => broadcast?.Current.AudioTracks ?? openAudioTracks;

	IReadOnlyList<DashTrack> CaptionTracks => broadcast?.Current.CaptionTracks ?? openCaptionTracks;

	bool IsSeekPending => appliedSeekSequence < requestedSeekSequence;

	// Where the media is, or where the seek that is still pending takes it
	TimeSpan TargetPosition => positionAfterReopening ?? (IsSeekPending ? requestedSeekPosition : lastPosition);

	/// <summary>
	/// Prepares <paramref name="request"/>, which <see cref="Start"/> opens with the first of <paramref name="audioTracks"/>. Create it on the UI thread.
	/// It disposes <paramref name="broadcast"/>, which only a request that is live has.
	/// </summary>
	public PlayReadyPlayback(PlayReadyOpenRequest request, IReadOnlyList<DashTrack> audioTracks, IReadOnlyList<DashTrack> captionTracks, BroadcastFollower? broadcast, PlayReadyPlayerElement element, DrmTransportOverlay transportControls)
	{
		openRequest = request;
		videoQuality = new AdaptiveVideoQuality(request.VideoTracks, broadcast?.LiveDelay);
		lastPosition = request.StartPosition;
		openAudioTracks = audioTracks;
		this.broadcast = broadcast;
		openCaptionTracks = captionTracks;
		this.element = element;
		this.transportControls = transportControls;

		foreach (var (name, value) in request.SegmentRequestHeaders)
		{
			captionHttpClient.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
		}

		transportControls.SetTracks([.. captionTracks.Select(t => t.Label)], [.. audioTracks.Select(t => t.Label)]);

		snapshotTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
		snapshotTimer.Tick += (_, _) => ReportSnapshot();
	}

	public bool IsLooping { get; set; }

	/// <summary>Opens the media, which then plays unless <see cref="Pause"/> was called.</summary>
	public void Start()
	{
		nativePlayer.Start(openRequest with { AudioTrack = openAudioTracks.FirstOrDefault() });
		snapshotTimer.Start();
		broadcast?.Start();
	}

	public void Play()
	{
		// As on the other platforms, Play at the end of the media plays it again from the start. The native player would
		// stay at the end: it plays on only from a position before it.
		if (IsAtEnd())
		{
			RequestSeek(TimeSpan.Zero);
		}
		else if (broadcast is { IsNextSegmentDeleted: true })
		{
			// After a long pause. The oldest part that is left would soon be deleted too.
			RequestSeek(broadcast.LivePosition);
		}

		// The MediaElement reported Stopped itself. When no snapshot has shown the pause yet, the state would never change, and Playing
		// would not be reported again
		if (isStopped && lastState is PlayReadyNativeState.Playing or PlayReadyNativeState.Buffering)
		{
			lastState = PlayReadyNativeState.Loading;
		}

		isStopped = false;
		nativePlayer.Play();
	}

	public void Pause()
	{
		isStopped = false;
		nativePlayer.Pause();
	}

	public void Stop()
	{
		isStopped = true;
		nativePlayer.Pause();
		Seek(TimeSpan.Zero);
	}

	/// <summary>Moves to <paramref name="position"/>, which the element reports at once: the app and the user can seek again from there.</summary>
	public void Seek(TimeSpan position)
	{
		RequestSeek(position);
		ReportPosition();
	}

	/// <summary>Plays a broadcast where it is live, also when it is paused.</summary>
	public void GoToLive()
	{
		if (broadcast is not null)
		{
			Seek(broadcast.LivePosition);
			Play();
		}
	}

	void RequestSeek(TimeSpan position)
	{
		hasReachedEnd = false;
		requestedSeekPosition = broadcast?.ClampToTheWindow(position, lastPosition) ?? ClampToTheMedia(position, lastDuration);
		if (positionAfterReopening is not null)
		{
			positionAfterReopening = requestedSeekPosition;
			return;
		}

		requestedSeekSequence = nativePlayer.Seek(requestedSeekPosition);
	}

	/// <summary>Moves by <paramref name="seconds"/> from the current position, back when it is negative. Repeated moves add up.</summary>
	public void SeekRelative(double seconds) => Seek(TargetPosition + TimeSpan.FromSeconds(seconds));

	public void SetSpeed(double speed) => nativePlayer.SetRate(speed);

	public void SetVideoWindow(nint windowHandle) => nativePlayer.SetVideoWindow(windowHandle);

	public void SetVolume(double volume)
	{
		this.volume = volume;
		ApplyVolume();
	}

	public void SetIsMuted(bool isMuted)
	{
		this.isMuted = isMuted;
		ApplyVolume();
	}

	public void Dispose()
	{
		if (isDisposed)
		{
			return;
		}

		isDisposed = true;
		snapshotTimer.Stop();
		captionTrackReader?.Dispose();
		captionHttpClient.Dispose();
		broadcast?.Dispose();
		nativePlayer.Dispose();
	}

	// A new native session plays the start of the media until it can seek: that must not be heard when the media is opened again
	void ApplyVolume() => nativePlayer.SetVolume(isMuted || isReopening ? 0 : volume);

	public void ShowCaptionTrack(int? index)
	{
		if (isDisposed)
		{
			return;
		}

		captionTrackReader?.Dispose();
		captionTrackIndex = index ?? 0;
		captionTrackReader = index is null ? null : new CaptionTrackReader(CaptionTracks[captionTrackIndex], captionHttpClient);
		ShowCaption(lastPosition);
	}

	void ShowCaption(TimeSpan position)
	{
		captionTrackReader?.UpdateTrack(CaptionTracks[captionTrackIndex]);
		element.ShowCaption(captionTrackReader?.GetText(position) ?? string.Empty);
	}

	// A native session keeps the audio track it was opened with
	public void SwitchAudioTrack(int index)
	{
		if (isDisposed || lastState is PlayReadyNativeState.Error)
		{
			return;
		}

		audioTrackIndex = index;
		Reopen();
	}

	/// <summary>
	/// Opens the media again at the position where it is, with the selected audio track and the current video quality. It keeps the speed and
	/// whether the media plays.
	/// </summary>
	void Reopen()
	{
		var isSeekPending = IsSeekPending;
		var position = broadcast switch
		{
			null => TargetPosition,
			{ IsNextSegmentDeleted: true } => broadcast.LivePosition,
			_ => broadcast.ClampToTheWindow(TargetPosition, lastPosition),
		};
		positionAfterReopening = position;
		isReopening = true;
		ApplyVolume();

		if (lastState is PlayReadyNativeState.Playing)
		{
			// Playing is reported again once the media plays on
			lastState = PlayReadyNativeState.Loading;
			element.ReportStateChanged(PlayReadyPlaybackState.Buffering);

			// The app can open other media from this event. Nothing would dispose the player that is created below then.
			if (isDisposed)
			{
				return;
			}
		}

		nativePlayer.Dispose();
		nativePlayer = nativePlayer.CreateReplacement();

		// The sequence numbers of a new player start at 0. A seek that is pending stays pending until the new player applies it.
		appliedSeekSequence = 0;
		requestedSeekSequence = isSeekPending ? 1UL : 0;
		element.ForgetSwapChain();
		videoQuality.ForgetRequest();
		broadcast?.ForgetSentSegments();
		nativePlayer.Start(openRequest with
		{
			AudioTrack = AudioTracks.ElementAtOrDefault(audioTrackIndex),
			VideoTracks = videoQuality.VideoTracks,
			VideoTrackIndex = videoQuality.CurrentIndex,
			StartPosition = broadcast is null ? TimeSpan.Zero : position,
		});
	}

	/// <summary>
	/// Moves the opening after <see cref="Reopen"/> on; returns whether it has completed, so that the snapshot shows the media where it was before.
	/// </summary>
	bool TryCompleteReopening(PlayReadyNativeSnapshot snapshot)
	{
		if (positionAfterReopening is TimeSpan position)
		{
			// A session forgets the seeks from before it started, and publishes its surface when it starts to apply them
			if (snapshot.Handle is not 0)
			{
				positionAfterReopening = null;
				RequestSeek(position);
			}

			return false;
		}

		if (snapshot.SeekAppliedSeq < requestedSeekSequence)
		{
			return false;
		}

		isReopening = false;
		ApplyVolume();
		return true;
	}

	// The native player reads as ended when it reaches the end while playing, and as paused when a seek puts it there while paused.
	// While a seek is pending, the snapshot still shows the position it leaves: a seek away from the end is not at the end.
	bool IsAtEnd() => !IsSeekPending
		&& (hasReachedEnd
			|| (lastDuration > TimeSpan.Zero && lastPosition >= lastDuration - TimeSpan.FromMilliseconds(50)));

	/// <summary>
	/// Keeps a seek inside the media, as the MediaElement does for other media: skipping forward near the end goes to the end.
	/// <paramref name="duration"/> is <see cref="TimeSpan.Zero"/> while it is not known.
	/// </summary>
	internal static TimeSpan ClampToTheMedia(TimeSpan position, TimeSpan duration)
	{
		if (position < TimeSpan.Zero)
		{
			return TimeSpan.Zero;
		}

		return duration > TimeSpan.Zero && position > duration ? duration : position;
	}

	// A broadcast can last longer than its license. One that has expired before the media plays would only be given again.
	bool CanBroadcastGoOnAfter(int errorCode) =>
		PlayReadyError.HasBroadcastBecomeEncrypted(errorCode)
		|| (PlayReadyError.IsLicenseExpired(errorCode) && !isReopening && lastState is not (PlayReadyNativeState.Idle or PlayReadyNativeState.Loading));

	/// <summary>Keeps the native player up to date with the broadcast; returns whether it still plays.</summary>
	bool TryFollow(BroadcastFollower broadcast)
	{
		broadcast.Update(nativePlayer, videoQuality, audioTrackIndex);
		if (broadcast.HasWaitedTooLong)
		{
			// A server that is out of order can still offer segments that it does not have: going to live again and again would never end
			nativePlayer.Dispose();
			element.ForgetSwapChain();
			ReportFailure("The server sends nothing new of the broadcast.");
			return false;
		}

		if (broadcast.MustGoToLive)
		{
			RequestSeek(broadcast.LivePosition);
		}

		return true;
	}

	void ReportFailure(string message)
	{
		lastState = PlayReadyNativeState.Error;
		snapshotTimer.Stop();
		broadcast?.Dispose();
		element.ReportMediaFailed(message);
	}

	void ReportPosition()
	{
		element.ReportPosition(TargetPosition, lastDuration);

		// The app can open other media from the events of the element
		if (!isDisposed)
		{
			transportControls.UpdatePosition(TargetPosition);
		}
	}

	void ReportSnapshot()
	{
		if (isDisposed || !nativePlayer.TryGetSnapshot(out var snapshot))
		{
			return;
		}

		if (isReopening && (PlayReadyNativeState)snapshot.State is not PlayReadyNativeState.Error && !TryCompleteReopening(snapshot))
		{
			return;
		}

		// The license of a better quality can require a display that this one is not, or allow fewer pixels. Windows only says so once the video
		// plays, and ends the session
		if ((PlayReadyNativeState)snapshot.State is PlayReadyNativeState.Error && PlayReadyError.IsRestrictionOfALicense(snapshot.ErrorHr) && videoQuality.TryGoBackToTheLowest())
		{
			Reopen();
			return;
		}

		if ((PlayReadyNativeState)snapshot.State is PlayReadyNativeState.Error && graphicsDeviceRecovery.TryBeginAttempt(snapshot.ErrorHr, Environment.TickCount64))
		{
			Reopen();
			return;
		}

		if (broadcast is not null && (PlayReadyNativeState)snapshot.State is PlayReadyNativeState.Error && CanBroadcastGoOnAfter(snapshot.ErrorHr))
		{
			Reopen();
			return;
		}

		videoQuality.Update(nativePlayer);
		if (broadcast is not null && (PlayReadyNativeState)snapshot.State is not PlayReadyNativeState.Error && !TryFollow(broadcast))
		{
			return;
		}

		element.ShowSwapChain(snapshot.Handle);
		element.SetVideoSize(snapshot.Width, snapshot.Height);

		var position = TimeSpan.FromMilliseconds(snapshot.PositionMs);
		var duration = TimeSpan.FromMilliseconds(snapshot.DurationMs);

		if (!hasReportedMediaOpened && snapshot.Width > 0 && snapshot.Height > 0)
		{
			hasReportedMediaOpened = true;
			element.ReportMediaOpened(snapshot.Width, snapshot.Height, duration);

			// The app can open other media from the events of the element
			if (isDisposed)
			{
				return;
			}
		}

		lastPosition = position;
		lastDuration = duration;
		appliedSeekSequence = snapshot.SeekAppliedSeq;
		transportControls.UpdateDuration(duration);
		transportControls.UpdateBroadcastRange(broadcast?.Range);
		ReportPosition();
		if (isDisposed)
		{
			return;
		}

		ShowCaption(position);

		var state = (PlayReadyNativeState)snapshot.State;
		if (isStopped && state is PlayReadyNativeState.Paused)
		{
			state = PlayReadyNativeState.Stopped;
		}

		// A seek away from the end is pending (Play at the end seeks to the start): until the native player applies it, it
		// still reads as ended, which is not a new end of the media
		if (state is PlayReadyNativeState.Ended && IsSeekPending)
		{
			return;
		}

		if (state == lastState)
		{
			return;
		}

		if (state is PlayReadyNativeState.Ended && IsLooping)
		{
			// Until the native player applies this seek, its snapshots still read as ended, and the check above leaves them out
			RequestSeek(TimeSpan.Zero);
			nativePlayer.Play();
			return;
		}

		lastState = state;

		switch (state)
		{
			case PlayReadyNativeState.Loading:
				element.ReportStateChanged(PlayReadyPlaybackState.Opening);
				break;

			case PlayReadyNativeState.Playing:
				transportControls.UpdateIsPlaying(true);
				element.ReportStateChanged(PlayReadyPlaybackState.Playing);
				break;

			case PlayReadyNativeState.Buffering:
				transportControls.UpdateIsPlaying(true);
				element.ReportStateChanged(PlayReadyPlaybackState.Buffering);
				break;

			case PlayReadyNativeState.Paused:
				transportControls.UpdateIsPlaying(false);
				element.ReportStateChanged(PlayReadyPlaybackState.Paused);
				break;

			case PlayReadyNativeState.Stopped:
				transportControls.UpdateIsPlaying(false);
				element.ReportStateChanged(PlayReadyPlaybackState.Stopped);
				break;

			case PlayReadyNativeState.Ended:
				// As on the other platforms, the media rests at its end: a seek from there does not start it again, Play does.
				// The native player keeps the play request otherwise, and would play from wherever a seek takes it.
				isStopped = true;
				hasReachedEnd = true;
				nativePlayer.Pause();
				transportControls.UpdateIsPlaying(false);
				element.ReportMediaEnded();
				break;

			case PlayReadyNativeState.Error:
				ReportFailure(PlayReadyError.GetMessage(snapshot.ErrorHr, nativePlayer.LastLicenseError));
				break;
		}
	}
}
