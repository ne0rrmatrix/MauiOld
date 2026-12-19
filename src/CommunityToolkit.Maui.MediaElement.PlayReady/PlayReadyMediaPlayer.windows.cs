using CommunityToolkit.Maui.Core;
using Microsoft.Maui;
using Microsoft.UI.Xaml;
using Style = Microsoft.UI.Xaml.Style;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// Plays PlayReady-protected DASH media with the native PlayReady component (<see cref="PlayReadyNativePlayer"/>), and
/// shows it in a <see cref="PlayReadyVideoView"/>. The native component publishes its state in snapshots, which a timer
/// reads on the UI thread and reports to the MediaElement.
/// </summary>
sealed partial class PlayReadyMediaPlayer : IProtectedMediaPlayer
{
	// MF_E_NET_READ: the native component reports a media segment that it could not download, even after retrying
	const int mediaSegmentDownloadFailed = unchecked((int)0xC00D426A);

	readonly PlayReadyNativePlayer nativePlayer;
	readonly IProtectedMediaPlayerHost host;
	readonly DrmTransportOverlay transportControls;
	readonly PlayReadyVideoView view;
	readonly DispatcherTimer snapshotTimer;

	PlayReadyNativeState lastState = PlayReadyNativeState.Idle;
	TimeSpan lastPosition;
	TimeSpan lastDuration;

	// The newest seek asked of the native player and the newest one it applied: until it applies a seek, its snapshot
	// still shows the position the seek leaves
	ulong requestedSeekSequence;
	ulong appliedSeekSequence;
	double volume = 1;
	bool isMuted;
	bool hasReportedMediaOpened;
	bool isDisposed;

	// The native player has no stopped state: Stop pauses it at the start, and its pause is reported as Stopped until Play
	bool isStopped;

	PlayReadyMediaPlayer(PlayReadyNativePlayer nativePlayer, IProtectedMediaPlayerHost host)
	{
		this.nativePlayer = nativePlayer;
		this.host = host;

		transportControls = new DrmTransportOverlay(host.EnterFullScreenText, host.ExitFullScreenText);
		if (host.TransportControlsStyle is Style style)
		{
			transportControls.Style = style;
		}

		transportControls.PlayRequested += (_, _) => Play();
		transportControls.PauseRequested += (_, _) => Pause();
		transportControls.StopRequested += (_, _) => Stop();
		transportControls.SeekRequested += (_, seconds) => Seek(TimeSpan.FromSeconds(seconds));
		transportControls.SkipBackwardRequested += (_, seconds) => SeekRelative(-seconds);
		transportControls.SkipForwardRequested += (_, seconds) => SeekRelative(seconds);

		// The MediaElement applies volume and mute through SetVolume and SetIsMuted
		transportControls.VolumeChanged += (_, volume) => host.ReportVolumeChanged(volume);
		transportControls.MuteChanged += (_, isMuted) => host.ReportMuteChanged(isMuted);
		transportControls.FullScreenRequested += (_, _) => host.ToggleFullScreen();

		view = new PlayReadyVideoView(transportControls);
		transportControls.ZoomRequested += (_, _) => view.ToggleZoom();

		snapshotTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
		snapshotTimer.Tick += (_, _) => ReportSnapshot();
	}

	public FrameworkElement View => view;

	/// <summary>
	/// Opens <paramref name="request"/>; the MediaElement then calls <see cref="Play"/> or <see cref="Pause"/>. Call it on the UI thread.
	/// </summary>
	public static PlayReadyMediaPlayer Start(PlayReadyOpenRequest request, IProtectedMediaPlayerHost host)
	{
		var nativePlayer = new PlayReadyNativePlayer();
		var player = new PlayReadyMediaPlayer(nativePlayer, host);

		nativePlayer.Start(request);
		player.snapshotTimer.Start();

		return player;
	}

	public void Play()
	{
		// As on the other platforms, Play at the end of the media plays it again from the start. The native player would
		// stay at the end: it plays on only from a position before it.
		if (IsAtEnd())
		{
			Seek(TimeSpan.Zero);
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

	public void Seek(TimeSpan position) => requestedSeekSequence = nativePlayer.Seek(ClampToTheMedia(position, lastDuration));

	public void SetSpeed(double speed) => nativePlayer.SetRate(speed);

	public void SetVolume(double volume)
	{
		this.volume = volume;
		transportControls.UpdateVolume(volume);
		nativePlayer.SetVolume(isMuted ? 0 : volume);
	}

	public void SetIsMuted(bool isMuted)
	{
		this.isMuted = isMuted;
		transportControls.UpdateIsMuted(isMuted);
		nativePlayer.SetVolume(isMuted ? 0 : volume);
	}

	public void SetAspect(Aspect aspect) => view.SetAspect(aspect);

	public void SetIsShownFullScreen(bool isShownFullScreen) => transportControls.UpdateFullScreenButton(isShownFullScreen);

	public void Dispose()
	{
		if (isDisposed)
		{
			return;
		}

		isDisposed = true;
		snapshotTimer.Stop();
		// A running DispatcherTimer is rooted: the overlay's would keep the overlay, this player and the MediaElement alive
		transportControls.StopAutoHide();
		nativePlayer.Dispose();
	}

	// The native player reads as ended when it reaches the end while playing, and as paused when a seek puts it there while paused.
	// While a seek is pending, the snapshot still shows the position it leaves: a seek away from the end is not at the end.
	bool IsAtEnd() => appliedSeekSequence >= requestedSeekSequence
		&& (lastState is PlayReadyNativeState.Ended
			|| (lastDuration > TimeSpan.Zero && lastPosition >= lastDuration - TimeSpan.FromMilliseconds(50)));

	void SeekRelative(double seconds) => Seek(lastPosition + TimeSpan.FromSeconds(seconds));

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

	void ReportSnapshot()
	{
		if (isDisposed || !nativePlayer.TryGetSnapshot(out var snapshot))
		{
			return;
		}

		view.ShowSwapChain(snapshot.Handle);
		view.SetVideoSize(snapshot.Width, snapshot.Height);

		var position = TimeSpan.FromMilliseconds(snapshot.PositionMs);
		var duration = TimeSpan.FromMilliseconds(snapshot.DurationMs);

		if (!hasReportedMediaOpened && snapshot.Width > 0 && snapshot.Height > 0)
		{
			hasReportedMediaOpened = true;
			host.ReportMediaOpened(snapshot.Width, snapshot.Height, duration);
		}

		lastPosition = position;
		lastDuration = duration;
		appliedSeekSequence = snapshot.SeekAppliedSeq;
		host.ReportPosition(position, duration);
		transportControls.UpdatePosition(position);
		transportControls.UpdateDuration(duration);

		var state = (PlayReadyNativeState)snapshot.State;
		if (isStopped && state is PlayReadyNativeState.Paused)
		{
			state = PlayReadyNativeState.Stopped;
		}

		// A seek away from the end is pending (Play at the end seeks to the start): until the native player applies it, it
		// still reads as ended, which is not a new end of the media
		if (state is PlayReadyNativeState.Ended && appliedSeekSequence < requestedSeekSequence)
		{
			return;
		}

		if (state == lastState)
		{
			return;
		}

		lastState = state;

		switch (state)
		{
			case PlayReadyNativeState.Loading:
				host.ReportStateChanged(MediaElementState.Opening);
				break;

			case PlayReadyNativeState.Playing:
				transportControls.UpdateIsPlaying(true);
				host.ReportStateChanged(MediaElementState.Playing);
				break;

			case PlayReadyNativeState.Paused:
				transportControls.UpdateIsPlaying(false);
				host.ReportStateChanged(MediaElementState.Paused);
				break;

			case PlayReadyNativeState.Stopped:
				transportControls.UpdateIsPlaying(false);
				host.ReportStateChanged(MediaElementState.Stopped);
				break;

			case PlayReadyNativeState.Ended:
				// As on the other platforms, the media rests at its end: a seek from there does not start it again, Play does.
				// The native player keeps the play request otherwise, and would play from wherever a seek takes it.
				isStopped = true;
				nativePlayer.Pause();
				transportControls.UpdateIsPlaying(false);
				host.ReportMediaEnded();
				break;

			case PlayReadyNativeState.Error:
				snapshotTimer.Stop();
				host.ReportMediaFailed(nativePlayer.LastLicenseError
					?? (snapshot.ErrorHr == mediaSegmentDownloadFailed
						? "A segment of the media could not be downloaded."
						: $"The native PlayReady component failed (0x{unchecked((uint)snapshot.ErrorHr):X8}). "
							+ "The component writes its diagnostics to the debugger output."));
				break;
		}
	}
}
