using CommunityToolkit.Maui.Core;
using CommunityToolkit.Maui.PlayReady;
using CommunityToolkit.Maui.PlayReady.PlaybackTests;
using CommunityToolkit.Maui.Views;
using Visibility = Microsoft.UI.Xaml.Visibility;

namespace CommunityToolkit.Maui.DeviceTests;

// Plays Axinom's public PlayReady test media in a MediaElement with the CommunityToolkit.Maui.MediaElement.PlayReady package and a license from
// Axinom's test server, so it needs the network.
[Category(TestCategory.PlayReadyPlaybackWindows)]
[Collection(TestCollections.DisableParallelization)]
public class PlayReadyPlaybackWindowsTests : WinMediaTestBase
{
	const int openTimeoutMilliseconds = 60000;

	static readonly AxinomTestVector testVector = new();

	static async Task RequireTestServersAsync()
	{
		DeviceTestCapabilities.SkipIfDeclaredMissing(DeviceTestCapabilities.PlayReadyTestServers);
		string? unavailableReason = null;
		try
		{
			using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
			using var response = await httpClient.GetAsync(testVector.ManifestUrl);
			response.EnsureSuccessStatusCode();
		}
		catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
		{
			unavailableReason = $"The PlayReady test media could not be reached: {ex.Message}";
		}

		DeviceTestCapabilities.Require(DeviceTestCapabilities.PlayReadyTestServers, unavailableReason);
	}

	static UriMediaSource NewTestSource(bool hasLicenseToken = true)
	{
		var drmConfiguration = new DrmConfiguration { Scheme = DrmScheme.PlayReady, LicenseServerUrl = testVector.LicenseServerUrl };
		if (hasLicenseToken)
		{
			foreach (var (name, value) in testVector.LicenseRequestHeaders)
			{
				drmConfiguration.LicenseRequestHeaders[name] = value;
			}
		}

		return new UriMediaSource { Uri = testVector.ManifestUrl, DrmConfiguration = drmConfiguration };
	}

	async Task RunInThePageAsync(MediaElement view, Func<Task> body)
	{
		SetupBuilder(builder =>
		{
			builder.ConfigureMauiHandlers(handlers => handlers.AddHandler<MediaElement, WinMediaHandler>());
			builder.UseMauiCommunityToolkitMediaElementPlayReady();
		});
		await RequireMediaPlayerAsync();
		await RequireTestServersAsync();

		var handler = await ConnectAsync(view);
		await InvokeOnMainThreadAsync(() =>
		{
			handler.MauiView.Width = 640;
			handler.MauiView.Height = 360;
		});
		await HostAsync(handler.MauiView, _ => body());
	}

	[Fact]
	public async Task ProtectedMediaOpensPlaysSeeksAndEnds()
	{
		// Arrange
		var view = NewMediaElement(view =>
		{
			view.ShouldAutoPlay = true;
			view.ShouldMute = true;
		});
		var failures = RecordFailures(view);
		var openedCount = 0;
		var endedCount = 0;
		view.MediaOpened += (_, _) => openedCount++;
		view.MediaEnded += (_, _) => endedCount++;

		void AssertNothingFailed() => Assert.Empty(failures.Select(f => f.ErrorMessage));

		await RunInThePageAsync(view, async () =>
		{
			// Act
			view.Source = NewTestSource();
			await WaitUntilOnUiAsync(() => view.Position > TimeSpan.FromSeconds(3) || failures.Any(), "The protected media never played 3 s.", openTimeoutMilliseconds);

			// Assert
			AssertNothingFailed();
			Assert.Equal(1, openedCount);
			Assert.Equal(MediaElementState.Playing, view.CurrentState);
			Assert.InRange(view.Duration, TimeSpan.FromSeconds(733), TimeSpan.FromSeconds(735));
			Assert.Equal((1920, 1080), (view.MediaWidth, view.MediaHeight));

			// Act
			view.Pause();

			// Assert
			await WaitUntilOnUiAsync(() => view.CurrentState is MediaElementState.Paused, "Pause did not pause the protected media.");

			// Act
			await view.SeekTo(view.Duration - TimeSpan.FromSeconds(4));
			view.Play();
			await WaitUntilOnUiAsync(() => endedCount > 0 || failures.Any(), "The protected media never ended after a seek to its last 4 s.", openTimeoutMilliseconds);

			// Assert
			AssertNothingFailed();
			Assert.Equal(1, endedCount);
			Assert.Equal(1, openedCount);
			Assert.InRange(view.Position, view.Duration - TimeSpan.FromSeconds(1), view.Duration + TimeSpan.FromSeconds(1));
		});
	}

	[Fact]
	public async Task ProtectedMediaThatLoopsPlaysFromItsStartAgainWithoutEndingUntilLoopingIsTurnedOff()
	{
		// Arrange
		var view = NewMediaElement(view =>
		{
			view.ShouldAutoPlay = true;
			view.ShouldMute = true;
			view.ShouldLoopPlayback = true;
		});
		var failures = RecordFailures(view);
		var endedCount = 0;
		var states = new List<MediaElementState>();
		view.MediaEnded += (_, _) => endedCount++;
		view.StateChanged += (_, e) => states.Add(e.NewState);

		await RunInThePageAsync(view, async () =>
		{
			view.Source = NewTestSource();
			await WaitUntilOnUiAsync(() => view.Position > TimeSpan.FromSeconds(1) || failures.Any(), "The protected media never played.", openTimeoutMilliseconds);
			states.Clear();

			// Act
			await view.SeekTo(view.Duration - TimeSpan.FromSeconds(4));
			await WaitUntilOnUiAsync(() => view.Position > view.Duration - TimeSpan.FromSeconds(3) || failures.Any(), "The protected media never played near its end.", openTimeoutMilliseconds);
			await WaitUntilOnUiAsync(() => (view.Position > TimeSpan.FromSeconds(1) && view.Position < TimeSpan.FromSeconds(20)) || failures.Any(), "The protected media never played from its start again.", openTimeoutMilliseconds);

			// Assert
			Assert.Empty(failures.Select(f => f.ErrorMessage));
			Assert.Equal(0, endedCount);
			Assert.Equal(MediaElementState.Playing, view.CurrentState);
			Assert.DoesNotContain(MediaElementState.Stopped, states);
			Assert.DoesNotContain(MediaElementState.Paused, states);

			// Act
			view.ShouldLoopPlayback = false;
			await view.SeekTo(view.Duration - TimeSpan.FromSeconds(4));
			await WaitUntilOnUiAsync(() => endedCount > 0 || failures.Any(), "The protected media never ended once it no longer looped.", openTimeoutMilliseconds);

			// Assert
			Assert.Empty(failures.Select(f => f.ErrorMessage));
			Assert.Equal(1, endedCount);
		});
	}

	[Fact]
	public async Task TheTransportControlsOfProtectedMediaAreShownOnlyWhenTheMediaElementShowsThem()
	{
		// Arrange
		var view = NewMediaElement(view => view.ShouldShowPlaybackControls = false);
		var failures = RecordFailures(view);

		await RunInThePageAsync(view, async () =>
		{
			PlayReadyVideoView? FindVideoView() => ((WinMediaHandler?)view.Handler)?.MauiView.Children.OfType<PlayReadyVideoView>().FirstOrDefault();
			Visibility? GetControlsVisibility() => FindVideoView()?.Children.OfType<DrmTransportOverlay>().Single().Visibility;

			// Act
			view.Source = NewTestSource();
			await WaitUntilOnUiAsync(() => FindVideoView() is not null || failures.Any(), "The view of the protected media was never shown.", openTimeoutMilliseconds);

			// Assert
			Assert.Empty(failures.Select(f => f.ErrorMessage));
			Assert.Equal(Visibility.Collapsed, GetControlsVisibility());

			// Act
			view.ShouldShowPlaybackControls = true;

			// Assert
			Assert.Equal(Visibility.Visible, GetControlsVisibility());
		});
	}

	[Fact]
	public async Task ALicenseThatTheServerRefusesFailsTheMediaAndNamesTheServerOnly()
	{
		// Arrange
		var view = NewMediaElement();
		var failures = RecordFailures(view);

		await RunInThePageAsync(view, async () =>
		{
			// Act
			view.Source = NewTestSource(hasLicenseToken: false);
			await WaitUntilOnUiAsync(failures.Any, "The refused license never raised MediaFailed.", openTimeoutMilliseconds);

			// Assert
			var message = Assert.Single(failures).ErrorMessage;
			Assert.Contains(testVector.LicenseServerUrl.Host, message, StringComparison.Ordinal);
			Assert.DoesNotContain(testVector.LicenseServerUrl.AbsolutePath, message, StringComparison.Ordinal);
			Assert.Equal(MediaElementState.Failed, view.CurrentState);
		});
	}

	[Fact]
	public async Task ProtectedMediaPlaysAfterOtherProtectedMediaWasReplacedWhileItOpened()
	{
		// Arrange
		var view = NewMediaElement(view =>
		{
			view.ShouldAutoPlay = true;
			view.ShouldMute = true;
		});
		var failures = RecordFailures(view);

		await RunInThePageAsync(view, async () =>
		{
			view.Source = NewTestSource();
			await WaitUntilOnUiAsync(() => view.CurrentState is MediaElementState.Opening, "The first protected media never started to open.");

			// Act
			view.Source = NewTestSource();
			await WaitUntilOnUiAsync(() => view.Position > TimeSpan.FromSeconds(2) || failures.Any(), "The second protected media never played 2 s.", openTimeoutMilliseconds);

			// Assert
			Assert.Empty(failures.Select(f => f.ErrorMessage));
			Assert.Equal(MediaElementState.Playing, view.CurrentState);
		});
	}
}
