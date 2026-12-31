namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// The time of the server of a broadcast. Which segments exist follows from it, and the clock of the PC can be minutes off.
/// </summary>
sealed class BroadcastClock
{
	static readonly TimeSpan longestWait = TimeSpan.FromSeconds(3);

	readonly TimeProvider timeProvider;
	readonly DateTimeOffset startTime;

	// Not the time of the PC, which its user or Windows can change during the broadcast
	readonly long startTimestamp;

	BroadcastClock(TimeProvider timeProvider, DateTimeOffset startTime)
	{
		this.timeProvider = timeProvider;
		this.startTime = startTime;
		startTimestamp = timeProvider.GetTimestamp();
	}

	public DateTimeOffset UtcNow => startTime + timeProvider.GetElapsedTime(startTimestamp);

	/// <summary>
	/// Asks the time servers that <paramref name="document"/> names (<c>UTCTiming</c>), in its order. Without an answer, the clock goes by the time
	/// at which the server sent the manifest, which has just arrived, and without that by the PC.
	/// </summary>
	public static async Task<BroadcastClock> CreateAsync(DashManifestDocument document, HttpClient http, TimeProvider timeProvider, CancellationToken token)
	{
		var clock = new BroadcastClock(timeProvider, document.ServerTime ?? timeProvider.GetUtcNow());
		foreach (var timing in document.Root.Elements(document.Root.Name.Namespace + "UTCTiming"))
		{
			var scheme = (string?)timing.Attribute("schemeIdUri") ?? string.Empty;
			foreach (var value in ((string?)timing.Attribute("value") ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
			{
				if (await GetTimeAsync(scheme, value, document.Url, http, token).ConfigureAwait(false) is DateTimeOffset time)
				{
					return new BroadcastClock(timeProvider, time);
				}
			}
		}

		return clock;
	}

	static async Task<DateTimeOffset?> GetTimeAsync(string scheme, string value, Uri manifestUrl, HttpClient http, CancellationToken token)
	{
		// The schemes of 2012 and 2014 mean the same
		var kind = scheme.StartsWith("urn:mpeg:dash:utc:", StringComparison.Ordinal) ? scheme.Split(':')[4] : string.Empty;
		if (kind is "direct")
		{
			return DashManifest.ParseTime(value);
		}

		if (kind is not ("http-xsdate" or "http-iso" or "http-head") || !Uri.TryCreate(manifestUrl, value, out var url))
		{
			return null;
		}

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
		timeout.CancelAfter(longestWait);
		try
		{
			// Without the headers of the app: the time server often belongs to another company
			using var request = new HttpRequestMessage(kind is "http-head" ? HttpMethod.Head : HttpMethod.Get, url);
			using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
			response.EnsureSuccessStatusCode();
			return kind is "http-head"
				? response.Headers.Date
				: DashManifest.ParseTime(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
		}
		catch (Exception ex) when (!token.IsCancellationRequested && ex is (HttpRequestException or OperationCanceledException or InvalidOperationException or NotSupportedException))
		{
			System.Diagnostics.Trace.WriteLine($"[playready] the time server {url.Host} did not answer: {ex.Message}");
			return null;
		}
	}
}
