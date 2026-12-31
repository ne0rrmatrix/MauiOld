using CommunityToolkit.Maui.PlayReady;
using AppBarButton = Microsoft.UI.Xaml.Controls.AppBarButton;
using Visibility = Microsoft.UI.Xaml.Visibility;

namespace CommunityToolkit.Maui.DeviceTests;

// The WinUI control of the CommunityToolkit.Maui.MediaElement.PlayReady package on its own, without a MediaElement and its transport controls style.
[Category(TestCategory.ProtectedMediaWindows)]
[Collection(TestCollections.DisableParallelization)]
public class PlayReadyPlayerElementWindowsTests : WinMediaTestBase
{
	static PlayReadyMediaSource NewSource(Uri manifestUrl) => new()
	{
		ManifestUrl = manifestUrl,
		LicenseServerUrl = new Uri("https://license.example.com/playready"),
	};

	async Task RunWithElementAsync(Func<PlayReadyPlayerElement, Task> body)
	{
		SetupWindowsBuilder();
		var element = await InvokeOnMainThreadAsync(() => new PlayReadyPlayerElement { Width = 640, Height = 360 });
		try
		{
			await HostAsync(element, _ => body(element));
		}
		finally
		{
			await InvokeOnMainThreadAsync(element.Dispose);
		}
	}

	[Fact]
	public Task TheDefaultControlsOfWinUIRequestWhatTheAppHasToDo() => RunWithElementAsync(async element =>
	{
		// Arrange
		var fullScreenRequestCount = 0;
		var pictureInPictureRequestCount = 0;
		var changedByUserCount = 0;
		element.FullScreenRequested += (_, _) => fullScreenRequestCount++;
		element.PictureInPictureRequested += (_, _) => pictureInPictureRequestCount++;
		element.IsMutedChangedByUser += (_, _) => changedByUserCount++;
		AppBarButton? FindButton(string name) => PlayReadyMediaPlayerWindowsTests.FindButton(element, name);
		await AssertionExtensions.AssertEventually(() => FindButton("FullWindowButton") is { ActualWidth: > 0 }, 5000, 50, "The template of the controls never loaded.");

		// Act
		WinMediaAutomation.Invoke(Assert.IsType<AppBarButton>(FindButton("FullWindowButton")));

		// Assert
		await AssertionExtensions.AssertEventually(() => fullScreenRequestCount is 1, 5000, 50, "The button did not request full screen.");
		Assert.Equal(0, pictureInPictureRequestCount);
		Assert.Equal(Visibility.Collapsed, Assert.IsType<AppBarButton>(FindButton("PictureInPictureButton")).Visibility);

		// Act
		element.IsPictureInPictureButtonShown = true;
		await AssertionExtensions.AssertEventually(() => FindButton("PictureInPictureButton") is { ActualWidth: > 0 }, 5000, 50, "The picture-in-picture button never appeared.");
		WinMediaAutomation.Invoke(Assert.IsType<AppBarButton>(FindButton("PictureInPictureButton")));

		// Assert
		await AssertionExtensions.AssertEventually(() => pictureInPictureRequestCount is 1, 5000, 50, "The button did not request picture-in-picture.");
		Assert.Equal(1, fullScreenRequestCount);

		// Act
		element.IsMuted = true;

		// Assert
		Assert.Equal(0, changedByUserCount);

		// Act
		var volumeFlyoutContent = await PlayReadyMediaPlayerWindowsTests.OpenVolumeFlyoutAsync(element);
		WinMediaAutomation.Invoke(Assert.IsType<AppBarButton>(volumeFlyoutContent.FindName("AudioMuteButton")));

		// Assert
		await AssertionExtensions.AssertEventually(() => changedByUserCount is 1, 5000, 50, "The change of the user was not reported.");
		Assert.False(element.IsMuted);
	});

	[Fact]
	public Task AnOpeningEndsWhenTheElementOpensOtherMedia() => RunWithElementAsync(async element =>
	{
		// Arrange
		var releaseSource = new TaskCompletionSource();
		await using var server = new WinMediaHttpServer
		{
			Handler = request => request.Path.Contains("slow", StringComparison.Ordinal)
				? new WinMediaResponse { ReleaseTask = releaseSource.Task }
				: WinMediaResponse.NotFound(),
		}.Start();

		try
		{
			// Act
			var slowOpeningTask = element.OpenAsync(NewSource(server.UriFor("slow.mpd")), CancellationToken.None);
			await AssertionExtensions.AssertEventually(() => server.Requests.Count is 1, 5000, 50, "The first manifest was never requested.");
			var nextOpeningTask = element.OpenAsync(NewSource(server.UriFor("missing.mpd")), CancellationToken.None);

			// Assert
			await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slowOpeningTask);
			var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => nextOpeningTask);
			Assert.Contains("127.0.0.1", exception.Message, StringComparison.Ordinal);
			Assert.Equal(PlayReadyPlaybackState.None, element.State);
		}
		finally
		{
			releaseSource.SetResult();
		}
	});

	[Fact]
	public Task AnOpeningEndsWhenTheElementIsDisposed() => RunWithElementAsync(async element =>
	{
		// Arrange
		var releaseSource = new TaskCompletionSource();
		await using var server = new WinMediaHttpServer { Handler = _ => new WinMediaResponse { ReleaseTask = releaseSource.Task } }.Start();
		try
		{
			var openingTask = element.OpenAsync(NewSource(server.UriFor("slow.mpd")), CancellationToken.None);
			await AssertionExtensions.AssertEventually(() => server.Requests.Count is 1, 5000, 50, "The manifest was never requested.");

			// Act
			element.Dispose();

			// Assert
			await Assert.ThrowsAnyAsync<OperationCanceledException>(() => openingTask);
			await Assert.ThrowsAsync<ObjectDisposedException>(() => element.OpenAsync(NewSource(server.UriFor("other.mpd")), CancellationToken.None));
		}
		finally
		{
			releaseSource.SetResult();
		}
	});
}
