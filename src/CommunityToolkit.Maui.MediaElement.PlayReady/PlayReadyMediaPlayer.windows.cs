using CommunityToolkit.Maui.Core;
using Microsoft.Maui;
using Microsoft.UI.Xaml;
using Style = Microsoft.UI.Xaml.Style;
using Visibility = Microsoft.UI.Xaml.Visibility;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// Plays PlayReady-protected DASH media with the native PlayReady component (<see cref="PlayReadyNativePlayer"/>), and
/// shows it in a <see cref="PlayReadyVideoView"/>. The native component publishes its state in snapshots, which a timer
/// reads on the UI thread and reports to the MediaElement.
/// </summary>
sealed partial class PlayReadyMediaPlayer : IProtectedMediaPlayer
{
	// MF_E_NET_READ: the native component could not download a part of the media, even after retrying
	const int mediaDownloadFailed = unchecked((int)0xC00D426A);

	// MF_E_NETWORK_RESOURCE_FAILURE: the license server gave no answer, even after asking again
	const int licenseServerNotReached = unchecked((int)0xC00D4268);

	// MF_E_UNSUPPORTED_FORMAT: the native component cannot play what the media's initialization segment describes
	const int mediaFormatNotSupported = unchecked((int)0xC00D3E98);

	// MF_E_INVALID_FORMAT: with hardware DRM, what HEVC with 10 bits per color fails with
	const int mediaFormatInvalid = unchecked((int)0xC00D3E8C);

	// MF_E_TOPO_CODEC_NOT_FOUND
	const int decoderMissing = unchecked((int)0xC00D5212);

	// MF_TYPE_ERR: the content decryption module did not accept the license
	const int licenseRejected = unchecked((int)0x80704005);

	// DRM_E_LICENSE_NOT_FOUND: the license that the server gave does not have the key that was asked for
	const int licenseMissing = unchecked((int)0x80041103);

	// E_FAIL: the native component could not start, and LastLicenseError says why
	const int nativePlayerMissing = unchecked((int)0x80004005);

	// DRM_E_LICENSE_EXPIRED and DRM_E_LICENSE_REALTIME_EXPIRED
	const int licenseExpired = unchecked((int)0x8004C009);
	const int licenseExpiredDuringPlayback = unchecked((int)0x8004C084);

	// DRM_E_INVALID_LICENSE: also what a license with an output protection that Windows does not know fails with
	const int licenseInvalid = unchecked((int)0x8004C006);

	// The errors of Windows' output protection manager (ERROR_GRAPHICS_OPM_...). ERROR_GRAPHICS_OPM_NOT_SUPPORTED, the first one, is what a license
	// without the play enabler for unknown outputs fails with on every display that Windows cannot identify, also when it asks for no protection
	const int firstOutputProtectionError = unchecked((int)0xC0262500);
	const int lastOutputProtectionError = unchecked((int)0xC02625FF);

	// MF_E_POLICY_UNSUPPORTED: the display does not have the version of HDCP that the license requires
	const int outputPolicyNotSupported = unchecked((int)0xC00D7159);

	// MF_E_TRANSFORM_STREAM_INVALID_RESOLUTION: the video has more pixels than the license allows to decode
	const int resolutionNotAllowed = unchecked((int)0xC00D6D79);

	// DRM_E_TEE_OUTPUT_PROTECTION_REQUIREMENTS_NOT_MET: the same with hardware DRM
	const int hardwareOutputProtectionNotSupported = unchecked((int)0x8004CD22);

	// MSPR_E_HWDRM_NOT_SUPPORTED: the server refused the license for software DRM, and this PC has no hardware DRM
	const int hardwareDrmMissing = unchecked((int)0x8004B8CE);

	// MSPR_E_CERTIFICATE_SECURITY_LEVEL_TOO_LOW: with hardware DRM, what audio whose license requires SL3000 fails with
	const int securityLevelTooLow = unchecked((int)0x8004B821);

	// HRESULT_FROM_WIN32(ERROR_TIMEOUT): the native component saw no picture of media that plays with hardware DRM
	const int hardwareDrmStalled = unchecked((int)0x800705B4);

	readonly PlayReadyOpenRequest openRequest;
	readonly IReadOnlyList<DashTrack> audioTracks;
	readonly IReadOnlyList<DashTrack> captionTracks;
	readonly AdaptiveVideoQuality videoQuality;
	readonly IProtectedMediaPlayerHost host;
	readonly HttpClient captionHttpClient = new();
	readonly DrmTransportOverlay transportControls;
	readonly PlayReadyVideoView view;
	readonly DispatcherTimer snapshotTimer;
	readonly GraphicsDeviceRecovery graphicsDeviceRecovery = new();

	PlayReadyNativePlayer nativePlayer = new();
	CaptionTrackReader? captionTrackReader;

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
	bool isLooping;
	bool hasReportedMediaOpened;
	bool isDisposed;

	// The native player has no stopped state: Stop pauses it at the start, and its pause is reported as Stopped until Play
	bool isStopped;

	PlayReadyMediaPlayer(PlayReadyOpenRequest openRequest, IReadOnlyList<DashTrack> audioTracks, IReadOnlyList<DashTrack> captionTracks, IProtectedMediaPlayerHost host)
	{
		this.openRequest = openRequest;
		videoQuality = new AdaptiveVideoQuality(openRequest.VideoTracks);
		this.audioTracks = audioTracks;
		this.captionTracks = captionTracks;
		this.host = host;

		foreach (var (name, value) in openRequest.SegmentRequestHeaders)
		{
			captionHttpClient.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
		}

		transportControls = new DrmTransportOverlay
		{
			EnterFullScreenText = host.EnterFullScreenText,
			ExitFullScreenText = host.ExitFullScreenText,
			EnterPictureInPictureText = host.EnterPictureInPictureText,
			ExitPictureInPictureText = host.ExitPictureInPictureText,
		};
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
		transportControls.PictureInPictureRequested += (_, _) => host.TogglePictureInPicture();
		transportControls.SetTracks([.. captionTracks.Select(t => t.Label)], [.. audioTracks.Select(t => t.Label)]);
		transportControls.CaptionTrackSelected += (_, index) => ShowCaptionTrack(index);
		transportControls.AudioTrackSelected += (_, index) => SwitchAudioTrack(index);

		view = new PlayReadyVideoView(transportControls);
		transportControls.ZoomRequested += (_, _) => view.ToggleZoom();
		view.Loaded += (_, _) =>
		{
			if (view.TryGetWindowHandle(out var windowHandle))
			{
				nativePlayer.SetVideoWindow(windowHandle);
			}
		};

		snapshotTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
		snapshotTimer.Tick += (_, _) => ReportSnapshot();
	}

	public FrameworkElement View => view;

	/// <summary>
	/// Opens <paramref name="request"/> with the first of <paramref name="audioTracks"/>; the MediaElement then calls <see cref="Play"/> or
	/// <see cref="Pause"/>. Call it on the UI thread.
	/// </summary>
	public static PlayReadyMediaPlayer Start(PlayReadyOpenRequest request, IReadOnlyList<DashTrack> audioTracks, IReadOnlyList<DashTrack> captionTracks, IProtectedMediaPlayerHost host)
	{
		var player = new PlayReadyMediaPlayer(request, audioTracks, captionTracks, host);

		player.nativePlayer.Start(request with { AudioTrack = audioTracks.FirstOrDefault() });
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

	public void Seek(TimeSpan position)
	{
		requestedSeekPosition = ClampToTheMedia(position, lastDuration);
		if (positionAfterReopening is not null)
		{
			positionAfterReopening = requestedSeekPosition;
			return;
		}

		requestedSeekSequence = nativePlayer.Seek(requestedSeekPosition);
	}

	public void SetSpeed(double speed) => nativePlayer.SetRate(speed);

	public void SetVolume(double volume)
	{
		this.volume = volume;
		transportControls.UpdateVolume(volume);
		ApplyVolume();
	}

	public void SetIsMuted(bool isMuted)
	{
		this.isMuted = isMuted;
		transportControls.UpdateIsMuted(isMuted);
		ApplyVolume();
	}

	public void SetIsLooping(bool isLooping) => this.isLooping = isLooping;

	public void SetAreTransportControlsShown(bool areTransportControlsShown) =>
		transportControls.Visibility = areTransportControlsShown ? Visibility.Visible : Visibility.Collapsed;

	public void SetAspect(Aspect aspect) => view.SetAspect(aspect);

	public void SetScreenState(MediaElementScreenState screenState) => transportControls.UpdateScreenState(screenState);

	public void SetIsPictureInPictureButtonShown(bool isPictureInPictureButtonShown) =>
		transportControls.UpdateIsPictureInPictureButtonShown(isPictureInPictureButtonShown);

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
		captionTrackReader?.Dispose();
		captionHttpClient.Dispose();
		nativePlayer.Dispose();
	}

	// A new native session plays the start of the media until it can seek: that must not be heard when the media is opened again
	void ApplyVolume() => nativePlayer.SetVolume(isMuted || isReopening ? 0 : volume);

	void ShowCaptionTrack(int? index)
	{
		if (isDisposed)
		{
			return;
		}

		captionTrackReader?.Dispose();
		captionTrackReader = index is int selectedIndex ? new CaptionTrackReader(captionTracks[selectedIndex], captionHttpClient) : null;
		view.ShowCaption(captionTrackReader?.GetText(lastPosition) ?? string.Empty);
	}

	// A native session keeps the audio track it was opened with
	void SwitchAudioTrack(int index)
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
		var isSeekPending = appliedSeekSequence < requestedSeekSequence;
		positionAfterReopening ??= isSeekPending ? requestedSeekPosition : lastPosition;
		isReopening = true;
		ApplyVolume();

		if (lastState is PlayReadyNativeState.Playing)
		{
			// Playing is reported again once the media plays on
			lastState = PlayReadyNativeState.Loading;
			host.ReportStateChanged(MediaElementState.Buffering);
		}

		nativePlayer.Dispose();
		nativePlayer = nativePlayer.CreateReplacement();

		// The sequence numbers of a new player start at 0. A seek that is pending stays pending until the new player applies it.
		appliedSeekSequence = 0;
		requestedSeekSequence = isSeekPending ? 1UL : 0;
		view.ForgetSwapChain();
		videoQuality.ForgetRequest();
		nativePlayer.Start(openRequest with { AudioTrack = audioTracks.ElementAtOrDefault(audioTrackIndex), VideoTrackIndex = videoQuality.CurrentIndex });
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
				Seek(position);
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

	static bool IsOutputProtectionError(int errorCode) => errorCode is (>= firstOutputProtectionError and <= lastOutputProtectionError) or outputPolicyNotSupported or hardwareOutputProtectionNotSupported;

	static bool IsRestrictionOfALicense(int errorCode) => errorCode is resolutionNotAllowed or licenseInvalid || IsOutputProtectionError(errorCode);

	/// <summary>The text for the app: why the license server refused the license, when that failed the media, or else what the error code means.</summary>
	internal static string GetErrorMessage(int errorCode, string? licenseError) => (errorCode, licenseError) switch
	{
		(hardwareDrmMissing, string error) => $"{error.TrimEnd('.')}. If the license requires hardware DRM (SL3000): this PC does not support it.",
		(licenseRejected or licenseServerNotReached or nativePlayerMissing, string error) => error,
		// The server can have refused the license for a better quality long before, which does not fail the media
		_ => GetErrorMessage(errorCode),
	};

	/// <summary>The text for the app, with the error code, which says exactly what Windows reported.</summary>
	internal static string GetErrorMessage(int errorCode) => $"{DescribeError(errorCode)} (0x{unchecked((uint)errorCode):X8})";

	static string DescribeError(int errorCode) => errorCode switch
	{
		mediaDownloadFailed => "A part of the media could not be downloaded.",
		licenseServerNotReached => "The PlayReady license server could not be reached.",
		mediaFormatNotSupported => "The PlayReady player for Windows cannot play this media. It plays H.264 and HEVC video and AAC audio that are encrypted with cenc or cbcs.",
		mediaFormatInvalid => "Windows does not accept the format of the media. HEVC video with 10 bits per color is known to fail with hardware DRM (SL3000) on some PCs.",
		decoderMissing => "Windows has no decoder for the media. HEVC video needs the HEVC Video Extensions from the Microsoft Store.",
		licenseRejected => "Windows did not accept the PlayReady license of the media.",
		licenseMissing => "The license server gave no PlayReady license for one of the keys of the media.",
		licenseExpired or licenseExpiredDuringPlayback => "The PlayReady license of the media has expired.",
		licenseInvalid => "The PlayReady license of the media is not valid, or it requires a protection that Windows does not support, such as HDCP type 1.",
		resolutionNotAllowed => "The PlayReady license of the media does not allow a video of this size, and the media has no smaller one.",
		hardwareDrmMissing => "The PlayReady license of the media requires hardware DRM (SL3000), which this PC does not support.",
		securityLevelTooLow => "The PlayReady license of the media requires a higher security level than Windows has for it. Hardware DRM (SL3000) protects only the video: the audio needs a key of its own, whose license allows software DRM (SL2000).",
		GraphicsDeviceRecovery.HardwareDrmReset or GraphicsDeviceRecovery.HardwareDrmResetByAmdDriver => "Windows reset the hardware DRM of the graphics device, for example because the PC slept or a display was connected. Open the media again.",
		_ when GraphicsDeviceRecovery.IsDeviceLost(errorCode) => "Windows lost the graphics device that plays the media, for example because its driver failed or was updated. Open the media again.",
		hardwareDrmStalled => "Windows accepted the PlayReady license for hardware DRM (SL3000), but does not play the media. This is known to happen on some PCs when the audio is encrypted with cenc.",
		_ when IsOutputProtectionError(errorCode) => "The PlayReady license of the media does not allow it to play on this display, because Windows cannot protect the video on its way there. The display may not support HDCP, or it may be the display of a virtual machine or a remote session.",
		_ => "The native PlayReady component failed. It writes its diagnostics to the debugger output.",
	};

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
		if ((PlayReadyNativeState)snapshot.State is PlayReadyNativeState.Error && IsRestrictionOfALicense(snapshot.ErrorHr) && videoQuality.TryGoBackToTheLowest())
		{
			Reopen();
			return;
		}

		if ((PlayReadyNativeState)snapshot.State is PlayReadyNativeState.Error && graphicsDeviceRecovery.TryBeginAttempt(snapshot.ErrorHr, Environment.TickCount64))
		{
			Reopen();
			return;
		}

		videoQuality.Update(nativePlayer);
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
		view.ShowCaption(captionTrackReader?.GetText(position) ?? string.Empty);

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

		if (state is PlayReadyNativeState.Ended && isLooping)
		{
			// Until the native player applies this seek, its snapshots still read as ended, and the check above leaves them out
			Seek(TimeSpan.Zero);
			nativePlayer.Play();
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

			case PlayReadyNativeState.Buffering:
				transportControls.UpdateIsPlaying(true);
				host.ReportStateChanged(MediaElementState.Buffering);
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
				host.ReportMediaFailed(GetErrorMessage(snapshot.ErrorHr, nativePlayer.LastLicenseError));
				break;
		}
	}
}
