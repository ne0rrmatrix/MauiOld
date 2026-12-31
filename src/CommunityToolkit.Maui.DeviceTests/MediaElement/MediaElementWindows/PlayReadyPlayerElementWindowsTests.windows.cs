using CommunityToolkit.Maui.PlayReady;
using AppBarButton = Microsoft.UI.Xaml.Controls.AppBarButton;
using Visibility = Microsoft.UI.Xaml.Visibility;

namespace CommunityToolkit.Maui.DeviceTests;

// The WinUI control of the CommunityToolkit.Maui.MediaElement.PlayReady package on its own, without a MediaElement and its transport controls style.
[Category(TestCategory.ProtectedMediaWindows)]
[Collection(TestCollections.DisableParallelization)]
public class PlayReadyPlayerElementWindowsTests : WinMediaTestBase
{
	const string clearManifestWithCaptions = """
		<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT8S">
		  <Period>
		    <AdaptationSet contentType="video" codecs="avc1.640028">
		      <Representation id="video"><SegmentTemplate duration="4" initialization="video/init.mp4" media="video/$Number$.m4s" /></Representation>
		    </AdaptationSet>
		    <AdaptationSet contentType="text" codecs="wvtt" lang="en">
		      <Representation id="captions"><SegmentTemplate duration="4" initialization="captions/init.mp4" media="captions/$Number$.m4s" /></Representation>
		    </AdaptationSet>
		  </Period>
		</MPD>
		""";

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
	public Task TheHeadersOfTheAppAreSentForTheManifestTheMediaAndTheCaptions() => RunWithElementAsync(async element =>
	{
		// Arrange: the video never arrives, so nothing plays
		var releaseSource = new TaskCompletionSource();
		await using var server = new WinMediaHttpServer
		{
			Handler = request => request.Path switch
			{
				"/movie.mpd" => WinMediaResponse.Text(clearManifestWithCaptions, "application/dash+xml"),
				"/video/init.mp4" => new WinMediaResponse { ReleaseTask = releaseSource.Task },
				_ => WinMediaResponse.NotFound()
			},
		}.Start();
		var headers = new Dictionary<string, string> { ["Authorization"] = "Bearer media-token", ["X-Playback-Session"] = "42" };
		var source = NewSource(server.UriFor("movie.mpd")) with { MediaRequestHeaders = headers };
		bool HasRequested(string path) => server.Requests.Any(r => r.Path == path);
		await AssertionExtensions.AssertEventually(() => PlayReadyMediaPlayerWindowsTests.FindButton(element, "CCSelectionButton") is not null, 5000, 50, "The template of the controls never loaded.");

		try
		{
			// Act
			await element.OpenAsync(source, CancellationToken.None);
			await AssertionExtensions.AssertEventually(() => HasRequested("/video/init.mp4"), 30000, 50, "The video was never requested.");
			PlayReadyMediaPlayerWindowsTests.SelectTrack(Assert.Single(await PlayReadyMediaPlayerWindowsTests.OpenTrackMenuAsync(element.Overlay, "CCSelectionButton")));
			await AssertionExtensions.AssertEventually(() => HasRequested("/captions/init.mp4"), 5000, 50, "The captions were never requested.");

			// Assert
			foreach (var path in new[] { "/movie.mpd", "/video/init.mp4", "/captions/init.mp4" })
			{
				var request = server.Requests.First(r => r.Path == path);
				Assert.All(headers, header => Assert.Equal(header.Value, request.Header(header.Key)));
			}
		}
		finally
		{
			releaseSource.SetResult();
		}
	});

	[Fact]
	public Task ARedirectedManifestSendsTheTokenOfTheAppToNoOtherServer() => RunWithElementAsync(async element =>
	{
		// Arrange: the video never arrives, so nothing plays
		var releaseSource = new TaskCompletionSource();
		await using var otherServer = new WinMediaHttpServer
		{
			Handler = request => request.Path switch
			{
				"/a/b/movie.mpd" => WinMediaResponse.Text(clearManifestWithCaptions, "application/dash+xml"),
				"/a/b/video/init.mp4" => new WinMediaResponse { ReleaseTask = releaseSource.Task },
				_ => WinMediaResponse.NotFound()
			},
		}.Start();
		var redirectedUrl = otherServer.UriFor("a/b/movie.mpd");
		await using var server = new WinMediaHttpServer
		{
			Handler = _ => new WinMediaResponse { StatusCode = 302, ReasonPhrase = "Found", Headers = [("Location", redirectedUrl.AbsoluteUri)] },
		}.Start();
		var headers = new Dictionary<string, string> { ["authorization"] = "Bearer media-token", ["X-Playback-Session"] = "42" };
		var source = NewSource(server.UriFor("movie.mpd")) with { MediaRequestHeaders = headers };
		bool HasRequested(string path) => otherServer.Requests.Any(r => r.Path == path);
		await AssertionExtensions.AssertEventually(() => PlayReadyMediaPlayerWindowsTests.FindButton(element, "CCSelectionButton") is not null, 5000, 50, "The template of the controls never loaded.");

		try
		{
			// Act
			await element.OpenAsync(source, CancellationToken.None);
			await AssertionExtensions.AssertEventually(() => HasRequested("/a/b/video/init.mp4"), 30000, 50, "The video was never requested beside the manifest.");
			PlayReadyMediaPlayerWindowsTests.SelectTrack(Assert.Single(await PlayReadyMediaPlayerWindowsTests.OpenTrackMenuAsync(element.Overlay, "CCSelectionButton")));
			await AssertionExtensions.AssertEventually(() => HasRequested("/a/b/captions/init.mp4"), 5000, 50, "The captions were never requested beside the manifest.");

			// Assert
			Assert.Equal("Bearer media-token", Assert.Single(server.Requests).Header("Authorization"));
			Assert.All(otherServer.Requests, request => Assert.Equal(("42", null), (request.Header("X-Playback-Session"), request.Header("Authorization"))));
		}
		finally
		{
			releaseSource.SetResult();
		}
	});

	[Fact]
	public Task SkippingForwardAgainWhileTheFirstSeekIsPendingMovesTwoSteps() => RunWithElementAsync(async element =>
	{
		// Arrange: the video never arrives, so no seek is applied and nothing plays
		var releaseSource = new TaskCompletionSource();
		await using var server = new WinMediaHttpServer
		{
			Handler = request => request.Path switch
			{
				"/movie.mpd" => WinMediaResponse.Text(clearManifestWithCaptions.Replace("PT8S", "PT3M", StringComparison.Ordinal), "application/dash+xml"),
				"/video/init.mp4" => new WinMediaResponse { ReleaseTask = releaseSource.Task },
				_ => WinMediaResponse.NotFound()
			},
		}.Start();
		AppBarButton FindButton(string name) => Assert.IsType<AppBarButton>(PlayReadyMediaPlayerWindowsTests.FindButton(element, name));
		await AssertionExtensions.AssertEventually(() => PlayReadyMediaPlayerWindowsTests.FindButton(element, "SkipForwardButton") is not null, 5000, 50, "The template of the controls never loaded.");

		try
		{
			await element.OpenAsync(NewSource(server.UriFor("movie.mpd")), CancellationToken.None);
			await AssertionExtensions.AssertEventually(() => server.Requests.Any(r => r.Path is "/video/init.mp4"), 30000, 50, "The video was never requested.");

			// Act
			WinMediaAutomation.Invoke(FindButton("SkipForwardButton"));
			WinMediaAutomation.Invoke(FindButton("SkipForwardButton"));

			// Assert
			await AssertionExtensions.AssertEventually(() => element.Position == TimeSpan.FromSeconds(60), 5000, 50, "The second step did not start where the first one goes.");

			// Act
			element.Seek(element.Position + TimeSpan.FromSeconds(10));
			element.Seek(element.Position + TimeSpan.FromSeconds(10));

			// Assert
			Assert.Equal(TimeSpan.FromSeconds(80), element.Position);

			// Act
			WinMediaAutomation.Invoke(FindButton("SkipBackwardButton"));

			// Assert
			await AssertionExtensions.AssertEventually(() => element.Position == TimeSpan.FromSeconds(70), 5000, 50, "The step back did not start where the last seek goes.");
			await Task.Delay(300);
			Assert.Equal(TimeSpan.FromSeconds(70), element.Position);
		}
		finally
		{
			releaseSource.SetResult();
		}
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
