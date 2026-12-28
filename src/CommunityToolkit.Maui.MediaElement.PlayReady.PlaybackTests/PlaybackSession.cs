namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <summary>One native player playing the test vector through a <see cref="SegmentProxy"/>, with the waits and checks the scenarios use.</summary>
sealed partial class PlaybackSession : IDisposable
{
	readonly PlayReadyOpenRequest openRequest;
	readonly IReadOnlyList<DashTrack> audioTracks;

	PlaybackSession(SegmentProxy proxy, PlayReadyOpenRequest openRequest, IReadOnlyList<DashTrack> audioTracks, TimeSpan duration, int firstNumber, int lastNumber)
	{
		Proxy = proxy;
		this.openRequest = openRequest;
		this.audioTracks = audioTracks;
		Player = Open(audioTracks.Count > 0 ? openRequest.WithAudioTrack(audioTracks[0]) : openRequest);
		Duration = duration;
		FirstNumber = firstNumber;
		LastNumber = lastNumber;
	}

	public SegmentProxy Proxy { get; }

	public PlayReadyNativePlayer Player { get; private set; }

	public TimeSpan Duration { get; }

	public int FirstNumber { get; }

	public int LastNumber { get; }

	public double SegmentDurationMs => Duration.TotalMilliseconds / (LastNumber - FirstNumber + 1);

	public TimeSpan Position => Player.TryGetSnapshot(out var snapshot) ? TimeSpan.FromMilliseconds(snapshot.PositionMs) : TimeSpan.Zero;

	public static async Task<PlaybackSession> OpenAsync(SegmentProxy proxy, int? segmentLimit)
	{
		using var http = new HttpClient();
		var manifest = await DashManifest.LoadAsync(new Uri(proxy.BaseUrl + "manifest.mpd"), http, CancellationToken.None);
		var segmentCount = segmentLimit ?? manifest.Video.SegmentCount;
		var duration = segmentLimit is int limit
			? TimeSpan.FromMilliseconds(manifest.Duration.TotalMilliseconds / manifest.Video.SegmentCount * limit)
			: manifest.Duration;

		var openRequest = new PlayReadyOpenRequest
		{
			InitUrl = manifest.Video.InitUrl.ToString(),
			SegmentBaseUrl = manifest.Video.SegmentBaseUrl,
			SegmentPrefix = manifest.Video.SegmentPrefix,
			SegmentSuffix = manifest.Video.SegmentSuffix,
			StartNumber = manifest.Video.StartNumber,
			SegmentCount = segmentCount,
			Duration = duration,
			LicenseServerUrl = proxy.Vector.LicenseServerUrl,
			LicenseRequestHeaders = proxy.Vector.LicenseRequestHeaders.ToDictionary(),
		};

		Console.WriteLine($"  manifest: {duration.TotalSeconds:F2} s, {segmentCount} segments, video {manifest.Video.SegmentPrefix}*, audio {string.Join(", ", manifest.AudioTracks.Select(t => t.SegmentPrefix + "*"))}");
		return new PlaybackSession(proxy, openRequest, manifest.AudioTracks, duration, manifest.Video.StartNumber, manifest.Video.StartNumber + segmentCount - 1);
	}

	static PlayReadyNativePlayer Open(PlayReadyOpenRequest openRequest)
	{
		var player = new PlayReadyNativePlayer();
		player.Start(openRequest);
		return player;
	}

	/// <summary>Opens the media again with another audio track, as PlayReadyMediaPlayer does when the user selects one.</summary>
	public void ReopenWithAudioTrack(int index)
	{
		Player.Dispose();
		Player = Open(openRequest.WithAudioTrack(audioTracks[index]));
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

	public void AssertLastSegmentsWereFetched()
	{
		var fetched = Proxy.GetSegmentEvents().Where(e => e.Kind is SegmentEventKind.Done).ToList();
		AssertTrue(fetched.Any(e => e.Track is "video" && e.Number == LastNumber), $"the last video segment ({LastNumber}) was never fetched");
		AssertTrue(fetched.Any(e => e.Track is "audio" && e.Number == LastNumber), $"the last audio segment ({LastNumber}) was never fetched: the end of the media played without audio");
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

	public void Dispose() => Player.Dispose();
}