using System.Text;
using CommunityToolkit.Maui.Core;
using CommunityToolkit.Maui.PlayReady;
using CommunityToolkit.Maui.Primitives;
using Microsoft.UI.Windowing;
using AppBarButton = Microsoft.UI.Xaml.Controls.AppBarButton;
using Border = Microsoft.UI.Xaml.Controls.Border;
using DependencyObject = Microsoft.UI.Xaml.DependencyObject;
using Flyout = Microsoft.UI.Xaml.Controls.Flyout;
using FrameworkElement = Microsoft.UI.Xaml.FrameworkElement;
using TextBlock = Microsoft.UI.Xaml.Controls.TextBlock;
using ToggleMenuFlyoutItem = Microsoft.UI.Xaml.Controls.ToggleMenuFlyoutItem;
using Visibility = Microsoft.UI.Xaml.Visibility;
using VisualTreeHelper = Microsoft.UI.Xaml.Media.VisualTreeHelper;
using WinSlider = Microsoft.UI.Xaml.Controls.Slider;

namespace CommunityToolkit.Maui.DeviceTests;

// The managed parts of the CommunityToolkit.Maui.MediaElement.PlayReady package that need neither a license server nor a PlayReady CDM.
[Category(TestCategory.ProtectedMediaWindows)]
[Collection(TestCollections.DisableParallelization)]
public class PlayReadyMediaPlayerWindowsTests : WinMediaTestBase
{
	internal static IEnumerable<DependencyObject> GetDescendants(DependencyObject parent)
	{
		for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
		{
			var child = VisualTreeHelper.GetChild(parent, i);
			yield return child;

			foreach (var descendant in GetDescendants(child))
			{
				yield return descendant;
			}
		}
	}

	internal static AppBarButton? FindButton(DependencyObject parent, string name) =>
		GetDescendants(parent).OfType<AppBarButton>().FirstOrDefault(b => b.Name == name);

	static bool IsButtonShown(DependencyObject parent, string name) => FindButton(parent, name) is AppBarButton { Visibility: Visibility.Visible };

	static DrmTransportOverlay NewControls(double width) => new()
	{
		EnterFullScreenText = CustomTransportControls.LoadEnterFullScreenText(),
		ExitFullScreenText = CustomTransportControls.LoadExitFullScreenText(),
		EnterPictureInPictureText = CustomTransportControls.LoadEnterPictureInPictureText(),
		ExitPictureInPictureText = CustomTransportControls.LoadExitPictureInPictureText(),
		Width = width,
		Height = 270,
	};

	async Task RunWithControlsAsync(double width, IReadOnlyList<string> captionTracks, IReadOnlyList<string> audioTracks, Func<DrmTransportOverlay, Task> body)
	{
		SetupWindowsBuilder();
		await RequireMediaPlayerAsync();
		var handler = await ConnectAsync(NewMediaElement());
		var controls = await InvokeOnMainThreadAsync(() =>
		{
			var controls = NewControls(width);
			controls.Style = handler.MauiView.TransportControlsStyle;
			controls.SetTracks(captionTracks, audioTracks);
			return controls;
		});

		await HostAsync(controls, async _ =>
		{
			await AssertionExtensions.AssertEventually(() => FindButton(controls, "PlayPauseButton") is { ActualWidth: > 0 }, 5000, 50, "The template of the controls never loaded.");
			await body(controls);
		});
	}

	internal static async Task<FrameworkElement> OpenVolumeFlyoutAsync(DependencyObject parent)
	{
		var button = Assert.IsType<AppBarButton>(FindButton(parent, "VolumeMuteButton"));
		var flyout = Assert.IsType<Flyout>(button.Flyout);
		WinMediaAutomation.Invoke(button);
		await AssertionExtensions.AssertEventually(() => flyout.IsOpen, 5000, 50, "The volume button did not open its flyout.");
		return Assert.IsType<FrameworkElement>(flyout.Content, exactMatch: false);
	}

	internal static async Task<List<ToggleMenuFlyoutItem>> OpenTrackMenuAsync(DrmTransportOverlay controls, string buttonName)
	{
		List<ToggleMenuFlyoutItem> GetOpenMenuItems() =>
			[.. VisualTreeHelper.GetOpenPopupsForXamlRoot(controls.XamlRoot).SelectMany(p => GetDescendants(p.Child)).OfType<ToggleMenuFlyoutItem>()];

		await AssertionExtensions.AssertEventually(() => GetOpenMenuItems().Count is 0, 5000, 50, "The previous menu never closed.");
		WinMediaAutomation.Invoke(Assert.IsType<AppBarButton>(FindButton(controls, buttonName)));
		await AssertionExtensions.AssertEventually(() => GetOpenMenuItems().Count > 0, 5000, 50, "The menu never opened.");
		return GetOpenMenuItems();
	}

	static async Task SelectTrackAsync(DrmTransportOverlay controls, string buttonName, string label) =>
		SelectTrack((await OpenTrackMenuAsync(controls, buttonName)).Single(i => i.Text == label));

	internal static void SelectTrack(ToggleMenuFlyoutItem item)
	{
		var peer = Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.CreatePeerForElement(item);
		((Microsoft.UI.Xaml.Automation.Provider.IToggleProvider)peer.GetPattern(Microsoft.UI.Xaml.Automation.Peers.PatternInterface.Toggle)).Toggle();
	}

	static async Task<string[]> GetCheckedTracksAsync(DrmTransportOverlay controls, string buttonName)
	{
		var items = await OpenTrackMenuAsync(controls, buttonName);
		string[] checkedTracks = [.. items.Where(i => i.IsChecked).Select(i => i.Text)];
		foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(controls.XamlRoot))
		{
			popup.IsOpen = false;
		}

		return checkedTracks;
	}

	// The controls share the template of the MediaElement's controls, in which WinUI names every button except these two: without the name, Narrator
	// reads only "app bar button" and hovering shows no tooltip (#3499).
	[Theory]
	[InlineData(AppWindowPresenterKind.Default, AppWindowPresenterKind.FullScreen)]
	[InlineData(AppWindowPresenterKind.FullScreen, AppWindowPresenterKind.CompactOverlay)]
	[InlineData(AppWindowPresenterKind.CompactOverlay, AppWindowPresenterKind.Default)]
	public async Task TheScreenButtonsAreNamedForWhatTheyOfferAlsoWhenTheStateWasSetBeforeTheTemplateLoaded(AppWindowPresenterKind stateBeforeTheTemplateLoads, AppWindowPresenterKind laterState)
	{
		// Arrange
		SetupWindowsBuilder();
		await RequireMediaPlayerAsync();
		var handler = await ConnectAsync(NewMediaElement());
		var controls = await InvokeOnMainThreadAsync(() =>
		{
			var controls = NewControls(width: 480);
			controls.Style = handler.MauiView.TransportControlsStyle;
			controls.UpdatePresentation(stateBeforeTheTemplateLoads);
			controls.UpdateIsPictureInPictureButtonShown(true);
			return controls;
		});

		await HostAsync(controls, async _ =>
		{
			// Act
			await AssertionExtensions.AssertEventually(() => FindButton(controls, "PictureInPictureButton") is { ActualWidth: > 0 }, 5000, 50, "The template of the controls never loaded.");

			// Assert
			AssertTheButtonsOfferToLeave(stateBeforeTheTemplateLoads);

			// Act
			controls.UpdatePresentation(laterState);

			// Assert
			AssertTheButtonsOfferToLeave(laterState);
		});

		void AssertTheButtonsOfferToLeave(AppWindowPresenterKind state)
		{
			AssertTheButtonOffers("FullWindowButton", state is AppWindowPresenterKind.FullScreen, controls.EnterFullScreenText, controls.ExitFullScreenText);
			AssertTheButtonOffers("PictureInPictureButton", state is AppWindowPresenterKind.CompactOverlay, controls.EnterPictureInPictureText, controls.ExitPictureInPictureText);
		}

		void AssertTheButtonOffers(string buttonName, bool isLeaveOffered, string enterText, string exitText)
		{
			Assert.NotEqual(enterText, exitText);
			var button = Assert.IsType<AppBarButton>(FindButton(controls, buttonName));
			var expectedText = isLeaveOffered ? exitText : enterText;
			Assert.Equal(expectedText, WinMediaAutomation.GetName(button));
			Assert.Equal(expectedText, WinMediaAutomation.GetToolTipText(button));
			Assert.Equal(isLeaveOffered, button.Icon is Microsoft.UI.Xaml.Controls.SymbolIcon { Symbol: Microsoft.UI.Xaml.Controls.Symbol.BackToWindow });
		}
	}

	// The small window of picture-in-picture is narrower than all the buttons
	[Theory]
	[InlineData(700)]
	[InlineData(240)]
	public Task ThePictureInPictureButtonIsShownOnlyWhenAskedForAndRequestsPictureInPicture(double width) => RunWithControlsAsync(width, ["English"], ["English", "Commentary"], async controls =>
	{
		// Arrange
		var requestCount = 0;
		controls.PictureInPictureRequested += (_, _) => requestCount++;
		await AssertionExtensions.AssertEventually(() => IsButtonShown(controls, "PlayPauseButton"), 5000, 50, "The buttons were never laid out.");
		Assert.False(IsButtonShown(controls, "PictureInPictureButton"));

		// Act
		controls.UpdateIsPictureInPictureButtonShown(true);

		// Assert
		await AssertionExtensions.AssertEventually(
			() => new[] { "PlayPauseButton", "PictureInPictureButton", "FullWindowButton" }.All(name =>
				FindButton(controls, name) is AppBarButton { Visibility: Visibility.Visible, ActualWidth: > 0 } button
				&& button.TransformToVisual(controls).TransformPoint(new(button.ActualWidth, 0)).X <= width),
			5000, 50, $"A button is missing or cut off at {width}.");

		// Act
		WinMediaAutomation.Invoke(Assert.IsType<AppBarButton>(FindButton(controls, "PictureInPictureButton")));

		// Assert
		await AssertionExtensions.AssertEventually(() => requestCount is 1, 5000, 50, "The button did not request picture-in-picture.");

		// Act
		controls.UpdateIsPictureInPictureButtonShown(false);

		// Assert
		Assert.False(IsButtonShown(controls, "PictureInPictureButton"));
	});

	[Theory]
	[InlineData(-10, 60, 0)]
	[InlineData(30, 60, 30)]
	[InlineData(60, 60, 60)]
	[InlineData(85, 60, 60)]
	[InlineData(85, 0, 85)]
	public void ASeekStaysInsideTheMediaOnceItsDurationIsKnown(int positionSeconds, int durationSeconds, int expectedSeconds)
	{
		// Act
		var position = PlayReadyPlayback.ClampToTheMedia(TimeSpan.FromSeconds(positionSeconds), TimeSpan.FromSeconds(durationSeconds));

		// Assert
		Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), position);
	}

	[Theory]
	[InlineData(0x8004C009, "has expired")]
	[InlineData(0x8004C084, "has expired")]
	[InlineData(0x80041103, "one of the keys")]
	[InlineData(0x8004C006, "does not support")]
	[InlineData(0x8004C006, "HDCP type 1")]
	[InlineData(0xC0262500, "HDCP")]
	[InlineData(0xC0262513, "HDCP")]
	[InlineData(0xC00D7159, "HDCP")]
	[InlineData(0xC00D6D79, "a video of this size")]
	[InlineData(0xC00D6D79, "0xC00D6D79")]
	[InlineData(0xC00D5212, "HEVC Video Extensions")]
	[InlineData(0xC00D3E8C, "10 bits per color")]
	[InlineData(0x8004CD22, "HDCP")]
	[InlineData(0x8004B8CE, "this PC does not support")]
	[InlineData(0x8004B821, "the audio needs a key of its own")]
	[InlineData(0x8004CD12, "Open the media again")]
	[InlineData(0x8004DD2E, "reset the hardware DRM")]
	[InlineData(0x887A0005, "lost the graphics device")]
	[InlineData(0xC00D4268, "license server could not be reached")]
	[InlineData(0xC00D426A, "could not be downloaded")]
	[InlineData(0x800705B4, "does not play the media")]
	[InlineData(0x8000FFFF, "0x8000FFFF")]
	public void TheMessageOfAFailureSaysWhy(uint errorCode, string expected)
	{
		// Act
		var message = PlayReadyError.GetMessage(unchecked((int)errorCode));

		// Assert
		Assert.Contains(expected, message, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData(0x80704005, "refused by the server")]
	[InlineData(0x80004005, "refused by the server")]
	[InlineData(0xC00D4268, "refused by the server")]
	[InlineData(0x8004B8CE, "refused by the server. If the license requires hardware DRM (SL3000): this PC does not support it.")]
	[InlineData(0x800705B4, "Windows accepted the PlayReady license for hardware DRM (SL3000), but does not play the media. This is known to happen on some PCs when the audio is encrypted with cenc. (0x800705B4)")]
	public void TheReasonOfTheLicenseServerIsShownWhenItFailedTheMedia(uint errorCode, string expected)
	{
		// Act
		var message = PlayReadyError.GetMessage(unchecked((int)errorCode), "refused by the server");

		// Assert
		Assert.Equal(expected, message);
	}

	[Theory]
	[InlineData(503, true)]
	[InlineData(502, true)]
	[InlineData(429, true)]
	[InlineData(500, false)]
	[InlineData(403, false)]
	public void ALicenseServerIsAskedAgainOnlyWhenItIsBusy(int statusCode, bool isExpected)
	{
		// Act
		var isBusy = PlayReadyNativePlayer.IsServerBusy((System.Net.HttpStatusCode)statusCode);

		// Assert
		Assert.Equal(isExpected, isBusy);
	}

	[Theory]
	[InlineData("<faultstring>Device Certificate Revoked.</faultstring><faultactor>https://example.com/?token=secret</faultactor><detail><Exception><StatusCode>0x8004c065</StatusCode></Exception></detail>", "Device Certificate Revoked. (0x8004c065)")]
	[InlineData("<faultstring> No subscription </faultstring>", "No subscription")]
	[InlineData("<faultstring /><detail><Exception><StatusCode>0x8004c600</StatusCode></Exception></detail>", "0x8004c600")]
	public void TheReasonOfALicenseServerIsReadFromItsFault(string fault, string expected)
	{
		// Arrange
		using var response = new MemoryStream(Encoding.UTF8.GetBytes($"<soap:Envelope xmlns:soap=\"http://schemas.xmlsoap.org/soap/envelope/\"><soap:Body><soap:Fault>{fault}</soap:Fault></soap:Body></soap:Envelope>"));

		// Act
		var hasReason = LicenseServerFaultReader.TryReadReason(response, out var reason);

		// Assert
		Assert.True(hasReason);
		Assert.Equal(expected, reason);
	}

	[Theory]
	[InlineData("")]
	[InlineData("Forbidden")]
	[InlineData("{\"error\":\"expired token\"}")]
	[InlineData("<html><body><p>Forbidden</p></body></html>")]
	[InlineData("<!DOCTYPE a [<!ENTITY b \"c\">]><Fault><faultstring>&b;</faultstring></Fault>")]
	[InlineData("<Fault><faultstring>cut off")]
	public void AnAnswerThatIsNoFaultHasNoReason(string answer)
	{
		// Arrange
		using var response = new MemoryStream(Encoding.UTF8.GetBytes(answer));

		// Act
		var hasReason = LicenseServerFaultReader.TryReadReason(response, out var reason);

		// Assert
		Assert.False(hasReason);
		Assert.Null(reason);
	}

	[Theory]
	[InlineData(0, 0, false, false)]
	[InlineData(0, 1, false, false)]
	[InlineData(1, 1, true, false)]
	[InlineData(0, 2, false, true)]
	public async Task TheTrackButtonsAreShownWhenThereIsSomethingToSelect(int captionTrackCount, int audioTrackCount, bool isCaptionButtonExpected, bool isAudioButtonExpected)
	{
		// Arrange
		string[] captionTracks = [.. Enumerable.Range(1, captionTrackCount).Select(i => $"Caption {i}")];
		string[] audioTracks = [.. Enumerable.Range(1, audioTrackCount).Select(i => $"Audio {i}")];

		// Act
		await RunWithControlsAsync(480, captionTracks, audioTracks, async controls =>
		{
			// Assert
			await AssertionExtensions.AssertEventually(
				() => IsButtonShown(controls, "CCSelectionButton") == isCaptionButtonExpected && IsButtonShown(controls, "AudioTracksSelectionButton") == isAudioButtonExpected,
				5000, 50, "The track buttons do not match the tracks.");
		});
	}

	[Fact]
	public Task SelectingTheCaptionsThatAreOnTurnsThemOff() => RunWithControlsAsync(480, ["English", "French"], ["English"], async controls =>
	{
		// Arrange
		List<int?> selectedTracks = [];
		controls.CaptionTrackSelected += (_, index) => selectedTracks.Add(index);

		// Act
		await SelectTrackAsync(controls, "CCSelectionButton", "French");

		// Assert
		Assert.Equal(["French"], await GetCheckedTracksAsync(controls, "CCSelectionButton"));

		// Act
		await SelectTrackAsync(controls, "CCSelectionButton", "French");

		// Assert
		Assert.Empty(await GetCheckedTracksAsync(controls, "CCSelectionButton"));
		Assert.Equal(2, selectedTracks.Count);
		Assert.True(selectedTracks[0] is 1);
		Assert.True(selectedTracks[1] is null);
	});

	[Fact]
	public Task SelectingTheAudioTrackThatPlaysChangesNothing() => RunWithControlsAsync(480, [], ["English", "Commentary"], async controls =>
	{
		// Arrange
		List<int> selectedTracks = [];
		controls.AudioTrackSelected += (_, index) => selectedTracks.Add(index);

		// Act
		await SelectTrackAsync(controls, "AudioTracksSelectionButton", "English");
		await SelectTrackAsync(controls, "AudioTracksSelectionButton", "Commentary");

		// Assert
		Assert.Equal(["Commentary"], await GetCheckedTracksAsync(controls, "AudioTracksSelectionButton"));
		Assert.Equal([1], selectedTracks);
	});

	[Fact]
	public Task MovingTheProgressSliderWithoutAPointerSeeksAndPlaybackMovesItWithoutASeek() => RunWithControlsAsync(700, [], [], async controls =>
	{
		// Arrange
		var seekRequests = new List<double>();
		controls.SeekRequested += (_, seconds) => seekRequests.Add(seconds);
		controls.UpdateDuration(TimeSpan.FromSeconds(200));
		var slider = GetDescendants(controls).OfType<WinSlider>().Single(s => s.Name is "ProgressSlider");

		// Act
		controls.UpdatePosition(TimeSpan.FromSeconds(20));
		await Task.Delay(100);

		// Assert
		Assert.Equal(10, slider.Value, 3);
		Assert.Empty(seekRequests);

		// Act: what the arrow keys and Narrator do
		slider.Value = 50;

		// Assert
		await AssertionExtensions.AssertEventually(() => seekRequests.Count > 0, 5000, 50, "The slider did not seek.");
		Assert.Equal(100, Assert.Single(seekRequests), 3);
	});

	static TextBlock FindText(DependencyObject parent, string name) => GetDescendants(parent).OfType<TextBlock>().Single(t => t.Name == name);

	[Fact]
	public Task InABroadcastTheSliderCoversWhatCanBeWatchedAndTheTimeSaysHowFarBehindLiveItIs() => RunWithControlsAsync(700, [], [], async controls =>
	{
		// Arrange
		var seekRequests = new List<double>();
		controls.SeekRequested += (_, seconds) => seekRequests.Add(seconds);
		var slider = GetDescendants(controls).OfType<WinSlider>().Single(s => s.Name is "ProgressSlider");

		// Act
		controls.UpdateDuration(TimeSpan.Zero);
		controls.UpdateBroadcastRange(new(TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(300), IsOnAir: true));
		controls.UpdatePosition(TimeSpan.FromSeconds(150));
		await Task.Delay(100);

		// Assert
		Assert.Equal(25, slider.Value, 3);
		Assert.Equal("-02:30", FindText(controls, "TimeElapsedElement").Text);
		Assert.Equal(string.Empty, FindText(controls, "TimeRemainingElement").Text);
		Assert.Empty(seekRequests);

		// Act: what the arrow keys and Narrator do
		slider.Value = 50;

		// Assert
		await AssertionExtensions.AssertEventually(() => seekRequests.Count > 0, 5000, 50, "The slider did not seek.");
		Assert.Equal(200, Assert.Single(seekRequests), 3);

		// Act: the server has deleted the part that still plays from the buffer
		controls.UpdateBroadcastRange(new(TimeSpan.FromSeconds(220), TimeSpan.FromSeconds(420), IsOnAir: true));
		controls.UpdatePosition(TimeSpan.FromSeconds(210));

		// Assert
		Assert.Equal(0, slider.Value, 3);

		// Act: the broadcast is over
		controls.UpdateBroadcastRange(new(TimeSpan.FromSeconds(220), TimeSpan.FromSeconds(420), IsOnAir: false));
		controls.UpdatePosition(TimeSpan.FromSeconds(320));

		// Assert
		Assert.Equal(50, slider.Value, 3);
		Assert.Equal("01:40", FindText(controls, "TimeElapsedElement").Text);
		Assert.Equal("03:20", FindText(controls, "TimeRemainingElement").Text);
	});

	[Theory]
	[InlineData(700)]
	[InlineData(200)]
	public Task TheLiveButtonIsShownInABroadcastOnlyAndSaysWhetherTheViewerSeesItLive(double width) => RunWithControlsAsync(width, ["English"], ["English", "Commentary"], async controls =>
	{
		// Arrange
		var liveRequestCount = 0;
		controls.LiveRequested += (_, _) => liveRequestCount++;
		var liveButton = Assert.IsType<AppBarButton>(FindButton(controls, "LiveButton"));
		var end = TimeSpan.FromSeconds(300);

		// Act
		controls.UpdateDuration(end);
		controls.UpdatePosition(end);

		// Assert
		Assert.False(IsButtonShown(controls, "LiveButton"));

		// Act
		controls.UpdateBroadcastRange(new(TimeSpan.Zero, end, IsOnAir: true));
		controls.UpdatePosition(end - TimeSpan.FromSeconds(5));

		// Assert
		Assert.True(IsButtonShown(controls, "LiveButton"));
		Assert.True(IsButtonShown(controls, "PlayPauseButton"));
		Assert.Equal(controls.LiveText, WinMediaAutomation.GetName(liveButton));
		Assert.Equal(string.Empty, FindText(controls, "TimeElapsedElement").Text);

		// Act: the media is paused, and the broadcast goes on
		controls.UpdateBroadcastRange(new(TimeSpan.Zero, end + TimeSpan.FromSeconds(60), IsOnAir: true));

		// Assert
		Assert.Equal(controls.GoToLiveText, WinMediaAutomation.GetName(liveButton));
		Assert.Equal(controls.GoToLiveText, WinMediaAutomation.GetToolTipText(liveButton));

		// Act
		WinMediaAutomation.Invoke(liveButton);

		// Assert
		await AssertionExtensions.AssertEventually(() => liveRequestCount is 1, 5000, 50, "The live button did nothing.");

		// Act: the broadcast is over
		controls.UpdateBroadcastRange(new(TimeSpan.Zero, end, IsOnAir: false));

		// Assert
		Assert.False(IsButtonShown(controls, "LiveButton"));
	});

	[Fact]
	public Task TheControlsAreShownWhileTheKeyboardIsInThem() => RunWithControlsAsync(700, [], [], async controls =>
	{
		// Arrange
		const string shownState = "ControlPanelFadeIn";
		const string hiddenState = "ControlPanelFadeOut";
		var states = GetDescendants(controls).OfType<FrameworkElement>()
			.SelectMany(Microsoft.UI.Xaml.VisualStateManager.GetVisualStateGroups)
			.Single(group => group.States.Any(s => s.Name is hiddenState));
		var button = Assert.IsType<AppBarButton>(FindButton(controls, "PlayPauseButton"));

		// Act
		controls.UpdateIsPlaying(true);

		// Assert
		await AssertionExtensions.AssertEventually(() => states.CurrentState?.Name is hiddenState, 10000, 50, "The controls were never hidden.");

		// Act
		button.Focus(Microsoft.UI.Xaml.FocusState.Keyboard);

		// Assert
		await AssertionExtensions.AssertEventually(() => states.CurrentState?.Name is shownState, 5000, 50, "The keyboard did not show the controls.");
		await Task.Delay(TimeSpan.FromSeconds(4));
		Assert.Equal(shownState, states.CurrentState?.Name);
	});

	[Fact]
	public Task ThePlayAndMuteButtonsAreNamedForWhatTheyDo() => RunWithControlsAsync(700, [], [], async controls =>
	{
		// Arrange
		(controls.PlayText, controls.PauseText, controls.MuteText, controls.UnmuteText) = ("play it", "pause it", "mute it", "unmute it");
		var playButton = Assert.IsType<AppBarButton>(FindButton(controls, "PlayPauseButton"));
		var muteButton = Assert.IsType<AppBarButton>((await OpenVolumeFlyoutAsync(controls)).FindName("AudioMuteButton"));

		foreach (var isOn in new[] { true, false })
		{
			// Act
			controls.UpdateIsPlaying(isOn);
			controls.UpdateIsMuted(isOn);

			// Assert
			Assert.Equal(isOn ? "pause it" : "play it", WinMediaAutomation.GetName(playButton));
			Assert.Equal(isOn ? "pause it" : "play it", WinMediaAutomation.GetToolTipText(playButton));
			Assert.Equal(isOn ? "unmute it" : "mute it", WinMediaAutomation.GetName(muteButton));
			Assert.Equal(isOn ? "unmute it" : "mute it", WinMediaAutomation.GetToolTipText(muteButton));
		}
	});

	[Fact]
	public Task TheVolumeButtonOnlyOpensItsFlyoutInWhichTheMuteButtonMutes() => RunWithControlsAsync(700, [], [], async controls =>
	{
		// Arrange
		var muteRequests = new List<bool>();
		controls.MuteChanged += (_, isMuted) => muteRequests.Add(isMuted);

		// Act
		var flyoutContent = await OpenVolumeFlyoutAsync(controls);

		// Assert
		Assert.Empty(muteRequests);

		// Act
		WinMediaAutomation.Invoke(Assert.IsType<AppBarButton>(flyoutContent.FindName("AudioMuteButton")));

		// Assert
		await AssertionExtensions.AssertEventually(() => muteRequests.Count is 1, 5000, 50, "The mute button did not mute.");
		Assert.Equal([true], muteRequests);
	});

	[Theory]
	[InlineData(true, 40, new[] { false })]
	[InlineData(true, 0, new bool[0])]
	[InlineData(false, 40, new bool[0])]
	public Task MovingTheVolumeSliderAboveZeroUnmutes(bool isMuted, double sliderValue, bool[] expectedMuteRequests) => RunWithControlsAsync(700, [], [], async controls =>
	{
		// Arrange
		var muteRequests = new List<bool>();
		var volumeRequests = new List<double>();
		controls.MuteChanged += (_, isMuted) => muteRequests.Add(isMuted);
		controls.VolumeChanged += (_, volume) => volumeRequests.Add(volume);
		controls.UpdateIsMuted(isMuted);
		var slider = Assert.IsType<WinSlider>((await OpenVolumeFlyoutAsync(controls)).FindName("VolumeSlider"));

		// Act
		slider.Value = sliderValue;

		// Assert
		Assert.Equal(sliderValue / 100, Assert.Single(volumeRequests), 3);
		Assert.Equal(expectedMuteRequests, muteRequests);
	});

	[Fact]
	public async Task AnExceptionOnTheThreadOfThePlayerIsAnErrorOfThePlayer()
	{
		// Arrange
		var dataRoot = Directory.CreateTempSubdirectory("playready-test");
		try
		{
			using var player = new PlayReadyNativePlayer(dataRoot.FullName);
			var baseUrl = new Uri("https://segments.example/");
			var period = new DashTrackPeriod
			{
				InitUrl = new Uri(baseUrl, "init.mp4"),
				SegmentUrlTemplate = new DashUrlTemplate(baseUrl, "http://[$Number$]/a.m4s", "v", 1),
				StartNumber = 1,
				SegmentTimes = [0],
				SegmentStarts = [TimeSpan.Zero],
				SegmentsEnd = TimeSpan.FromSeconds(4),
				Label = "Video",
			};

			// Act
			player.Start(new PlayReadyOpenRequest { VideoTracks = [new DashTrack(period, [period])], LicenseServerUrl = new Uri("https://license.example/playready") });

			// Assert
			var snapshot = default(PlayReadyNativeSnapshot);
			await AssertionExtensions.AssertEventually(() => player.TryGetSnapshot(out snapshot), 5000, 50, "The player never reported its error.");
			Assert.Equal((int)PlayReadyNativeState.Error, snapshot.State);
			Assert.False(string.IsNullOrEmpty(player.LastLicenseError));
		}
		finally
		{
			dataRoot.Delete(recursive: true);
		}
	}

	// WinUI fits the buttons only of the controls of a MediaPlayerElement
	[Fact]
	public Task ControlsThatGetNarrowerKeepTheMostImportantButtonsInside() => RunWithControlsAsync(700, ["English"], ["English", "Commentary"], async controls =>
	{
		foreach (var (width, areSkipButtonsExpected) in new[] { (320d, false), (700d, true) })
		{
			// Act
			controls.Width = width;

			// Assert
			await AssertionExtensions.AssertEventually(() => IsButtonShown(controls, "SkipForwardButton") == areSkipButtonsExpected, 5000, 50, $"The buttons were not laid out for {width}.");
			await AssertionExtensions.AssertEventually(
				() => new[] { "PlayPauseButton", "CCSelectionButton", "AudioTracksSelectionButton", "FullWindowButton" }.All(name =>
					FindButton(controls, name) is AppBarButton { Visibility: Visibility.Visible } button
					&& button.TransformToVisual(controls).TransformPoint(new(button.ActualWidth, 0)).X <= width),
				5000, 50, $"A button is cut off at {width}.");
		}
	});

	[Fact]
	public async Task ACaptionIsShownOverTheVideoUntilItsTextIsEmpty()
	{
		// Arrange
		SetupWindowsBuilder();
		var view = await InvokeOnMainThreadAsync(() => new PlayReadyPlayerElement { Width = 480, Height = 270 });

		await HostAsync(view, async _ =>
		{
			Border? FindCaption() => GetDescendants(view).OfType<Border>().FirstOrDefault(b => b.Child is TextBlock { Text: "Whatever, Thom." } && b.ActualHeight > 0);

			// Act
			view.ShowCaption("Whatever, Thom.");

			// Assert
			await AssertionExtensions.AssertEventually(() => FindCaption() is not null, 5000, 50, "The caption was never shown.");

			// Act
			view.ShowCaption(string.Empty);

			// Assert
			Assert.DoesNotContain(GetDescendants(view).OfType<Border>(), b => b is { Child: TextBlock { Text: "Whatever, Thom." }, Visibility: Visibility.Visible });
			Assert.Null(FindCaption());
		});
	}

	[Fact]
	public async Task ThePlayerElementKnowsItsWindowOnceItIsInOne()
	{
		// Arrange
		SetupWindowsBuilder();
		var view = await InvokeOnMainThreadAsync(() => new PlayReadyPlayerElement { Width = 480, Height = 270 });
		var isInWindowBeforeItIsShown = await InvokeOnMainThreadAsync(() => view.TryGetWindowHandle(out _));

		await HostAsync(view, window =>
		{
			// Act
			var isInWindow = view.TryGetWindowHandle(out var windowHandle);

			// Assert
			Assert.False(isInWindowBeforeItIsShown);
			Assert.True(isInWindow);
			Assert.Equal(WinMediaWindowing.GetHandle(window), windowHandle);
			return Task.CompletedTask;
		});
	}
}
