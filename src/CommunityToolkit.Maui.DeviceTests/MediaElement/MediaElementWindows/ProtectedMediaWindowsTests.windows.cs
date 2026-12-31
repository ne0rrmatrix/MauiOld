using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using CommunityToolkit.Maui.Core;
using CommunityToolkit.Maui.PlayReady;
using CommunityToolkit.Maui.Primitives;
using CommunityToolkit.Maui.Views;
using FrameworkElement = Microsoft.UI.Xaml.FrameworkElement;
using MediaPlayerElement = Microsoft.UI.Xaml.Controls.MediaPlayerElement;
using MediaTransportControls = Microsoft.UI.Xaml.Controls.MediaTransportControls;
using Popup = Microsoft.UI.Xaml.Controls.Primitives.Popup;
using Stretch = Microsoft.UI.Xaml.Media.Stretch;
using WinGrid = Microsoft.UI.Xaml.Controls.Grid;

namespace CommunityToolkit.Maui.DeviceTests;

public sealed record WinProtectedMediaCall(string Name, object? Argument = null);

// Records what the MediaElement asks of it. Created on the UI thread, like the players of a real factory, because its view is a XAML element.
public sealed class WinFakeProtectedMediaPlayer(IProtectedMediaPlayerHost host) : IProtectedMediaPlayer
{
	readonly ConcurrentQueue<WinProtectedMediaCall> calls = new();
	volatile bool isDisposed;
	volatile bool wasCalledOffTheUiThread;

	public IProtectedMediaPlayerHost Host { get; } = host;

	public FrameworkElement View { get; } = new Microsoft.UI.Xaml.Controls.Grid();

	public bool IsDisposed => isDisposed;

	// IProtectedMediaPlayer is called on the UI thread, which has a DispatcherQueue
	public bool WasCalledOffTheUiThread => wasCalledOffTheUiThread;

	// Returns the calls since the last TakeCalls, so that a step of a test sees only the calls it caused.
	public WinProtectedMediaCall[] TakeCalls()
	{
		var taken = new List<WinProtectedMediaCall>();
		while (calls.TryDequeue(out var call))
		{
			taken.Add(call);
		}

		return [.. taken];
	}

	public void Play() => calls.Enqueue(new(nameof(Play)));

	public void Pause() => calls.Enqueue(new(nameof(Pause)));

	public void Stop() => calls.Enqueue(new(nameof(Stop)));

	public void Seek(TimeSpan position)
	{
		wasCalledOffTheUiThread |= Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread() is null;
		calls.Enqueue(new(nameof(Seek), position));
	}

	public void SetSpeed(double speed) => calls.Enqueue(new(nameof(SetSpeed), speed));

	public void SetVolume(double volume) => calls.Enqueue(new(nameof(SetVolume), volume));

	public void SetIsMuted(bool isMuted) => calls.Enqueue(new(nameof(SetIsMuted), isMuted));

	public void SetIsLooping(bool isLooping) => calls.Enqueue(new(nameof(SetIsLooping), isLooping));

	public void SetAreTransportControlsShown(bool areTransportControlsShown) => calls.Enqueue(new(nameof(SetAreTransportControlsShown), areTransportControlsShown));

	public void SetAspect(Aspect aspect) => calls.Enqueue(new(nameof(SetAspect), aspect));

	public void SetScreenState(MediaElementScreenState screenState) => calls.Enqueue(new(nameof(SetScreenState), screenState));

	public void SetIsPictureInPictureButtonShown(bool isPictureInPictureButtonShown) => calls.Enqueue(new(nameof(SetIsPictureInPictureButtonShown), isPictureInPictureButtonShown));

	public void Dispose()
	{
		calls.Enqueue(new(nameof(Dispose)));
		isDisposed = true;
	}
}

public sealed class WinFakeProtectedMediaPlayerFactory : IProtectedMediaPlayerFactory
{
	public bool CanPlayPlayReady { get; init; } = true;

	// Thrown by CreateAsync in place of a player.
	public Exception? CreationException { get; init; }

	// CreateAsync waits for it before it creates the player.
	public Task? CreationGateTask { get; init; }

	// Whether CreateAsync stops waiting for CreationGateTask when its token is cancelled, as a factory that can cancel its work does.
	public bool IsCancellable { get; init; }

	int cancelledCreationCount;

	// The creations that ended because their token was cancelled.
	public int CancelledCreationCount => Volatile.Read(ref cancelledCreationCount);

	public ConcurrentQueue<ProtectedMediaRequest> Requests { get; } = new();

	public ConcurrentQueue<IProtectedMediaPlayerHost> Hosts { get; } = new();

	// The token of each CreateAsync call. Unless IsCancellable is set, the fake does not stop for it, like a factory that cannot cancel its work.
	public ConcurrentQueue<CancellationToken> Tokens { get; } = new();

	public ConcurrentQueue<WinFakeProtectedMediaPlayer> Players { get; } = new();

	public bool CanPlay(DrmScheme scheme) => CanPlayPlayReady && scheme is DrmScheme.PlayReady;

	public async Task<IProtectedMediaPlayer> CreateAsync(ProtectedMediaRequest request, IProtectedMediaPlayerHost host, CancellationToken token)
	{
		Requests.Enqueue(request);
		Hosts.Enqueue(host);
		Tokens.Enqueue(token);

		// Resumes on the UI thread, where the MediaElement called it, so the player's view is created there
		if (CreationGateTask is not null)
		{
			try
			{
				await (IsCancellable ? CreationGateTask.WaitAsync(token) : CreationGateTask);
			}
			catch (OperationCanceledException)
			{
				Interlocked.Increment(ref cancelledCreationCount);
				throw;
			}
		}

		if (CreationException is not null)
		{
			throw CreationException;
		}

		var player = new WinFakeProtectedMediaPlayer(host);
		Players.Enqueue(player);
		return player;
	}
}

// The extension point that the CommunityToolkit.Maui.MediaElement.PlayReady package plugs into: a source with a DrmConfiguration is played by the
// player of the IProtectedMediaPlayerFactory registered in the app's services. A fake factory stands in for the package, so these tests need neither
// a license server nor a PlayReady CDM.
[Category(TestCategory.ProtectedMediaWindows)]
[Collection(TestCollections.DisableParallelization)]
public class ProtectedMediaWindowsTests : WinMediaTestBase
{
	static readonly Uri manifestUri = new("https://media.example/protected/manifest.mpd");
	static readonly Uri licenseServerUri = new("https://license.example/playready");

	const string authorizationHeader = "Bearer manifest-token";

	void SetupProtectedMediaBuilder(IProtectedMediaPlayerFactory factory) =>
		SetupBuilder(builder =>
		{
			builder.ConfigureMauiHandlers(handlers => handlers.AddHandler<MediaElement, WinMediaHandler>());
			builder.Services.AddSingleton(factory);
		});

	static UriMediaSource NewProtectedSource(DrmScheme scheme = DrmScheme.PlayReady)
	{
		var source = new UriMediaSource
		{
			Uri = manifestUri,
			DrmConfiguration = new DrmConfiguration { Scheme = scheme, LicenseServerUrl = licenseServerUri },
		};
		source.HttpHeaders["Authorization"] = authorizationHeader;
		return source;
	}

	static WinProtectedMediaCall NewScreenStateCall(MediaElementScreenState screenState) => new(nameof(IProtectedMediaPlayer.SetScreenState), screenState);

	static bool ShowsMediaPlayerElement(WinMediaHandler handler) => handler.MauiView.Children.OfType<MediaPlayerElement>().Any();

	async Task<(MediaElement View, WinMediaHandler Handler, WinFakeProtectedMediaPlayer Player)> ConnectProtectedAsync(
		WinFakeProtectedMediaPlayerFactory factory, Action<MediaElement>? configure = null)
	{
		SetupProtectedMediaBuilder(factory);
		await RequireMediaPlayerAsync();

		var view = NewMediaElement(view =>
		{
			configure?.Invoke(view);
			view.Source = NewProtectedSource();
		});
		var handler = await ConnectAsync(view);

		await WaitUntilOnUiAsync(() => factory.Players.TryPeek(out var shown) && handler.MauiView.Children.Contains(shown.View),
			"The view of the protected media player was never shown.");

		return (view, handler, Assert.Single(factory.Players));
	}

	[Fact]
	public async Task ProtectedSourceWithoutAFactoryFailsAndNamesThePackageThatPlaysIt()
	{
		// Arrange
		SetupWindowsBuilder();
		await RequireMediaPlayerAsync();

		var view = NewMediaElement(view => view.Source = NewProtectedSource());
		var failures = RecordFailures(view);

		// Act
		var handler = await ConnectAsync(view);

		await WaitUntilAsync(() => failures.Any(), "A PlayReady source without a registered factory never raised MediaFailed.");

		// Assert
		var failure = Assert.Single(failures);
		Assert.Contains("CommunityToolkit.Maui.MediaElement.PlayReady", failure.ErrorMessage, StringComparison.Ordinal);
		Assert.Contains("UseMauiCommunityToolkitMediaElementPlayReady", failure.ErrorMessage, StringComparison.Ordinal);
		Assert.Equal(MediaElementState.Failed, view.CurrentState);
		Assert.True(await InvokeOnMainThreadAsync(() => ShowsMediaPlayerElement(handler)));
	}

	[Theory]
	[InlineData(false, DrmScheme.PlayReady)]
	[InlineData(true, DrmScheme.Widevine)]
	public async Task ProtectedSourceThatTheFactoryCannotPlayFailsWithoutAskingForAPlayer(bool canPlayPlayReady, DrmScheme scheme)
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory { CanPlayPlayReady = canPlayPlayReady };
		SetupProtectedMediaBuilder(factory);
		await RequireMediaPlayerAsync();

		var view = NewMediaElement(view => view.Source = NewProtectedSource(scheme));
		var failures = RecordFailures(view);

		// Act
		await ConnectAsync(view);

		await WaitUntilAsync(() => failures.Any(), $"A {scheme} source that the factory cannot play never raised MediaFailed.");

		// Assert
		Assert.Contains(scheme.ToString(), Assert.Single(failures).ErrorMessage, StringComparison.Ordinal);
		Assert.Empty(factory.Requests);
	}

	[Fact]
	public async Task ProtectedSourceShowsThePlayersViewInPlaceOfTheMediaPlayerElement()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();

		// Act
		var (view, handler, player) = await ConnectProtectedAsync(factory, view =>
		{
			view.Aspect = Aspect.Fill;
			view.Volume = 0.4;
			view.ShouldMute = true;
		});

		// Assert
		var request = Assert.Single(factory.Requests);
		Assert.Equal(manifestUri, request.Source);
		Assert.Same(((UriMediaSource)view.Source!).DrmConfiguration, request.DrmConfiguration);
		Assert.Equal(authorizationHeader, request.HttpHeaders["Authorization"]);

		Assert.False(await InvokeOnMainThreadAsync(() => ShowsMediaPlayerElement(handler)));
		Assert.Equal(MediaElementState.Opening, view.CurrentState);

		var calls = player.TakeCalls();
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetAspect), Aspect.Fill), calls);
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetVolume), 0.4), calls);
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetIsMuted), true), calls);
	}

	[Fact]
	public async Task WhatTheProtectedPlayerReportsReachesTheMediaElement()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, _, player) = await ConnectProtectedAsync(factory);

		var openedCount = 0;
		var endedCount = 0;
		view.MediaOpened += (_, _) => Interlocked.Increment(ref openedCount);
		view.MediaEnded += (_, _) => Interlocked.Increment(ref endedCount);
		var failures = RecordFailures(view);

		await InvokeOnMainThreadAsync(() =>
		{
			// Act
			player.Host.ReportMediaOpened(1280, 720, TimeSpan.FromSeconds(30));

			// Assert
			Assert.Equal(1280, view.MediaWidth);
			Assert.Equal(720, view.MediaHeight);
			Assert.Equal(TimeSpan.FromSeconds(30), view.Duration);
			Assert.Equal(1, Volatile.Read(ref openedCount));

			// Act
			player.Host.ReportStateChanged(MediaElementState.Playing);

			// Assert
			Assert.Equal(MediaElementState.Playing, view.CurrentState);

			// Act
			player.Host.ReportPosition(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(31));

			// Assert
			Assert.Equal(TimeSpan.FromSeconds(5), view.Position);
			Assert.Equal(TimeSpan.FromSeconds(31), view.Duration);

			// Act
			// A duration the player does not know yet leaves the one it reported
			player.Host.ReportPosition(TimeSpan.FromSeconds(6), TimeSpan.Zero);

			// Assert
			Assert.Equal(TimeSpan.FromSeconds(6), view.Position);
			Assert.Equal(TimeSpan.FromSeconds(31), view.Duration);

			// Act
			player.Host.ReportMediaEnded();

			// Assert
			Assert.Equal(1, Volatile.Read(ref endedCount));
			Assert.Equal(MediaElementState.Stopped, view.CurrentState);

			// Act
			player.Host.ReportMediaFailed("The license expired.");

			// Assert
			Assert.Equal("The license expired.", Assert.Single(failures).ErrorMessage);
			Assert.Equal(MediaElementState.Failed, view.CurrentState);
		});
	}

	[Fact]
	public async Task TheVolumeAndMuteThePlayerReportsUpdateTheMediaElementAndComeBackToThePlayer()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, _, player) = await ConnectProtectedAsync(factory);
		player.TakeCalls();

		// Act
		await InvokeOnMainThreadAsync(() => player.Host.ReportVolumeChanged(0.25));

		// Assert
		Assert.Equal(0.25, view.Volume);
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetVolume), 0.25), player.TakeCalls());

		// Act
		await InvokeOnMainThreadAsync(() => player.Host.ReportMuteChanged(true));

		// Assert
		Assert.True(view.ShouldMute);
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetIsMuted), true), player.TakeCalls());
	}

	[Fact]
	public async Task TheMediaElementsCommandsAndPropertiesReachTheProtectedPlayer()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, _, player) = await ConnectProtectedAsync(factory);
		player.TakeCalls();

		var seekCompletedCount = 0;
		view.SeekCompleted += (_, _) => Interlocked.Increment(ref seekCompletedCount);

		await InvokeOnMainThreadAsync(() =>
		{
			// Act
			view.Play();

			// Assert
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Play)), player.TakeCalls());

			// Act
			view.Pause();

			// Assert
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Pause)), player.TakeCalls());

			// Act
			view.Stop();

			// Assert
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Stop)), player.TakeCalls());
			Assert.Equal(MediaElementState.Stopped, view.CurrentState);

			// Act
			view.Speed = 1.5;

			// Assert
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetSpeed), 1.5), player.TakeCalls());

			// Act
			view.Speed = 0;

			// Assert: the MediaElement pauses instead of asking for a rate of 0
			var zeroSpeedCalls = player.TakeCalls();
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Pause)), zeroSpeedCalls);
			Assert.DoesNotContain(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetSpeed), 0.0), zeroSpeedCalls);

			// Act
			view.Aspect = Aspect.AspectFill;

			// Assert
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetAspect), Aspect.AspectFill), player.TakeCalls());

			// Act
			view.Volume = 0.3;

			// Assert
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetVolume), 0.3), player.TakeCalls());

			// Act
			view.ShouldMute = true;

			// Assert: mute leaves the volume as it is, so that the player's controls can show both
			var muteCalls = player.TakeCalls();
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetIsMuted), true), muteCalls);
			Assert.DoesNotContain(muteCalls, call => call.Name == nameof(IProtectedMediaPlayer.SetVolume));

			// Act
			view.ShouldMute = false;

			// Assert
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetIsMuted), false), player.TakeCalls());
		});

		// Act: the wait is bounded, because a SeekTo that never completes must fail this test, not hang the run
		await InvokeOnMainThreadAsync(async () => await view.SeekTo(TimeSpan.FromSeconds(7)).WaitAsync(TimeSpan.FromMilliseconds(decodeTimeoutMilliseconds)));

		// Assert
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Seek), TimeSpan.FromSeconds(7)), player.TakeCalls());
		Assert.Equal(1, Volatile.Read(ref seekCompletedCount));
	}

	[Theory]
	[InlineData(false, true)]
	[InlineData(true, false)]
	public async Task LoopingAndTheTransportControlsFollowTheMediaElementFromTheStart(bool shouldLoop, bool shouldShowControls)
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();

		// Act
		var (view, handler, player) = await ConnectProtectedAsync(factory, view =>
		{
			view.ShouldLoopPlayback = shouldLoop;
			view.ShouldShowPlaybackControls = shouldShowControls;
		});

		// Assert
		var calls = player.TakeCalls();
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetIsLooping), shouldLoop), calls);
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetAreTransportControlsShown), shouldShowControls), calls);

		await InvokeOnMainThreadAsync(() =>
		{
			// Act
			view.ShouldLoopPlayback = !shouldLoop;
			view.ShouldShowPlaybackControls = !shouldShowControls;
		});

		// Assert
		calls = player.TakeCalls();
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetIsLooping), !shouldLoop), calls);
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetAreTransportControlsShown), !shouldShowControls), calls);

		// Act: media that is not protected plays in the MediaPlayerElement, which must have the settings changed meanwhile
		await SetSourceAsync(view, MediaSource.FromFile(WinMediaAssets.VideoPath));

		// Assert
		await WaitUntilOnUiAsync(() => ShowsMediaPlayerElement(handler), "The MediaPlayerElement was never shown again.");
		await InvokeOnMainThreadAsync(() =>
		{
			var mediaPlayerElement = handler.MauiView.Children.OfType<MediaPlayerElement>().Single();
			Assert.Equal(!shouldLoop, mediaPlayerElement.MediaPlayer.IsLoopingEnabled);
			Assert.Equal(!shouldShowControls, mediaPlayerElement.AreTransportControlsEnabled);
		});
	}

	[Fact]
	public async Task ASeekFromAnotherThreadReachesTheProtectedPlayerOnTheUiThread()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (_, handler, player) = await ConnectProtectedAsync(factory);
		player.TakeCalls();

		// Act
		// The manager's Seek runs on the thread of the SeekTo that asked for it, and an app can call SeekTo from any thread
		await Task.Run(() => handler.Manager!.Seek(TimeSpan.FromSeconds(4), CancellationToken.None)).WaitAsync(TimeSpan.FromMilliseconds(decodeTimeoutMilliseconds));

		// Assert
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Seek), TimeSpan.FromSeconds(4)), player.TakeCalls());
		Assert.False(player.WasCalledOffTheUiThread, "The protected media player was asked to seek off the UI thread.");
	}

	[Fact]
	public async Task ANullSourceDisposesTheProtectedPlayerShowsTheMediaPlayerElementAndIgnoresTheOldPlayer()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, handler, player) = await ConnectProtectedAsync(factory);

		var openedCount = 0;
		view.MediaOpened += (_, _) => Interlocked.Increment(ref openedCount);
		var failures = RecordFailures(view);

		// Act
		await SetSourceAsync(view, null);

		// Assert
		await WaitUntilAsync(() => player.IsDisposed, "A null source never disposed the protected media player.");
		await WaitUntilOnUiAsync(() => ShowsMediaPlayerElement(handler) && !handler.MauiView.Children.Contains(player.View),
			"A null source never put the MediaPlayerElement back in place of the protected player's view.");

		// Act
		var volume = view.Volume;
		await InvokeOnMainThreadAsync(() =>
		{
			player.TakeCalls();

			// What the old player still reports changes nothing
			player.Host.ReportMediaOpened(640, 360, TimeSpan.FromSeconds(10));
			player.Host.ReportStateChanged(MediaElementState.Playing);
			player.Host.ReportVolumeChanged(volume / 2);
			player.Host.ReportMediaFailed("A late failure.");
			player.Host.ToggleFullScreen();

			// and the MediaElement no longer calls it
			view.Volume = volume / 3;
		});

		// Assert
		Assert.Equal(0, Volatile.Read(ref openedCount));
		Assert.Equal(0, view.MediaWidth);
		Assert.NotEqual(MediaElementState.Playing, view.CurrentState);
		Assert.Equal(volume / 3, view.Volume);
		Assert.Empty(failures);
		Assert.Empty(player.TakeCalls());
	}

	[Fact]
	public async Task AnUnprotectedSourceAfterProtectedMediaPlaysWithTheSettingsChangedMeanwhile()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, handler, player) = await ConnectProtectedAsync(factory);

		// These reach only the protected player while it plays
		await InvokeOnMainThreadAsync(() =>
		{
			view.Aspect = Aspect.Fill;
			view.Speed = 1.5;
			view.Volume = 0.3;
		});
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetVolume), 0.3), player.TakeCalls());

		// Act
		await SetSourceAsync(view, MediaSource.FromFile(WinMediaAssets.VideoPath));

		// Assert
		await WaitUntilAsync(() => player.IsDisposed, "The unprotected source never disposed the protected media player.");
		await WaitUntilOnUiAsync(() => ShowsMediaPlayerElement(handler), "The unprotected source never put the MediaPlayerElement back.");

		var mediaPlayer = await GetPlayerAsync(handler);
		await WaitUntilOnUiAsync(() => Math.Abs(mediaPlayer.Volume - 0.3) < 0.001, "The Volume set during protected media never reached the MediaPlayer.");
		await InvokeOnMainThreadAsync(() =>
		{
			Assert.Equal(1.5, mediaPlayer.PlaybackRate, 3);
			Assert.Equal(Stretch.Fill, handler.MauiView.Children.OfType<MediaPlayerElement>().Single().Stretch);
		});

		// Arrange
		await SetSourceAsync(view, NewProtectedSource());
		await WaitUntilAsync(() => factory.Players.Count is 2, "The second protected source never created a player.");
		var secondPlayer = factory.Players.Last();
		await WaitUntilOnUiAsync(() => handler.MauiView.Children.Contains(secondPlayer.View), "The second protected player's view was never shown.");

		// Set while protected media plays, so only the re-applied settings can mute the MediaPlayer
		await InvokeOnMainThreadAsync(() => view.ShouldMute = true);
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetIsMuted), true), secondPlayer.TakeCalls());
		Assert.False(await InvokeOnMainThreadAsync(() => mediaPlayer.IsMuted));

		// Act
		await SetSourceAsync(view, MediaSource.FromFile(WinMediaAssets.VideoPath));

		// Assert
		await WaitUntilOnUiAsync(() => ShowsMediaPlayerElement(handler) && mediaPlayer.IsMuted, "ShouldMute set during protected media never reached the MediaPlayer.");
	}

	[Fact]
	public async Task AProtectedSourceAfterUnprotectedMediaShowsThePlayersViewWithTheMediaElementsSettings()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();
		SetupProtectedMediaBuilder(factory);
		await RequireMediaPlayerAsync();

		var view = NewMediaElement(view => view.Source = MediaSource.FromFile(WinMediaAssets.VideoPath));
		var handler = await ConnectAsync(view);
		await InvokeOnMainThreadAsync(() =>
		{
			view.Volume = 0.6;
			view.Aspect = Aspect.AspectFill;
		});

		// Act
		await SetSourceAsync(view, NewProtectedSource());

		// Assert
		await WaitUntilOnUiAsync(() => factory.Players.TryPeek(out var shown) && handler.MauiView.Children.Contains(shown.View),
			"The view of the protected media player was never shown.");
		var player = Assert.Single(factory.Players);
		Assert.False(await InvokeOnMainThreadAsync(() => ShowsMediaPlayerElement(handler)));

		var calls = player.TakeCalls();
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetVolume), 0.6), calls);
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetAspect), Aspect.AspectFill), calls);
	}

	[Fact]
	public async Task TheProtectedPlayerIsCollectedOnceItsSourceIsReplaced()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, handler, playerReference, playerViewReference) = await ConnectProtectedAndAbandonThePlayerAsync(factory);

		// Act
		await SetSourceAsync(view, null);
		await WaitUntilOnUiAsync(() => ShowsMediaPlayerElement(handler), "A null source never put the MediaPlayerElement back.");

		// Assert
		await AssertionExtensions.WaitForGC(playerReference, playerViewReference);
	}

	// Only weak references to the player and its view leave this method, and it is not inlined, so only the MediaElement can still hold them.
	// The factory's own records of the player go too.
	[MethodImpl(MethodImplOptions.NoInlining)]
	async Task<(MediaElement View, WinMediaHandler Handler, WeakReference Player, WeakReference PlayerView)> ConnectProtectedAndAbandonThePlayerAsync(
		WinFakeProtectedMediaPlayerFactory factory)
	{
		var (view, handler, player) = await ConnectProtectedAsync(factory);
		factory.Players.Clear();
		factory.Hosts.Clear();

		return (view, handler, new WeakReference(player), new WeakReference(player.View));
	}

	[Fact]
	public async Task AnotherProtectedSourceReplacesThePlayerAndItsView()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, handler, first) = await ConnectProtectedAsync(factory);

		// Act
		await SetSourceAsync(view, NewProtectedSource());

		// Assert
		await WaitUntilAsync(() => factory.Players.Count is 2, "The second protected source never created a player.");
		var second = factory.Players.Last();

		await WaitUntilOnUiAsync(() => handler.MauiView.Children.Contains(second.View), "The view of the second protected player was never shown.");
		Assert.True(first.IsDisposed);
		Assert.False(second.IsDisposed);
		Assert.True(await InvokeOnMainThreadAsync(() => !handler.MauiView.Children.Contains(first.View) && !ShowsMediaPlayerElement(handler)));
	}

	[Fact]
	public async Task AFailedCreationRaisesMediaFailedAndDetachesItsHost()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory { CreationException = new InvalidOperationException("The license server refused the request.") };
		SetupProtectedMediaBuilder(factory);
		await RequireMediaPlayerAsync();

		var view = NewMediaElement(view => view.Source = NewProtectedSource());
		var failures = RecordFailures(view);

		// Act
		var handler = await ConnectAsync(view);

		await WaitUntilAsync(() => failures.Any(), "A failed creation of the protected player never raised MediaFailed.");

		// Assert
		Assert.Equal("The license server refused the request.", Assert.Single(failures).ErrorMessage);
		Assert.Equal(MediaElementState.Failed, view.CurrentState);
		Assert.True(await InvokeOnMainThreadAsync(() => ShowsMediaPlayerElement(handler)));

		// Act
		var host = Assert.Single(factory.Hosts);
		await InvokeOnMainThreadAsync(() => host.ReportStateChanged(MediaElementState.Playing));

		// Assert
		Assert.Equal(MediaElementState.Failed, view.CurrentState);
	}

	[Theory]
	[InlineData("license.example.com/AcquireLicense")]
	[InlineData("ftp://license.example.com/AcquireLicense")]
	public async Task APlayReadySourceWhoseLicenseServerUrlIsNoWebAddressFailsAndSaysWhatToChange(string licenseServerUrl)
	{
		// Arrange
		SetupProtectedMediaBuilder(new PlayReadyMediaPlayerFactory());
		await RequireMediaPlayerAsync();

		var view = NewMediaElement(view => view.Source = new UriMediaSource
		{
			Uri = manifestUri,
			DrmConfiguration = new DrmConfiguration { Scheme = DrmScheme.PlayReady, LicenseServerUrl = new Uri(licenseServerUrl, UriKind.RelativeOrAbsolute) },
		});
		var failures = RecordFailures(view);

		// Act
		await ConnectAsync(view);

		await WaitUntilAsync(() => failures.Any(), "A license server URL that is no web address never raised MediaFailed.");

		// Assert
		var message = Assert.Single(failures).ErrorMessage;
		Assert.Contains(nameof(DrmConfiguration.LicenseServerUrl), message, StringComparison.Ordinal);
		Assert.Contains("https://", message, StringComparison.Ordinal);
		Assert.Equal(MediaElementState.Failed, view.CurrentState);
	}

	[Fact]
	public async Task ACreationThatANewerSourceSupersededDisposesItsPlayerWithoutShowingIt()
	{
		// Arrange
		var creationGateSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var factory = new WinFakeProtectedMediaPlayerFactory { CreationGateTask = creationGateSource.Task };
		SetupProtectedMediaBuilder(factory);
		await RequireMediaPlayerAsync();

		var view = NewMediaElement(view => view.Source = NewProtectedSource());
		var handler = await ConnectAsync(view);
		await WaitUntilAsync(() => !factory.Requests.IsEmpty, "The protected source never asked the factory for a player.");

		// Act
		await SetSourceAsync(view, null);
		creationGateSource.SetResult();

		// Assert
		await WaitUntilAsync(() => factory.Players.TryPeek(out var created) && created.IsDisposed, "The superseded player was never disposed.");
		var player = Assert.Single(factory.Players);

		Assert.True(await InvokeOnMainThreadAsync(() => ShowsMediaPlayerElement(handler) && !handler.MauiView.Children.Contains(player.View)));

		// Act
		await InvokeOnMainThreadAsync(() => player.Host.ReportStateChanged(MediaElementState.Playing));

		// Assert
		Assert.NotEqual(MediaElementState.Playing, view.CurrentState);
	}

	[Fact]
	public async Task ACreationThatANewerSourceSupersededIsCancelledWithoutAFailure()
	{
		// Arrange
		var creationGateSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var factory = new WinFakeProtectedMediaPlayerFactory { CreationGateTask = creationGateSource.Task, IsCancellable = true };
		SetupProtectedMediaBuilder(factory);
		await RequireMediaPlayerAsync();

		var view = NewMediaElement(view => view.Source = NewProtectedSource());
		var failures = RecordFailures(view);
		await ConnectAsync(view);
		await WaitUntilAsync(() => !factory.Tokens.IsEmpty, "The protected source never asked the factory for a player.");
		var token = Assert.Single(factory.Tokens);
		Assert.False(token.IsCancellationRequested);

		try
		{
			// Act
			await SetSourceAsync(view, null);

			// Assert
			// A factory that stops opening on the cancellation starts no playback for a source that is gone, and the cancellation is no failure
			await WaitUntilAsync(() => factory.CancelledCreationCount is 1, "Replacing the source never cancelled the creation of the protected player.");
			Assert.True(token.IsCancellationRequested);
			Assert.Empty(factory.Players);
			Assert.Empty(failures);
			Assert.Equal(MediaElementState.None, await InvokeOnMainThreadAsync(() => view.CurrentState));
		}
		finally
		{
			creationGateSource.TrySetResult();
		}
	}

	[Fact]
	public async Task APlayWhileTheProtectedPlayerIsCreatedStartsItWithoutShouldAutoPlay()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();
		SetupProtectedMediaBuilder(factory);
		await RequireMediaPlayerAsync();

		var view = NewMediaElement(view => view.ShouldAutoPlay = false);
		var handler = await ConnectAsync(view);

		// Act
		// The usual `Source = ...; Play();`: Play runs before the factory has created the player
		await InvokeOnMainThreadAsync(() =>
		{
			view.Source = NewProtectedSource();
			view.Play();
		});

		await WaitUntilOnUiAsync(() => factory.Players.TryPeek(out var shown) && handler.MauiView.Children.Contains(shown.View),
			"The view of the protected media player was never shown.");

		// Assert
		var calls = Assert.Single(factory.Players).TakeCalls();
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Play)), calls);
		Assert.DoesNotContain(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Pause)), calls);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task TheProtectedPlayerPlaysOnlyWhenShouldAutoPlayIsSet(bool shouldAutoPlay)
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();

		// Act
		var (_, _, player) = await ConnectProtectedAsync(factory, view => view.ShouldAutoPlay = shouldAutoPlay);

		// Assert
		var calls = player.TakeCalls();
		Assert.Contains(new WinProtectedMediaCall(shouldAutoPlay ? nameof(IProtectedMediaPlayer.Play) : nameof(IProtectedMediaPlayer.Pause)), calls);
		Assert.DoesNotContain(new WinProtectedMediaCall(shouldAutoPlay ? nameof(IProtectedMediaPlayer.Pause) : nameof(IProtectedMediaPlayer.Play)), calls);
	}

	[Fact]
	public async Task ProtectedMediaPlaysAgainAfterASpeedOfZero()
	{
		// Arrange
		var (view, _, player) = await ConnectProtectedAsync(new WinFakeProtectedMediaPlayerFactory());
		var play = new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Play));

		await InvokeOnMainThreadAsync(() =>
		{
			view.Speed = 0;
			player.TakeCalls();

			// Act
			view.Speed = 2;

			// Assert
			Assert.Equal([new(nameof(IProtectedMediaPlayer.SetSpeed), 2.0), play], player.TakeCalls());

			// Act
			view.Speed = 1.5;

			// Assert
			Assert.DoesNotContain(play, player.TakeCalls());

			// Act
			view.Speed = 0;
			player.TakeCalls();
			view.Play();

			// Assert
			Assert.Equal([new(nameof(IProtectedMediaPlayer.SetSpeed), 1.0), play], player.TakeCalls());
			Assert.Equal(1, view.Speed);
		});
	}

	[Theory]
	[InlineData(true, true, true)]
	[InlineData(true, false, false)]
	[InlineData(false, true, false)]
	public async Task ProtectedMediaThatStartsByItselfKeepsTheScreenOnWhenTheAppAsksForIt(bool shouldKeepScreenOn, bool shouldAutoPlay, bool isRequestExpected)
	{
		// Act
		var (view, handler, _) = await ConnectProtectedAsync(new WinFakeProtectedMediaPlayerFactory(), view =>
		{
			view.ShouldKeepScreenOn = shouldKeepScreenOn;
			view.ShouldAutoPlay = shouldAutoPlay;
		});
		var manager = Assert.IsType<Core.Views.MediaManager>(handler.Manager, exactMatch: false);
		Task<bool> IsDisplayRequestedAsync() => InvokeOnMainThreadAsync(() => WinMediaReflection.GetField<bool>(manager, "displayActiveRequested"));

		// Assert
		Assert.Equal(isRequestExpected, await IsDisplayRequestedAsync());

		// Act
		await InvokeOnMainThreadAsync(view.Pause);

		// Assert
		Assert.False(await IsDisplayRequestedAsync());
	}

	sealed record ProtectedMediaInThePage(
		MediaElement View, WinMediaHandler Handler, WinFakeProtectedMediaPlayer Player, Popup Popup, Popup PictureInPicturePopup, Microsoft.UI.Windowing.AppWindow Window)
	{
		public WinGrid FullScreenGrid => Assert.IsType<WinGrid>(Popup.Child);
	}

	// Shows protected media in a 320x180 MediaElement in a window, and puts the window back afterwards, whatever the body left it in.
	async Task RunWithProtectedMediaInThePageAsync(Func<ProtectedMediaInThePage, Task> body)
	{
		var (view, handler, player) = await ConnectProtectedAsync(new WinFakeProtectedMediaPlayerFactory());
		var platformView = await InvokeOnMainThreadAsync(() => handler.MauiView);
		await InvokeOnMainThreadAsync(() =>
		{
			platformView.Width = 320;
			platformView.Height = 180;
		});

		await HostAsync(platformView, window => RunAgainstTheRunnerPageAsync(async (_, _) =>
		{
			var popup = WinMediaReflection.GetField<Popup>(platformView, "popup");
			var pictureInPicturePopup = WinMediaReflection.GetField<Popup>(platformView, "pictureInPicturePopup");

			try
			{
				await body(new ProtectedMediaInThePage(view, handler, player, popup, pictureInPicturePopup, window.AppWindow));
			}
			finally
			{
				window.AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.Default);
				pictureInPicturePopup.IsOpen = false;
				popup.IsOpen = false;
			}
		}));
	}

	[Fact]
	public async Task TheProtectedPlayersViewFillsTheScreenInFullScreenAndReturnsToThePageAtItsSize()
	{
		await RunWithProtectedMediaInThePageAsync(media =>
		{
			// Arrange
			var (view, handler, player, popup, _, window) = media;
			Assert.Contains(NewScreenStateCall(MediaElementScreenState.Default), player.TakeCalls());

			// Act
			player.Host.ToggleFullScreen();

			// Assert
			Assert.True(popup.IsOpen);
			var fullScreenGrid = media.FullScreenGrid;
			Assert.Equal(Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen, window.Presenter.Kind);
			Assert.Same(player.View, Assert.Single(fullScreenGrid.Children));
			Assert.Empty(handler.MauiView.Children);
			AotSafeAssert.Equal((fullScreenGrid.Width, fullScreenGrid.Height), (player.View.Width, player.View.Height));
			Assert.Equal(MediaElementScreenState.FullScreen, view.FullScreenState);
			Assert.Contains(NewScreenStateCall(MediaElementScreenState.FullScreen), player.TakeCalls());

			// Act
			player.Host.ToggleFullScreen();

			// Assert
			Assert.False(popup.IsOpen);
			Assert.NotEqual(Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen, window.Presenter.Kind);
			Assert.Empty(fullScreenGrid.Children);
			Assert.Same(player.View, Assert.Single(handler.MauiView.Children));
			AotSafeAssert.Equal((320d, 180d), (player.View.Width, player.View.Height));
			Assert.Equal(MediaElementScreenState.Default, view.FullScreenState);
			Assert.Contains(NewScreenStateCall(MediaElementScreenState.Default), player.TakeCalls());

			return Task.CompletedTask;
		});
	}

	// Catches: the MediaPlayerElement keeping the size that an earlier exit from full screen gave it, which showed the next item of a playlist at its
	// size in the page, in the middle of the screen.
	[Fact]
	public async Task ClearMediaThatReplacesProtectedMediaInFullScreenFillsTheScreenAndReturnsToThePageAtItsSize()
	{
		await RunWithProtectedMediaInThePageAsync(async media =>
		{
			// Arrange
			var (view, handler, player, _, _, _) = media;
			player.Host.ToggleFullScreen();
			player.Host.ToggleFullScreen();
			player.Host.ToggleFullScreen();

			// Act
			await SetSourceAsync(view, MediaSource.FromFile(WinMediaAssets.VideoPath));
			await AssertionExtensions.AssertEventually(() => media.FullScreenGrid.Children.OfType<MediaPlayerElement>().Any(), 5000, 50,
				"The MediaPlayerElement never replaced the protected player's view in full screen.");

			// Assert
			var mediaPlayerElement = Assert.IsType<MediaPlayerElement>(Assert.Single(media.FullScreenGrid.Children));
			AotSafeAssert.Equal((media.FullScreenGrid.Width, media.FullScreenGrid.Height), (mediaPlayerElement.Width, mediaPlayerElement.Height));
			Assert.Equal(MediaElementScreenState.FullScreen, view.FullScreenState);

			// Act
			WinMediaReflection.Invoke(handler.MauiView, "OnFullScreenButtonClick", null, null);

			// Assert
			Assert.Same(mediaPlayerElement, Assert.Single(handler.MauiView.Children));
			AotSafeAssert.Equal((320d, 180d), (mediaPlayerElement.Width, mediaPlayerElement.Height));
			Assert.Equal(MediaElementScreenState.Default, view.FullScreenState);
		});
	}

	// A page that is popped disconnects the handler and then unloads the view, which is when the platform view is disposed
	[Fact]
	public async Task ThePageThatIsLeftInFullScreenLeavesFullScreenAndDisposesTheProtectedPlayer()
	{
		await RunWithProtectedMediaInThePageAsync(async media =>
		{
			// Arrange
			var (view, handler, player, popup, _, window) = media;
			var platformView = handler.MauiView;
			var presenterKindInThePage = window.Presenter.Kind;
			player.Host.ToggleFullScreen();
			Assert.True(popup.IsOpen);

			// Act
			((IElementHandler)handler).DisconnectHandler();
			Assert.IsType<Microsoft.UI.Xaml.Controls.Panel>(platformView.Parent, exactMatch: false).Children.Remove(platformView);

			// Assert
			await AssertionExtensions.AssertEventually(() => !popup.IsOpen, 5000, 50, "The full-screen popup stayed open after the page was left.");
			Assert.Equal(presenterKindInThePage, window.Presenter.Kind);
			Assert.Equal(MediaElementScreenState.Default, view.FullScreenState);
			Assert.True(player.IsDisposed);
		});
	}


	// A playlist can go from unprotected to protected media while it is shown full screen, and back after the user left full screen.
	// Catches: leaving full screen resizing only the protected player's view, which left the MediaPlayerElement as large as the display in the page.
	[Fact]
	public async Task LeavingFullScreenDuringProtectedMediaRestoresTheSizeOfTheMediaPlayerElement()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();
		SetupProtectedMediaBuilder(factory);
		await RequireMediaPlayerAsync();
		var mediaElement = NewMediaElement();
		var handler = await ConnectAsync(mediaElement);
		var platformView = await InvokeOnMainThreadAsync(() => handler.MauiView);
		await InvokeOnMainThreadAsync(() =>
		{
			platformView.Width = 320;
			platformView.Height = 180;
		});

		await HostAsync(platformView, window => RunAgainstTheRunnerPageAsync(async (_, _) =>
		{
			var mediaPlayerElement = handler.PlayerElement;
			var popup = WinMediaReflection.GetField<Microsoft.UI.Xaml.Controls.Primitives.Popup>(platformView, "popup");

			try
			{
				// Act: full screen starts with the MediaPlayerElement, and protected media replaces it there
				WinMediaReflection.Invoke(platformView, "OnFullScreenButtonClick", null, null);
				await SetSourceAsync(mediaElement, NewProtectedSource());
				await AssertionExtensions.AssertEventually(
					() => factory.Players.TryPeek(out var shown) && popup.Child is Microsoft.UI.Xaml.Controls.Grid popupGrid && popupGrid.Children.Contains(shown.View),
					5000, 50, "The view of the protected media player was never shown full screen.");

				// Assert
				var player = Assert.Single(factory.Players);
				Assert.Contains(NewScreenStateCall(MediaElementScreenState.FullScreen), player.TakeCalls());

				// Act
				player.Host.ToggleFullScreen();

				// Assert
				Assert.False(popup.IsOpen);
				Assert.Same(player.View, Assert.Single(platformView.Children));
				Assert.Equal(MediaElementScreenState.Default, mediaElement.FullScreenState);
				Assert.Contains(NewScreenStateCall(MediaElementScreenState.Default), player.TakeCalls());

				// Act
				await SetSourceAsync(mediaElement, null);
				await AssertionExtensions.AssertEventually(() => platformView.Children.Contains(mediaPlayerElement), 5000, 50,
					"A null source never put the MediaPlayerElement back in place of the protected player's view.");

				// Assert
				Assert.Equal(320, mediaPlayerElement.Width);
				Assert.Equal(180, mediaPlayerElement.Height);
			}
			finally
			{
				window.AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.Default);
				popup.IsOpen = false;
			}
		}));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task TheProtectedPlayersViewFillsThePictureInPictureWindowAndReturnsToWhereItWas(bool isShownFullScreenFirst)
	{
		await RunWithProtectedMediaInThePageAsync(async media =>
		{
			// Arrange
			var (view, handler, player, popup, pictureInPicturePopup, window) = media;
			var presenterKindInThePage = window.Presenter.Kind;
			if (isShownFullScreenFirst)
			{
				player.Host.ToggleFullScreen();
			}

			player.TakeCalls();

			// Act
			player.Host.TogglePictureInPicture();

			// Assert
			Assert.Equal(MediaElementScreenState.PictureInPicture, view.FullScreenState);
			Assert.Equal(Microsoft.UI.Windowing.AppWindowPresenterKind.CompactOverlay, window.Presenter.Kind);
			Assert.True(pictureInPicturePopup.IsOpen);
			Assert.False(popup.IsOpen);
			Assert.Same(player.View, pictureInPicturePopup.Child);
			Assert.Empty(handler.MauiView.Children);
			Assert.Contains(NewScreenStateCall(MediaElementScreenState.PictureInPicture), player.TakeCalls());
			await AssertionExtensions.AssertEventually(
				() => Math.Abs(player.View.ActualWidth - handler.MauiView.XamlRoot.Size.Width) < 1 && Math.Abs(player.View.ActualHeight - handler.MauiView.XamlRoot.Size.Height) < 1,
				5000, 50, "The protected player's view does not fill the picture-in-picture window.");

			// Act
			player.Host.TogglePictureInPicture();

			// Assert
			Assert.False(pictureInPicturePopup.IsOpen);
			if (isShownFullScreenFirst)
			{
				Assert.Equal(MediaElementScreenState.FullScreen, view.FullScreenState);
				Assert.Same(player.View, Assert.Single(media.FullScreenGrid.Children));
				Assert.Contains(NewScreenStateCall(MediaElementScreenState.FullScreen), player.TakeCalls());

				// Act
				player.Host.ToggleFullScreen();
			}

			// Assert
			Assert.Equal(MediaElementScreenState.Default, view.FullScreenState);
			Assert.Equal(presenterKindInThePage, window.Presenter.Kind);
			Assert.Same(player.View, Assert.Single(handler.MauiView.Children));
			AotSafeAssert.Equal((320d, 180d), (player.View.Width, player.View.Height));
			Assert.Contains(NewScreenStateCall(MediaElementScreenState.Default), player.TakeCalls());
		});
	}

	[Fact]
	public async Task TheFullScreenButtonOfTheProtectedPlayerGoesStraightFromPictureInPictureToFullScreen()
	{
		await RunWithProtectedMediaInThePageAsync(media =>
		{
			// Arrange
			var (view, handler, player, _, pictureInPicturePopup, window) = media;
			player.Host.TogglePictureInPicture();
			player.TakeCalls();

			// Act
			player.Host.ToggleFullScreen();

			// Assert
			Assert.Equal(MediaElementScreenState.FullScreen, view.FullScreenState);
			Assert.Equal(Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen, window.Presenter.Kind);
			Assert.False(pictureInPicturePopup.IsOpen);
			Assert.Same(player.View, Assert.Single(media.FullScreenGrid.Children));
			Assert.Empty(handler.MauiView.Children);
			Assert.Equal([NewScreenStateCall(MediaElementScreenState.FullScreen)], player.TakeCalls().Where(call => call.Name is nameof(IProtectedMediaPlayer.SetScreenState)));

			return Task.CompletedTask;
		});
	}

	[Fact]
	public async Task ClosingThePictureInPictureWindowPausesTheProtectedPlayerAndShowsItInThePage()
	{
		await RunWithProtectedMediaInThePageAsync(async media =>
		{
			// Arrange
			var (view, handler, player, _, _, window) = media;
			player.Host.TogglePictureInPicture();
			player.TakeCalls();

			// Act
			MauiMediaElementWindowsTests.PressTheCloseButton(window);

			// Assert
			await AssertionExtensions.AssertEventually(() => view.FullScreenState is MediaElementScreenState.Default, 5000, 50, "The close button did not leave picture-in-picture.");
			Assert.True(window.IsVisible);
			Assert.Same(player.View, Assert.Single(handler.MauiView.Children));
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Pause)), player.TakeCalls());
		});
	}

	[Fact]
	public async Task ThePictureInPictureButtonOfTheProtectedPlayerFollowsTheVideoAndTheSettingAndStaysInPictureInPicture()
	{
		await RunWithProtectedMediaInThePageAsync(media =>
		{
			// Arrange
			var (view, _, player, _, _, _) = media;
			bool? GetLastRequest() => player.TakeCalls().LastOrDefault(call => call.Name is nameof(IProtectedMediaPlayer.SetIsPictureInPictureButtonShown))?.Argument as bool?;
			view.ShouldAllowPictureInPicture = true;
			Assert.False(GetLastRequest());

			// Act
			player.Host.ReportMediaOpened(1920, 1080, TimeSpan.FromSeconds(10));

			// Assert
			Assert.True(GetLastRequest());

			// Act
			player.Host.TogglePictureInPicture();
			view.ShouldAllowPictureInPicture = false;

			// Assert
			Assert.True(GetLastRequest());

			// Act
			player.Host.TogglePictureInPicture();

			// Assert
			Assert.False(GetLastRequest());

			return Task.CompletedTask;
		});
	}

	[Fact]
	public async Task ThePageThatIsLeftInPictureInPictureRestoresTheWindowAndDisposesTheProtectedPlayer()
	{
		await RunWithProtectedMediaInThePageAsync(async media =>
		{
			// Arrange
			var (view, handler, player, _, pictureInPicturePopup, window) = media;
			var platformView = handler.MauiView;
			var presenterKindInThePage = window.Presenter.Kind;
			player.Host.TogglePictureInPicture();

			// Act
			((IElementHandler)handler).DisconnectHandler();
			Assert.IsType<Microsoft.UI.Xaml.Controls.Panel>(platformView.Parent, exactMatch: false).Children.Remove(platformView);

			// Assert
			await AssertionExtensions.AssertEventually(() => !pictureInPicturePopup.IsOpen, 5000, 50, "Picture-in-picture stayed open after the page was left.");
			Assert.Equal(presenterKindInThePage, window.Presenter.Kind);
			Assert.Equal(MediaElementScreenState.Default, view.FullScreenState);
			Assert.True(player.IsDisposed);
		});
	}

	// Closing the small window must also stop media that has no player to pause yet, such as the next one of a playlist
	[Fact]
	public async Task ClosingThePictureInPictureWindowWhileProtectedMediaOpensKeepsItFromPlaying()
	{
		// Arrange
		var creationGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var factory = new WinFakeProtectedMediaPlayerFactory { CreationGateTask = creationGate.Task };
		SetupProtectedMediaBuilder(factory);
		await RequireMediaPlayerAsync();
		var mediaElement = NewMediaElement(view => view.ShouldAutoPlay = true);
		var handler = await ConnectAsync(mediaElement);
		var platformView = await InvokeOnMainThreadAsync(() => handler.MauiView);

		await HostAsync(platformView, window => RunAgainstTheRunnerPageAsync(async (_, _) =>
		{
			try
			{
				platformView.TogglePictureInPicture();
				mediaElement.Source = NewProtectedSource();
				await AssertionExtensions.AssertEventually(() => !factory.Requests.IsEmpty, 5000, 50, "The protected media never started to open.");

				// Act
				MauiMediaElementWindowsTests.PressTheCloseButton(window.AppWindow);
				await AssertionExtensions.AssertEventually(() => mediaElement.FullScreenState is MediaElementScreenState.Default, 5000, 50, "The close button did not leave picture-in-picture.");
				creationGate.SetResult();
				await AssertionExtensions.AssertEventually(() => factory.Players.TryPeek(out var shown) && platformView.Children.Contains(shown.View), 5000, 50, "The protected media never opened.");

				// Assert
				var calls = Assert.Single(factory.Players).TakeCalls();
				Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Pause)), calls);
				Assert.DoesNotContain(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Play)), calls);
			}
			finally
			{
				window.AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.Default);
				WinMediaReflection.GetField<Popup>(platformView, "pictureInPicturePopup").IsOpen = false;
			}
		}));
	}

	// A playlist can go from unprotected to protected media and back while picture-in-picture shows
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task PictureInPictureStaysWhenProtectedMediaReplacesClearMediaAndBack(bool isShownFullScreenFirst)
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();
		SetupProtectedMediaBuilder(factory);
		await RequireMediaPlayerAsync();
		var mediaElement = NewMediaElement();
		var handler = await ConnectAsync(mediaElement);
		var platformView = await InvokeOnMainThreadAsync(() => handler.MauiView);
		await InvokeOnMainThreadAsync(() =>
		{
			platformView.Width = 320;
			platformView.Height = 180;
		});

		await HostAsync(platformView, window => RunAgainstTheRunnerPageAsync(async (_, _) =>
		{
			var mediaPlayerElement = handler.PlayerElement;
			var fullScreenPopup = WinMediaReflection.GetField<Popup>(platformView, "popup");
			var pictureInPicturePopup = WinMediaReflection.GetField<Popup>(platformView, "pictureInPicturePopup");
			var presenterKindInThePage = window.AppWindow.Presenter.Kind;

			void AssertPictureInPictureShows(FrameworkElement view)
			{
				Assert.Same(view, pictureInPicturePopup.Child);
				Assert.True(pictureInPicturePopup.IsOpen);
				Assert.Empty(platformView.Children);
				Assert.Equal(MediaElementScreenState.PictureInPicture, mediaElement.FullScreenState);
				Assert.Equal(Microsoft.UI.Windowing.AppWindowPresenterKind.CompactOverlay, window.AppWindow.Presenter.Kind);
				Assert.Equal(platformView.XamlRoot.Size.Width, view.Width, 1);
				Assert.Equal(platformView.XamlRoot.Size.Height, view.Height, 1);
			}

			try
			{
				if (isShownFullScreenFirst)
				{
					platformView.ToggleFullScreen();
				}

				platformView.TogglePictureInPicture();
				List<MediaElementScreenState> states = [];
				mediaElement.FullScreenStateChanged += (_, e) => states.Add(e.NewState);

				// Act
				await SetSourceAsync(mediaElement, NewProtectedSource());
				await AssertionExtensions.AssertEventually(() => factory.Players.TryPeek(out var shown) && pictureInPicturePopup.Child == shown.View, 5000, 50,
					"The protected player's view never showed in picture-in-picture.");

				// Assert
				var player = Assert.Single(factory.Players);
				AssertPictureInPictureShows(player.View);
				Assert.Contains(NewScreenStateCall(MediaElementScreenState.PictureInPicture), player.TakeCalls());

				// Act
				await SetSourceAsync(mediaElement, MediaSource.FromFile(WinMediaAssets.VideoPath));
				await AssertionExtensions.AssertEventually(() => pictureInPicturePopup.Child == mediaPlayerElement, 5000, 50,
					"The MediaPlayerElement never replaced the protected player's view in picture-in-picture.");

				// Assert
				AssertPictureInPictureShows(mediaPlayerElement);
				Assert.Empty(states);

				// Act
				platformView.TogglePictureInPicture();

				// Assert
				if (isShownFullScreenFirst)
				{
					Assert.Equal(MediaElementScreenState.FullScreen, mediaElement.FullScreenState);
					Assert.Same(mediaPlayerElement, Assert.Single(Assert.IsType<WinGrid>(fullScreenPopup.Child).Children));

					// Act
					platformView.ToggleFullScreen();
				}

				// Assert
				Assert.Equal(MediaElementScreenState.Default, mediaElement.FullScreenState);
				Assert.Equal(presenterKindInThePage, window.AppWindow.Presenter.Kind);
				Assert.Same(mediaPlayerElement, Assert.Single(platformView.Children));
				AotSafeAssert.Equal((320d, 180d), (mediaPlayerElement.Width, mediaPlayerElement.Height));
			}
			finally
			{
				window.AppWindow.SetPresenter(Microsoft.UI.Windowing.AppWindowPresenterKind.Default);
				pictureInPicturePopup.IsOpen = false;
				fullScreenPopup.IsOpen = false;
			}
		}));
	}

	[Fact]
	public async Task DisconnectingTheHandlerDisposesTheProtectedPlayer()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, handler, player) = await ConnectProtectedAsync(factory);

		// Act
		await InvokeOnMainThreadAsync(() => ((IElementHandler)handler).DisconnectHandler());

		// Assert
		Assert.True(player.IsDisposed);

		// Arrange
		var openedCount = 0;
		view.MediaOpened += (_, _) => Interlocked.Increment(ref openedCount);

		// Act
		await InvokeOnMainThreadAsync(() => player.Host.ReportMediaOpened(640, 360, TimeSpan.FromSeconds(10)));

		// Assert
		Assert.Equal(0, Volatile.Read(ref openedCount));
	}

	[Fact]
	public async Task TheHostOffersTheButtonTextsOfTheMediaElementsOwnControls()
	{
		// Arrange
		var (_, _, player) = await ConnectProtectedAsync(new WinFakeProtectedMediaPlayerFactory());

		// Act
		var playbackTexts = await InvokeOnMainThreadAsync(() => (player.Host.PlayText, player.Host.PauseText, player.Host.MuteText, player.Host.UnmuteText));
		var texts = await InvokeOnMainThreadAsync(() => (
			player.Host.EnterFullScreenText, player.Host.ExitFullScreenText, player.Host.EnterPictureInPictureText, player.Host.ExitPictureInPictureText));

		// Assert
		AotSafeAssert.Equal((
			CustomTransportControls.LoadPlayText(), CustomTransportControls.LoadPauseText(),
			CustomTransportControls.LoadMuteText(), CustomTransportControls.LoadUnmuteText()), playbackTexts);
		AotSafeAssert.Equal((
			CustomTransportControls.LoadEnterFullScreenText(), CustomTransportControls.LoadExitFullScreenText(),
			CustomTransportControls.LoadEnterPictureInPictureText(), CustomTransportControls.LoadExitPictureInPictureText()), texts);
	}

	[Fact]
	public async Task TheHostOffersTheTransportControlsStyleOfTheMediaElement()
	{
		// Arrange
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (_, handler, player) = await ConnectProtectedAsync(factory);

		await InvokeOnMainThreadAsync(() =>
		{
			// Act
			var style = player.Host.TransportControlsStyle;

			// Assert
			Assert.NotNull(style);
			Assert.Equal(typeof(MediaTransportControls), style.TargetType);
			Assert.Same(handler.MauiView.Resources["customTransportcontrols"], style);
		});
	}
}
