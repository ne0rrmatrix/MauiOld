using Microsoft.UI;
using Microsoft.UI.Content;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Media.ClosedCaptioning;
using Border = Microsoft.UI.Xaml.Controls.Border;
using Grid = Microsoft.UI.Xaml.Controls.Grid;
using HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment;
using SolidColorBrush = Microsoft.UI.Xaml.Media.SolidColorBrush;
using Stretch = Microsoft.UI.Xaml.Media.Stretch;
using TextAlignment = Microsoft.UI.Xaml.TextAlignment;
using VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment;
using Visibility = Microsoft.UI.Xaml.Visibility;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// Plays PlayReady-protected DASH media in a WinUI 3 app, where <see cref="MediaPlayerElement"/> cannot: the video, with the captions and the
/// transport controls over it. Use it on the UI thread, and dispose of it when it is no longer needed.
/// </summary>
/// <remarks>
/// It needs Windows 10 version 2004 (10.0.19041) or later. Media without encryption plays too. The video is a <see cref="SwapChainPanel"/> that
/// shows the swap chain of the native media engine. The panel is part of the XAML tree, so XAML draws over it, clips it and moves it with the page.
/// </remarks>
sealed partial class PlayReadyPlayerElement : Grid, IDisposable
{
	readonly Viewbox videoBox;
	readonly SwapChainPanel videoPanel;
	readonly Border captionBox;
	readonly TextBlock captionText;
	ulong swapChainHandle;

	PlayReadyPlayback? playback;
	CancellationTokenSource? openCancellation;
	bool isDisposed;

	/// <summary>
	/// Initializes a new instance of the <see cref="PlayReadyPlayerElement"/> class.
	/// </summary>
	public PlayReadyPlayerElement()
	{
		// The panel shows the swap chain at one swap chain pixel per DIP, so it gets the video's natural size (SetVideoSize)
		// and the Viewbox scales it to the view, like the Stretch of MediaPlayerElement
		videoPanel = new SwapChainPanel();
		videoBox = new Viewbox
		{
			Child = videoPanel,
			Stretch = Stretch.Uniform,
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Center,
			Visibility = Visibility.Collapsed,
		};

		captionText = new TextBlock
		{
			TextAlignment = TextAlignment.Center,
			TextWrapping = TextWrapping.Wrap,
		};
		captionBox = new Border
		{
			Child = captionText,
			Padding = new(8, 2, 8, 4),
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Bottom,
			IsHitTestVisible = false,
			Visibility = Visibility.Collapsed,
		};

		Background = new SolidColorBrush(Microsoft.UI.Colors.Black);
		Children.Add(videoBox);
		Children.Add(captionBox);
		Children.Add(Overlay);

		SizeChanged += OnSizeChanged;
		Loaded += (_, _) => SetVideoWindow();
		HandleTheTransportControls();
	}

	/// <summary>Occurs when <see cref="State"/> changes.</summary>
	public event EventHandler? StateChanged;

	/// <summary>Occurs when the first picture of the media is there, and its size and duration are known.</summary>
	public event EventHandler? MediaOpened;

	/// <summary>Occurs when the media reaches its end, unless <see cref="IsLooping"/> is set.</summary>
	public event EventHandler? MediaEnded;

	/// <summary>Occurs when the media fails while it opens or plays. The value says why.</summary>
	public event EventHandler<string>? MediaFailed;

	/// <summary>Occurs about ten times a second while media is open.</summary>
	public event EventHandler? PositionChanged;

	/// <summary>Occurs when the user changes <see cref="Volume"/> with the transport controls.</summary>
	public event EventHandler? VolumeChangedByUser;

	/// <summary>Occurs when the user changes <see cref="IsMuted"/> with the transport controls.</summary>
	public event EventHandler? IsMutedChangedByUser;

	/// <summary>Occurs when the user selects the full-screen button. The app shows the element full screen, or back in its place, and sets <see cref="Presentation"/>.</summary>
	public event EventHandler? FullScreenRequested;

	/// <summary>Occurs when the user selects the picture-in-picture button. The app shows the element in a compact window, or back in its place, and sets <see cref="Presentation"/>.</summary>
	public event EventHandler? PictureInPictureRequested;

	/// <summary>Gets the transport controls. Set their style to change how they look, and their visibility to hide them.</summary>
	public MediaTransportControls TransportControls => Overlay;

	/// <summary>Gets what the media does.</summary>
	public PlayReadyPlaybackState State { get; private set; }

	/// <summary>Gets the playback position. In a broadcast, it counts from the oldest point that the server offered when the media was opened.</summary>
	public TimeSpan Position { get; private set; }

	/// <summary>Gets the duration of the media, <see cref="TimeSpan.Zero"/> while it is not known and for a broadcast.</summary>
	public TimeSpan Duration { get; private set; }

	/// <summary>Gets the width of the best quality of the video in pixels, 0 while it is not known.</summary>
	public int VideoWidth { get; private set; }

	/// <summary>Gets the height of the best quality of the video in pixels, 0 while it is not known.</summary>
	public int VideoHeight { get; private set; }

	/// <summary>Gets or sets the volume, from 0 to 1.</summary>
	public double Volume
	{
		get;
		set
		{
			field = value;
			Overlay.UpdateVolume(value);
			playback?.SetVolume(value);
		}
	} = 1;

	/// <summary>Gets or sets whether the sound is off. <see cref="Volume"/> keeps its value.</summary>
	public bool IsMuted
	{
		get;
		set
		{
			field = value;
			Overlay.UpdateIsMuted(value);
			playback?.SetIsMuted(value);
		}
	}

	/// <summary>Gets or sets the playback speed, 1 for normal speed. Windows plays protected media at speeds from 0.25 to 3.</summary>
	public double Speed
	{
		get;
		set
		{
			field = value;
			playback?.SetSpeed(value);
		}
	} = 1;

	/// <summary>Gets or sets whether the media plays again from its start when it reaches its end.</summary>
	public bool IsLooping
	{
		get;
		set
		{
			field = value;
			playback?.IsLooping = value;
		}
	}

	/// <summary>Gets or sets how the video is scaled to the element. The zoom button of the transport controls changes it too.</summary>
	public Stretch Stretch
	{
		get => videoBox.Stretch;
		set => videoBox.Stretch = value;
	}

	/// <summary>
	/// Gets or sets where the app shows the element: <see cref="AppWindowPresenterKind.FullScreen"/>, <see cref="AppWindowPresenterKind.CompactOverlay"/> for
	/// picture-in-picture, or any other value for its place in the page. The full-screen and picture-in-picture buttons then offer to leave it.
	/// </summary>
	public AppWindowPresenterKind Presentation
	{
		get;
		set
		{
			field = value;
			Overlay.UpdatePresentation(value);
		}
	}

	/// <summary>Gets or sets whether the transport controls have a picture-in-picture button.</summary>
	public bool IsPictureInPictureButtonShown
	{
		get;
		set
		{
			field = value;
			Overlay.UpdateIsPictureInPictureButtonShown(value);
		}
	}

	internal DrmTransportOverlay Overlay { get; } = new()
	{
		HorizontalAlignment = HorizontalAlignment.Stretch,
		VerticalAlignment = VerticalAlignment.Stretch,
	};

	/// <summary>
	/// Opens <paramref name="source"/> in place of the media that is open. It completes when the manifest is read; the media then plays, unless
	/// <see cref="Pause"/> is called right after it. A failure after that, for example of the license, raises <see cref="MediaFailed"/>.
	/// </summary>
	/// <param name="source">The media to play.</param>
	/// <param name="token">Cancels the opening.</param>
	/// <returns>A task that completes when the manifest is read.</returns>
	/// <exception cref="OperationCanceledException"><paramref name="token"/> was cancelled, or the element opened other media, was closed or was disposed meanwhile.</exception>
	/// <exception cref="PlatformNotSupportedException">Windows is older than Windows 10 version 2004.</exception>
	/// <exception cref="NotSupportedException">The player cannot play this kind of media.</exception>
	/// <exception cref="InvalidOperationException">The manifest could not be read, or the native component could not be loaded.</exception>
	public async Task OpenAsync(PlayReadyMediaSource source, CancellationToken token = default)
	{
		ArgumentNullException.ThrowIfNull(source);
		ObjectDisposedException.ThrowIf(isDisposed, this);

		// Its Media Foundation CDM (IMFContentDecryptionModuleFactory) came with Windows 10 version 2004
		if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
		{
			throw new PlatformNotSupportedException("PlayReady playback needs Windows 10 version 2004 (10.0.19041) or later.");
		}

		if (!PlayReadyNativePlayer.IsAvailable)
		{
			throw new InvalidOperationException("PlayReady is unavailable: its native component (CommunityToolkit.Maui.MediaElement.PlayReady.Native.dll) could not be loaded.");
		}

		Close();

		using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
		openCancellation = cancellation;
		var mediaRequestHeaders = new MediaRequestHeaders(source.ManifestUrl, source.MediaRequestHeaders);
		DashManifest manifest;
		BroadcastFollower? broadcast = null;
		try
		{
			// Resumes on the UI thread: the playback uses XAML objects
			(manifest, broadcast) = await LoadManifestAsync(source, mediaRequestHeaders, cancellation.Token);
			cancellation.Token.ThrowIfCancellationRequested();
		}
		catch
		{
			broadcast?.Dispose();
			throw;
		}
		finally
		{
			if (openCancellation == cancellation)
			{
				openCancellation = null;
			}
		}

		var request = new PlayReadyOpenRequest
		{
			VideoTracks = manifest.VideoTracks,
			Duration = manifest.Duration,
			IsLive = broadcast is not null,
			StartPosition = broadcast?.LivePosition ?? TimeSpan.Zero,
			LicenseServerUrl = source.LicenseServerUrl,
			LicenseRequestHeaders = source.LicenseRequestHeaders.ToDictionary(),
			SegmentRequestHeaders = mediaRequestHeaders.GetHeadersFor(manifest.Url),
		};
		playback = new PlayReadyPlayback(request, manifest.AudioTracks, manifest.CaptionTracks, broadcast, this, Overlay) { IsLooping = IsLooping };
		playback.SetVolume(Volume);
		playback.SetIsMuted(IsMuted);
		playback.SetSpeed(Speed);
		SetVideoWindow();
		playback.Start();
	}

	/// <summary>Plays the media, from its start when it is at its end.</summary>
	public void Play() => playback?.Play();

	/// <summary>Pauses the media.</summary>
	public void Pause() => playback?.Pause();

	/// <summary>Pauses the media and moves to its start.</summary>
	public void Stop() => playback?.Stop();

	/// <summary>Moves to <paramref name="position"/>.</summary>
	/// <param name="position">
	/// The position to move to. One outside the media moves to its start or end, and in a broadcast to the oldest point that the server still offers or
	/// to live.
	/// </param>
	public void Seek(TimeSpan position) => playback?.Seek(position);

	/// <summary>Closes the media, or cancels its opening. The element can open other media afterwards.</summary>
	public void Close()
	{
		openCancellation?.Cancel();
		if (playback is null)
		{
			return;
		}

		playback.Dispose();
		playback = null;

		ForgetSwapChain();
		videoBox.Visibility = Visibility.Collapsed;
		ShowCaption(string.Empty);
		Overlay.UpdateBroadcastRange(null);
		Overlay.UpdateDuration(TimeSpan.Zero);
		Overlay.UpdatePosition(TimeSpan.Zero);
		Overlay.UpdateIsPlaying(false);
		Overlay.SetTracks([], []);
		(Position, Duration, VideoWidth, VideoHeight) = (TimeSpan.Zero, TimeSpan.Zero, 0, 0);
		ReportStateChanged(PlayReadyPlaybackState.None);
	}

	/// <summary>Closes the media for good.</summary>
	public void Dispose()
	{
		if (isDisposed)
		{
			return;
		}

		isDisposed = true;
		openCancellation?.Cancel();
		playback?.Dispose();
		playback = null;
		// A running DispatcherTimer is rooted: the overlay's would keep the overlay and this element alive
		Overlay.StopAutoHide();
	}

	internal void ReportStateChanged(PlayReadyPlaybackState state)
	{
		State = state;
		StateChanged?.Invoke(this, EventArgs.Empty);
	}

	internal void ReportMediaOpened(int width, int height, TimeSpan duration)
	{
		(VideoWidth, VideoHeight, Duration) = (width, height, duration);
		MediaOpened?.Invoke(this, EventArgs.Empty);
	}

	internal void ReportPosition(TimeSpan position, TimeSpan duration)
	{
		(Position, Duration) = (position, duration);
		PositionChanged?.Invoke(this, EventArgs.Empty);
	}

	internal void ReportMediaEnded() => MediaEnded?.Invoke(this, EventArgs.Empty);

	internal void ReportMediaFailed(string message)
	{
		ReportStateChanged(PlayReadyPlaybackState.Failed);
		MediaFailed?.Invoke(this, message);
	}

	static async Task<(DashManifest Manifest, BroadcastFollower? Broadcast)> LoadManifestAsync(PlayReadyMediaSource source, MediaRequestHeaders headers, CancellationToken token)
	{
		var httpClient = DownloadClient.Create(TimeSpan.FromSeconds(30));
		LiveDashManifest? liveManifest = null;
		try
		{
			var document = await DashManifestDocument.DownloadAsync(source.ManifestUrl, httpClient, headers, token);
			if (!document.IsLive)
			{
				return (DashManifest.Create(document), null);
			}

			liveManifest = await LiveDashManifest.OpenAsync(document, httpClient, headers, TimeProvider.System, token);
			return (liveManifest.Current, new BroadcastFollower(liveManifest));
		}
		catch (NotSupportedException ex)
		{
			throw new NotSupportedException($"The PlayReady player for Windows cannot play this media. {ex.Message}", ex);
		}
		// HttpClient reports its own timeout as a TaskCanceledException: only the caller's cancellation is not a failure
		catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
		{
			// The host only: the path and the query of the URL can carry the app's tokens
			throw new InvalidOperationException($"The DASH manifest from {source.ManifestUrl.Host} could not be read: {ex.Message}", ex);
		}
		finally
		{
			// A broadcast goes on downloading its manifest
			if (liveManifest is null)
			{
				httpClient.Dispose();
			}
		}
	}

	void HandleTheTransportControls()
	{
		Overlay.PlayRequested += (_, _) => Play();
		Overlay.PauseRequested += (_, _) => Pause();
		Overlay.StopRequested += (_, _) => Stop();
		Overlay.SeekRequested += (_, seconds) => Seek(TimeSpan.FromSeconds(seconds));
		Overlay.LiveRequested += (_, _) => playback?.GoToLive();
		Overlay.SkipBackwardRequested += (_, seconds) => playback?.SeekRelative(-seconds);
		Overlay.SkipForwardRequested += (_, seconds) => playback?.SeekRelative(seconds);
		Overlay.VolumeChanged += (_, volume) =>
		{
			Volume = volume;
			VolumeChangedByUser?.Invoke(this, EventArgs.Empty);
		};
		Overlay.MuteChanged += (_, isMuted) =>
		{
			IsMuted = isMuted;
			IsMutedChangedByUser?.Invoke(this, EventArgs.Empty);
		};
		Overlay.FullScreenRequested += (_, _) => FullScreenRequested?.Invoke(this, EventArgs.Empty);
		Overlay.PictureInPictureRequested += (_, _) => PictureInPictureRequested?.Invoke(this, EventArgs.Empty);
		Overlay.CaptionTrackSelected += (_, index) => playback?.ShowCaptionTrack(index);
		Overlay.AudioTrackSelected += (_, index) => playback?.SwitchAudioTrack(index);
		Overlay.ZoomRequested += (_, _) => ToggleZoom();
	}

	void SetVideoWindow()
	{
		if (TryGetWindowHandle(out var windowHandle))
		{
			playback?.SetVideoWindow(windowHandle);
		}
	}

	/// <summary>
	/// Returns whether the element is in a window, and the handle of that window.
	/// </summary>
	internal bool TryGetWindowHandle(out nint windowHandle)
	{
		windowHandle = XamlRoot?.ContentIslandEnvironment is ContentIslandEnvironment environment && environment.AppWindowId.Value is not 0
			? Win32Interop.GetWindowFromWindowId(environment.AppWindowId)
			: 0;
		return windowHandle is not 0;
	}

	/// <summary>
	/// Shows the swap chain whose composition surface handle is <paramref name="handle"/>; a no-op for the handle already shown.
	/// </summary>
	internal void ShowSwapChain(ulong handle)
	{
		if (handle is 0 || handle == swapChainHandle)
		{
			return;
		}

		SwapChainPanelInterop.SetSwapChainHandle(videoPanel, (nint)handle);
		swapChainHandle = handle;
	}

	/// <summary>
	/// Shows the next swap chain also when its handle has the same value: Windows uses the values of closed handles again.
	/// </summary>
	internal void ForgetSwapChain() => swapChainHandle = 0;

	/// <summary>
	/// Sizes the video to the swap chain, which has the natural size of the video.
	/// </summary>
	internal void SetVideoSize(int width, int height)
	{
		if (width <= 0 || height <= 0)
		{
			return;
		}

		videoPanel.Width = width;
		videoPanel.Height = height;
		videoBox.Visibility = Visibility.Visible;
	}

	/// <summary>
	/// Toggles the video between fitting and filling the view, as the zoom button of MediaPlayerElement's transport controls does.
	/// </summary>
	void ToggleZoom() =>
		videoBox.Stretch = videoBox.Stretch is Stretch.UniformToFill ? Stretch.Uniform : Stretch.UniformToFill;

	/// <summary>The caption that is shown, or empty.</summary>
	internal string CaptionText => captionText.Text;

	/// <summary>
	/// Shows <paramref name="text"/> over the video in the user's caption style (Windows Settings, Accessibility, Captions), or no caption when it is empty.
	/// </summary>
	internal void ShowCaption(string text)
	{
		if (text == captionText.Text)
		{
			return;
		}

		captionText.Text = text;
		captionBox.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
		if (text.Length > 0)
		{
			ApplyCaptionStyle();
		}
	}

	void ApplyCaptionStyle()
	{
		var textColor = ClosedCaptionProperties.FontColor is ClosedCaptionColor.Default ? Microsoft.UI.Colors.White : ClosedCaptionProperties.ComputedFontColor;
		captionText.Foreground = new SolidColorBrush(textColor) { Opacity = GetOpacity(ClosedCaptionProperties.FontOpacity, 1) };

		var backgroundColor = ClosedCaptionProperties.BackgroundColor is ClosedCaptionColor.Default ? Microsoft.UI.Colors.Black : ClosedCaptionProperties.ComputedBackgroundColor;
		captionBox.Background = new SolidColorBrush(backgroundColor) { Opacity = GetOpacity(ClosedCaptionProperties.BackgroundOpacity, 0.75) };

		var fontScale = ClosedCaptionProperties.FontSize switch
		{
			ClosedCaptionSize.FiftyPercent => 0.5,
			ClosedCaptionSize.OneHundredFiftyPercent => 1.5,
			ClosedCaptionSize.TwoHundredPercent => 2,
			_ => 1,
		};
		captionText.FontSize = Math.Max(ActualHeight * 0.05, 14) * fontScale;
		captionBox.Margin = new(ActualWidth * 0.05, 0, ActualWidth * 0.05, ActualHeight * 0.05);
	}

	static double GetOpacity(ClosedCaptionOpacity opacity, double defaultOpacity) => opacity switch
	{
		ClosedCaptionOpacity.OneHundredPercent => 1,
		ClosedCaptionOpacity.SeventyFivePercent => 0.75,
		ClosedCaptionOpacity.TwentyFivePercent => 0.25,
		ClosedCaptionOpacity.ZeroPercent => 0,
		_ => defaultOpacity,
	};

	void OnSizeChanged(object sender, SizeChangedEventArgs e)
	{
		// AspectFill makes the Viewbox larger than the view: the view clips it
		Clip = new RectangleGeometry { Rect = new(0, 0, e.NewSize.Width, e.NewSize.Height) };
		ApplyCaptionStyle();
	}
}
