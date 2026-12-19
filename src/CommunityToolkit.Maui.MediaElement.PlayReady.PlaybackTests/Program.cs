using System.Diagnostics;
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
				Console.WriteLine($"{scenario.Name,-13} {scenario.Description}");
			}

			return (int)ScenarioExitCode.Passed;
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

	// The native component keeps one session per process, as an app does: a fresh process per scenario keeps them independent.
	// A single scenario runs in this process, which is how each of those processes runs its own.
	static async Task<int> RunEachScenarioInItsOwnProcessAsync(IReadOnlyList<PlaybackScenario> scenarios)
	{
		if (!await CanReachAxinomAsync())
		{
			// A test server that is down says nothing about this code, so it must not fail the build
			WriteWarning("Axinom's test vector or license server could not be reached, so the PlayReady playback tests were skipped.");
			return (int)ScenarioExitCode.Passed;
		}

		var results = new List<(string Name, string Result, bool HasFailed)>();
		foreach (var scenario in scenarios)
		{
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
			Console.WriteLine($"{name,-13} {result}");
		}

		var passedCount = results.Count(r => r.Result is "PASS");
		Console.WriteLine($"{passedCount} of {results.Count} PlayReady playback scenarios passed");
		return (int)(results.Any(r => r.HasFailed) ? ScenarioExitCode.Failed : ScenarioExitCode.Passed);
	}

	static async Task<ScenarioExitCode> RunScenarioAsync(PlaybackScenario scenario)
	{
		Console.WriteLine($"== {scenario.Name}: {scenario.Description}");
		await using var proxy = new SegmentProxy(AxinomTestVector.ManifestBaseUrl);
		using var session = await PlaybackSession.OpenAsync(proxy, scenario.SegmentLimit);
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

	static async Task<bool> CanReachAxinomAsync()
	{
		try
		{
			using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
			using var manifestResponse = await http.GetAsync(AxinomTestVector.ManifestBaseUrl + "manifest.mpd");
			if (!manifestResponse.IsSuccessStatusCode)
			{
				Console.WriteLine($"The test vector's manifest returned HTTP {(int)manifestResponse.StatusCode}.");
				return false;
			}

			// The license server only answers license requests, so a connection is all that can be checked before a test asks for one
			using var licenseServerConnection = new TcpClient();
			using var connectTimeoutSource = new CancellationTokenSource(TimeSpan.FromSeconds(30));
			await licenseServerConnection.ConnectAsync(AxinomTestVector.LicenseServerUrl.Host, 443, connectTimeoutSource.Token);
			return true;
		}
		catch (Exception ex) when (ex is HttpRequestException or SocketException or OperationCanceledException)
		{
			Console.WriteLine($"Axinom could not be reached: {ex.Message}");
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

/// <summary>Axinom's public "DASH H.264 Single Key" vector (https://github.com/Axinom/public-test-vectors), which the Sample plays on Windows.</summary>
static class AxinomTestVector
{
	public const string ManifestBaseUrl = "https://media.axprod.net/TestVectors/Dash/protected_dash_1080p_h264_singlekey/";

	public static readonly Uri LicenseServerUrl = new("https://drm-playready-licensing.axprod.net/AcquireLicense");

	// Axinom publishes this token with the vector; it only unlocks the vector's test key
	public const string LicenseToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.ewogICJ2ZXJzaW9uIjogMSwKICAiY29tX2tleV9pZCI6ICI2OWU1NDA4OC1lOWUwLTQ1MzAtOGMxYS0xZWI2ZGNkMGQxNGUiLAogICJtZXNzYWdlIjogewogICAgInR5cGUiOiAiZW50aXRsZW1lbnRfbWVzc2FnZSIsCiAgICAidmVyc2lvbiI6IDIsCiAgICAibGljZW5zZSI6IHsKICAgICAgImFsbG93X3BlcnNpc3RlbmNlIjogdHJ1ZQogICAgfSwKICAgICJjb250ZW50X2tleXNfc291cmNlIjogewogICAgICAiaW5saW5lIjogWwogICAgICAgIHsKICAgICAgICAgICJpZCI6ICI0MDYwYTg2NS04ODc4LTQyNjctOWNiZi05MWFlNWJhZTFlNzIiLAogICAgICAgICAgImVuY3J5cHRlZF9rZXkiOiAid3QzRW51dVI1UkFybjZBRGYxNkNCQT09IiwKICAgICAgICAgICJ1c2FnZV9wb2xpY3kiOiAiUG9saWN5IEEiCiAgICAgICAgfQogICAgICBdCiAgICB9LAogICAgImNvbnRlbnRfa2V5X3VzYWdlX3BvbGljaWVzIjogWwogICAgICB7CiAgICAgICAgIm5hbWUiOiAiUG9saWN5IEEiLAogICAgICAgICJwbGF5cmVhZHkiOiB7CiAgICAgICAgICAibWluX2RldmljZV9zZWN1cml0eV9sZXZlbCI6IDE1MCwKICAgICAgICAgICJwbGF5X2VuYWJsZXJzIjogWwogICAgICAgICAgICAiNzg2NjI3RDgtQzJBNi00NEJFLThGODgtMDhBRTI1NUIwMUE3IgogICAgICAgICAgXQogICAgICAgIH0KICAgICAgfQogICAgXQogIH0KfQ.l8PnZznspJ6lnNmfAE9UQV532Ypzt1JXQkvrk8gFSRw";
}

/// <summary>Thrown when a scenario could not create the condition it checks, so it says nothing about the code.</summary>
sealed class InconclusiveException(string message) : Exception(message);