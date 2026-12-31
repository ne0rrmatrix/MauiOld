using System.Diagnostics;
using System.Xml.Linq;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// The manifest of a broadcast, which changes while the broadcast goes on. The times in <see cref="Current"/> count from the oldest point that
/// the server offered when the manifest was opened. Use it from one thread at a time.
/// </summary>
sealed partial class LiveDashManifest : IDisposable
{
	// A manifest can ask for an update at once, or name none for the next hours although new segments follow from the clock every few seconds
	static readonly TimeSpan shortestUpdateInterval = TimeSpan.FromSeconds(1);

	readonly HttpClient http;
	readonly MediaRequestHeaders headers;
	readonly TimeProvider timeProvider;
	readonly BroadcastClock clock;

	DashManifestDocument document;
	long downloadTimestamp;

	LiveDashManifest(DashManifestDocument document, HttpClient http, MediaRequestHeaders headers, TimeProvider timeProvider, BroadcastClock clock)
	{
		this.document = document;
		this.http = http;
		this.headers = headers;
		this.timeProvider = timeProvider;
		this.clock = clock;
		downloadTimestamp = timeProvider.GetTimestamp();
		Current = DashManifest.CreateLive(document, clock.UtcNow, null);
	}

	/// <summary>What the server offers since the last call of <see cref="UpdateAsync"/>. Its tracks stay the same ones, in the same order.</summary>
	public DashManifest Current { get; private set; }

	/// <summary>How long to wait before the next call of <see cref="UpdateAsync"/>: about as long as until there is another segment.</summary>
	public TimeSpan UpdateInterval
	{
		get
		{
			var segmentDuration = Current.Live?.SegmentDuration ?? shortestUpdateInterval;
			var interval = MinimumUpdatePeriod is TimeSpan period && period < segmentDuration ? period : segmentDuration;
			return interval > shortestUpdateInterval ? interval : shortestUpdateInterval;
		}
	}

	// Without one, the manifest is complete: every later segment follows from the clock
	TimeSpan? MinimumUpdatePeriod => DashManifest.ParseIsoDuration((string?)document.Root.Attribute("minimumUpdatePeriod"));

	/// <param name="document">The manifest that <see cref="DashManifestDocument.DownloadAsync"/> has just downloaded.</param>
	/// <param name="http">Downloads the updates. It must not send the headers of the app by itself. The manifest disposes it, unless the opening fails.</param>
	/// <param name="headers">The headers of the app.</param>
	/// <param name="timeProvider">The clock of the PC.</param>
	/// <param name="token">Cancels the opening.</param>
	/// <exception cref="NotSupportedException">The player cannot play the broadcast; the message says why.</exception>
	/// <exception cref="InvalidOperationException">The manifest is not valid, or the broadcast has not started yet.</exception>
	public static async Task<LiveDashManifest> OpenAsync(DashManifestDocument document, HttpClient http, MediaRequestHeaders headers, TimeProvider timeProvider, CancellationToken token)
	{
		var clock = await BroadcastClock.CreateAsync(document, http, timeProvider, token).ConfigureAwait(false);
		return new LiveDashManifest(document, http, headers, timeProvider, clock);
	}

	/// <summary>
	/// Brings <see cref="Current"/> up to date, and downloads the manifest again when that is due. A download that fails leaves what is known,
	/// from which the broadcast often goes on: the next call tries it again.
	/// </summary>
	/// <exception cref="OperationCanceledException"><paramref name="token"/> was cancelled.</exception>
	public async Task UpdateAsync(CancellationToken token)
	{
		if (Current.Live is { IsEnded: true })
		{
			return;
		}

		var isDownloadDue = MinimumUpdatePeriod is TimeSpan period && timeProvider.GetElapsedTime(downloadTimestamp) >= period;
		if (!isDownloadDue || !await TryDownloadAsync(token).ConfigureAwait(false))
		{
			TryUseDocument(document);
		}
	}

	public void Dispose() => http.Dispose();

	async Task<bool> TryDownloadAsync(CancellationToken token)
	{
		var timestamp = timeProvider.GetTimestamp();
		try
		{
			var next = await DashManifestDocument.DownloadAsync(GetNextUrl(), http, headers, token).ConfigureAwait(false);
			downloadTimestamp = timestamp;
			if (IsOlder(next, document) || !TryUseDocument(next))
			{
				return false;
			}

			document = next;
			return true;
		}
		catch (Exception ex) when (!token.IsCancellationRequested && ex is (HttpRequestException or OperationCanceledException or IOException or NotSupportedException))
		{
			Trace.WriteLine($"[playready] the manifest of the broadcast could not be updated: {ex.Message}");
			return false;
		}
	}

	bool TryUseDocument(DashManifestDocument next)
	{
		try
		{
			var updated = DashManifest.CreateLive(next, clock.UtcNow, Current);

			// Servers behind one address are not always equally up to date. The end of the broadcast can take back segments that the clock promised.
			if (next.IsLive && next.Root.Attribute("mediaPresentationDuration") is null && updated.Live?.End < Current.Live?.End)
			{
				return false;
			}

			Current = updated;
			return true;
		}
		catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or FormatException or OverflowException)
		{
			Trace.WriteLine($"[playready] an update of the broadcast cannot be used: {ex.Message}");
			return false;
		}
	}

	// The manifest can move, for example to an address that names the session of this viewer
	Uri GetNextUrl() =>
		(string?)document.Root.Element(document.Root.Name.Namespace + "Location") is string location && Uri.TryCreate(document.Url, location.Trim(), out var url)
			? url
			: document.Url;

	static bool IsOlder(DashManifestDocument document, DashManifestDocument other) =>
		GetPublishTime(document.Root) is DateTimeOffset time && GetPublishTime(other.Root) is DateTimeOffset otherTime && time < otherTime;

	static DateTimeOffset? GetPublishTime(XElement root) => DashManifest.ParseTime((string?)root.Attribute("publishTime"));
}
