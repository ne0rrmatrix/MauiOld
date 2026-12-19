using System.Diagnostics;
using System.Runtime.InteropServices;
using CommunityToolkit.Maui.PlayReady;

namespace PlayReadyHarness;

static class Program
{
	// Axinom public test vector "DASH H.264 Single Key" (https://github.com/Axinom/public-test-vectors), the one the Sample plays on Windows
	const string upstreamBase = "https://media.axprod.net/TestVectors/Dash/protected_dash_1080p_h264_singlekey/";
	const string licenseServerUrl = "https://drm-playready-licensing.axprod.net/AcquireLicense";
	const string licenseToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.ewogICJ2ZXJzaW9uIjogMSwKICAiY29tX2tleV9pZCI6ICI2OWU1NDA4OC1lOWUwLTQ1MzAtOGMxYS0xZWI2ZGNkMGQxNGUiLAogICJtZXNzYWdlIjogewogICAgInR5cGUiOiAiZW50aXRsZW1lbnRfbWVzc2FnZSIsCiAgICAidmVyc2lvbiI6IDIsCiAgICAibGljZW5zZSI6IHsKICAgICAgImFsbG93X3BlcnNpc3RlbmNlIjogdHJ1ZQogICAgfSwKICAgICJjb250ZW50X2tleXNfc291cmNlIjogewogICAgICAiaW5saW5lIjogWwogICAgICAgIHsKICAgICAgICAgICJpZCI6ICI0MDYwYTg2NS04ODc4LTQyNjctOWNiZi05MWFlNWJhZTFlNzIiLAogICAgICAgICAgImVuY3J5cHRlZF9rZXkiOiAid3QzRW51dVI1UkFybjZBRGYxNkNCQT09IiwKICAgICAgICAgICJ1c2FnZV9wb2xpY3kiOiAiUG9saWN5IEEiCiAgICAgICAgfQogICAgICBdCiAgICB9LAogICAgImNvbnRlbnRfa2V5X3VzYWdlX3BvbGljaWVzIjogWwogICAgICB7CiAgICAgICAgIm5hbWUiOiAiUG9saWN5IEEiLAogICAgICAgICJwbGF5cmVhZHkiOiB7CiAgICAgICAgICAibWluX2RldmljZV9zZWN1cml0eV9sZXZlbCI6IDE1MCwKICAgICAgICAgICJwbGF5X2VuYWJsZXJzIjogWwogICAgICAgICAgICAiNzg2NjI3RDgtQzJBNi00NEJFLThGODgtMDhBRTI1NUIwMUE3IgogICAgICAgICAgXQogICAgICAgIH0KICAgICAgfQogICAgXQogIH0KfQ.l8PnZznspJ6lnNmfAE9UQV532Ypzt1JXQkvrk8gFSRw";

	static readonly Dictionary<string, (string Description, Func<Session, Task> Run)> scenarios = new(StringComparer.OrdinalIgnoreCase)
	{
		["play"] = ("opens, gets a license and plays 8 s", PlayAsync),
		["stop"] = ("Stop (Pause + seek to 0) then Play plays from the start", StopAsync),
		["pausestop"] = ("Pause, then Stop, then Play plays from the start", PauseStopAsync),
		["back"] = ("a seek back into the buffer plays from there and fetches nothing before it again", BackAsync),
		["race"] = ("a buffered seek that cancels an audio request keeps audio and video on the same segment (fix b7eab4d1)", RaceAsync),
		["end"] = ("plays to the end (both last segments fetched), then Play restarts from 0", EndAsync),
		["endseek"] = ("at the end, a seek back into the buffer fetches no segment again and ends again", EndSeekAsync),
		["raceend"] = ("the same race near the end: the last audio segment is still fetched and the media ends", RaceEndAsync),
		["stopbuffered"] = ("Stop at 4 s is served from the buffer: no segment is fetched again (WIN3-2)", StopBufferedAsync),
		["shortstop"] = ("media of 4 segments (all in the startup burst): Stop then Play plays from the start (WIN3-1)", StopAsync),
		["shortnearend"] = ("control: 4 segments, a seek to 13 s is applied and the media ends", session => SeekThenEndAsync(session, TimeSpan.FromSeconds(13))),
		["shortend"] = ("4 segments, a seek to 16 s, where the last sample ends, is applied and the media ends (NAT4-1)", session => SeekThenEndAsync(session, TimeSpan.FromSeconds(16))),
		["shortduration"] = ("4 segments, a seek to the reported duration is applied and the media ends (NAT4-1)", session => SeekThenEndAsync(session, session.Duration)),
		["shortpast"] = ("4 segments, skip forward 30 s from 4 s is applied and the media ends (NAT4-1)", session => SeekThenEndAsync(session, TimeSpan.FromSeconds(34))),
		["longpast"] = ("control: the whole media, a seek 15 s past its end is applied and the media ends", session => SeekThenEndAsync(session, session.Duration + TimeSpan.FromSeconds(15))),
		["shortreplay"] = ("media of 4 segments: Play at the end plays from the start again (WIN3-1)", ShortReplayAsync),
	};

	// Media that the startup burst loads whole: no feeder runs, and only the session tick can apply a seek
	const int shortSegmentCount = 4;

	static async Task<int> Main(string[] args)
	{
		var nativeDll = Environment.GetEnvironmentVariable("CTM_NATIVE_DLL");
		if (!string.IsNullOrEmpty(nativeDll))
		{
			// Test another build of the native component, for example one from before a fix
			NativeLibrary.SetDllImportResolver(typeof(PlayReadyNativePlayer).Assembly, (name, _, _) =>
				name.StartsWith("CommunityToolkit.Maui.MediaElement.PlayReady.Native", StringComparison.OrdinalIgnoreCase) ? NativeLibrary.Load(nativeDll) : 0);
			Console.WriteLine($"native DLL: {nativeDll}");
		}

		var requested = args.Length > 0 ? args : [Environment.GetEnvironmentVariable("SCENARIO") ?? "all"];
		if (requested is ["list"])
		{
			foreach (var (name, scenario) in scenarios)
			{
				Console.WriteLine($"{name,-10} {scenario.Description}");
			}

			return 0;
		}

		if (requested is ["all"])
		{
			return await RunEachInOwnProcessAsync();
		}

		var failures = 0;
		foreach (var name in requested)
		{
			if (!scenarios.TryGetValue(name, out var scenario))
			{
				Console.WriteLine($"unknown scenario '{name}'; scenarios: {string.Join(", ", scenarios.Keys)}");
				return 2;
			}

			failures += await RunScenarioAsync(name, scenario.Run) ? 0 : 1;
		}

		return failures is 0 ? 0 : 1;
	}

	// The native session is one per process: each scenario gets a fresh process, as an app would after a restart
	static async Task<int> RunEachInOwnProcessAsync()
	{
		var results = new List<(string Name, int ExitCode)>();
		foreach (var name in scenarios.Keys)
		{
			using var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, name) { UseShellExecute = false })
				?? throw new InvalidOperationException("Could not start a scenario process.");
			await process.WaitForExitAsync();
			results.Add((name, process.ExitCode));
		}

		Console.WriteLine();
		Console.WriteLine("== summary ==");
		foreach (var (name, exitCode) in results)
		{
			Console.WriteLine($"{name,-10} {(exitCode is 0 ? "PASS" : $"FAIL ({exitCode})")}");
		}

		return results.All(r => r.ExitCode is 0) ? 0 : 1;
	}

	static async Task<bool> RunScenarioAsync(string name, Func<Session, Task> run)
	{
		Console.WriteLine($"== {name}: {scenarios[name].Description}");
		await using var proxy = new SegmentProxy(upstreamBase);
		using var session = await Session.OpenAsync(proxy, licenseServerUrl, licenseToken, name.StartsWith("short", StringComparison.Ordinal) ? shortSegmentCount : null);
		try
		{
			await run(session);
			Console.WriteLine($"PASS {name}");
			return true;
		}
		catch (InconclusiveException ex)
		{
			Console.WriteLine($"{ex.Message} ({name})");
			session.PrintSegments();
			return false;
		}
		catch (Exception ex)
		{
			Console.WriteLine($"FAIL {name}: {ex.Message}");
			session.PrintState();
			session.PrintSegments();
			return false;
		}
	}

	static async Task PlayAsync(Session session)
	{
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(8_000, "playback never reached 8 s");
	}

	static async Task StopAsync(Session session)
	{
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(6_000, "playback never reached 6 s");

		session.Player.Pause();
		await session.SeekAndWaitAsync(TimeSpan.Zero);
		await session.WaitAsync(s => s.State is (int)PlayReadyNativeState.Paused && s.PositionMs < 1_000, TimeSpan.FromSeconds(10), "Stop did not leave it paused at 0");

		session.Player.Play();
		await session.WaitAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs is >= 2_000 and < 8_000, TimeSpan.FromSeconds(15), "Play after Stop did not play from the start");
	}

	static async Task SeekThenEndAsync(Session session, TimeSpan target)
	{
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(4_000, "playback never reached 4 s");
		Console.WriteLine($"  seek to {target.TotalSeconds:F2} s (duration {session.Duration.TotalSeconds:F2} s)");
		await session.SeekAndWaitAsync(target);
		session.PrintState();
		await session.WaitForEndAsync(TimeSpan.FromSeconds(30));
	}

	static async Task PauseStopAsync(Session session)
	{
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(6_000, "playback never reached 6 s");

		session.Player.Pause();
		await session.WaitAsync(s => s.State is (int)PlayReadyNativeState.Paused, TimeSpan.FromSeconds(10), "Pause did not pause");
		await Task.Delay(1_000);

		session.Player.Pause();
		await session.SeekAndWaitAsync(TimeSpan.Zero);
		session.Player.Play();
		await session.WaitAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs is >= 2_000 and < 8_000, TimeSpan.FromSeconds(15), "Play after Pause and Stop did not play from the start");
	}

	static async Task BackAsync(Session session)
	{
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(20_000, "playback never reached 20 s");

		var before = session.Proxy.Snapshot().Count;
		var highestVideoBefore = session.HighestNumber("video");
		// 5 s: the buffer keeps 300 samples behind the playhead per track, about 12 s of this video but only about 7 s of its audio
		var target = TimeSpan.FromMilliseconds(session.Position.TotalMilliseconds - 5_000);
		await session.SeekAndWaitAsync(target);
		await session.WaitAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs > target.TotalMilliseconds + 3_000, TimeSpan.FromSeconds(15), "it did not play on after the seek back");

		var refetched = session.Proxy.Snapshot().Skip(before).Where(e => e.Kind is SegmentEventKind.Started && e.Number < highestVideoBefore).ToList();
		Check(refetched.Count is 0, $"the buffered seek fetched earlier segments again: {string.Join(", ", refetched.Select(e => $"{e.Track} {e.Number}"))}");
	}

	static async Task RaceAsync(Session session)
	{
		session.Proxy.AudioDelayMs = 1_500;
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(10_000, "playback never reached 10 s");
		await ForceAudioCancelRaceAsync(session);
	}

	static async Task EndAsync(Session session)
	{
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(2_000, "playback never reached 2 s");
		await session.SeekAndWaitAsync(session.Duration - TimeSpan.FromSeconds(14));
		await session.WaitForEndAsync(TimeSpan.FromSeconds(45));
		session.CheckLastSegmentsFetched();

		// What PlayReadyMediaPlayer.Play does at the end: back to 0, then play
		await session.SeekAndWaitAsync(TimeSpan.Zero);
		session.Player.Play();
		await session.WaitAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs is >= 2_000 and < 10_000, TimeSpan.FromSeconds(20), "Play at the end did not play from the start");
	}

	static async Task StopBufferedAsync(Session session)
	{
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(4_000, "playback never reached 4 s");

		var before = session.Proxy.Snapshot().Count;
		session.Player.Pause();
		await session.SeekAndWaitAsync(TimeSpan.Zero);
		session.Player.Play();
		await session.WaitAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs is >= 1_000 and < 4_000, TimeSpan.FromSeconds(15), "Play after Stop did not play from the start");

		var refetched = session.Proxy.Snapshot().Skip(before).Where(e => e.Kind is SegmentEventKind.Started && e.Number == session.FirstNumber).ToList();
		Check(refetched.Count is 0, $"Stop fetched the first segments again: {string.Join(", ", refetched.Select(e => $"{e.Track} {e.Number}"))}");
	}

	static async Task ShortReplayAsync(Session session)
	{
		await session.PlayFromStartAsync();
		await session.WaitForEndAsync(TimeSpan.FromSeconds(40));

		// What PlayReadyMediaPlayer.Play does at the end: back to 0, then play
		await session.SeekAndWaitAsync(TimeSpan.Zero);
		session.Player.Play();
		await session.WaitAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs is >= 2_000 and < 10_000, TimeSpan.FromSeconds(20), "Play at the end did not play from the start");
	}

	static async Task EndSeekAsync(Session session)
	{
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(2_000, "playback never reached 2 s");
		await session.SeekAndWaitAsync(session.Duration - TimeSpan.FromSeconds(14));
		await session.WaitForEndAsync(TimeSpan.FromSeconds(45));

		var before = session.Proxy.Snapshot().Count;
		await session.SeekAndWaitAsync(session.Duration - TimeSpan.FromSeconds(4));
		session.Player.Play();
		await session.WaitForEndAsync(TimeSpan.FromSeconds(20));

		var fetched = session.Proxy.Snapshot().Skip(before).Where(e => e.Kind is SegmentEventKind.Started).ToList();
		Check(fetched.Count is 0, $"the seek back into the buffer at the end fetched segments again: {string.Join(", ", fetched.Select(e => $"{e.Track} {e.Number}"))}");
	}

	static async Task RaceEndAsync(Session session)
	{
		session.Proxy.AudioDelayMs = 1_500;
		session.Proxy.AudioDelayFromNumber = session.LastNumber - 12;
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(2_000, "playback never reached 2 s");
		await session.SeekAndWaitAsync(session.Duration - TimeSpan.FromSeconds(44));
		await session.WaitForPositionAsync((long)(session.Duration.TotalMilliseconds - 40_000), "playback never resumed after the seek near the end");
		await ForceAudioCancelRaceAsync(session);
		await session.WaitForEndAsync(TimeSpan.FromSeconds(70));
		session.CheckLastSegmentsFetched();
	}

	// Waits until audio segment k is in flight after video segment k was appended, then seeks into the buffer, which
	// cancels that audio request. Before the fix video went on at k + 1 and audio at k for the rest of the media.
	static async Task ForceAudioCancelRaceAsync(Session session)
	{
		var unbufferedSeeks = 0;
		for (var attempt = 1; attempt <= 6; attempt++)
		{
			var deadline = Environment.TickCount64 + 20_000;
			var audioNumber = -1;
			while (Environment.TickCount64 < deadline && (audioNumber = session.Proxy.FindAudioInFlightAfterItsVideo()) < 0)
			{
				await Task.Delay(5);
			}

			Check(audioNumber >= 0, "no audio segment request was ever in flight after its video segment");

			var before = session.Proxy.Snapshot().Count;
			// Into segment k - 1, the last one both tracks have whole: forward of the playhead, as the buffer behind it is trimmed
			var target = TimeSpan.FromMilliseconds(Math.Max(session.Position.TotalMilliseconds, (audioNumber - session.FirstNumber - 1) * session.SegmentDurationMs + 500));
			await session.SeekAndWaitAsync(target);

			await session.WaitForAsync(() => session.Proxy.Snapshot().Skip(before).Any(e => e.Track is "audio" && e.Number == audioNumber && e.Kind is not SegmentEventKind.Started), TimeSpan.FromSeconds(10));
			var cancelled = session.Proxy.Snapshot().Skip(before).Any(e => e.Track is "audio" && e.Number == audioNumber && e.Kind is SegmentEventKind.Aborted);
			var after = await session.WaitForRequestsAsync(before, 3, TimeSpan.FromSeconds(60));
			var videoNumbers = after.Where(e => e.Track is "video").Select(e => e.Number).Take(3).ToList();
			var audioNumbers = after.Where(e => e.Track is "audio").Select(e => e.Number).Take(3).ToList();
			Console.WriteLine($"  attempt {attempt}: audio {audioNumber} in flight; seek to {target.TotalSeconds:F1} s; then video {string.Join(",", videoNumbers)} audio {string.Join(",", audioNumbers)}{(cancelled ? string.Empty : " (audio request finished, not cancelled)")}");

			if (Environment.GetEnvironmentVariable("HARNESS_VERBOSE") is "1")
			{
				session.PrintSegments(before - 6);
			}

			// A seek the buffer cannot serve restarts both tracks at the segment that holds the target: no race to check
			var targetNumber = session.FirstNumber + (int)(target.TotalMilliseconds / session.SegmentDurationMs);
			var wasBuffered = videoNumbers.Count > 0 && videoNumbers[0] > targetNumber;
			if (!wasBuffered)
			{
				unbufferedSeeks++;
			}

			if (!cancelled || !wasBuffered || audioNumbers.Count is 0)
			{
				continue;
			}

			Check(videoNumbers.SequenceEqual(audioNumbers), $"audio and video went on from different segments after the buffered seek: video {string.Join(",", videoNumbers)}, audio {string.Join(",", audioNumbers)}");
			return;
		}

		throw new InconclusiveException(unbufferedSeeks is 6
			? "INCONCLUSIVE: none of the 6 seeks into the buffer was served from it (they refetched from the target's segment), so the buffered-seek path never ran"
			: "INCONCLUSIVE: the race could not be forced in 6 attempts");
	}

	static void Check(bool condition, string message)
	{
		if (!condition)
		{
			throw new InvalidOperationException(message);
		}
	}

	sealed class InconclusiveException(string message) : Exception(message);

	internal sealed class Session : IDisposable
	{
		Session(SegmentProxy proxy, PlayReadyNativePlayer player, TimeSpan duration, int firstNumber, int lastNumber)
		{
			Proxy = proxy;
			Player = player;
			Duration = duration;
			FirstNumber = firstNumber;
			LastNumber = lastNumber;
		}

		public SegmentProxy Proxy { get; }

		public PlayReadyNativePlayer Player { get; }

		public TimeSpan Duration { get; }

		public int FirstNumber { get; }

		public int LastNumber { get; }

		public double SegmentDurationMs => Duration.TotalMilliseconds / (LastNumber - FirstNumber + 1);

		public TimeSpan Position => Player.TryGetSnapshot(out var snapshot) ? TimeSpan.FromMilliseconds(snapshot.PositionMs) : TimeSpan.Zero;

		public static async Task<Session> OpenAsync(SegmentProxy proxy, string licenseUrl, string token, int? segmentLimit = null)
		{
			using var http = new HttpClient();
			var manifest = await DashManifest.LoadAsync(new Uri(proxy.BaseUrl + "manifest.mpd"), http, CancellationToken.None);
			var audio = manifest.Audio ?? throw new InvalidOperationException("the test vector has no audio track");
			var segmentCount = segmentLimit ?? manifest.Video.SegmentCount;
			var duration = segmentLimit is int limit
				? TimeSpan.FromMilliseconds(manifest.Duration.TotalMilliseconds / manifest.Video.SegmentCount * limit)
				: manifest.Duration;

			var player = new PlayReadyNativePlayer();
			player.Start(new PlayReadyOpenRequest
			{
				InitUrl = manifest.Video.InitUrl.ToString(),
				SegmentBaseUrl = manifest.Video.SegmentBaseUrl,
				SegmentPrefix = manifest.Video.SegmentPrefix,
				SegmentSuffix = manifest.Video.SegmentSuffix,
				StartNumber = manifest.Video.StartNumber,
				SegmentCount = segmentCount,
				Duration = duration,
				AudioInitUrl = audio.InitUrl.ToString(),
				AudioSegmentBaseUrl = audio.SegmentBaseUrl,
				AudioSegmentPrefix = audio.SegmentPrefix,
				AudioSegmentSuffix = audio.SegmentSuffix,
				LicenseServerUrl = new Uri(licenseUrl),
				LicenseRequestHeaders = new Dictionary<string, string> { ["X-AxDRM-Message"] = token },
			});

			Console.WriteLine($"  manifest: {duration.TotalSeconds:F2} s, {segmentCount} segments, video {manifest.Video.SegmentPrefix}*, audio {audio.SegmentPrefix}*");
			return new Session(proxy, player, duration, manifest.Video.StartNumber, manifest.Video.StartNumber + segmentCount - 1);
		}

		public async Task PlayFromStartAsync()
		{
			await WaitAsync(s => s.Handle != 0 && s.State is not (int)PlayReadyNativeState.Loading and not (int)PlayReadyNativeState.Idle, TimeSpan.FromSeconds(60), "the media never opened (license or first segments)");
			Player.Play();
			await WaitAsync(s => s.State is (int)PlayReadyNativeState.Playing, TimeSpan.FromSeconds(20), "Play never reached Playing");
		}

		public Task WaitForPositionAsync(long positionMs, string message) =>
			WaitAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs >= positionMs, TimeSpan.FromMilliseconds(positionMs + 40_000), message);

		public Task WaitForEndAsync(TimeSpan timeout) =>
			WaitAsync(s => s.State is (int)PlayReadyNativeState.Ended, timeout, "the media never ended");

		public async Task SeekAndWaitAsync(TimeSpan position)
		{
			var sequence = Player.Seek(position);
			await WaitAsync(s => s.SeekAppliedSeq >= sequence, TimeSpan.FromSeconds(30), $"the seek to {position.TotalSeconds:F1} s was never applied");
		}

		public async Task WaitAsync(Func<PlayReadyNativeSnapshot, bool> condition, TimeSpan timeout, string message)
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

					if (condition(snapshot))
					{
						return;
					}
				}

				await Task.Delay(20);
			}

			throw new TimeoutException(message);
		}

		public async Task<bool> WaitForAsync(Func<bool> condition, TimeSpan timeout)
		{
			var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
			while (Environment.TickCount64 < deadline)
			{
				if (condition())
				{
					return true;
				}

				await Task.Delay(20);
			}

			return false;
		}

		// The requests started after event index `from` once each track has `count` of them (cancelled ones excluded)
		public async Task<List<SegmentEvent>> WaitForRequestsAsync(int from, int count, TimeSpan timeout)
		{
			List<SegmentEvent> Started()
			{
				var all = Proxy.Snapshot();
				var later = all.Skip(from).ToList();
				return [.. later.Where(e => e.Kind is SegmentEventKind.Started
					&& !later.Any(a => a.Kind is SegmentEventKind.Aborted && a.RequestId == e.RequestId))];
			}

			await WaitForAsync(() => Started() is var s && s.Count(e => e.Track is "video") >= count && s.Count(e => e.Track is "audio") >= count, timeout);
			return Started();
		}

		public int HighestNumber(string track) =>
			Proxy.Snapshot().Where(e => e.Track == track && e.Kind is SegmentEventKind.Done).Select(e => e.Number).DefaultIfEmpty(-1).Max();

		public void CheckLastSegmentsFetched()
		{
			var done = Proxy.Snapshot().Where(e => e.Kind is SegmentEventKind.Done).ToList();
			Check(done.Any(e => e.Track is "video" && e.Number == LastNumber), $"the last video segment ({LastNumber}) was never fetched");
			Check(done.Any(e => e.Track is "audio" && e.Number == LastNumber), $"the last audio segment ({LastNumber}) was never fetched: the end of the media played without audio");
		}

		public void PrintState()
		{
			if (Player.TryGetSnapshot(out var s))
			{
				Console.WriteLine($"  state {(PlayReadyNativeState)s.State} position {s.PositionMs} ms duration {s.DurationMs} ms error 0x{s.ErrorHr:X8} {Player.LastLicenseError}");
			}
		}

		public void PrintSegments(int from = -1)
		{
			var all = Proxy.Snapshot();
			var lines = (from >= 0 ? all.Skip(from) : all.TakeLast(40)).Select(e => $"  {e.Ms,7} ms #{e.RequestId,-4} {e.Track} {e.Number} {e.Kind}");
			Console.WriteLine(string.Join(Environment.NewLine, lines));
		}

		public void Dispose() => Player.Dispose();
	}
}
