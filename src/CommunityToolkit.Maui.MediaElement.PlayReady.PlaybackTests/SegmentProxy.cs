using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

enum SegmentEventKind { Started, Done, Aborted }

/// <summary>What happens to a request while the network is down.</summary>
enum NetworkFault { ConnectionLost, NeverAnswered }

/// <summary>One segment request the native feeder made, as the proxy saw it.</summary>
/// <param name="Status">The HTTP status of a request that is done.</param>
sealed record SegmentEvent(long Ms, string Track, int Number, SegmentEventKind Kind, long RequestId, int Status = 0);

/// <summary>
/// A localhost reverse proxy for the test vector: its manifest has relative segment URLs, which come back here.
/// Logs every media segment request (start, done, aborted by the client) and can hold audio segments back, which widens the
/// window in which a seek cancels an audio request after the video segment of the same number was appended.
/// </summary>
sealed class SegmentProxy : IAsyncDisposable
{
	const string manifestName = "manifest.mpd";
	const string licenseName = "license";

	readonly HttpListener listener;
	readonly HttpClient upstream = new() { Timeout = TimeSpan.FromSeconds(15) };
	readonly ConcurrentDictionary<string, byte[]> cache = new(StringComparer.Ordinal);
	readonly ConcurrentQueue<SegmentEvent> events = new();
	readonly Stopwatch clock = Stopwatch.StartNew();
	readonly CancellationTokenSource stopping = new();
	readonly Task acceptLoopTask;
	long lastRequestId;

	int forwardedLicenseRequestCount;
	string? openedVideoTrack;

	public SegmentProxy(TestVector vector)
	{
		Vector = vector;
		listener = StartListener();
		BaseUrl = listener.Prefixes.Single();
		acceptLoopTask = AcceptLoopAsync();
	}

	public TestVector Vector { get; }

	public string BaseUrl { get; }

	/// <summary>Audio segments numbered at least <see cref="AudioDelayFromNumber"/> wait this long before they are fetched.</summary>
	public int AudioDelayMs { get; set; }

	public int AudioDelayFromNumber { get; set; } = 5;

	/// <summary>Every video segment waits this long before it is fetched.</summary>
	public int VideoDelayMs { get; set; }

	/// <summary>
	/// After this many license requests the license server is down, while the segments still arrive; never when it is <see langword="null"/>.
	/// </summary>
	public int? LicenseCountUntilTheServerIsDown { get; set; }

	/// <summary>How many license requests lost their connection.</summary>
	public int LostLicenseRequestCount { get; private set; }

	/// <summary>The speed of the connection that the player sees, or <see langword="null"/> for as fast as it goes.</summary>
	public int? BitsPerSecond { get; set; }

	/// <summary>
	/// What <see cref="BitsPerSecond"/> becomes when the player first requests another video than the one it opened, or <see langword="null"/>
	/// when it does not change.
	/// </summary>
	public int? BitsPerSecondFromAnotherVideo { get; set; }

	/// <summary>What happens to every request that arrives now, or <see langword="null"/> while the network works.</summary>
	public NetworkFault? Fault { get; set; }

	/// <summary>The address of the license server behind this proxy, so that <see cref="Fault"/> reaches the license requests too.</summary>
	public Uri LicenseServerUrl => new(BaseUrl + licenseName);

	public long NowMs => clock.ElapsedMilliseconds;

	public IReadOnlyList<SegmentEvent> GetSegmentEvents() => [.. events];

	/// <summary>The file name of the last requested audio segment, without its number: <c>audio-en</c>.</summary>
	public string? LastRequestedAudioTrack { get; private set; }

	/// <summary>The number of an audio segment that is in flight while the video segment of the same number is done, or -1.</summary>
	public int FindAudioInFlightAfterItsVideo()
	{
		var all = GetSegmentEvents();
		var fetchedVideoNumbers = all.Where(e => e.Track is "video" && e.Kind is SegmentEventKind.Done).Select(e => e.Number).ToHashSet();
		foreach (var started in all.Where(e => e.Track is "audio" && e.Kind is SegmentEventKind.Started).Reverse())
		{
			var isFinished = all.Any(e => e.RequestId == started.RequestId && e.Kind is not SegmentEventKind.Started);
			if (!isFinished && fetchedVideoNumbers.Contains(started.Number))
			{
				return started.Number;
			}
		}

		return -1;
	}

	async Task AcceptLoopAsync()
	{
		var handlers = new List<Task>();
		while (!stopping.IsCancellationRequested)
		{
			HttpListenerContext context;
			try
			{
				context = await listener.GetContextAsync().WaitAsync(stopping.Token);
			}
			catch (Exception ex) when (ex is OperationCanceledException or HttpListenerException or ObjectDisposedException)
			{
				break;
			}

			handlers.RemoveAll(t => t.IsCompleted);
			handlers.Add(Task.Run(() => HandleAsync(context)));
		}

		await Task.WhenAll(handlers);
	}

	async Task HandleAsync(HttpListenerContext context)
	{
		var name = context.Request.Url?.AbsolutePath.TrimStart('/') ?? string.Empty;
		var segment = Vector.FindSegment(name);
		var isAudio = segment?.Track.StartsWith("audio", StringComparison.Ordinal) is true;
		if (isAudio)
		{
			LastRequestedAudioTrack = segment?.Track;
		}

		var isCaption = segment?.Track.StartsWith("captions", StringComparison.Ordinal) is true;
		var track = segment is null || isCaption ? null : isAudio ? "audio" : "video";
		var number = segment?.Number ?? -1;
		var requestId = Interlocked.Increment(ref lastRequestId);

		if (track is not null)
		{
			events.Enqueue(new(NowMs, track, number, SegmentEventKind.Started, requestId));
		}

		if (track is "video")
		{
			openedVideoTrack ??= segment?.Track;
			if (segment?.Track != openedVideoTrack)
			{
				BitsPerSecond ??= BitsPerSecondFromAnotherVideo;
			}
		}

		try
		{
			if (Fault is NetworkFault.NeverAnswered)
			{
				await Task.Delay(Timeout.Infinite, stopping.Token);
			}

			if (Fault is NetworkFault.ConnectionLost)
			{
				throw new IOException("The network is down.");
			}

			if (name is licenseName && forwardedLicenseRequestCount >= LicenseCountUntilTheServerIsDown)
			{
				LostLicenseRequestCount++;
				throw new IOException("The license server is down.");
			}

			if (name is licenseName)
			{
				Interlocked.Increment(ref forwardedLicenseRequestCount);
				await ForwardLicenseRequestAsync(context);
				return;
			}

			if (track is "audio" && AudioDelayMs > 0 && number >= AudioDelayFromNumber)
			{
				await Task.Delay(AudioDelayMs, stopping.Token);
			}

			if (track is "video" && VideoDelayMs > 0)
			{
				await Task.Delay(VideoDelayMs, stopping.Token);
			}

			var errorStatus = Vector.FindErrorStatus(name);
			var body = errorStatus is null ? await GetUpstreamAsync(name) : null;
			var status = body is null ? errorStatus ?? 404 : 200;
			context.Response.StatusCode = status;

			// The native HTTP client (Windows.Web.Http) caches responses without cache headers: a segment fetched again would
			// then never reach this proxy, and the log would miss it
			context.Response.Headers["Cache-Control"] = "no-store";
			if (body is not null)
			{
				context.Response.ContentType = name.EndsWith(".mpd", StringComparison.Ordinal) ? "application/dash+xml" : "video/mp4";
				context.Response.ContentLength64 = body.Length;
				await WriteBodyAsync(context.Response.OutputStream, body);
			}

			context.Response.Close();
			if (track is not null)
			{
				events.Enqueue(new(NowMs, track, number, SegmentEventKind.Done, requestId, status));
			}
		}
		catch (Exception)
		{
			// The feeder cancelled the request (a seek or a stop) and closed the connection, or the network is down
			if (track is not null)
			{
				events.Enqueue(new(NowMs, track, number, SegmentEventKind.Aborted, requestId));
			}

			try
			{
				context.Response.Abort();
			}
			catch (Exception)
			{
				// Already gone
			}
		}
	}

	async Task ForwardLicenseRequestAsync(HttpListenerContext context)
	{
		using var request = new HttpRequestMessage(HttpMethod.Post, Vector.LicenseServerUrl) { Content = new StreamContent(context.Request.InputStream) };
		foreach (var name in context.Request.Headers.AllKeys.OfType<string>().Where(name => name is not "Host" and not "Connection"))
		{
			if (!request.Headers.TryAddWithoutValidation(name, context.Request.Headers[name]))
			{
				request.Content.Headers.TryAddWithoutValidation(name, context.Request.Headers[name]);
			}
		}

		using var response = await upstream.SendAsync(request, stopping.Token);
		context.Response.StatusCode = (int)response.StatusCode;
		await response.Content.CopyToAsync(context.Response.OutputStream, stopping.Token);
		context.Response.Close();
	}

	async Task WriteBodyAsync(Stream output, byte[] body)
	{
		const int chunkSize = 8 * 1024;
		var dueMs = (double)NowMs;
		for (var offset = 0; offset < body.Length; offset += chunkSize)
		{
			var chunk = body.AsMemory(offset, Math.Min(chunkSize, body.Length - offset));
			await output.WriteAsync(chunk, stopping.Token);
			if (BitsPerSecond is int bitsPerSecond)
			{
				await output.FlushAsync(stopping.Token);
				dueMs = Math.Max(dueMs, NowMs - 100) + chunk.Length * 8000d / bitsPerSecond;
				if (dueMs > NowMs)
				{
					await Task.Delay(TimeSpan.FromMilliseconds(dueMs - NowMs), stopping.Token);
				}
			}
		}
	}

	async Task<byte[]?> GetUpstreamAsync(string name)
	{
		var cacheKey = Vector.GetCacheKey(name);
		if (cache.TryGetValue(cacheKey, out var cached))
		{
			return cached;
		}

		if (name is manifestName && Vector.ManifestOverride is byte[] manifest)
		{
			return manifest;
		}

		if (Vector.FindContent(name) is byte[] content)
		{
			return content;
		}

		var body = new MemoryStream();
		foreach (var url in name is manifestName ? [Vector.ManifestUrl] : Vector.GetUpstreamUrls(name))
		{
			using var response = await GetFromUpstreamAsync(url);
			if (!response.IsSuccessStatusCode)
			{
				return null;
			}

			await response.Content.CopyToAsync(body, stopping.Token);
		}

		var bytes = body.ToArray();
		Vector.Edit(name, bytes);
		cache[cacheKey] = bytes;
		return bytes;
	}

	// A public test server sometimes never answers a request, which says nothing about the player
	async Task<HttpResponseMessage> GetFromUpstreamAsync(Uri url)
	{
		const int attemptCount = 3;
		for (var attempt = 1; ; attempt++)
		{
			try
			{
				return await upstream.GetAsync(url, stopping.Token);
			}
			catch (Exception ex) when (attempt < attemptCount && ex is HttpRequestException or TaskCanceledException { InnerException: TimeoutException })
			{
				Console.WriteLine($"  attempt {attempt} to download {url} failed: {ex.Message}");
			}
		}
	}

	// Another test process can take the port between the moment it is found free and the moment the listener starts on it.
	static HttpListener StartListener()
	{
		const int maximumAttempts = 10;
		for (var attempt = 1; ; attempt++)
		{
			// A listener that could not start is closed for good, so every attempt needs a new one
			var listener = new HttpListener();
			listener.Prefixes.Add($"http://localhost:{GetFreePort()}/");
			try
			{
				listener.Start();
				return listener;
			}
			catch (HttpListenerException ex) when (attempt < maximumAttempts)
			{
				Console.WriteLine($"  proxy: {ex.Message}");
			}
		}
	}

	static int GetFreePort()
	{
		using var probe = new TcpListener(IPAddress.Loopback, 0);
		probe.Start();
		var port = ((IPEndPoint)probe.LocalEndpoint).Port;
		probe.Stop();
		return port;
	}

	public async ValueTask DisposeAsync()
	{
		await stopping.CancelAsync();
		listener.Stop();
		await acceptLoopTask;
		listener.Close();
		upstream.Dispose();
		stopping.Dispose();
	}
}