using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using WinMenuFlyout = Microsoft.UI.Xaml.Controls.MenuFlyout;
using WinMenuFlyoutItem = Microsoft.UI.Xaml.Controls.MenuFlyoutItem;
using WinSlider = Microsoft.UI.Xaml.Controls.Slider;
using WinVisualStateManager = Microsoft.UI.Xaml.VisualStateManager;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// Transport controls overlay for DRM-protected playback rendered outside the
/// standard <see cref="Windows.Media.Playback.MediaPlayer"/> pipeline (e.g. native PlayReady).
/// Subclasses <see cref="MediaTransportControls"/> and reuses the
/// <c>customTransportcontrols</c> style/template from
/// <c>ResourceDictionary.windows.xaml</c> so the controls look identical
/// to the standard MediaPlayerElement transport bar.
/// Button clicks and slider changes raise events consumed by the backend
/// driving DRM playback instead of a native <see cref="Windows.Media.Playback.MediaPlayer"/>.
/// </summary>
sealed partial class DrmTransportOverlay : MediaTransportControls
{
	readonly DispatcherTimer autoHideTimer;
	readonly string enterFullScreenText;
	readonly string exitFullScreenText;
	bool isViewShownFullScreen;

	AppBarButton? playPauseButton;
	SymbolIcon? playPauseSymbol;
	WinSlider? progressSlider;
	TextBlock? timeElapsedElement;
	TextBlock? timeRemainingElement;
	AppBarButton? volumeMuteButton;
	SymbolIcon? volumeMuteSymbol;
	AppBarButton? audioMuteButton;
	SymbolIcon? audioMuteSymbol;
	WinSlider? volumeSlider;
	AppBarButton? fullWindowButton;
	AppBarButton? stopButton;
	AppBarButton? zoomButton;
	AppBarButton? skipBackwardButton;
	AppBarButton? skipForwardButton;
	AppBarButton? ccSelectionButton;
	AppBarButton? audioTracksSelectionButton;

	bool isSeeking;
	bool isPlaying;
	bool isMuted;
	bool isUpdatingVolume;
	double currentVolume = 1.0;
	TimeSpan duration;

	JsonArray? captionTrackList;
	JsonArray? audioTrackList;
	int selectedCaptionIndex = -1;
	int selectedAudioIndex = -1;

	/// <summary>Raised when the user requests playback to start.</summary>
	public event EventHandler? PlayRequested;

	/// <summary>Raised when the user requests playback to pause.</summary>
	public event EventHandler? PauseRequested;

	/// <summary>Raised when the user seeks to a new position. The value is the target time in seconds.</summary>
	public event EventHandler<double>? SeekRequested;

	/// <summary>Raised when the user changes the volume. The value is 0.0–1.0.</summary>
	public event EventHandler<double>? VolumeChanged;

	/// <summary>Raised when the user toggles mute.</summary>
	public event EventHandler<bool>? MuteChanged;

	/// <summary>Raised when the user requests fullscreen toggle.</summary>
	public event EventHandler? FullScreenRequested;

	/// <summary>Raised when the user requests playback to stop.</summary>
	public event EventHandler? StopRequested;

	/// <summary>Raised when the user requests an aspect ratio / zoom toggle.</summary>
	public event EventHandler? ZoomRequested;

	/// <summary>Raised when the user requests skipping backward. The value is the number of seconds to skip.</summary>
	public event EventHandler<double>? SkipBackwardRequested;

	/// <summary>Raised when the user requests skipping forward. The value is the number of seconds to skip.</summary>
	public event EventHandler<double>? SkipForwardRequested;

	/// <summary>Raised when the user selects a closed-caption (text) track. The value is the track index, or -1 to disable captions.</summary>
	public event EventHandler<int>? CaptionTrackSelected;

	/// <summary>Raised when the user selects an audio track. The value is the track index.</summary>
	public event EventHandler<int>? AudioTrackSelected;

	/// <summary>
	/// Initializes a new instance of the <see cref="DrmTransportOverlay"/> class. The player gives it the style of the
	/// MediaElement's transport controls (IProtectedMediaPlayerHost.TransportControlsStyle).
	/// </summary>
	/// <param name="enterFullScreenText">The name and tooltip of the full-screen button while the view is in the page.</param>
	/// <param name="exitFullScreenText">The name and tooltip of the full-screen button while the view is shown full screen.</param>
	public DrmTransportOverlay(string enterFullScreenText, string exitFullScreenText)
	{
		this.enterFullScreenText = enterFullScreenText;
		this.exitFullScreenText = exitFullScreenText;

		IsVolumeButtonVisible = true;
		IsSeekBarVisible = true;
		IsZoomButtonVisible = true;	
		IsStopButtonVisible = false;
		IsStopEnabled = false;
		IsSkipBackwardButtonVisible = true;
		IsSkipForwardButtonVisible = true;
		IsRepeatButtonVisible = false;
		IsNextTrackButtonVisible = false;
		IsPreviousTrackButtonVisible = false;
		IsFastForwardButtonVisible = false;
		IsFastRewindButtonVisible = false;
		IsPlaybackRateButtonVisible = false;
		IsCompact = false;

		autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
		autoHideTimer.Tick += (s, e) =>
		{
			if (isPlaying && !isSeeking)
			{
				SetControlPanelVisible(false);
			}
		};

		PointerMoved += (s, e) =>
		{
			SetControlPanelVisible(true);
			ResetAutoHide();
		};

		PointerPressed += (s, e) =>
		{
			SetControlPanelVisible(true);
			ResetAutoHide();
		};
	}

	/// <summary>Fades the button and slider bar in or out.</summary>
	void SetControlPanelVisible(bool isVisible)
	{
		WinVisualStateManager.GoToState(this, isVisible ? "ControlPanelFadeIn" : "ControlPanelFadeOut", true);
	}

	/// <inheritdoc/>
	protected override void OnApplyTemplate()
	{
		base.OnApplyTemplate();

		UnhookTemplateParts();

		playPauseButton = GetTemplateChild("PlayPauseButton") as AppBarButton;
		playPauseSymbol = GetTemplateChild("PlayPauseSymbol") as SymbolIcon;
		progressSlider = GetTemplateChild("ProgressSlider") as WinSlider;
		timeElapsedElement = GetTemplateChild("TimeElapsedElement") as TextBlock;
		timeRemainingElement = GetTemplateChild("TimeRemainingElement") as TextBlock;
		volumeMuteButton = GetTemplateChild("VolumeMuteButton") as AppBarButton;
		volumeMuteSymbol = GetTemplateChild("VolumeMuteSymbol") as SymbolIcon;
		audioMuteButton = GetTemplateChild("AudioMuteButton") as AppBarButton;
		audioMuteSymbol = GetTemplateChild("AudioMuteSymbol") as SymbolIcon;
		volumeSlider = GetTemplateChild("VolumeSlider") as WinSlider;
		fullWindowButton = GetTemplateChild("FullWindowButton") as AppBarButton;
		stopButton = GetTemplateChild("StopButton") as AppBarButton;
		zoomButton = GetTemplateChild("ZoomButton") as AppBarButton;
		skipBackwardButton = GetTemplateChild("SkipBackwardButton") as AppBarButton;
		skipForwardButton = GetTemplateChild("SkipForwardButton") as AppBarButton;
		ccSelectionButton = GetTemplateChild("CCSelectionButton") as AppBarButton;
		audioTracksSelectionButton = GetTemplateChild("AudioTracksSelectionButton") as AppBarButton;

		playPauseButton?.Click += OnPlayPauseClick;

		if (progressSlider is not null)
		{
			progressSlider.AddHandler(PointerPressedEvent, new PointerEventHandler((s, e) => isSeeking = true), true);
			progressSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnProgressSliderPointerReleased), true);
			progressSlider.ValueChanged += OnProgressSliderValueChanged;
		}

		volumeMuteButton?.Click += OnMuteToggleClick;
		audioMuteButton?.Click += OnMuteToggleClick;
		volumeSlider?.ValueChanged += OnVolumeSliderChanged;
		fullWindowButton?.Click += OnFullWindowClick;
		ApplyFullScreenButtonState();
		stopButton?.Click += OnStopClick;
		zoomButton?.Click += OnZoomClick;
		skipBackwardButton?.Click += OnSkipBackwardClick;
		skipForwardButton?.Click += OnSkipForwardClick;
		ccSelectionButton?.Click += OnCcSelectionClick;
		audioTracksSelectionButton?.Click += OnAudioTracksSelectionClick;

		stopButton?.IsEnabled = true;
		zoomButton?.IsEnabled = true;
		skipBackwardButton?.IsEnabled = true;
		skipForwardButton?.IsEnabled = true;
		fullWindowButton?.IsEnabled = true;
		playPauseButton?.IsEnabled = true;
		volumeMuteButton?.IsEnabled = true;
		progressSlider?.IsEnabled = true;

		UpdatePlayPauseVisual();

		// The player sets the volume as soon as it is created, usually before the template is applied
		UpdateVolume(currentVolume);
	}

	/// <summary>Updates the current playback position displayed in the overlay.</summary>
	public void UpdatePosition(TimeSpan pos)
	{
		timeElapsedElement?.Text = FormatTime(pos);

		if (!isSeeking && progressSlider is not null && duration.TotalSeconds > 0)
		{
			progressSlider.Value = pos.TotalSeconds / duration.TotalSeconds * 100;
		}
	}

	/// <summary>Updates the total duration displayed in the overlay.</summary>
	public void UpdateDuration(TimeSpan dur)
	{
		duration = dur;
		timeRemainingElement?.Text = FormatTime(dur);
	}

	/// <summary>Updates the play/pause button state and control panel visibility.</summary>
	public void UpdateIsPlaying(bool isPlaying)
	{
		this.isPlaying = isPlaying;
		UpdatePlayPauseVisual();

		if (isPlaying)
		{
			ResetAutoHide();
		}
		else
		{
			SetControlPanelVisible(true);
			autoHideTimer.Stop();
		}
	}

	/// <summary>Updates the volume slider position.</summary>
	public void UpdateVolume(double volume)
	{
		currentVolume = volume;

		// The slider raises ValueChanged for this too: it reports only what the user changes
		isUpdatingVolume = true;
		try
		{
			volumeSlider?.Value = volume * 100;
		}
		finally
		{
			isUpdatingVolume = false;
		}

		UpdateVolumeVisual();
	}

	/// <summary>Updates the mute state icon.</summary>
	public void UpdateIsMuted(bool isMuted)
	{
		this.isMuted = isMuted;
		UpdateVolumeVisual();
	}

	/// <summary>
	/// Updates the available closed-caption and audio tracks surfaced by the
	/// DRM backend. Each track is a JSON object with <c>index</c> and
	/// <c>label</c> properties. When tracks are present the corresponding
	/// selection button is shown via the template's availability visual states.
	/// </summary>
	public void UpdateTracks(JsonArray? captionTracks, JsonArray? audioTracks)
	{
		captionTrackList = captionTracks;
		audioTrackList = audioTracks;

		WinVisualStateManager.GoToState(this, captionTrackList is { Count: > 0 } ? "CCSelectionAvailable" : "CCSelectionUnavailable", true);
		WinVisualStateManager.GoToState(this, audioTrackList is { Count: > 0 } ? "AudioSelectionAvailable" : "AudioSelectionUnavailable", true);
	}

	void OnPlayPauseClick(object sender, RoutedEventArgs e)
	{
		if (isPlaying)
		{
			PauseRequested?.Invoke(this, EventArgs.Empty);
		}
		else
		{
			PlayRequested?.Invoke(this, EventArgs.Empty);
		}

		ResetAutoHide();
	}

	void OnProgressSliderValueChanged(object sender, RangeBaseValueChangedEventArgs e)
	{
		if (isSeeking && duration.TotalSeconds > 0 && timeElapsedElement is not null)
		{
			var targetSeconds = e.NewValue / 100 * duration.TotalSeconds;
			timeElapsedElement.Text = FormatTime(TimeSpan.FromSeconds(targetSeconds));
		}
	}

	void OnProgressSliderPointerReleased(object sender, PointerRoutedEventArgs e)
	{
		if (isSeeking)
		{
			isSeeking = false;
			if (progressSlider is not null && duration.TotalSeconds > 0)
			{
				var targetSeconds = progressSlider.Value / 100 * duration.TotalSeconds;
				SeekRequested?.Invoke(this, targetSeconds);
			}
		}

		ResetAutoHide();
	}

	void OnMuteToggleClick(object sender, RoutedEventArgs e)
	{
		isMuted = !isMuted;
		UpdateVolumeVisual();
		MuteChanged?.Invoke(this, isMuted);
		ResetAutoHide();
	}

	void OnVolumeSliderChanged(object sender, RangeBaseValueChangedEventArgs e)
	{
		currentVolume = e.NewValue / 100;
		UpdateVolumeVisual();

		if (isUpdatingVolume)
		{
			return;
		}

		VolumeChanged?.Invoke(this, currentVolume);
		ResetAutoHide();
	}

	void OnFullWindowClick(object sender, RoutedEventArgs e)
	{
		FullScreenRequested?.Invoke(this, EventArgs.Empty);
	}

	void OnStopClick(object sender, RoutedEventArgs e)
	{
		StopRequested?.Invoke(this, EventArgs.Empty);
		ResetAutoHide();
	}

	void OnZoomClick(object sender, RoutedEventArgs e)
	{
		ZoomRequested?.Invoke(this, EventArgs.Empty);
		ResetAutoHide();
	}

	void OnSkipBackwardClick(object sender, RoutedEventArgs e)
	{
		SkipBackwardRequested?.Invoke(this, 10.0);
		ResetAutoHide();
	}

	void OnSkipForwardClick(object sender, RoutedEventArgs e)
	{
		SkipForwardRequested?.Invoke(this, 30.0);
		ResetAutoHide();
	}

	void OnCcSelectionClick(object sender, RoutedEventArgs e)
	{
		ShowTrackFlyout(ccSelectionButton, captionTrackList, selectedCaptionIndex, OnCaptionTrackMenuItemClick, includeOffOption: true);
		ResetAutoHide();
	}

	void OnAudioTracksSelectionClick(object sender, RoutedEventArgs e)
	{
		ShowTrackFlyout(audioTracksSelectionButton, audioTrackList, selectedAudioIndex, OnAudioTrackMenuItemClick, includeOffOption: false);
		ResetAutoHide();
	}

	void OnCaptionTrackMenuItemClick(object sender, RoutedEventArgs e)
	{
		if (sender is WinMenuFlyoutItem { Tag: int index })
		{
			selectedCaptionIndex = index;
			CaptionTrackSelected?.Invoke(this, index);
		}

		ResetAutoHide();
	}

	void OnAudioTrackMenuItemClick(object sender, RoutedEventArgs e)
	{
		if (sender is WinMenuFlyoutItem { Tag: int index })
		{
			selectedAudioIndex = index;
			AudioTrackSelected?.Invoke(this, index);
		}

		ResetAutoHide();
	}

	void UpdatePlayPauseVisual()
	{
		playPauseSymbol?.Symbol = isPlaying ? Symbol.Pause : Symbol.Play;

		WinVisualStateManager.GoToState(this, isPlaying ? "PauseState" : "PlayState", true);
	}

	void UpdateVolumeVisual()
	{
		var isSilent = isMuted || currentVolume == 0;

		audioMuteSymbol?.Symbol = isSilent ? Symbol.Mute : Symbol.Volume;

		volumeMuteSymbol?.Symbol = isSilent ? Symbol.Mute : Symbol.Volume;

		WinVisualStateManager.GoToState(this, isSilent ? "MuteState" : "VolumeState", true);
	}

	void UnhookTemplateParts()
	{
		playPauseButton?.Click -= OnPlayPauseClick;

		progressSlider?.ValueChanged -= OnProgressSliderValueChanged;

		volumeMuteButton?.Click -= OnMuteToggleClick;

		audioMuteButton?.Click -= OnMuteToggleClick;

		volumeSlider?.ValueChanged -= OnVolumeSliderChanged;

		fullWindowButton?.Click -= OnFullWindowClick;

		stopButton?.Click -= OnStopClick;

		zoomButton?.Click -= OnZoomClick;

		skipBackwardButton?.Click -= OnSkipBackwardClick;

		skipForwardButton?.Click -= OnSkipForwardClick;

		ccSelectionButton?.Click -= OnCcSelectionClick;

		audioTracksSelectionButton?.Click -= OnAudioTracksSelectionClick;
	}

	/// <summary>Shows the full-screen button's icon, name and tooltip for where the view is: the button leaves full screen while the view is shown full screen.</summary>
	public void UpdateFullScreenButton(bool isShownFullScreen)
	{
		isViewShownFullScreen = isShownFullScreen;
		ApplyFullScreenButtonState();
	}

	// The template can load after the state was set. WinUI names the other buttons of the template, but not this one: the code that did is
	// compiled out (DISABLE_FULL_WINDOW), so Narrator would read a button without a name.
	void ApplyFullScreenButtonState()
	{
		if (fullWindowButton is null)
		{
			return;
		}

		fullWindowButton.Icon = isViewShownFullScreen
			? new SymbolIcon(Symbol.BackToWindow)
			: new FontIcon { Glyph = "" };

		var text = isViewShownFullScreen ? exitFullScreenText : enterFullScreenText;
		Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(fullWindowButton, text);
		ToolTipService.SetToolTip(fullWindowButton, text);
	}

	/// <summary>Stops hiding the controls after a pause in the pointer's moves, for good: the player is being disposed.</summary>
	public void StopAutoHide() => autoHideTimer.Stop();

	void ResetAutoHide()
	{
		autoHideTimer.Stop();
		if (isPlaying)
		{
			autoHideTimer.Start();
		}
	}

	void ShowTrackFlyout(AppBarButton? button, JsonArray? tracks, int selectedIndex, RoutedEventHandler itemClick, bool includeOffOption)
	{
		if (button is null || tracks is null || tracks.Count == 0)
		{
			return;
		}

		var flyout = new WinMenuFlyout();

		if (includeOffOption)
		{
			var offItem = new WinMenuFlyoutItem
			{
				Text = "Off",
				Tag = -1,
			};
			offItem.Click += itemClick;
			flyout.Items.Add(offItem);
		}

		foreach (var node in tracks)
		{
			if (node is not JsonObject track)
			{
				continue;
			}

			var index = track["index"]?.GetValue<int>() ?? -1;
			var label = track["label"]?.GetValue<string>() ?? $"Track {index}";

			var item = new WinMenuFlyoutItem
			{
				Text = label,
				Tag = index,
			};
			item.Click += itemClick;

			if (index == selectedIndex)
			{
				item.Icon = new SymbolIcon(Symbol.Accept);
			}

			flyout.Items.Add(item);
		}

		flyout.ShowAt(button);
	}

	static string FormatTime(TimeSpan time)
	{
		if (time.TotalHours >= 1)
		{
			return $"{(int)time.TotalHours}:{time.Minutes:D2}:{time.Seconds:D2}";
		}

		return $"{time.Minutes:D2}:{time.Seconds:D2}";
	}
}