using System.Runtime.CompilerServices;
using CommunityToolkit.Maui.Core;
using CommunityToolkit.Maui.PlayReady;
using CommunityToolkit.Maui.PlayReady.PlaybackTests;
using CommunityToolkit.Maui.Views;
using Visibility = Microsoft.UI.Xaml.Visibility;

namespace CommunityToolkit.Maui.DeviceTests;

// Only holds its player weakly, so that a test can see whether anything else still holds it
sealed class WeaklyReferencingPlayReadyPlayerFactory : IProtectedMediaPlayerFactory
{
	readonly PlayReadyMediaPlayerFactory factory = new();

	public WeakReference? Player { get; private set; }

	public bool CanPlay(DrmScheme scheme) => factory.CanPlay(scheme);

	public async Task<IProtectedMediaPlayer> CreateAsync(ProtectedMediaRequest request, IProtectedMediaPlayerHost host, CancellationToken token)
	{
		var player = await factory.CreateAsync(request, host, token);
		Player = new WeakReference(player);
		return player;
	}
}

// Plays Axinom's public PlayReady test media in a MediaElement with the CommunityToolkit.Maui.MediaElement.PlayReady package and a license from
// Axinom's test server, so it needs the network.
[Category(TestCategory.PlayReadyPlaybackWindows)]
[Collection(TestCollections.DisableParallelization)]
public class PlayReadyPlaybackWindowsTests : WinMediaTestBase
{
	const int openTimeoutMilliseconds = 60000;

	static readonly AxinomTestVector testVector = new();

	static async Task RequireTestServersAsync(params IReadOnlyList<TestVector> vectors)
	{
		DeviceTestCapabilities.SkipIfDeclaredMissing(DeviceTestCapabilities.PlayReadyTestServers);
		string? unavailableReason = null;
		try
		{
			using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
			foreach (var vector in vectors)
			{
				using var response = await httpClient.GetAsync(vector.ManifestUrl);
				response.EnsureSuccessStatusCode();
			}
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

	// Its video goes up to 4096 x 1828, and becomes better than 1280 x 720 after some seconds on a fast connection
	static readonly MicrosoftTestVector testVectorWhoseLicenseAllows720p = new("maxres:1280x720,allowunknownhd:true");

	static UriMediaSource NewTestSourceWhoseLicenseAllows720p() => new()
	{
		Uri = testVectorWhoseLicenseAllows720p.ManifestUrl,
		DrmConfiguration = new DrmConfiguration { Scheme = DrmScheme.PlayReady, LicenseServerUrl = testVectorWhoseLicenseAllows720p.LicenseServerUrl },
	};

	Task RunInThePageAsync(MediaElement view, Func<Task> body, IProtectedMediaPlayerFactory? factory = null) => RunInThePageAsync([view], body, factory);

	async Task RunInThePageAsync(IReadOnlyList<MediaElement> views, Func<Task> body, IProtectedMediaPlayerFactory? factory = null)
	{
		SetupBuilder(builder =>
		{
			builder.ConfigureMauiHandlers(handlers => handlers.AddHandler<MediaElement, WinMediaHandler>());
			if (factory is null)
			{
				builder.UseMauiCommunityToolkitMediaElementPlayReady();
			}
			else
			{
				builder.Services.AddSingleton(factory);
			}
		});
		await RequireMediaPlayerAsync();
		await RequireTestServersAsync(testVector);

		var handlers = new List<WinMediaHandler>();
		foreach (var view in views)
		{
			handlers.Add(await ConnectAsync(view));
		}

		var page = await InvokeOnMainThreadAsync(() =>
		{
			var panel = new Microsoft.UI.Xaml.Controls.StackPanel();
			foreach (var handler in handlers)
			{
				handler.MauiView.Width = 640;
				handler.MauiView.Height = 360;
				panel.Children.Add(handler.MauiView);
			}

			return panel;
		});
		await HostAsync(page, _ => body());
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

	// Without a MediaElement, which makes a new player for each source
	[Fact]
	public async Task OnePlayerElementPlaysTwoMediaInTurnAndKeepsItsVolumeAndSpeed()
	{
		// Arrange
		SetupWindowsBuilder();
		TestVector[] vectors = [testVector, new MicrosoftTestVector("allowunknownhd:true")];
		await RequireTestServersAsync(vectors);
		PlayReadyMediaSource[] sources = [.. vectors.Select(vector => new PlayReadyMediaSource
		{
			ManifestUrl = vector.ManifestUrl,
			LicenseServerUrl = vector.LicenseServerUrl,
			LicenseRequestHeaders = vector.LicenseRequestHeaders,
		})];
		List<string> failures = [];
		List<(int Width, int Height)> openedSizes = [];
		var element = await InvokeOnMainThreadAsync(() => new PlayReadyPlayerElement { Width = 640, Height = 360, Volume = 0.1, Speed = 1.5 });

		await HostAsync(element, async _ =>
		{
			element.MediaFailed += (_, message) => failures.Add(message);
			element.MediaOpened += (_, _) => openedSizes.Add((element.VideoWidth, element.VideoHeight));

			foreach (var source in sources)
			{
				// Act
				await element.OpenAsync(source);

				// Assert
				Assert.Equal(TimeSpan.Zero, element.Position);
				await WaitUntilOnUiAsync(() => element.Position > TimeSpan.FromSeconds(2) || failures.Count > 0, $"{source.ManifestUrl.Host} never played 2 s.", openTimeoutMilliseconds);
				Assert.Empty(failures);
				Assert.Equal(PlayReadyPlaybackState.Playing, element.State);
			}

			Assert.Equal(2, openedSizes.Count);
			Assert.NotEqual(openedSizes[0], openedSizes[1]);
			Assert.Equal((0.1, 1.5), (element.Volume, element.Speed));

			// Act
			element.Close();

			// Assert
			Assert.Equal((PlayReadyPlaybackState.None, TimeSpan.Zero, 0), (element.State, element.Duration, element.VideoWidth));
		});
		await InvokeOnMainThreadAsync(element.Dispose);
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
			PlayReadyPlayerElement? FindVideoView() => ((WinMediaHandler?)view.Handler)?.MauiView.Children.OfType<PlayReadyPlayerElement>().FirstOrDefault();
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
	public async Task ProtectedMediaPlaysOnWhenItsLicenseDoesNotAllowTheBetterQualities()
	{
		// Arrange
		await RequireTestServersAsync(testVectorWhoseLicenseAllows720p);
		var view = NewMediaElement(view =>
		{
			view.ShouldAutoPlay = true;
			view.ShouldMute = true;
		});
		var failures = RecordFailures(view);
		var openedCount = 0;
		var positionsOfTheInterruptions = new List<TimeSpan>();
		view.MediaOpened += (_, _) => openedCount++;
		view.StateChanged += (_, e) =>
		{
			if (e.NewState is MediaElementState.Buffering)
			{
				positionsOfTheInterruptions.Add(view.Position);
			}
		};

		await RunInThePageAsync(view, async () =>
		{
			// Act
			view.Source = NewTestSourceWhoseLicenseAllows720p();
			await WaitUntilOnUiAsync(() => positionsOfTheInterruptions.Count > 0 || failures.Any(), "The video never became better than the license allows.", openTimeoutMilliseconds);

			// It would try a better quality after about 10 s
			await WaitUntilOnUiAsync(() => failures.Any() || view.Position > positionsOfTheInterruptions[^1] + TimeSpan.FromSeconds(15), "The protected media never played on for 15 s.", 2 * openTimeoutMilliseconds);

			// Assert: at most one interruption for the sizes above 1080p and one for those above 720p
			Assert.Empty(failures.Select(f => f.ErrorMessage));
			Assert.InRange(positionsOfTheInterruptions.Count, 1, 2);
			Assert.All(positionsOfTheInterruptions, position => Assert.True(position > TimeSpan.FromSeconds(2), $"It was interrupted at {position}."));
			Assert.Equal(MediaElementState.Playing, view.CurrentState);
			Assert.Equal(1, openedCount);
		});
	}

	[Fact]
	public async Task ProtectedMediaIsBufferingWhileTheNetworkIsDownAndPlaysOnFromThereAfterwards()
	{
		// Arrange
		await using var proxy = new SegmentProxy(testVector);
		var source = NewTestSource();
		source.Uri = new Uri(proxy.BaseUrl + "manifest.mpd");
		var view = NewMediaElement(view =>
		{
			view.ShouldAutoPlay = true;
			view.ShouldMute = true;
		});
		var failures = RecordFailures(view);
		var states = new List<MediaElementState>();
		view.StateChanged += (_, e) => states.Add(e.NewState);

		await RunInThePageAsync(view, async () =>
		{
			view.Source = source;
			await WaitUntilOnUiAsync(() => view.Position > TimeSpan.FromSeconds(1) || failures.Any(), "The protected media never played 1 s.", openTimeoutMilliseconds);
			states.Clear();

			// Act
			proxy.Fault = NetworkFault.ConnectionLost;
			await WaitUntilOnUiAsync(() => view.CurrentState is MediaElementState.Buffering || failures.Any(), "The protected media never waited for the network.", openTimeoutMilliseconds);
			var position = view.Position;
			proxy.Fault = null;
			await WaitUntilOnUiAsync(() => view.Position > position + TimeSpan.FromSeconds(2) || failures.Any(), "The protected media did not play on after the network was back.", openTimeoutMilliseconds);

			// Assert
			Assert.Empty(failures.Select(f => f.ErrorMessage));
			Assert.Equal([MediaElementState.Buffering, MediaElementState.Playing], states);
			Assert.InRange(view.Position, position + TimeSpan.FromSeconds(2), position + TimeSpan.FromSeconds(4));
		});
	}

	[Fact]
	public async Task ABroadcastOpensNearLiveSeeksWithinWhatItsServerOffersAndEnds()
	{
		// Arrange
		var broadcast = new BroadcastTestVector { SecondsOnAirAtStart = 100, WindowSeconds = 40 };
		await using var proxy = new SegmentProxy(broadcast);
		var source = NewTestSource();
		source.Uri = new Uri(proxy.BaseUrl + "manifest.mpd");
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

		Task PlayFromAsync(TimeSpan position, string failureMessage) =>
			WaitUntilOnUiAsync(() => (view.CurrentState is MediaElementState.Playing && view.Position > position) || failures.Any(), failureMessage, openTimeoutMilliseconds);

		await RunInThePageAsync(view, async () =>
		{
			// Act
			view.Source = source;
			await PlayFromAsync(TimeSpan.FromSeconds(25), "The broadcast never played near live.");

			// Assert
			Assert.Empty(failures.Select(f => f.ErrorMessage));
			Assert.Equal(1, openedCount);
			Assert.Equal(TimeSpan.Zero, view.Duration);
			Assert.InRange(view.Position, TimeSpan.FromSeconds(25), GetPositionOnAir(broadcast));

			// Act
			await view.SeekTo(TimeSpan.Zero);
			var oldestPosition = view.Position;
			await PlayFromAsync(oldestPosition + TimeSpan.FromSeconds(1), "The broadcast did not play on from its oldest point.");

			// Assert
			Assert.InRange(oldestPosition, GetPositionOnAir(broadcast) - TimeSpan.FromSeconds(broadcast.WindowSeconds + 12), GetPositionOnAir(broadcast) - TimeSpan.FromSeconds(broadcast.WindowSeconds - 8));

			// Act
			await view.SeekTo(TimeSpan.FromHours(1));
			var livePosition = view.Position;
			await PlayFromAsync(livePosition + TimeSpan.FromSeconds(1), "The broadcast did not play on from live.");

			// Assert
			Assert.InRange(livePosition, GetPositionOnAir(broadcast) - TimeSpan.FromSeconds(24), GetPositionOnAir(broadcast));

			// Act
			var end = TimeSpan.FromSeconds(broadcast.End() - broadcast.SecondsOnAirAtStart + broadcast.WindowSeconds);
			await WaitUntilOnUiAsync(() => endedCount > 0 || failures.Any(), "The broadcast never ended.", openTimeoutMilliseconds);

			// Assert
			Assert.Empty(failures.Select(f => f.ErrorMessage));
			Assert.Equal(1, endedCount);
			Assert.InRange(view.Position, end - TimeSpan.FromSeconds(1), end + TimeSpan.FromSeconds(1));

			// Act
			view.Play();
			await WaitUntilOnUiAsync(() => (view.CurrentState is MediaElementState.Playing && view.Position < end - TimeSpan.FromSeconds(8)) || failures.Any(), "The broadcast did not play again after its end.", openTimeoutMilliseconds);

			// Assert
			Assert.Empty(failures.Select(f => f.ErrorMessage));
			Assert.Equal((1, 1), (openedCount, endedCount));
		});
	}

	async Task RunWithABroadcastAsync(BroadcastTestVector broadcast, Func<MediaElement, SegmentProxy, List<MediaElementState>, Task> body, bool isLicenseServerBehindProxy = false)
	{
		await using var proxy = new SegmentProxy(broadcast);
		var source = NewTestSource();
		source.Uri = new Uri(proxy.BaseUrl + "manifest.mpd");
		if (isLicenseServerBehindProxy)
		{
			source.DrmConfiguration = new DrmConfiguration { Scheme = DrmScheme.PlayReady, LicenseServerUrl = proxy.LicenseServerUrl };
		}

		var view = NewMediaElement(view =>
		{
			view.ShouldAutoPlay = true;
			view.ShouldMute = true;
			view.ShouldShowPlaybackControls = true;
		});
		var failures = RecordFailures(view);
		var openedCount = 0;
		var states = new List<MediaElementState>();
		view.MediaOpened += (_, _) => openedCount++;
		view.StateChanged += (_, e) => states.Add(e.NewState);

		await RunInThePageAsync(view, async () =>
		{
			view.Source = source;
			await WaitUntilOnUiAsync(() => view.CurrentState is MediaElementState.Playing || failures.Any(), "The broadcast never played.", openTimeoutMilliseconds);
			Skip.If(broadcast.NeedsHardwareDrm && failures.Any(f => f.ErrorMessage.Contains("this PC does not support", StringComparison.Ordinal)), "This PC has no hardware DRM.");
			await body(view, proxy, states);

			Assert.Empty(failures.Select(f => f.ErrorMessage));
			Assert.Equal(1, openedCount);
		});
	}

	// The positions count from the oldest point that the server offered at the opening
	static TimeSpan GetPositionOnAir(BroadcastTestVector broadcast) =>
		TimeSpan.FromSeconds(broadcast.SecondsOnAir - broadcast.SecondsOnAirAtStart + broadcast.WindowSeconds);

	[Fact]
	public async Task TheLiveButtonPlaysABroadcastThatIsPausedBehindLiveWhereItIsLive()
	{
		// Arrange
		var broadcast = new BroadcastTestVector();
		await RunWithABroadcastAsync(broadcast, async (view, _, _) =>
		{
			var controls = PlayReadyMediaPlayerWindowsTests.GetDescendants(Assert.IsType<WinMediaHandler>(view.Handler).MauiView).OfType<DrmTransportOverlay>().Single();
			var liveButton = Assert.IsType<Microsoft.UI.Xaml.Controls.AppBarButton>(PlayReadyMediaPlayerWindowsTests.FindButton(controls, "LiveButton"));
			await WaitUntilOnUiAsync(() => WinMediaAutomation.GetName(liveButton) == controls.LiveText, "The live button never said that the broadcast is live.");
			view.Pause();
			await view.SeekTo(TimeSpan.Zero);
			await WaitUntilOnUiAsync(() => view.CurrentState is MediaElementState.Paused && WinMediaAutomation.GetName(liveButton) == controls.GoToLiveText, "The live button never offered to go to live.");

			// Act
			WinMediaAutomation.Invoke(liveButton);
			await WaitUntilOnUiAsync(() => view.CurrentState is MediaElementState.Playing && view.Position > GetPositionOnAir(broadcast) - TimeSpan.FromSeconds(24), "The broadcast did not play live.", openTimeoutMilliseconds);

			// Assert
			Assert.Equal(controls.LiveText, WinMediaAutomation.GetName(liveButton));
		});
	}

	[Fact]
	public async Task ABroadcastThatWasPausedForLongerThanItsServerKeepsItPlaysOnLive()
	{
		// Arrange
		var broadcast = new BroadcastTestVector { WindowSeconds = 16 };
		await RunWithABroadcastAsync(broadcast, async (view, _, _) =>
		{
			// Act: about 40 s are buffered during the pause
			view.Pause();
			var pausedPosition = view.Position;
			await Task.Delay(TimeSpan.FromSeconds(70));

			// Assert
			Assert.Equal(MediaElementState.Paused, view.CurrentState);
			Assert.InRange(view.Position, pausedPosition, pausedPosition + TimeSpan.FromSeconds(1));

			// Act
			view.Play();
			var livePosition = view.Position;
			await WaitUntilOnUiAsync(() => view.CurrentState is MediaElementState.Playing && view.Position > livePosition + TimeSpan.FromSeconds(2) && view.Position > pausedPosition + TimeSpan.FromSeconds(40),
				"The broadcast did not play on live.", openTimeoutMilliseconds);

			// Assert
			Assert.InRange(view.Position, GetPositionOnAir(broadcast) - TimeSpan.FromSeconds(24), GetPositionOnAir(broadcast));
		});
	}

	[Fact]
	public async Task ABroadcastThatOpensInAnAdvertisementWithoutEncryptionPlaysOnInTheProgram()
	{
		// Arrange
		const int advertisementSeconds = 60;
		var broadcast = new BroadcastTestVector(new PeriodCut(PeriodSource.Clear, 100, advertisementSeconds), new PeriodCut(PeriodSource.Protected, 0, 120)) { SecondsOnAirAtStart = 58, WindowSeconds = 40 };
		var programPosition = TimeSpan.FromSeconds(advertisementSeconds - (broadcast.SecondsOnAirAtStart / BroadcastTestVector.SegmentSeconds * BroadcastTestVector.SegmentSeconds) + broadcast.WindowSeconds);
		await RunWithABroadcastAsync(broadcast, async (view, _, states) =>
		{
			var openPosition = view.Position;
			states.Clear();

			// Act
			await WaitUntilOnUiAsync(() => view.CurrentState is MediaElementState.Playing && view.Position > programPosition + TimeSpan.FromSeconds(5), "The program after the advertisement never played.", openTimeoutMilliseconds);

			// Assert
			Assert.True(openPosition < programPosition, $"It opened at {openPosition}, in the program, which starts at {programPosition}.");
			Assert.Equal([MediaElementState.Buffering, MediaElementState.Playing], states);
			Assert.InRange(view.Position, programPosition + TimeSpan.FromSeconds(5), programPosition + TimeSpan.FromSeconds(7));
		});
	}

	[Theory]
	[InlineData(150)]
	[InlineData(3000)]
	public async Task ABroadcastPlaysOnAfterItsLicenseHasExpired(int securityLevel)
	{
		// Arrange
		var licenseDuration = TimeSpan.FromSeconds(25);
		TestVector CreateLicensedVector()
		{
			var license = $"persist:false,sl:{securityLevel},playenablers:(786627D8-C2A6-44BE-8F88-08AE255B01A7),expiration:{DateTime.UtcNow + licenseDuration:yyyyMMddHHmmss},realtime:true";
			return new AxinomKeyPerPeriodTestVector(license, has288pVideo: false, license, licenseConfigurationOfAudio: null, needsHardwareDrm: securityLevel is 3000);
		}

		// One key all the time: a new one would get a new license anyway
		var broadcast = new BroadcastTestVector(new PeriodCut(PeriodSource.WithAKeyPerPeriod[0] with { HasAudio = false }, 0, 240)) { CreateLicensedVector = CreateLicensedVector };
		await RunWithABroadcastAsync(broadcast, async (view, _, _) =>
		{
			var openPosition = view.Position;
			var target = openPosition + licenseDuration + TimeSpan.FromSeconds(15);

			// Act
			await WaitUntilOnUiAsync(() => (view.CurrentState is MediaElementState.Playing && view.Position > target) || view.CurrentState is MediaElementState.Failed, "The broadcast did not play on.", openTimeoutMilliseconds * 2);

			// Assert
			Assert.InRange(view.Position, target, target + TimeSpan.FromSeconds(2));
		}, isLicenseServerBehindProxy: true);
	}

	[Fact]
	public async Task TheCaptionsOfABroadcastGoOnAlsoWithAnotherAudioTrack()
	{
		// Arrange: there are captions in nearly all of this part, and it is repeated
		const int partSeconds = 40;
		var broadcast = new BroadcastTestVector(new PeriodCut(PeriodSource.ProtectedWithCaptions, 192, partSeconds)) { WindowSeconds = partSeconds };
		await RunWithABroadcastAsync(broadcast, async (view, proxy, states) =>
		{
			var player = Assert.IsType<WinMediaHandler>(view.Handler).MauiView;
			var controls = PlayReadyMediaPlayerWindowsTests.GetDescendants(player).OfType<DrmTransportOverlay>().Single();
			var element = PlayReadyMediaPlayerWindowsTests.GetDescendants(player).OfType<PlayReadyPlayerElement>().Single();
			var positionsWithACaption = new List<TimeSpan>();
			element.PositionChanged += (_, _) =>
			{
				if (element.CaptionText.Length > 0)
				{
					positionsWithACaption.Add(element.Position);
				}
			};

			// Act
			PlayReadyMediaPlayerWindowsTests.SelectTrack((await PlayReadyMediaPlayerWindowsTests.OpenTrackMenuAsync(controls, "CCSelectionButton")).Single());
			var firstAudioTrack = proxy.LastRequestedAudioTrack;
			var otherAudioTrack = (await PlayReadyMediaPlayerWindowsTests.OpenTrackMenuAsync(controls, "AudioTracksSelectionButton")).Single(i => !i.IsChecked);
			states.Clear();
			var position = view.Position;
			PlayReadyMediaPlayerWindowsTests.SelectTrack(otherAudioTrack);
			await WaitUntilOnUiAsync(() => states.Contains(MediaElementState.Playing) && view.Position > position + TimeSpan.FromSeconds(1), "The broadcast did not play on with the other audio track.", openTimeoutMilliseconds);

			// Assert
			Assert.Equal([MediaElementState.Buffering, MediaElementState.Playing], states);
			Assert.InRange(view.Position, position + TimeSpan.FromSeconds(1), position + TimeSpan.FromSeconds(4));
			Assert.NotEqual(firstAudioTrack, proxy.LastRequestedAudioTrack);

			// Act: past everything that the manifest had at the opening
			await WaitUntilOnUiAsync(() => view.Position > TimeSpan.FromSeconds(partSeconds + 16), "The broadcast did not play on.", openTimeoutMilliseconds);

			// Assert
			Assert.Contains(positionsWithACaption, p => p < TimeSpan.FromSeconds(partSeconds));
			Assert.Contains(positionsWithACaption, p => p > TimeSpan.FromSeconds(partSeconds + 8));
		});
	}

	async Task RunWithAnotherAudioTrackAsync(Func<MediaElement, List<MediaElementState>, TimeSpan, Task> body)
	{
		await using var proxy = new SegmentProxy(testVector);
		var source = NewTestSource();
		source.Uri = new Uri(proxy.BaseUrl + "manifest.mpd");
		var view = NewMediaElement(view =>
		{
			view.ShouldAutoPlay = true;
			view.ShouldMute = true;
			view.ShouldShowPlaybackControls = true;
		});
		var failures = RecordFailures(view);
		var states = new List<MediaElementState>();
		view.StateChanged += (_, e) => states.Add(e.NewState);

		await RunInThePageAsync(view, async () =>
		{
			view.Source = source;
			await WaitUntilOnUiAsync(() => view.Position > TimeSpan.FromSeconds(3) || failures.Any(), "The protected media never played 3 s.", openTimeoutMilliseconds);
			var controls = PlayReadyMediaPlayerWindowsTests.GetDescendants(Assert.IsType<WinMediaHandler>(view.Handler).MauiView).OfType<DrmTransportOverlay>().Single();
			var firstTrack = proxy.LastRequestedAudioTrack;
			var otherTrack = (await PlayReadyMediaPlayerWindowsTests.OpenTrackMenuAsync(controls, "AudioTracksSelectionButton")).First(i => !i.IsChecked);
			states.Clear();
			var position = view.Position;
			PlayReadyMediaPlayerWindowsTests.SelectTrack(otherTrack);

			await body(view, states, position);

			Assert.Empty(failures.Select(f => f.ErrorMessage));
			Assert.NotNull(proxy.LastRequestedAudioTrack);
			Assert.NotEqual(firstTrack, proxy.LastRequestedAudioTrack);
		});
	}

	[Fact]
	public Task AnotherAudioTrackPlaysOnFromTheSamePosition() => RunWithAnotherAudioTrackAsync(async (view, states, position) =>
	{
		// Act
		await WaitUntilOnUiAsync(() => states.Contains(MediaElementState.Playing) && view.Position > position + TimeSpan.FromSeconds(2),
			"The protected media did not play on with the other audio track.", openTimeoutMilliseconds);

		// Assert
		Assert.Equal([MediaElementState.Buffering, MediaElementState.Playing], states);
		Assert.InRange(view.Position, position + TimeSpan.FromSeconds(2), position + TimeSpan.FromSeconds(4));
	});

	[Fact]
	public Task MediaThatIsPausedAndMovedWhileAnotherAudioTrackOpensIsPausedThere() => RunWithAnotherAudioTrackAsync(async (view, states, _) =>
	{
		// Arrange
		var target = TimeSpan.FromSeconds(60);

		// Act
		view.Pause();
		await view.SeekTo(target);
		await WaitUntilOnUiAsync(() => view.CurrentState is MediaElementState.Paused && view.Position >= target - TimeSpan.FromSeconds(1),
			"The protected media was never paused at the new position.", openTimeoutMilliseconds);

		// Assert
		Assert.DoesNotContain(MediaElementState.Playing, states);
		Assert.InRange(view.Position, target - TimeSpan.FromSeconds(1), target + TimeSpan.FromSeconds(1));
	});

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

	[Fact]
	public async Task ProtectedMediaPlaysOnWhileOtherProtectedMediaOpensPlaysAndCloses()
	{
		// Arrange
		static MediaElement NewPlayingMediaElement() => NewMediaElement(view =>
		{
			view.ShouldAutoPlay = true;
			view.ShouldMute = true;
		});
		var first = NewPlayingMediaElement();
		var second = NewPlayingMediaElement();
		var failuresOfTheFirst = RecordFailures(first);
		var failuresOfTheSecond = RecordFailures(second);
		var statesOfTheFirst = new List<MediaElementState>();
		first.StateChanged += (_, e) => statesOfTheFirst.Add(e.NewState);

		bool HasAnyFailed() => failuresOfTheFirst.Any() || failuresOfTheSecond.Any();

		await RunInThePageAsync([first, second], async () =>
		{
			first.Source = NewTestSource();
			await WaitUntilOnUiAsync(() => first.Position > TimeSpan.FromSeconds(1) || HasAnyFailed(), "The first protected media never played 1 s.", openTimeoutMilliseconds);
			statesOfTheFirst.Clear();

			// Act
			second.Source = NewTestSource();
			await WaitUntilOnUiAsync(() => second.Position > TimeSpan.FromSeconds(3) || HasAnyFailed(), "The second protected media never played 3 s.", openTimeoutMilliseconds);
			second.Source = null;
			var position = first.Position;
			await WaitUntilOnUiAsync(() => first.Position > position + TimeSpan.FromSeconds(3) || HasAnyFailed(), "The first protected media did not play on after the second one closed.", openTimeoutMilliseconds);

			// Assert
			Assert.Empty(failuresOfTheFirst.Select(f => f.ErrorMessage));
			Assert.Empty(failuresOfTheSecond.Select(f => f.ErrorMessage));
			Assert.Empty(statesOfTheFirst);
			Assert.Equal(MediaElementState.Playing, first.CurrentState);
		});
	}

	[Fact]
	public async Task ProtectedMediaPlaysOnWhenItEntersAndLeavesPictureInPicture()
	{
		// Arrange
		var view = NewMediaElement(view =>
		{
			view.ShouldAutoPlay = true;
			view.ShouldMute = true;
			view.ShouldShowPlaybackControls = true;
			view.ShouldAllowPictureInPicture = true;
		});
		var failures = RecordFailures(view);
		var states = new List<MediaElementState>();
		view.StateChanged += (_, e) => states.Add(e.NewState);

		async Task AssertItPlaysOnAsync()
		{
			var position = view.Position;
			await WaitUntilOnUiAsync(() => view.Position > position + TimeSpan.FromSeconds(3) || failures.Any(), "The protected media did not play on for 3 s.", openTimeoutMilliseconds);
			Assert.Empty(failures.Select(f => f.ErrorMessage));
			Assert.Empty(states);
		}

		await RunInThePageAsync(view, async () =>
		{
			view.Source = NewTestSource();
			await WaitUntilOnUiAsync(() => view.Position > TimeSpan.FromSeconds(1) || failures.Any(), "The protected media never played 1 s.", openTimeoutMilliseconds);
			Assert.Empty(failures.Select(f => f.ErrorMessage));
			states.Clear();
			var videoView = Assert.Single(Assert.IsType<WinMediaHandler>(view.Handler).MauiView.Children.OfType<PlayReadyPlayerElement>());
			var controls = Assert.Single(videoView.Children.OfType<DrmTransportOverlay>());
			var button = Assert.IsType<Microsoft.UI.Xaml.Controls.AppBarButton>(PlayReadyMediaPlayerWindowsTests.FindButton(controls, "PictureInPictureButton"));
			Assert.Equal(Visibility.Visible, button.Visibility);

			// Act
			WinMediaAutomation.Invoke(button);

			// Assert
			await WaitUntilOnUiAsync(() => view.FullScreenState is MediaElementScreenState.PictureInPicture, "The button did not enter picture-in-picture.");
			await AssertItPlaysOnAsync();

			// Act
			WinMediaAutomation.Invoke(button);

			// Assert
			await WaitUntilOnUiAsync(() => view.FullScreenState is MediaElementScreenState.Default, "The button did not leave picture-in-picture.");
			await AssertItPlaysOnAsync();
		});
	}

	[Fact]
	public async Task APlayRightAfterAStopIsReportedAsPlayingAgain()
	{
		// Arrange: media without encryption, which needs no license
		await using var proxy = new SegmentProxy(new MultiPeriodTestVector(new PeriodCut(PeriodSource.Clear, 0, 60)));
		var view = NewMediaElement(view =>
		{
			view.ShouldAutoPlay = true;
			view.ShouldMute = true;
		});
		var failures = RecordFailures(view);

		await RunInThePageAsync(view, async () =>
		{
			view.Source = new UriMediaSource
			{
				Uri = new Uri(proxy.BaseUrl + "manifest.mpd"),
				DrmConfiguration = new DrmConfiguration { Scheme = DrmScheme.PlayReady, LicenseServerUrl = proxy.LicenseServerUrl },
			};
			await WaitUntilOnUiAsync(() => view.Position > TimeSpan.FromSeconds(3) || failures.Any(), "The media never played 3 s.", openTimeoutMilliseconds);
			Assert.Empty(failures.Select(f => f.ErrorMessage));

			// Act
			view.Stop();
			view.Play();

			// Assert
			await WaitUntilOnUiAsync(() => view.Position < TimeSpan.FromSeconds(1) || failures.Any(), "Stop did not move to the start.");
			await WaitUntilOnUiAsync(() => view.Position > TimeSpan.FromSeconds(1.5) || failures.Any(), "The media did not play again.");
			Assert.Empty(failures.Select(f => f.ErrorMessage));
			Assert.Equal(MediaElementState.Playing, view.CurrentState);
		});
	}

	[Fact]
	public async Task ThePlayerAndItsViewAreCollectedOnceTheSourceOfTheMediaElementIsReplaced()
	{
		// Arrange
		var factory = new WeaklyReferencingPlayReadyPlayerFactory();
		var view = NewMediaElement(view =>
		{
			view.ShouldAutoPlay = true;
			view.ShouldMute = true;
		});
		var failures = RecordFailures(view);

		await RunInThePageAsync(view, async () =>
		{
			view.Source = NewTestSource();
			await WaitUntilOnUiAsync(() => view.Position > TimeSpan.FromSeconds(1) || failures.Any(), "The protected media never played 1 s.", openTimeoutMilliseconds);
			Assert.Empty(failures.Select(f => f.ErrorMessage));
			var videoViewReference = Assert.IsType<WeakReference>(FindVideoView(view));

			// Act
			view.Source = null;
			await WaitUntilOnUiAsync(() => FindVideoView(view) is null, "The view of the protected media was never removed.");

			// Assert
			await AssertionExtensions.WaitForGC(Assert.IsType<WeakReference>(factory.Player), videoViewReference);
		}, factory);

		// Not inlined, so that no local of the test keeps the view alive
		[MethodImpl(MethodImplOptions.NoInlining)]
		static WeakReference? FindVideoView(MediaElement view) =>
			((WinMediaHandler?)view.Handler)?.MauiView.Children.OfType<PlayReadyPlayerElement>().FirstOrDefault() is PlayReadyPlayerElement videoView ? new WeakReference(videoView) : null;
	}
}
