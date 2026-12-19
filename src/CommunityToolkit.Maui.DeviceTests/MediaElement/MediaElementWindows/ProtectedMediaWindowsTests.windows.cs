using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using CommunityToolkit.Maui.Core;
using CommunityToolkit.Maui.Views;
using FrameworkElement = Microsoft.UI.Xaml.FrameworkElement;
using MediaPlayerElement = Microsoft.UI.Xaml.Controls.MediaPlayerElement;
using MediaTransportControls = Microsoft.UI.Xaml.Controls.MediaTransportControls;
using Stretch = Microsoft.UI.Xaml.Media.Stretch;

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

	public void SetAspect(Aspect aspect) => calls.Enqueue(new(nameof(SetAspect), aspect));

	public void SetIsShownFullScreen(bool isShownFullScreen) => calls.Enqueue(new(nameof(SetIsShownFullScreen), isShownFullScreen));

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
		SetupWindowsBuilder();
		await RequireMediaPlayerAsync();

		var view = NewMediaElement(view => view.Source = NewProtectedSource());
		var failures = RecordFailures(view);
		var handler = await ConnectAsync(view);

		await WaitUntilAsync(() => failures.Any(), "A PlayReady source without a registered factory never raised MediaFailed.");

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
		var factory = new WinFakeProtectedMediaPlayerFactory { CanPlayPlayReady = canPlayPlayReady };
		SetupProtectedMediaBuilder(factory);
		await RequireMediaPlayerAsync();

		var view = NewMediaElement(view => view.Source = NewProtectedSource(scheme));
		var failures = RecordFailures(view);
		await ConnectAsync(view);

		await WaitUntilAsync(() => failures.Any(), $"A {scheme} source that the factory cannot play never raised MediaFailed.");

		Assert.Contains(scheme.ToString(), Assert.Single(failures).ErrorMessage, StringComparison.Ordinal);
		Assert.Empty(factory.Requests);
	}

	[Fact]
	public async Task ProtectedSourceShowsThePlayersViewInPlaceOfTheMediaPlayerElement()
	{
		var factory = new WinFakeProtectedMediaPlayerFactory();

		var (view, handler, player) = await ConnectProtectedAsync(factory, view =>
		{
			view.Aspect = Aspect.Fill;
			view.Volume = 0.4;
			view.ShouldMute = true;
		});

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
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, _, player) = await ConnectProtectedAsync(factory);

		var openedCount = 0;
		var endedCount = 0;
		view.MediaOpened += (_, _) => Interlocked.Increment(ref openedCount);
		view.MediaEnded += (_, _) => Interlocked.Increment(ref endedCount);
		var failures = RecordFailures(view);

		await InvokeOnMainThreadAsync(() =>
		{
			player.Host.ReportMediaOpened(1280, 720, TimeSpan.FromSeconds(30));
			Assert.Equal(1280, view.MediaWidth);
			Assert.Equal(720, view.MediaHeight);
			Assert.Equal(TimeSpan.FromSeconds(30), view.Duration);
			Assert.Equal(1, Volatile.Read(ref openedCount));

			player.Host.ReportStateChanged(MediaElementState.Playing);
			Assert.Equal(MediaElementState.Playing, view.CurrentState);

			player.Host.ReportPosition(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(31));
			Assert.Equal(TimeSpan.FromSeconds(5), view.Position);
			Assert.Equal(TimeSpan.FromSeconds(31), view.Duration);

			// A duration the player does not know yet leaves the one it reported
			player.Host.ReportPosition(TimeSpan.FromSeconds(6), TimeSpan.Zero);
			Assert.Equal(TimeSpan.FromSeconds(6), view.Position);
			Assert.Equal(TimeSpan.FromSeconds(31), view.Duration);

			player.Host.ReportMediaEnded();
			Assert.Equal(1, Volatile.Read(ref endedCount));
			Assert.Equal(MediaElementState.Stopped, view.CurrentState);

			player.Host.ReportMediaFailed("The license expired.");
			Assert.Equal("The license expired.", Assert.Single(failures).ErrorMessage);
			Assert.Equal(MediaElementState.Failed, view.CurrentState);
		});
	}

	[Fact]
	public async Task TheVolumeAndMuteThePlayerReportsUpdateTheMediaElementAndComeBackToThePlayer()
	{
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, _, player) = await ConnectProtectedAsync(factory);
		player.TakeCalls();

		await InvokeOnMainThreadAsync(() => player.Host.ReportVolumeChanged(0.25));
		Assert.Equal(0.25, view.Volume);
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetVolume), 0.25), player.TakeCalls());

		await InvokeOnMainThreadAsync(() => player.Host.ReportMuteChanged(true));
		Assert.True(view.ShouldMute);
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetIsMuted), true), player.TakeCalls());
	}

	[Fact]
	public async Task TheMediaElementsCommandsAndPropertiesReachTheProtectedPlayer()
	{
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, _, player) = await ConnectProtectedAsync(factory);
		player.TakeCalls();

		var seekCompletedCount = 0;
		view.SeekCompleted += (_, _) => Interlocked.Increment(ref seekCompletedCount);

		WinProtectedMediaCall[] Run(Action action)
		{
			action();
			return player.TakeCalls();
		}

		await InvokeOnMainThreadAsync(() =>
		{
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Play)), Run(view.Play));
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Pause)), Run(view.Pause));

			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Stop)), Run(view.Stop));
			Assert.Equal(MediaElementState.Stopped, view.CurrentState);

			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetSpeed), 1.5), Run(() => view.Speed = 1.5));

			// The MediaElement pauses instead of asking for a rate of 0
			var zeroSpeedCalls = Run(() => view.Speed = 0);
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Pause)), zeroSpeedCalls);
			Assert.DoesNotContain(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetSpeed), 0.0), zeroSpeedCalls);

			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetAspect), Aspect.AspectFill), Run(() => view.Aspect = Aspect.AspectFill));
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetVolume), 0.3), Run(() => view.Volume = 0.3));
			// Mute leaves the volume as it is, so that the player's controls can show both
			var muteCalls = Run(() => view.ShouldMute = true);
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetIsMuted), true), muteCalls);
			Assert.DoesNotContain(muteCalls, call => call.Name == nameof(IProtectedMediaPlayer.SetVolume));
			Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetIsMuted), false), Run(() => view.ShouldMute = false));
		});

		// The waits are bounded: a SeekTo that never completes must fail this test, not hang the run.
		await InvokeOnMainThreadAsync(async () => await view.SeekTo(TimeSpan.FromSeconds(7)).WaitAsync(TimeSpan.FromMilliseconds(decodeTimeoutMilliseconds)));
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Seek), TimeSpan.FromSeconds(7)), player.TakeCalls());
		Assert.Equal(1, Volatile.Read(ref seekCompletedCount));
	}

	[Fact]
	public async Task ASeekFromAnotherThreadReachesTheProtectedPlayerOnTheUiThread()
	{
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (_, handler, player) = await ConnectProtectedAsync(factory);
		player.TakeCalls();

		// The manager's Seek runs on the thread of the SeekTo that asked for it, and an app can call SeekTo from any thread
		await Task.Run(() => handler.Manager!.Seek(TimeSpan.FromSeconds(4), CancellationToken.None)).WaitAsync(TimeSpan.FromMilliseconds(decodeTimeoutMilliseconds));

		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Seek), TimeSpan.FromSeconds(4)), player.TakeCalls());
		Assert.False(player.WasCalledOffTheUiThread, "The protected media player was asked to seek off the UI thread.");
	}

	[Fact]
	public async Task ANullSourceDisposesTheProtectedPlayerShowsTheMediaPlayerElementAndIgnoresTheOldPlayer()
	{
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, handler, player) = await ConnectProtectedAsync(factory);

		var openedCount = 0;
		view.MediaOpened += (_, _) => Interlocked.Increment(ref openedCount);
		var failures = RecordFailures(view);

		await SetSourceAsync(view, null);

		await WaitUntilAsync(() => player.IsDisposed, "A null source never disposed the protected media player.");
		await WaitUntilOnUiAsync(() => ShowsMediaPlayerElement(handler) && !handler.MauiView.Children.Contains(player.View),
			"A null source never put the MediaPlayerElement back in place of the protected player's view.");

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

		await SetSourceAsync(view, MediaSource.FromFile(WinMediaAssets.VideoPath));

		await WaitUntilAsync(() => player.IsDisposed, "The unprotected source never disposed the protected media player.");
		await WaitUntilOnUiAsync(() => ShowsMediaPlayerElement(handler), "The unprotected source never put the MediaPlayerElement back.");

		var mediaPlayer = await GetPlayerAsync(handler);
		await WaitUntilOnUiAsync(() => Math.Abs(mediaPlayer.Volume - 0.3) < 0.001, "The Volume set during protected media never reached the MediaPlayer.");
		await InvokeOnMainThreadAsync(() =>
		{
			Assert.Equal(1.5, mediaPlayer.PlaybackRate, 3);
			Assert.Equal(Stretch.Fill, handler.MauiView.Children.OfType<MediaPlayerElement>().Single().Stretch);
		});

		await SetSourceAsync(view, NewProtectedSource());
		await WaitUntilAsync(() => factory.Players.Count is 2, "The second protected source never created a player.");
		var secondPlayer = factory.Players.Last();
		await WaitUntilOnUiAsync(() => handler.MauiView.Children.Contains(secondPlayer.View), "The second protected player's view was never shown.");

		// Set while protected media plays, so only the re-applied settings can mute the MediaPlayer
		await InvokeOnMainThreadAsync(() => view.ShouldMute = true);
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetIsMuted), true), secondPlayer.TakeCalls());
		Assert.False(await InvokeOnMainThreadAsync(() => mediaPlayer.IsMuted));

		await SetSourceAsync(view, MediaSource.FromFile(WinMediaAssets.VideoPath));

		await WaitUntilOnUiAsync(() => ShowsMediaPlayerElement(handler) && mediaPlayer.IsMuted, "ShouldMute set during protected media never reached the MediaPlayer.");
	}

	[Fact]
	public async Task AProtectedSourceAfterUnprotectedMediaShowsThePlayersViewWithTheMediaElementsSettings()
	{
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

		await SetSourceAsync(view, NewProtectedSource());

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
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, handler, playerReference, playerViewReference) = await ConnectProtectedAndAbandonThePlayerAsync(factory);

		await SetSourceAsync(view, null);
		await WaitUntilOnUiAsync(() => ShowsMediaPlayerElement(handler), "A null source never put the MediaPlayerElement back.");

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
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, handler, first) = await ConnectProtectedAsync(factory);

		await SetSourceAsync(view, NewProtectedSource());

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
		var factory = new WinFakeProtectedMediaPlayerFactory { CreationException = new InvalidOperationException("The license server refused the request.") };
		SetupProtectedMediaBuilder(factory);
		await RequireMediaPlayerAsync();

		var view = NewMediaElement(view => view.Source = NewProtectedSource());
		var failures = RecordFailures(view);
		var handler = await ConnectAsync(view);

		await WaitUntilAsync(() => failures.Any(), "A failed creation of the protected player never raised MediaFailed.");

		Assert.Equal("The license server refused the request.", Assert.Single(failures).ErrorMessage);
		Assert.Equal(MediaElementState.Failed, view.CurrentState);
		Assert.True(await InvokeOnMainThreadAsync(() => ShowsMediaPlayerElement(handler)));

		var host = Assert.Single(factory.Hosts);
		await InvokeOnMainThreadAsync(() => host.ReportStateChanged(MediaElementState.Playing));
		Assert.Equal(MediaElementState.Failed, view.CurrentState);
	}

	[Fact]
	public async Task ACreationThatANewerSourceSupersededDisposesItsPlayerWithoutShowingIt()
	{
		var creationGateSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var factory = new WinFakeProtectedMediaPlayerFactory { CreationGateTask = creationGateSource.Task };
		SetupProtectedMediaBuilder(factory);
		await RequireMediaPlayerAsync();

		var view = NewMediaElement(view => view.Source = NewProtectedSource());
		var handler = await ConnectAsync(view);
		await WaitUntilAsync(() => !factory.Requests.IsEmpty, "The protected source never asked the factory for a player.");

		await SetSourceAsync(view, null);
		creationGateSource.SetResult();

		await WaitUntilAsync(() => factory.Players.TryPeek(out var created) && created.IsDisposed, "The superseded player was never disposed.");
		var player = Assert.Single(factory.Players);

		Assert.True(await InvokeOnMainThreadAsync(() => ShowsMediaPlayerElement(handler) && !handler.MauiView.Children.Contains(player.View)));

		await InvokeOnMainThreadAsync(() => player.Host.ReportStateChanged(MediaElementState.Playing));
		Assert.NotEqual(MediaElementState.Playing, view.CurrentState);
	}

	[Fact]
	public async Task ACreationThatANewerSourceSupersededIsCancelledWithoutAFailure()
	{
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
			await SetSourceAsync(view, null);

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
		var factory = new WinFakeProtectedMediaPlayerFactory();
		SetupProtectedMediaBuilder(factory);
		await RequireMediaPlayerAsync();

		var view = NewMediaElement(view => view.ShouldAutoPlay = false);
		var handler = await ConnectAsync(view);

		// The usual `Source = ...; Play();`: Play runs before the factory has created the player
		await InvokeOnMainThreadAsync(() =>
		{
			view.Source = NewProtectedSource();
			view.Play();
		});

		await WaitUntilOnUiAsync(() => factory.Players.TryPeek(out var shown) && handler.MauiView.Children.Contains(shown.View),
			"The view of the protected media player was never shown.");

		var calls = Assert.Single(factory.Players).TakeCalls();
		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Play)), calls);
		Assert.DoesNotContain(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.Pause)), calls);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task TheProtectedPlayerPlaysOnlyWhenShouldAutoPlayIsSet(bool shouldAutoPlay)
	{
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (_, _, player) = await ConnectProtectedAsync(factory, view => view.ShouldAutoPlay = shouldAutoPlay);

		var calls = player.TakeCalls();
		Assert.Contains(new WinProtectedMediaCall(shouldAutoPlay ? nameof(IProtectedMediaPlayer.Play) : nameof(IProtectedMediaPlayer.Pause)), calls);
		Assert.DoesNotContain(new WinProtectedMediaCall(shouldAutoPlay ? nameof(IProtectedMediaPlayer.Pause) : nameof(IProtectedMediaPlayer.Play)), calls);
	}

	[Fact]
	public async Task TheProtectedPlayerIsToldWhenItsViewIsShownFullScreen()
	{
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (_, _, player) = await ConnectProtectedAsync(factory);

		Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetIsShownFullScreen), false), player.TakeCalls());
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
				Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetIsShownFullScreen), true), player.TakeCalls());

				// Act
				player.Host.ToggleFullScreen();

				// Assert
				Assert.False(popup.IsOpen);
				Assert.Same(player.View, Assert.Single(platformView.Children));
				Assert.Equal(MediaElementScreenState.Default, mediaElement.FullScreenState);
				Assert.Contains(new WinProtectedMediaCall(nameof(IProtectedMediaPlayer.SetIsShownFullScreen), false), player.TakeCalls());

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

	[Fact]
	public async Task DisconnectingTheHandlerDisposesTheProtectedPlayer()
	{
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (view, handler, player) = await ConnectProtectedAsync(factory);

		await InvokeOnMainThreadAsync(() => ((IElementHandler)handler).DisconnectHandler());

		Assert.True(player.IsDisposed);

		var openedCount = 0;
		view.MediaOpened += (_, _) => Interlocked.Increment(ref openedCount);
		await InvokeOnMainThreadAsync(() => player.Host.ReportMediaOpened(640, 360, TimeSpan.FromSeconds(10)));
		Assert.Equal(0, Volatile.Read(ref openedCount));
	}

	[Fact]
	public async Task TheHostOffersTheTransportControlsStyleOfTheMediaElement()
	{
		var factory = new WinFakeProtectedMediaPlayerFactory();
		var (_, handler, player) = await ConnectProtectedAsync(factory);

		await InvokeOnMainThreadAsync(() =>
		{
			var style = player.Host.TransportControlsStyle;
			Assert.NotNull(style);
			Assert.Equal(typeof(MediaTransportControls), style.TargetType);
			Assert.Same(handler.MauiView.Resources["customTransportcontrols"], style);
		});
	}
}
