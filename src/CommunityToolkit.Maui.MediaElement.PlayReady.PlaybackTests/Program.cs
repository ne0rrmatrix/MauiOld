using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

static class Program
{
	// The longest scenario plays about 60 s of media; a hang must not hold the CI job until its own timeout
	static readonly TimeSpan scenarioTimeout = TimeSpan.FromMinutes(4);

	static readonly bool isRunningInGitHubActions = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") is "true";

	static async Task<int> Main(string[] args)
	{
		var nativeDll = Environment.GetEnvironmentVariable("CTM_PLAYREADY_NATIVE_DLL");
		if (!string.IsNullOrEmpty(nativeDll))
		{
			// Lets a test be run against another build of the native component, for example one from before a fix, to see it fail
			NativeLibrary.SetDllImportResolver(typeof(PlayReadyNativePlayer).Assembly, (name, _, _) =>
				name.StartsWith("CommunityToolkit.Maui.MediaElement.PlayReady.Native", StringComparison.OrdinalIgnoreCase) ? NativeLibrary.Load(nativeDll) : 0);
			Console.WriteLine($"native DLL: {nativeDll}");
		}

		if (args is ["list"])
		{
			foreach (var scenario in PlaybackScenarios.All)
			{
				Console.WriteLine($"{scenario.Name,-14} {scenario.Description}");
			}

			return (int)ScenarioExitCode.Passed;
		}

		if (args is ["serve", ..])
		{
			return await ServeBroadcastAsync(hasTimeline: args.Contains("timeline"));
		}

		if (args is ["long", var minutes, ..])
		{
			var duration = TimeSpan.FromMinutes(int.Parse(minutes, CultureInfo.InvariantCulture));
			TestVector vector = args.Contains("dashif") ? new EzdrmTestVector(isLive: true) : new BroadcastTestVector();
			return (int)await RunScenarioAsync(new("long", $"{vector.Name} plays for {duration} without a standstill, a delay or a leak", session => new LongPlayback(session, duration).PlayAsync()) { Vector = vector });
		}

		var scenarios = new List<PlaybackScenario>();
		foreach (var name in args is [] or ["all"] ? PlaybackScenarios.All.Select(s => s.Name) : args)
		{
			var scenario = PlaybackScenarios.All.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
			if (scenario is null)
			{
				Console.WriteLine($"Unknown scenario '{name}'. Scenarios: {string.Join(", ", PlaybackScenarios.All.Select(s => s.Name))}");
				return (int)ScenarioExitCode.UnknownScenario;
			}

			scenarios.Add(scenario);
		}

		return scenarios is [var onlyScenario]
			? (int)await RunScenarioAsync(onlyScenario)
			: await RunEachScenarioInItsOwnProcessAsync(scenarios);
	}

	// Offers the test broadcast to another player, for example the Sample app, until the program is stopped
	static async Task<int> ServeBroadcastAsync(bool hasTimeline)
	{
		await using var proxy = new SegmentProxy(new BroadcastTestVector { HasTimeline = hasTimeline });
		Console.WriteLine($"{proxy.BaseUrl}manifest.mpd");
		await Task.Delay(Timeout.Infinite);
		return (int)ScenarioExitCode.Passed;
	}

	// The native component keeps some of what Windows needs for protected media until its process ends: a fresh process per scenario keeps them
	// independent.
	// A single scenario runs in this process, which is how each of those processes runs its own.
	static async Task<int> RunEachScenarioInItsOwnProcessAsync(IReadOnlyList<PlaybackScenario> scenarios)
	{
		// A test server that is down says nothing about this code, so it must not fail the build
		var unreachableVectors = new HashSet<string>(StringComparer.Ordinal);
		foreach (var vector in scenarios.SelectMany(GetVectors).DistinctBy(v => v.Name))
		{
			if (!await CanReachAsync(vector))
			{
				unreachableVectors.Add(vector.Name);
				WriteWarning($"The {vector.Name} test vector or license server could not be reached, so its PlayReady playback tests were skipped.");
			}
		}

		var results = new List<(string Name, string Result, bool HasFailed)>();
		foreach (var scenario in scenarios)
		{
			if (GetVectors(scenario).Any(v => unreachableVectors.Contains(v.Name)))
			{
				results.Add((scenario.Name, "SKIPPED", false));
				continue;
			}

			var startInfo = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("The test process has no path."))
			{
				UseShellExecute = false,
			};
			startInfo.ArgumentList.Add(scenario.Name);

			using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"The process for scenario {scenario.Name} did not start.");
			using var timeoutSource = new CancellationTokenSource(scenarioTimeout);
			try
			{
				await process.WaitForExitAsync(timeoutSource.Token);
			}
			catch (OperationCanceledException)
			{
				process.Kill(entireProcessTree: true);
				await process.WaitForExitAsync();
				Console.WriteLine($"FAIL {scenario.Name}: it did not finish within {scenarioTimeout.TotalMinutes:F0} minutes and was stopped");
				results.Add((scenario.Name, "FAIL (timed out)", true));
				continue;
			}

			var exitCode = (ScenarioExitCode)process.ExitCode;
			if (exitCode is ScenarioExitCode.Inconclusive)
			{
				WriteWarning($"PlayReady playback scenario {scenario.Name} was inconclusive: it could not create the condition it checks.");
			}

			results.Add(exitCode switch
			{
				ScenarioExitCode.Passed => (scenario.Name, "PASS", false),
				ScenarioExitCode.Inconclusive => (scenario.Name, "INCONCLUSIVE", false),
				_ => (scenario.Name, $"FAIL ({process.ExitCode})", true),
			});
		}

		Console.WriteLine();
		Console.WriteLine("== summary ==");
		foreach (var (name, result, _) in results)
		{
			Console.WriteLine($"{name,-14} {result}");
		}

		var passedCount = results.Count(r => r.Result is "PASS");
		Console.WriteLine($"{passedCount} of {results.Count} PlayReady playback scenarios passed");
		return (int)(results.Any(r => r.HasFailed) ? ScenarioExitCode.Failed : ScenarioExitCode.Passed);
	}

	static IEnumerable<TestVector> GetVectors(PlaybackScenario scenario) => [scenario.Vector, .. scenario.OtherVectors];

	static async Task<ScenarioExitCode> RunScenarioAsync(PlaybackScenario scenario)
	{
		Console.WriteLine($"== {scenario.Name}: {scenario.Description}");
		if (scenario.HasOwnLicenseStore)
		{
			LicenseStore.DeleteOldFolders();
			PlaybackSession.DataFolder = LicenseStore.CreateFolderPath();
		}

		await using var proxy = new SegmentProxy(scenario.Vector);
		using var session = await PlaybackSession.OpenAsync(proxy, scenario.SegmentLimit, scenario.OpensBestQuality, scenario.IsLicenseServerBehindProxy);
		try
		{
			await scenario.RunAsync(session);
			Console.WriteLine($"PASS {scenario.Name}");
			return ScenarioExitCode.Passed;
		}
		catch (InconclusiveException ex)
		{
			Console.WriteLine($"INCONCLUSIVE {scenario.Name}: {ex.Message}");
			session.PrintSegments();
			return ScenarioExitCode.Inconclusive;
		}
		catch (Exception ex)
		{
			Console.WriteLine($"FAIL {scenario.Name}: {ex.Message}");
			session.PrintState();
			session.PrintSegments();
			return ScenarioExitCode.Failed;
		}
	}

	static async Task<bool> CanReachAsync(TestVector vector)
	{
		try
		{
			using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
			foreach (var manifestUrl in vector.UpstreamManifestUrls)
			{
				using var manifestResponse = await http.GetAsync(manifestUrl);
				if (!manifestResponse.IsSuccessStatusCode)
				{
					Console.WriteLine($"The manifest of the {vector.Name} test vector returned HTTP {(int)manifestResponse.StatusCode}.");
					return false;
				}
			}

			// The license server only answers license requests, so a connection is all that can be checked before a test asks for one
			using var licenseServerConnection = new TcpClient();
			using var connectTimeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
			await licenseServerConnection.ConnectAsync(vector.LicenseServerUrl.Host, 443, connectTimeoutSource.Token);
			return true;
		}
		catch (Exception ex) when (ex is HttpRequestException or SocketException or OperationCanceledException)
		{
			Console.WriteLine($"The {vector.Name} test vector could not be reached: {ex.Message}");
			return false;
		}
	}

	static void WriteWarning(string message) =>
		Console.WriteLine(isRunningInGitHubActions ? $"::warning::{message}" : $"WARNING: {message}");
}

enum ScenarioExitCode
{
	Passed = 0,
	Failed = 1,
	UnknownScenario = 2,
	Inconclusive = 3,
}

/// <summary>Thrown when a scenario could not create the condition it checks, so it says nothing about the code.</summary>
sealed class InconclusiveException(string message) : Exception(message);