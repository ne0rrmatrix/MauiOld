using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using WinMenuFlyout = Microsoft.UI.Xaml.Controls.MenuFlyout;
using WinSlider = Microsoft.UI.Xaml.Controls.Slider;
using Thickness = Microsoft.UI.Xaml.Thickness;
using Visibility = Microsoft.UI.Xaml.Visibility;
using WinVisualStateManager = Microsoft.UI.Xaml.VisualStateManager;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// Transport controls overlay for DRM-protected playback rendered outside the
/// standard <see cref="Windows.Media.Playback.MediaPlayer"/> pipeline (e.g. native PlayReady).
/// Subclasses <see cref="MediaTransportControls"/>, so it takes any style of the controls of a MediaPlayerElement and looks the same.
/// Button clicks and slider changes raise events consumed by the backend
/// driving DRM playback instead of a native <see cref="Windows.Media.Playback.MediaPlayer"/>.
/// </summary>
sealed partial class DrmTransportOverlay : MediaTransportControls
{
	// The orders of the commented out buttons in the default template of WinUI
	const int fullWindowDropoutOrder = 17;
	const int pictureInPictureDropoutOrder = 24;

	// The play button has 23, the one that is dropped last
	const int liveDropoutOrder = 22;

	// Opening takes some seconds, and so does a network that is slow for a moment: the viewer still sees the broadcast live then
	static readonly TimeSpan longestLiveDelay = TimeSpan.FromSeconds(15);

	readonly DispatcherTimer autoHideTimer;
	AppWindowPresenterKind presentation = AppWindowPresenterKind.Default;
	bool isPictureInPictureButtonShown;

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
	AppBarButton? pictureInPictureButton;
	AppBarButton? stopButton;
	AppBarButton? liveButton;
	AppBarButton? zoomButton;
	AppBarButton? skipBackwardButton;
	AppBarButton? skipForwardButton;
	AppBarButton? ccSelectionButton;
	AppBarButton? audioTracksSelectionButton;
	CommandBar? commandBar;
	AppBarSeparator? leftSeparator;
	AppBarSeparator? rightSeparator;

	bool isSeeking;
	bool isUpdatingProgress;
	bool hasKeyboardFocus;
	bool isPlaying;
	bool isMuted;
	bool isUpdatingVolume;
	double currentVolume = 1.0;
	TimeSpan duration;
	TimeSpan position;

	// Null for media that is no broadcast
	BroadcastRange? broadcastRange;
	bool isShownLive;

	IReadOnlyList<string> captionTrackLabels = [];
	IReadOnlyList<string> audioTrackLabels = [];
	int? selectedCaptionIndex;
	int selectedAudioIndex;

	/// <summary>Raised when the user requests playback to start.</summary>
	public event EventHandler? PlayRequested;

	/// <summary>Raised when the user requests playback to pause.</summary>
	public event EventHandler? PauseRequested;

	/// <summary>Raised when the user seeks to a new position. The value is the target time in seconds.</summary>
	public event EventHandler<double>? SeekRequested;

	/// <summary>Raised when the user wants to see a broadcast live.</summary>
	public event EventHandler? LiveRequested;

	/// <summary>Raised when the user changes the volume. The value is 0.0–1.0.</summary>
	public event EventHandler<double>? VolumeChanged;

	/// <summary>Raised when the user toggles mute.</summary>
	public event EventHandler<bool>? MuteChanged;

	/// <summary>Raised when the user requests fullscreen toggle.</summary>
	public event EventHandler? FullScreenRequested;

	/// <summary>Raised when the user requests picture-in-picture, or to leave it.</summary>
	public event EventHandler? PictureInPictureRequested;

	/// <summary>Raised when the user requests playback to stop.</summary>
	public event EventHandler? StopRequested;

	/// <summary>Raised when the user requests an aspect ratio / zoom toggle.</summary>
	public event EventHandler? ZoomRequested;

	/// <summary>Raised when the user requests skipping backward. The value is the number of seconds to skip.</summary>
	public event EventHandler<double>? SkipBackwardRequested;

	/// <summary>Raised when the user requests skipping forward. The value is the number of seconds to skip.</summary>
	public event EventHandler<double>? SkipForwardRequested;

	/// <summary>Raised when the user selects a caption track. The value is the track index, or <see langword="null"/> to turn captions off.</summary>
	public event EventHandler<int?>? CaptionTrackSelected;

	/// <summary>Raised when the user selects an audio track. The value is the track index.</summary>
	public event EventHandler<int>? AudioTrackSelected;

	/// <summary>
	/// Initializes a new instance of the <see cref="DrmTransportOverlay"/> class.
	/// </summary>
	public DrmTransportOverlay()
	{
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
			// As WinUI does for other media: the keyboard would move through buttons that nobody sees
			if (isPlaying && !isSeeking && !hasKeyboardFocus)
			{
				SetControlPanelVisible(false);
			}
		};

		PointerMoved += (_, _) => ShowControlPanel();
		PointerPressed += (_, _) => ShowControlPanel();

		// Also the keys that a button or a slider handles
		AddHandler(KeyDownEvent, new KeyEventHandler((_, _) => ShowControlPanel()), true);
		GotFocus += (_, e) =>
		{
			hasKeyboardFocus = e.OriginalSource is Control { FocusState: FocusState.Keyboard };
			if (hasKeyboardFocus)
			{
				ShowControlPanel();
			}
		};
		LostFocus += (_, _) => hasKeyboardFocus = false;

		SizeChanged += (_, _) => LayOutButtons();
	}

	/// <summary>The name and tooltip of the play button while the media does not play.</summary>
	public string PlayText { get; set; } = "Play";

	/// <summary>The name and tooltip of the play button while the media plays.</summary>
	public string PauseText { get; set; } = "Pause";

	/// <summary>The name and tooltip of the mute button while the media is not muted.</summary>
	public string MuteText { get; set; } = "Mute";

	/// <summary>The name and tooltip of the mute button while the media is muted.</summary>
	public string UnmuteText { get; set; } = "Unmute";

	/// <summary>The name and tooltip of the full-screen button while the view is not shown full screen.</summary>
	public string EnterFullScreenText { get; set; } = "Full screen";

	/// <summary>The name and tooltip of the full-screen button while the view is shown full screen.</summary>
	public string ExitFullScreenText { get; set; } = "Exit full screen";

	/// <summary>The name and tooltip of the picture-in-picture button while the view is not in picture-in-picture.</summary>
	public string EnterPictureInPictureText { get; set; } = "Picture-in-picture";

	/// <summary>The name and tooltip of the picture-in-picture button while the view is in picture-in-picture.</summary>
	public string ExitPictureInPictureText { get; set; } = "Exit picture-in-picture";

	// WinUI has no texts for a broadcast in the languages of Windows

	/// <summary>The name and tooltip of the live button while the viewer sees the broadcast live.</summary>
	public string LiveText { get; set; } = "Live";

	/// <summary>The name and tooltip of the live button while the viewer is behind the broadcast.</summary>
	public string GoToLiveText { get; set; } = "Go to live";

	bool IsOnAir => broadcastRange is { IsOnAir: true };

	// What the slider covers
	(TimeSpan Start, TimeSpan End) Range => broadcastRange is BroadcastRange range ? (range.Start, range.End) : (TimeSpan.Zero, duration);

	void ShowControlPanel()
	{
		SetControlPanelVisible(true);
		ResetAutoHide();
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
		stopButton = GetTemplateChild("StopButton") as AppBarButton;
		zoomButton = GetTemplateChild("ZoomButton") as AppBarButton;
		skipBackwardButton = GetTemplateChild("SkipBackwardButton") as AppBarButton;
		skipForwardButton = GetTemplateChild("SkipForwardButton") as AppBarButton;
		ccSelectionButton = GetTemplateChild("CCSelectionButton") as AppBarButton;
		audioTracksSelectionButton = GetTemplateChild("AudioTracksSelectionButton") as AppBarButton;
		commandBar = GetTemplateChild("MediaControlsCommandBar") as CommandBar;
		pictureInPictureButton = GetOrAddButton("PictureInPictureButton", pictureInPictureDropoutOrder);
		fullWindowButton = GetOrAddButton("FullWindowButton", fullWindowDropoutOrder);
		liveButton = AddLiveButton();
		leftSeparator = GetTemplateChild("LeftSeparator") as AppBarSeparator;
		rightSeparator = GetTemplateChild("RightSeparator") as AppBarSeparator;

		playPauseButton?.Click += OnPlayPauseClick;

		if (progressSlider is not null)
		{
			progressSlider.AddHandler(PointerPressedEvent, new PointerEventHandler((s, e) => isSeeking = true), true);
			progressSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(OnProgressSliderPointerReleased), true);

			// Without these, a drag that Windows ends itself (another window takes the pointer) would never end here
			progressSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(OnProgressSliderPointerReleased), true);
			progressSlider.AddHandler(PointerCanceledEvent, new PointerEventHandler(OnProgressSliderPointerReleased), true);
			progressSlider.ValueChanged += OnProgressSliderValueChanged;
		}

		volumeMuteButton?.Click += OnVolumeClick;
		audioMuteButton?.Click += OnMuteToggleClick;
		volumeSlider?.ValueChanged += OnVolumeSliderChanged;
		fullWindowButton?.Click += OnFullWindowClick;
		pictureInPictureButton?.Click += OnPictureInPictureClick;
		ApplyPresentation();
		stopButton?.Click += OnStopClick;
		zoomButton?.Click += OnZoomClick;
		skipBackwardButton?.Click += OnSkipBackwardClick;
		skipForwardButton?.Click += OnSkipForwardClick;
		ccSelectionButton?.Click += OnCcSelectionClick;
		audioTracksSelectionButton?.Click += OnAudioTracksSelectionClick;
		commandBar?.Loaded += OnCommandBarLoaded;

		stopButton?.IsEnabled = true;
		zoomButton?.IsEnabled = true;
		skipBackwardButton?.IsEnabled = true;
		skipForwardButton?.IsEnabled = true;
		ccSelectionButton?.IsEnabled = true;
		audioTracksSelectionButton?.IsEnabled = true;
		fullWindowButton?.IsEnabled = true;
		pictureInPictureButton?.IsEnabled = true;
		playPauseButton?.IsEnabled = true;
		liveButton?.IsEnabled = true;
		volumeMuteButton?.IsEnabled = true;
		progressSlider?.IsEnabled = true;

		UpdatePlayPauseVisual();
		UpdateLiveVisual();

		// The player sets the volume as soon as it is created, usually before the template is applied
		UpdateVolume(currentVolume);
	}

	// The default template of WinUI has neither button: both are commented out there until WinUI supports full screen for a MediaPlayerElement
	AppBarButton? GetOrAddButton(string name, int dropoutOrder)
	{
		if (GetTemplateChild(name) is AppBarButton templateButton)
		{
			return templateButton;
		}

		if (commandBar is null)
		{
			return null;
		}

		var button = new AppBarButton { Name = name, Style = playPauseButton?.Style };
		MediaTransportControlsHelper.SetDropoutOrder(button, dropoutOrder);
		commandBar.PrimaryCommands.Add(button);
		return button;
	}

	// No template has it. It is the last one of the buttons on the left.
	AppBarButton? AddLiveButton()
	{
		if (commandBar is null)
		{
			return null;
		}

		var button = new AppBarButton { Name = "LiveButton", Style = playPauseButton?.Style, Width = 72 };
		MediaTransportControlsHelper.SetDropoutOrder(button, liveDropoutOrder);
		var leftSeparator = commandBar.PrimaryCommands.OfType<AppBarSeparator>().FirstOrDefault(s => s.Name is "LeftSeparator");
		commandBar.PrimaryCommands.Insert(leftSeparator is null ? 0 : commandBar.PrimaryCommands.IndexOf(leftSeparator), button);
		button.Click += OnLiveClick;
		return button;
	}

	/// <summary>Updates the current playback position displayed in the overlay.</summary>
	public void UpdatePosition(TimeSpan pos)
	{
		position = pos;
		UpdateIsShownLive();
		var (start, end) = Range;
		if (!isSeeking)
		{
			ShowPositionText(pos);
		}

		if (!isSeeking && progressSlider is not null && end > start)
		{
			// The slider raises ValueChanged for this too: only what the user changes is a seek
			isUpdatingProgress = true;
			try
			{
				// What is buffered plays also after the server of a broadcast has deleted it
				progressSlider.Value = Math.Clamp((pos - start) / (end - start), 0, 1) * 100;
			}
			finally
			{
				isUpdatingProgress = false;
			}
		}
	}

	/// <summary>Updates the total duration displayed in the overlay.</summary>
	public void UpdateDuration(TimeSpan dur)
	{
		duration = dur;
		ShowEndText();
	}

	/// <summary>Updates what the slider covers in a broadcast, or in media that is no broadcast when it is <see langword="null"/>.</summary>
	public void UpdateBroadcastRange(BroadcastRange? range)
	{
		var wasOnAir = IsOnAir;
		broadcastRange = range;
		ShowEndText();
		UpdateIsShownLive();
		if (IsOnAir != wasOnAir)
		{
			LayOutButtons();
		}
	}

	void UpdateIsShownLive()
	{
		var isLive = IsOnAir && Range.End - position <= longestLiveDelay;
		if (isLive != isShownLive)
		{
			isShownLive = isLive;
			UpdateLiveVisual();
		}
	}

	// The length of a broadcast that goes on says nothing to a viewer
	void ShowEndText() => timeRemainingElement?.Text = IsOnAir ? string.Empty : FormatTime(Range.End - Range.Start);

	// In a broadcast that goes on: how far behind live
	void ShowPositionText(TimeSpan shownPosition)
	{
		var (start, end) = Range;
		timeElapsedElement?.Text = IsOnAir
			? end - shownPosition <= longestLiveDelay ? string.Empty : $"-{FormatTime(end - shownPosition)}"
			: FormatTime(shownPosition - start);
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
	/// Offers the caption tracks, and the audio tracks when there is more than one, as the transport controls of other media do.
	/// The first audio track plays and captions are off until the user selects a track.
	/// </summary>
	public void SetTracks(IReadOnlyList<string> captionTrackLabels, IReadOnlyList<string> audioTrackLabels)
	{
		this.captionTrackLabels = captionTrackLabels;
		this.audioTrackLabels = audioTrackLabels;
		selectedCaptionIndex = null;
		selectedAudioIndex = 0;
		LayOutButtons();
	}

	// WinUI lays the buttons out once when the command bar loads: this replaces that layout
	void OnCommandBarLoaded(object sender, RoutedEventArgs e) => LayOutButtons();

	// WinUI fits the buttons to the width only for the controls of a MediaPlayerElement. Here they would keep their first layout, and controls
	// that get narrower would cut off the buttons at their end. As in WinUI, the buttons with the lowest DropoutOrder make room for the others.
	void LayOutButtons()
	{
		if (commandBar is null || ActualWidth is 0)
		{
			return;
		}

		var buttons = commandBar.PrimaryCommands.OfType<AppBarButton>().ToList();
		var shownButtons = buttons.Where(IsOffered).ToList();
		while (shownButtons.Sum(b => b.Width) > ActualWidth && shownButtons.Count > 1)
		{
			shownButtons.Remove(shownButtons.MinBy(GetDropoutOrder) ?? shownButtons[0]);
		}

		foreach (var button in buttons)
		{
			button.Visibility = shownButtons.Contains(button) ? Visibility.Visible : Visibility.Collapsed;
		}

		CenterMiddleButtons(shownButtons);
	}

	// The template gives the picture-in-picture button a negative order, with which WinUI never drops it: without it, the user could not leave
	// picture-in-picture, whose window is narrow
	int GetDropoutOrder(AppBarButton button) =>
		button == pictureInPictureButton ? int.MaxValue : MediaTransportControlsHelper.GetDropoutOrder(button) ?? 0;

	// The Cast button is left out: it casts the media of a MediaPlayerElement, and does nothing here
	bool IsOffered(AppBarButton button) =>
		button == volumeMuteButton
		|| (button == liveButton && IsOnAir)
		|| (button == ccSelectionButton && captionTrackLabels.Count > 0)
		|| (button == audioTracksSelectionButton && audioTrackLabels.Count > 1)
		|| button == skipBackwardButton
		|| button == playPauseButton
		|| button == skipForwardButton
		|| button == zoomButton
		|| (button == pictureInPictureButton && isPictureInPictureButtonShown)
		|| button == fullWindowButton;

	void CenterMiddleButtons(List<AppBarButton> shownButtons)
	{
		if (commandBar is null || leftSeparator is null || rightSeparator is null)
		{
			return;
		}

		var leftSeparatorIndex = commandBar.PrimaryCommands.IndexOf(leftSeparator);
		var rightSeparatorIndex = commandBar.PrimaryCommands.IndexOf(rightSeparator);
		var leftWidth = shownButtons.Where(b => commandBar.PrimaryCommands.IndexOf(b) < leftSeparatorIndex).Sum(b => b.Width);
		var rightWidth = shownButtons.Where(b => commandBar.PrimaryCommands.IndexOf(b) > rightSeparatorIndex).Sum(b => b.Width);
		var middleWidth = shownButtons.Sum(b => b.Width) - leftWidth - rightWidth;

		var leftGap = (ActualWidth - middleWidth) / 2 - leftWidth;
		var rightGap = (ActualWidth - middleWidth) / 2 - rightWidth;
		if (leftGap < 0 || rightGap < 0)
		{
			leftGap = rightGap = Math.Max(0, ActualWidth - leftWidth - middleWidth - rightWidth) / 2;
		}

		leftSeparator.Margin = new Thickness(leftGap, 0, 0, 0);
		rightSeparator.Margin = new Thickness(rightGap, 0, 0, 0);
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
		if (isUpdatingProgress || !TryGetPosition(e.NewValue, out var target))
		{
			return;
		}

		ShowPositionText(target);
		if (isSeeking)
		{
			return;
		}

		// The keyboard and Narrator move the slider without a pointer. A press of the pointer moves it before PointerPressed is raised: its
		// seek waits until the pointer is released
		DispatcherQueue.TryEnqueue(() =>
		{
			if (!isSeeking)
			{
				SeekRequested?.Invoke(this, target.TotalSeconds);
			}
		});
	}

	bool TryGetPosition(double sliderValue, out TimeSpan target)
	{
		var (start, end) = Range;
		target = start + (sliderValue / 100 * (end - start));
		return end > start;
	}

	void OnProgressSliderPointerReleased(object sender, PointerRoutedEventArgs e)
	{
		if (isSeeking)
		{
			isSeeking = false;
			if (progressSlider is not null && TryGetPosition(progressSlider.Value, out var target))
			{
				SeekRequested?.Invoke(this, target.TotalSeconds);
			}
		}

		ResetAutoHide();
	}

	// WinUI opens the flyout of the button, which has the mute button and the volume slider
	void OnVolumeClick(object sender, RoutedEventArgs e) => ResetAutoHide();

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
		if (isMuted && currentVolume > 0)
		{
			isMuted = false;
			UpdateVolumeVisual();
			MuteChanged?.Invoke(this, isMuted);
		}

		ResetAutoHide();
	}

	void OnFullWindowClick(object sender, RoutedEventArgs e)
	{
		FullScreenRequested?.Invoke(this, EventArgs.Empty);
	}

	void OnPictureInPictureClick(object sender, RoutedEventArgs e)
	{
		PictureInPictureRequested?.Invoke(this, EventArgs.Empty);
	}

	void OnStopClick(object sender, RoutedEventArgs e)
	{
		StopRequested?.Invoke(this, EventArgs.Empty);
		ResetAutoHide();
	}

	void OnLiveClick(object sender, RoutedEventArgs e)
	{
		LiveRequested?.Invoke(this, EventArgs.Empty);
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
		ShowTrackFlyout(ccSelectionButton, captionTrackLabels, selectedCaptionIndex, SelectCaptionTrack);
		ResetAutoHide();
	}

	void OnAudioTracksSelectionClick(object sender, RoutedEventArgs e)
	{
		ShowTrackFlyout(audioTracksSelectionButton, audioTrackLabels, selectedAudioIndex, SelectAudioTrack);
		ResetAutoHide();
	}

	// As in the menu of other media, selecting the captions that are on turns them off
	void SelectCaptionTrack(int index)
	{
		selectedCaptionIndex = index == selectedCaptionIndex ? null : index;
		CaptionTrackSelected?.Invoke(this, selectedCaptionIndex);
		ResetAutoHide();
	}

	void SelectAudioTrack(int index)
	{
		if (index != selectedAudioIndex)
		{
			selectedAudioIndex = index;
			AudioTrackSelected?.Invoke(this, index);
		}

		ResetAutoHide();
	}

	void UpdatePlayPauseVisual()
	{
		playPauseSymbol?.Symbol = isPlaying ? Symbol.Pause : Symbol.Play;
		SetNameAndToolTip(playPauseButton, isPlaying ? PauseText : PlayText);

		WinVisualStateManager.GoToState(this, isPlaying ? "PauseState" : "PlayState", true);
	}

	void UpdateLiveVisual()
	{
		// Not by color alone, which not everybody sees
		liveButton?.Icon = new FontIcon { Glyph = isShownLive ? "\u25CF LIVE" : "\u25CB LIVE", FontFamily = new("Segoe UI") };
		SetNameAndToolTip(liveButton, isShownLive ? LiveText : GoToLiveText);
	}

	void UpdateVolumeVisual()
	{
		var isSilent = isMuted || currentVolume == 0;

		audioMuteSymbol?.Symbol = isSilent ? Symbol.Mute : Symbol.Volume;
		SetNameAndToolTip(audioMuteButton, isMuted ? UnmuteText : MuteText);

		volumeMuteSymbol?.Symbol = isSilent ? Symbol.Mute : Symbol.Volume;

		WinVisualStateManager.GoToState(this, isSilent ? "MuteState" : "VolumeState", true);
	}

	void UnhookTemplateParts()
	{
		playPauseButton?.Click -= OnPlayPauseClick;

		progressSlider?.ValueChanged -= OnProgressSliderValueChanged;

		volumeMuteButton?.Click -= OnVolumeClick;

		audioMuteButton?.Click -= OnMuteToggleClick;

		volumeSlider?.ValueChanged -= OnVolumeSliderChanged;

		fullWindowButton?.Click -= OnFullWindowClick;

		pictureInPictureButton?.Click -= OnPictureInPictureClick;

		stopButton?.Click -= OnStopClick;

		liveButton?.Click -= OnLiveClick;

		zoomButton?.Click -= OnZoomClick;

		skipBackwardButton?.Click -= OnSkipBackwardClick;

		skipForwardButton?.Click -= OnSkipForwardClick;

		ccSelectionButton?.Click -= OnCcSelectionClick;

		audioTracksSelectionButton?.Click -= OnAudioTracksSelectionClick;

		commandBar?.Loaded -= OnCommandBarLoaded;
	}

	/// <summary>Shows the icons, names and tooltips of the full-screen and picture-in-picture buttons for where the view is: each button leaves what it entered.</summary>
	public void UpdatePresentation(AppWindowPresenterKind presentation)
	{
		this.presentation = presentation;
		ApplyPresentation();
	}

	/// <summary>Shows or hides the picture-in-picture button.</summary>
	public void UpdateIsPictureInPictureButtonShown(bool isPictureInPictureButtonShown)
	{
		if (this.isPictureInPictureButtonShown == isPictureInPictureButtonShown)
		{
			return;
		}

		this.isPictureInPictureButtonShown = isPictureInPictureButtonShown;
		LayOutButtons();
	}

	// The template can load after the state was set
	void ApplyPresentation()
	{
		ShowWhatTheButtonOffers(fullWindowButton, presentation is AppWindowPresenterKind.FullScreen, "\uE740", EnterFullScreenText, ExitFullScreenText);
		ShowWhatTheButtonOffers(pictureInPictureButton, presentation is AppWindowPresenterKind.CompactOverlay, "\uE8B9", EnterPictureInPictureText, ExitPictureInPictureText);
	}

	// WinUI names the other buttons of the template, but not these: the code that did is compiled out (DISABLE_FULL_WINDOW), so Narrator would
	// read a button without a name
	static void ShowWhatTheButtonOffers(AppBarButton? button, bool isExitOffered, string enterGlyph, string enterText, string exitText)
	{
		if (button is null)
		{
			return;
		}

		button.Icon = isExitOffered
			? new SymbolIcon(Symbol.BackToWindow)
			: new FontIcon { Glyph = enterGlyph };

		SetNameAndToolTip(button, isExitOffered ? exitText : enterText);
	}

	static void SetNameAndToolTip(AppBarButton? button, string text)
	{
		if (button is null)
		{
			return;
		}

		Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, text);
		ToolTipService.SetToolTip(button, text);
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

	static void ShowTrackFlyout(AppBarButton? button, IReadOnlyList<string> trackLabels, int? selectedIndex, Action<int> selectTrack)
	{
		if (button is null)
		{
			return;
		}

		var flyout = new WinMenuFlyout();
		for (var i = 0; i < trackLabels.Count; i++)
		{
			var index = i;
			var item = new ToggleMenuFlyoutItem
			{
				Text = trackLabels[index],
				IsChecked = index == selectedIndex,
			};
			item.Click += (_, _) => selectTrack(index);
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