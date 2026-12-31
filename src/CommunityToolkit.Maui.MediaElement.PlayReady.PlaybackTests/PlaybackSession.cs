namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <summary>One native player playing the test vector through a <see cref="SegmentProxy"/>, with the waits and checks the scenarios use.</summary>
sealed partial class PlaybackSession : IDisposable
{
	// MF_E_TOPO_CODEC_NOT_FOUND
	const int decoderMissing = unchecked((int)0xC00D5212);

	// MSPR_E_HWDRM_NOT_SUPPORTED
	const int hardwareDrmMissing = unchecked((int)0x8004B8CE);

	readonly PlayReadyOpenRequest openRequest;
	readonly IReadOnlyList<DashTrack> audioTracks;
	readonly AdaptiveVideoQuality videoQuality;
	readonly BroadcastFollower? broadcast;
	readonly CancellationTokenSource disposalSource = new();
	readonly Task followingTask = Task.CompletedTask;

	PlaybackSession(SegmentProxy proxy, PlayReadyOpenRequest openRequest, IReadOnlyList<DashTrack> audioTracks, TimeSpan duration, BroadcastFollower? broadcast = null)
	{
		Proxy = proxy;
		this.openRequest = openRequest;
		this.audioTracks = audioTracks;
		videoQuality = new AdaptiveVideoQuality(openRequest.VideoTracks, broadcast?.LiveDelay);
		Player = new PlayReadyNativePlayer(DataFolder);
		Player.Start(openRequest with { AudioTrack = audioTracks.FirstOrDefault() });
		Duration = duration;
		if (broadcast is not null)
		{
			this.broadcast = broadcast;
			broadcast.Start();
			followingTask = FollowBroadcastAsync(broadcast, disposalSource.Token);
		}
	}

	/// <summary>Where the players of this process keep their PlayReady data. Not the folder of the apps on this computer: their licenses must
	/// not decide a test, and a test must not change them.</summary>
	public static string DataFolder { get; set; } =
		Environment.GetEnvironmentVariable(LicenseStore.FolderVariable) ?? Path.Combine(AppContext.BaseDirectory, "PlayReadyData");

	public SegmentProxy Proxy { get; }

	public PlayReadyNativePlayer Player { get; private set; }

	public TimeSpan Duration { get; }

	public IReadOnlyList<DashTrack> VideoTracks => openRequest.VideoTracks;

	public DashTrack Video => openRequest.VideoTracks[0];

	public DashTrack Audio => audioTracks[0];

	public double SegmentDurationMs => broadcast?.Current.Live?.SegmentDuration.TotalMilliseconds ?? Duration.TotalMilliseconds / Video.SegmentCount;

	/// <summary>What the server of the broadcast offers now.</summary>
	public DashLiveWindow Window => broadcast?.Current.Live ?? throw new InvalidOperationException("The media is not a broadcast.");

	/// <summary>Whether the viewer of the broadcast has waited so long that the app gets an error.</summary>
	public bool HasWaitedTooLong => broadcast?.HasWaitedTooLong is true;

	public bool HasFailed => Player.TryGetSnapshot(out var snapshot) && snapshot.State is (int)PlayReadyNativeState.Error;

	public TimeSpan Position => Player.TryGetSnapshot(out var snapshot) ? TimeSpan.FromMilliseconds(snapshot.PositionMs) : TimeSpan.Zero;

	public static async Task<PlaybackSession> OpenAsync(SegmentProxy proxy, int? segmentLimit, bool opensBestQuality, bool isLicenseServerBehindProxy)
	{
		var http = new HttpClient();
		var document = await DashManifestDocument.DownloadAsync(proxy.Vector.IsBehindProxy ? new(proxy.BaseUrl + "manifest.mpd") : proxy.Vector.ManifestUrl, http, null, CancellationToken.None);
		if (document.IsLive)
		{
			var liveManifest = await LiveDashManifest.OpenAsync(document, http, new MediaRequestHeaders(document.Url, new Dictionary<string, string>()), TimeProvider.System, CancellationToken.None);
			return OpenBroadcast(proxy, new BroadcastFollower(liveManifest), opensBestQuality);
		}

		http.Dispose();
		var manifest = DashManifest.Create(document);
		var videoTracks = manifest.VideoTracks;
		var audioTracks = manifest.AudioTracks;
		if (segmentLimit is int count)
		{
			var end = videoTracks[0].SegmentStarts[count];
			videoTracks = [.. videoTracks.Select(t => TakeSegmentsBefore(t, end))];
			audioTracks = [.. audioTracks.Select(t => TakeSegmentsBefore(t, end))];
		}

		var duration = segmentLimit is int limit
			? TimeSpan.FromMilliseconds(manifest.Duration.TotalMilliseconds / manifest.VideoTracks[0].SegmentCount * limit)
			: manifest.Duration;

		var openRequest = new PlayReadyOpenRequest
		{
			VideoTracks = videoTracks,
			VideoTrackIndex = opensBestQuality ? videoTracks.Count - 1 : 0,
			Duration = duration,
			LicenseServerUrl = isLicenseServerBehindProxy ? proxy.LicenseServerUrl : proxy.Vector.LicenseServerUrl,
			LicenseRequestHeaders = proxy.Vector.LicenseRequestHeaders.ToDictionary(),
		};

		Console.WriteLine($"  manifest: {duration.TotalSeconds:F2} s, {videoTracks.Count} qualities of {videoTracks[0].SegmentCount} segments, audio {string.Join(", ", audioTracks.Select(t => $"{t.Label} of {t.SegmentCount}"))}");
		return new PlaybackSession(proxy, openRequest, audioTracks, duration);
	}

	static PlaybackSession OpenBroadcast(SegmentProxy proxy, BroadcastFollower broadcast, bool opensBestQuality)
	{
		var manifest = broadcast.Current;
		var openRequest = new PlayReadyOpenRequest
		{
			VideoTracks = manifest.VideoTracks,
			VideoTrackIndex = opensBestQuality ? manifest.VideoTracks.Count - 1 : 0,
			IsLive = true,
			StartPosition = broadcast.LivePosition,
			LicenseServerUrl = proxy.Vector.LicenseServerUrl,
			LicenseRequestHeaders = proxy.Vector.LicenseRequestHeaders.ToDictionary(),
		};

		Console.WriteLine($"  broadcast: {manifest.VideoTracks.Count} qualities, {manifest.Live}");
		return new PlaybackSession(proxy, openRequest, manifest.AudioTracks, TimeSpan.Zero, broadcast);
	}

	// What PlayReadyPlayback does ten times a second
	async Task FollowBroadcastAsync(BroadcastFollower broadcast, CancellationToken token)
	{
		while (!token.IsCancellationRequested)
		{
			videoQuality.Update(Player);
			broadcast.Update(Player, videoQuality, 0);
			if (broadcast.MustGoToLive)
			{
				Console.WriteLine($"  to live, at {broadcast.LivePosition.TotalSeconds:F1} s");
				Player.Seek(broadcast.LivePosition);
			}

			await Task.Delay(100, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
		}
	}

	static DashTrack TakeSegmentsBefore(DashTrack track, TimeSpan end)
	{
		var period = track.Periods[0];
		var count = period.SegmentStarts.Count(start => start < end);
		var shortPeriod = period with { SegmentTimes = period.SegmentTimes[..count], SegmentStarts = period.SegmentStarts[..count], SegmentsEnd = end };
		return new DashTrack(shortPeriod, [shortPeriod]);
	}

	/// <summary>Opens the media again with another audio track, as PlayReadyMediaPlayer does when the user selects one.</summary>
	public void ReopenWithAudioTrack(int index)
	{
		Reopen(openRequest with { AudioTrack = audioTracks[index], VideoTrackIndex = videoQuality.CurrentIndex });
	}

	/// <summary>Closes the media and opens it again from its start.</summary>
	public void Reopen() => Reopen(openRequest with { AudioTrack = audioTracks.FirstOrDefault() });

	void Reopen(PlayReadyOpenRequest nextOpenRequest)
	{
		Player.Dispose();
		videoQuality.ForgetRequest();
		Player = Player.CreateReplacement();
		Player.Start(nextOpenRequest);
	}

	public static void AssertTrue(bool condition, string failureMessage)
	{
		if (!condition)
		{
			throw new InvalidOperationException(failureMessage);
		}
	}

	public async Task PlayFromStartAsync()
	{
		await WaitUntilAsync(s => s.Handle is not 0 && s.State is not (int)PlayReadyNativeState.Loading and not (int)PlayReadyNativeState.Idle, TimeSpan.FromSeconds(60), "the media never opened (license or first segments)");
		Player.Play();
		await WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing, TimeSpan.FromSeconds(20), "Play never reached Playing");
	}

	public Task WaitForPositionAsync(long positionMs, string failureMessage) =>
		WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs >= positionMs, TimeSpan.FromMilliseconds(positionMs + 40_000), failureMessage);

	/// <summary>Waits until the media, which plays, reaches <paramref name="positionMs"/> or its end, and throws if it does not play on smoothly meanwhile.</summary>
	public Task PlaySmoothlyToAsync(long positionMs, TimeSpan timeout, string failureMessage)
	{
		var smoothPlayback = new SmoothPlaybackCheck();
		return WaitUntilAsync(s =>
		{
			if (s.State is (int)PlayReadyNativeState.Ended || s.PositionMs >= positionMs)
			{
				return true;
			}

			if (Player.TryGetQualitySnapshot(out var snapshot))
			{
				smoothPlayback.Update(snapshot);
			}

			return false;
		}, timeout, failureMessage);
	}

	public async Task WaitUntilBufferedAsync(TimeSpan duration)
	{
		await WaitUntilOrTimeoutAsync(() => Player.TryGetQualitySnapshot(out var snapshot) && snapshot.BufferedMs >= duration.TotalMilliseconds, TimeSpan.FromSeconds(20));
		AssertTrue(Player.TryGetQualitySnapshot(out var snapshot) && snapshot.BufferedMs >= duration.TotalMilliseconds, $"only {snapshot.BufferedMs} ms are buffered");
	}

	public Task WaitForEndAsync(TimeSpan timeout) =>
		WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Ended, timeout, "the media never ended");

	public async Task SeekAndWaitAsync(TimeSpan position)
	{
		var sequence = Player.Seek(position);
		await WaitUntilAsync(s => s.SeekAppliedSeq >= sequence, TimeSpan.FromSeconds(30), $"the seek to {position.TotalSeconds:F1} s was never applied");
	}

	/// <summary>Waits until the player's state satisfies <paramref name="isReached"/>, and throws if the session fails or the time runs out.</summary>
	public async Task WaitUntilAsync(Func<PlayReadyNativeSnapshot, bool> isReached, TimeSpan timeout, string failureMessage)
	{
		var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
		while (Environment.TickCount64 < deadline)
		{
			if (Player.TryGetSnapshot(out var snapshot))
			{
				if (snapshot.State is (int)PlayReadyNativeState.Error)
				{
					if (Proxy.Vector.IsHevc && snapshot.ErrorHr is decoderMissing)
					{
						throw new InconclusiveException("this PC has no HEVC decoder");
					}

					if (Proxy.Vector.NeedsHardwareDrm && snapshot.ErrorHr is hardwareDrmMissing)
					{
						throw new InconclusiveException("this PC has no hardware DRM");
					}

					throw new InvalidOperationException($"the session failed: 0x{snapshot.ErrorHr:X8} {Player.LastLicenseError}");
				}

				if (isReached(snapshot))
				{
					return;
				}
			}

			await Task.Delay(20);
		}

		throw new TimeoutException(failureMessage);
	}

	/// <summary>
	/// Plays on with a quality that adapts to the connection, as PlayReadyMediaPlayer does, until the height of the decoded video satisfies
	/// <paramref name="isReached"/>, and then for 5 s more. Throws if the video stands still meanwhile, or if its buffer runs dry.
	/// </summary>
	public async Task PlayUntilDecodedHeightAsync(Func<int, bool> isReached, TimeSpan timeout, string failureMessage)
	{
		var lowestBufferedMs = long.MaxValue;
		var decodedHeight = 0;
		var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
		long? reachedTickCount = null;
		var smoothPlayback = new SmoothPlaybackCheck();
		while (reachedTickCount is null || Environment.TickCount64 < reachedTickCount + 5_000)
		{
			AssertTrue(reachedTickCount is not null || Environment.TickCount64 < deadline, $"{failureMessage} (it is {decodedHeight} pixels high)");
			videoQuality.Update(Player);
			if (Player.TryGetQualitySnapshot(out var snapshot))
			{
				AssertTrue(snapshot.Snapshot.State is not (int)PlayReadyNativeState.Error, $"the session failed: 0x{snapshot.Snapshot.ErrorHr:X8} {Player.LastLicenseError}");
				if (snapshot.DecodedHeight != decodedHeight)
				{
					decodedHeight = snapshot.DecodedHeight;
					Console.WriteLine($"  {snapshot.DecodedWidth}x{decodedHeight} at {snapshot.Snapshot.PositionMs} ms, {snapshot.BufferedMs} ms buffered, surface {snapshot.Snapshot.Width}x{snapshot.Snapshot.Height}");
				}

				smoothPlayback.Update(snapshot);
				lowestBufferedMs = Math.Min(lowestBufferedMs, snapshot.BufferedMs);
				AssertTrue(lowestBufferedMs > 0, $"the video stood still at {snapshot.Snapshot.PositionMs} ms: nothing was buffered");
				if (reachedTickCount is null && isReached(decodedHeight))
				{
					reachedTickCount = Environment.TickCount64;
				}
			}

			await Task.Delay(100);
		}

		Console.WriteLine($"  the buffer never held less than {lowestBufferedMs} ms");
		AssertTrue(isReached(decodedHeight), $"the quality did not stay: the video is {decodedHeight} pixels high");
	}

	/// <summary>Waits until the session fails, and returns its error code.</summary>
	public async Task<int> WaitForErrorAsync()
	{
		var errorCode = 0;
		await WaitUntilOrTimeoutAsync(() =>
		{
			if (!Player.TryGetSnapshot(out var snapshot) || snapshot.State is not (int)PlayReadyNativeState.Error)
			{
				return false;
			}

			errorCode = snapshot.ErrorHr;
			return true;
		}, TimeSpan.FromSeconds(60));

		return errorCode is not 0 ? errorCode : throw new TimeoutException("the session never failed");
	}

	/// <summary>Waits until the session fails, and returns its error code, or until it has played to <paramref name="positionMs"/>, and returns 0 for the code.</summary>
	public async Task<(int ErrorCode, long PositionMs)> PlayUntilErrorOrPositionAsync(long positionMs)
	{
		var result = default(PlayReadyNativeSnapshot);
		await WaitUntilOrTimeoutAsync(() => Player.TryGetSnapshot(out result) && (result.State is (int)PlayReadyNativeState.Error || result.PositionMs >= positionMs),
			TimeSpan.FromMilliseconds(positionMs + 60_000));

		var hasFailed = result.State is (int)PlayReadyNativeState.Error;
		AssertTrue(hasFailed || result.PositionMs >= positionMs, $"it neither failed nor played to {positionMs} ms, but is at {result.PositionMs} ms");
		return (hasFailed ? result.ErrorHr : 0, result.PositionMs);
	}

	/// <summary>Waits until <paramref name="hasHappened"/> returns <see langword="true"/> or the time runs out; the caller checks which.</summary>
	public async Task WaitUntilOrTimeoutAsync(Func<bool> hasHappened, TimeSpan timeout)
	{
		var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
		while (Environment.TickCount64 < deadline && !hasHappened())
		{
			await Task.Delay(20);
		}
	}

	/// <summary>The requests started after event <paramref name="firstEventIndex"/>, once each track has <paramref name="countPerTrack"/>, without cancelled ones.</summary>
	public async Task<List<SegmentEvent>> WaitForRequestsAsync(int firstEventIndex, int countPerTrack, TimeSpan timeout)
	{
		List<SegmentEvent> GetRequestsNotCancelled()
		{
			var later = Proxy.GetSegmentEvents().Skip(firstEventIndex).ToList();
			return [.. later.Where(e => e.Kind is SegmentEventKind.Started && !later.Any(a => a.Kind is SegmentEventKind.Aborted && a.RequestId == e.RequestId))];
		}

		await WaitUntilOrTimeoutAsync(() => GetRequestsNotCancelled() is var requests
			&& requests.Count(e => e.Track is "video") >= countPerTrack
			&& requests.Count(e => e.Track is "audio") >= countPerTrack, timeout);
		return GetRequestsNotCancelled();
	}

	public int GetHighestFetchedNumber(string track) =>
		Proxy.GetSegmentEvents().Where(e => e.Track == track && e.Kind is SegmentEventKind.Done).Select(e => e.Number).DefaultIfEmpty(-1).Max();

	/// <summary>The number of the first segment of a track. A <see cref="MultiPeriodTestVector"/> counts on from it in the later Periods.</summary>
	public int FirstNumber => Proxy.Vector switch
	{
		MultiPeriodTestVector => 1,
		BroadcastTestVector => Proxy.GetSegmentEvents().Min(e => e.Number),
		_ => checked((int)Video.Periods[0].StartNumber),
	};

	public int GetLastNumber(DashTrack track) => FirstNumber + track.SegmentCount - 1;

	public void AssertLastSegmentsWereFetched()
	{
		var fetched = Proxy.GetSegmentEvents().Where(e => e.Kind is SegmentEventKind.Done).ToList();
		var lastVideoNumber = GetLastNumber(Video);
		AssertTrue(fetched.Any(e => e.Track is "video" && e.Number == lastVideoNumber), $"the last video segment ({lastVideoNumber}) was never fetched");
		if (audioTracks.Count is 0)
		{
			return;
		}

		var lastAudioNumber = GetLastNumber(Audio);
		AssertTrue(fetched.Any(e => e.Track is "audio" && e.Number == lastAudioNumber), $"the last audio segment ({lastAudioNumber}) was never fetched: the end of the media played without audio");
	}

	/// <summary>Throws if a segment before the last one that was fetched did not arrive: the sound would be missing there.</summary>
	public void AssertNoSegmentIsMissing()
	{
		foreach (var track in audioTracks.Count is 0 ? ["video"] : new[] { "video", "audio" })
		{
			var fetched = Proxy.GetSegmentEvents().Where(e => e.Track == track && e.Kind is SegmentEventKind.Done).Select(e => e.Number).ToHashSet();
			var missing = Enumerable.Range(FirstNumber, fetched.Max() - FirstNumber).Where(number => !fetched.Contains(number)).ToList();
			AssertTrue(missing.Count is 0, $"these {track} segments are missing: {string.Join(", ", missing)}");
		}

		if (audioTracks.Count is 0)
		{
			return;
		}

		var behindMs = (GetHighestFetchedNumber("video") - GetHighestFetchedNumber("audio")) * SegmentDurationMs;
		AssertTrue(behindMs <= 2 * SegmentDurationMs, $"the sound is {behindMs} ms behind the picture");
	}

	public void PrintState()
	{
		if (Player.TryGetSnapshot(out var snapshot))
		{
			Console.WriteLine($"  state {(PlayReadyNativeState)snapshot.State} position {snapshot.PositionMs} ms duration {snapshot.DurationMs} ms error 0x{snapshot.ErrorHr:X8} {Player.LastLicenseError}");
		}
	}

	/// <summary>Prints the last 40 segment events, which show what the feeder fetched around a failure.</summary>
	public void PrintSegments()
	{
		var lines = Proxy.GetSegmentEvents().TakeLast(40).Select(e => $"  {e.Ms,7} ms #{e.RequestId,-4} {e.Track} {e.Number} {e.Kind}");
		Console.WriteLine(string.Join(Environment.NewLine, lines));
	}

	public void Dispose()
	{
		disposalSource.Cancel();
		followingTask.Wait();
		disposalSource.Dispose();
		broadcast?.Dispose();
		Player.Dispose();
	}
}