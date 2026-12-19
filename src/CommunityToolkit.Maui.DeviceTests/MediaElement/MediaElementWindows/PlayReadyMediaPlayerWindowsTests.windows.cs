using CommunityToolkit.Maui.PlayReady;
using CommunityToolkit.Maui.Primitives;
using AppBarButton = Microsoft.UI.Xaml.Controls.AppBarButton;
using DependencyObject = Microsoft.UI.Xaml.DependencyObject;
using VisualTreeHelper = Microsoft.UI.Xaml.Media.VisualTreeHelper;

namespace CommunityToolkit.Maui.DeviceTests;

// The managed parts of the CommunityToolkit.Maui.MediaElement.PlayReady package that need neither a license server nor a PlayReady CDM.
[Category(TestCategory.ProtectedMediaWindows)]
[Collection(TestCollections.DisableParallelization)]
public class PlayReadyMediaPlayerWindowsTests : WinMediaTestBase
{
	static AppBarButton? FindFullScreenButton(DependencyObject parent)
	{
		for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
		{
			var child = VisualTreeHelper.GetChild(parent, i);
			if (child is AppBarButton { Name: "FullWindowButton" } button)
			{
				return button;
			}

			if (FindFullScreenButton(child) is AppBarButton descendant)
			{
				return descendant;
			}
		}

		return null;
	}

	// The controls share the template of the MediaElement's controls, in which WinUI names every button except this one: without the name, Narrator
	// reads only "app bar button" and hovering shows no tooltip (#3499).
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task TheFullScreenButtonIsNamedForWhatItOffersAlsoWhenTheStateWasSetBeforeTheTemplateLoaded(bool isShownFullScreenBeforeTheTemplateLoads)
	{
		// Arrange
		SetupWindowsBuilder();
		await RequireMediaPlayerAsync();
		var handler = await ConnectAsync(NewMediaElement());
		var enterFullScreenText = CustomTransportControls.LoadEnterFullScreenText();
		var exitFullScreenText = CustomTransportControls.LoadExitFullScreenText();
		Assert.NotEqual(enterFullScreenText, exitFullScreenText);
		var controls = await InvokeOnMainThreadAsync(() => new DrmTransportOverlay(enterFullScreenText, exitFullScreenText)
		{
			Style = handler.MauiView.TransportControlsStyle,
			Width = 480,
			Height = 270,
		});
		await InvokeOnMainThreadAsync(() => controls.UpdateFullScreenButton(isShownFullScreenBeforeTheTemplateLoads));

		await HostAsync(controls, async _ =>
		{
			// Act
			await AssertionExtensions.AssertEventually(() => FindFullScreenButton(controls) is not null, 5000, 50, "The template of the controls never loaded.");

			// Assert
			AssertTheButtonOffersToLeaveFullScreen(isShownFullScreenBeforeTheTemplateLoads);

			// Act
			controls.UpdateFullScreenButton(!isShownFullScreenBeforeTheTemplateLoads);

			// Assert
			AssertTheButtonOffersToLeaveFullScreen(!isShownFullScreenBeforeTheTemplateLoads);
		});

		void AssertTheButtonOffersToLeaveFullScreen(bool isLeaveOffered)
		{
			var button = Assert.IsType<AppBarButton>(FindFullScreenButton(controls));
			var expectedText = isLeaveOffered ? exitFullScreenText : enterFullScreenText;
			Assert.Equal(expectedText, WinMediaAutomation.GetName(button));
			Assert.Equal(expectedText, WinMediaAutomation.GetToolTipText(button));
			Assert.Equal(isLeaveOffered, button.Icon is Microsoft.UI.Xaml.Controls.SymbolIcon { Symbol: Microsoft.UI.Xaml.Controls.Symbol.BackToWindow });
		}
	}

	[Theory]
	[InlineData(-10, 60, 0)]
	[InlineData(30, 60, 30)]
	[InlineData(60, 60, 60)]
	[InlineData(85, 60, 60)]
	[InlineData(85, 0, 85)]
	public void ASeekStaysInsideTheMediaOnceItsDurationIsKnown(int positionSeconds, int durationSeconds, int expectedSeconds)
	{
		// Act
		var position = PlayReadyMediaPlayer.ClampToTheMedia(TimeSpan.FromSeconds(positionSeconds), TimeSpan.FromSeconds(durationSeconds));

		// Assert
		Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), position);
	}
}
