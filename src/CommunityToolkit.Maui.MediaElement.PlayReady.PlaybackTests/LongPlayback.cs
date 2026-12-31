using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <summary>
/// Plays a broadcast for hours, and reports what only shows after a long time: memory and handles that grow, and playback that gets later than live.
/// It is not one of the <see cref="PlaybackScenarios"/>, which all together take less time.
/// </summary>
sealed partial class LongPlayback(PlaybackSession session, TimeSpan duration)
{
	const double megabyte = 1024 * 1024;

	const int samplesPerRun = 180;

	// Windows and the player keep more until the buffer is full and every quality has played, and the test server until its stream comes again
	const double warmUpPart = 0.15;

	const double allowedGrowthMegabytes = 50;
	const int allowedHandleGrowth = 100;

	const uint keepUntilCleared = 0x80000000, keepSystemOn = 0x1, keepDisplayOn = 0x2;

	static readonly TimeSpan allowedDrift = TimeSpan.FromSeconds(2);

	readonly List<Sample> samples = [];

	int standstillCount;

	/// <exception cref="InvalidOperationException">The broadcast stood still, got later, or left memory or handles behind.</exception>
	public async Task PlayAsync()
	{
		// Only as long as this process runs, and without a change to the settings of the PC
		if (SetThreadExecutionState(keepUntilCleared | keepSystemOn | keepDisplayOn) is 0)
		{
			Console.WriteLine("  WARNING: the PC can go to sleep during this run");
		}

		await session.PlayFromStartAsync();
		var clock = Stopwatch.StartNew();
		var firstPosition = session.Position;
		var nextSample = TimeSpan.Zero;
		var smoothPlayback = new SmoothPlaybackCheck();
		while (clock.Elapsed < duration)
		{
			PlaybackSession.AssertTrue(session.Player.TryGetQualitySnapshot(out var snapshot), "the player has no state");
			PlaybackSession.AssertTrue(!session.HasFailed, $"the session failed after {clock.Elapsed}: 0x{snapshot.Snapshot.ErrorHr:X8} {session.Player.LastLicenseError}");
			PlaybackSession.AssertTrue(!session.HasWaitedTooLong, $"nothing new came for a minute, after {clock.Elapsed}");
			try
			{
				smoothPlayback.Update(snapshot);
			}
			catch (InvalidOperationException ex)
			{
				// The rest of the run still tells about memory, so it goes on
				standstillCount++;
				Console.WriteLine($"  {clock.Elapsed:hh\\:mm\\:ss} {ex.Message}");
				smoothPlayback = new SmoothPlaybackCheck();
			}

			if (clock.Elapsed >= nextSample)
			{
				AddSample(clock.Elapsed, clock.Elapsed - (session.Position - firstPosition), snapshot);
				nextSample += duration / samplesPerRun;
			}

			await Task.Delay(100);
		}

		Check();
	}

	[LibraryImport("kernel32.dll")]
	private static partial uint SetThreadExecutionState(uint flags);

	static double GetMedian(IEnumerable<double> values)
	{
		var sorted = values.Order().ToList();
		return sorted[sorted.Count / 2];
	}

	// Windows plays protected media in processes of their own. Those of other apps count as well, so it is reported and not checked.
	static double GetMegabytesOfProtectedProcesses()
	{
		var processes = Process.GetProcessesByName("mfpmp");
		var bytes = processes.Sum(p => p.PrivateMemorySize64);
		foreach (var process in processes)
		{
			process.Dispose();
		}

		return bytes / megabyte;
	}

	void AddSample(TimeSpan time, TimeSpan drift, in PlayReadyNativeQualitySnapshot snapshot)
	{
		GC.Collect();
		GC.WaitForPendingFinalizers();
		using var process = Process.GetCurrentProcess();

		// The test server of this process keeps its segments in managed memory, which says nothing about the player
		var managed = GC.GetGCMemoryInfo().TotalCommittedBytes / megabyte;
		var sample = new Sample((process.PrivateMemorySize64 / megabyte) - managed, GC.GetTotalMemory(false) / megabyte, process.HandleCount, process.Threads.Count, drift);
		samples.Add(sample);
		Console.WriteLine(
			$"  {time:hh\\:mm\\:ss} {(PlayReadyNativeState)snapshot.Snapshot.State}, {drift.TotalMilliseconds:F0} ms later, {(session.Window.LivePosition - session.Position).TotalSeconds:F1} s behind live, "
			+ $"{snapshot.BufferedMs} ms buffered, height {snapshot.DecodedHeight}, native {sample.NativeMegabytes:F0} MB, managed {sample.ManagedMegabytes:F0} MB, protected processes {GetMegabytesOfProtectedProcesses():F0} MB, {sample.HandleCount} handles, {sample.ThreadCount} threads");
	}

	void Check()
	{
		var settled = samples.Skip((int)(samples.Count * warmUpPart)).ToList();
		var count = Math.Max(1, settled.Count / 10);
		var (first, last) = (settled.Take(count).ToList(), settled.TakeLast(count).ToList());
		var megabytes = GetMedian(last.Select(s => s.NativeMegabytes)) - GetMedian(first.Select(s => s.NativeMegabytes));
		var handles = GetMedian(last.Select(s => (double)s.HandleCount)) - GetMedian(first.Select(s => (double)s.HandleCount));
		var drift = TimeSpan.FromMilliseconds(GetMedian(last.Select(s => s.Drift.TotalMilliseconds)));
		Console.WriteLine($"  after {duration}: {megabytes:F1} MB and {handles:F0} handles more, {drift.TotalMilliseconds:F0} ms later than it opened, stood still {standstillCount} times");
		PlaybackSession.AssertTrue(standstillCount is 0, $"it stood still {standstillCount} times");
		PlaybackSession.AssertTrue(megabytes <= allowedGrowthMegabytes, $"the memory grew by {megabytes:F1} MB");
		PlaybackSession.AssertTrue(handles <= allowedHandleGrowth, $"the number of handles grew by {handles:F0}");
		PlaybackSession.AssertTrue(drift.Duration() <= allowedDrift, $"it is {drift.TotalSeconds:F1} s later than it opened");
	}

	readonly record struct Sample(double NativeMegabytes, double ManagedMegabytes, int HandleCount, int ThreadCount, TimeSpan Drift);
}
