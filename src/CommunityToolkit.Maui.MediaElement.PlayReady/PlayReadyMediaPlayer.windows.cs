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
	readonly PlayReadyNativePlayer nativePlayer;
	readonly IProtectedMediaPlayerHost host;
	readonly DrmTransportOverlay transportControls;
	readonly PlayReadyVideoView view;
	readonly DispatcherTimer snapshotTimer;

	PlayReadyNativeState lastState = PlayReadyNativeState.Idle;
	TimeSpan lastPosition;
	bool hasReportedMediaOpened;
	bool isDisposed;

	PlayReadyMediaPlayer(PlayReadyNativePlayer nativePlayer, IProtectedMediaPlayerHost host)
	{
		this.nativePlayer = nativePlayer;
		this.host = host;

		transportControls = new DrmTransportOverlay();
		if (host.TransportControlsStyle is Style style)
		{
			transportControls.Style = style;
		}

		transportControls.PlayRequested += (_, _) => nativePlayer.Play();
		transportControls.PauseRequested += (_, _) => nativePlayer.Pause();
		transportControls.SeekRequested += (_, seconds) => nativePlayer.Seek(TimeSpan.FromSeconds(seconds));
		transportControls.SkipBackwardRequested += (_, seconds) => SeekRelative(-seconds);
		transportControls.SkipForwardRequested += (_, seconds) => SeekRelative(seconds);

		// The MediaElement applies volume and mute through SetVolume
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
	/// Starts playing <paramref name="request"/>. Call it on the UI thread.
	/// </summary>
	public static PlayReadyMediaPlayer Start(PlayReadyOpenRequest request, IProtectedMediaPlayerHost host)
	{
		var nativePlayer = new PlayReadyNativePlayer();
		var player = new PlayReadyMediaPlayer(nativePlayer, host);

		nativePlayer.Start(request);
		player.snapshotTimer.Start();

		return player;
	}

	public void Play() => nativePlayer.Play();

	public void Pause() => nativePlayer.Pause();

	public void Stop()
	{
		nativePlayer.Pause();
		nativePlayer.Seek(TimeSpan.Zero);
	}

	public void Seek(TimeSpan position) => nativePlayer.Seek(position);

	public void SetSpeed(double speed) => nativePlayer.SetRate(speed);

	public void SetVolume(double volume) => nativePlayer.SetVolume(volume);

	public void SetAspect(Aspect aspect) => view.SetAspect(aspect);

	public void Dispose()
	{
		if (isDisposed)
		{
			return;
		}

		isDisposed = true;
		snapshotTimer.Stop();
		nativePlayer.Dispose();
	}

	void SeekRelative(double seconds)
	{
		var position = lastPosition + TimeSpan.FromSeconds(seconds);
		nativePlayer.Seek(position < TimeSpan.Zero ? TimeSpan.Zero : position);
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
		host.ReportPosition(position, duration);
		transportControls.UpdatePosition(position);
		transportControls.UpdateDuration(duration);

		var state = (PlayReadyNativeState)snapshot.State;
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
				transportControls.UpdateIsPlaying(false);
				host.ReportMediaEnded();
				break;

			case PlayReadyNativeState.Error:
				snapshotTimer.Stop();
				host.ReportMediaFailed(nativePlayer.LastLicenseError
					?? $"The native PlayReady component failed (0x{unchecked((uint)snapshot.ErrorHr):X8}). "
					+ @"See %LOCALAPPDATA%\CommunityToolkit.Maui\PlayReady\desktop-playready.log.");
				break;
		}
	}
}
