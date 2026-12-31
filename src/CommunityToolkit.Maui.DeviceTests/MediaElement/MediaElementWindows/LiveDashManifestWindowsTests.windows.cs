using System.Globalization;
using System.Net;
using System.Text;
using CommunityToolkit.Maui.PlayReady;

namespace CommunityToolkit.Maui.DeviceTests;

// What the CommunityToolkit.Maui.MediaElement.PlayReady package reads from the manifest of a broadcast while the broadcast goes on. The server is a
// fake HttpMessageHandler and the time is set by the test, so no network is needed and nothing waits.
[Category(TestCategory.ProtectedMediaWindows)]
public class LiveDashManifestWindowsTests
{
	const string manifestUrl = "https://cdn.example/live/manifest.mpd";
	const string numberedTemplate = """<SegmentTemplate duration="2" startNumber="0" initialization="i.mp4" media="$Number$.m4s" />""";

	static readonly DateTimeOffset now = new(2026, 12, 31, 12, 0, 1, TimeSpan.Zero);

	sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
	{
		TimeSpan elapsed;

		public override long TimestampFrequency => TimeSpan.TicksPerSecond;

		public override DateTimeOffset GetUtcNow() => start + elapsed;

		public override long GetTimestamp() => elapsed.Ticks;

		public void Advance(double seconds) => elapsed += TimeSpan.FromSeconds(seconds);
	}

	sealed class BroadcastServer : HttpMessageHandler
	{
		public Dictionary<string, Func<HttpResponseMessage>> Answers { get; } = [];

		public List<(string Url, HttpMethod Method, string? Authorization, string? Custom)> Requests { get; } = [];

		public string Manifest
		{
			set => Answers[manifestUrl] = () => CreateAnswer(value);
		}

		public int CountRequests(string url) => Requests.Count(r => r.Url == url);

		public static HttpResponseMessage CreateAnswer(string content) =>
			new(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "application/dash+xml") };

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
			Requests.Add((url, request.Method, GetHeader("Authorization"), GetHeader("X-Custom")));
			var response = Answers.TryGetValue(url, out var createAnswer) ? createAnswer() : new HttpResponseMessage(HttpStatusCode.NotFound);
			response.RequestMessage ??= request;
			return Task.FromResult(response);

			string? GetHeader(string name) => request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
		}
	}

	sealed class Broadcast : IDisposable
	{
		readonly HttpClient http;

		public Broadcast(string manifest, DateTimeOffset? pcTime = null)
		{
			http = new HttpClient(Server);
			Time = new ManualTimeProvider(pcTime ?? now);
			Server.Manifest = manifest;
		}

		public BroadcastServer Server { get; } = new();

		public ManualTimeProvider Time { get; }

		public async Task<LiveDashManifest> OpenAsync()
		{
			var headers = new MediaRequestHeaders(new Uri(manifestUrl), new Dictionary<string, string> { ["Authorization"] = "Bearer token", ["X-Custom"] = "42" });
			var document = await DashManifestDocument.DownloadAsync(new Uri(manifestUrl), http, headers, CancellationToken.None);
			return await LiveDashManifest.OpenAsync(document, http, headers, Time, CancellationToken.None);
		}

		public void Dispose() => http.Dispose();
	}

	static string FormatTime(DateTimeOffset time) => time.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

	static string CreateManifest(string periods, string attributes = "", string elements = "", string type = "dynamic", string availabilityStart = "1970-01-01T00:00:00Z") => $"""
		<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="{type}" availabilityStartTime="{availabilityStart}" {attributes}>{elements}{periods}</MPD>
		""";

	static string CreatePeriod(string videoTemplate, string attributes = """start="PT0S" """, string otherSets = "") => $"""
		<Period {attributes}><AdaptationSet contentType="video" codecs="avc1.640028">{videoTemplate}<Representation id="v" bandwidth="300000" height="360" /></AdaptationSet>{otherSets}</Period>
		""";

	static string CreateTimeline(string runs, int timescale = 1, string attributes = "") => $"""
		<SegmentTemplate timescale="{timescale}" {attributes} initialization="i.mp4" media="$Time$.m4s"><SegmentTimeline>{runs}</SegmentTimeline></SegmentTemplate>
		""";

	static DashLiveWindow GetWindow(LiveDashManifest manifest)
	{
		Assert.NotNull(manifest.Current.Live);
		return manifest.Current.Live;
	}

	static List<string> GetSegmentNames(DashTrack track) =>
		[.. Enumerable.Range(0, track.SegmentCount).Select(i =>
		{
			var (period, indexInPeriod) = track.FindSegment(i);
			return Path.GetFileNameWithoutExtension(period.GetSegmentUrl(indexInPeriod).AbsolutePath);
		})];

	static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);

	// The time of the test in whole seconds since 1970, from which the segments of the test broadcasts count
	static long UnixNow => now.ToUnixTimeSeconds();

	[Fact]
	public async Task ABroadcastThatCountsFrom1970OffersOnlyTheSegmentsInItsWindow()
	{
		// Arrange
		using var broadcast = new Broadcast(CreateManifest(CreatePeriod(numberedTemplate), """timeShiftBufferDepth="PT10S" minimumUpdatePeriod="PT2S" """));
		var newestNumber = (UnixNow / 2) - 1;

		// Act
		var manifest = await broadcast.OpenAsync();

		// Assert
		var video = Assert.Single(manifest.Current.VideoTracks);
		Assert.Equal(Enumerable.Range(0, 5).Select(i => (newestNumber - 4 + i).ToString(CultureInfo.InvariantCulture)), GetSegmentNames(video)[^5..]);
		Assert.Equal(TimeSpan.Zero, video.SegmentStarts[0]);
		Assert.Equal(TimeSpan.Zero, manifest.Current.Duration);
		Assert.False(video.Periods[0].IsLastSegmentEstimated);
		var window = GetWindow(manifest);
		Assert.Equal((TimeSpan.Zero, video.SegmentsEnd, Seconds(2), false), (window.Start, window.End, window.SegmentDuration, window.IsEnded));
		Assert.Equal(Seconds((newestNumber + 1) * 2), window.Origin + window.End);
	}

	[Fact]
	public async Task TheTimesOfABroadcastThatCountsFrom1970AreExact()
	{
		// Arrange
		const uint timescale = 90_000;
		var firstTime = (UnixNow - 10) * timescale;
		using var broadcast = new Broadcast(CreateManifest(CreatePeriod(CreateTimeline($"""<S t="{firstTime + 1}" d="180000" r="3" />""", (int)timescale)), """timeShiftBufferDepth="PT1M" """));

		// Act
		var manifest = await broadcast.OpenAsync();

		// Assert
		var video = manifest.Current.VideoTracks[0];
		Assert.Equal([TimeSpan.Zero, Seconds(2), Seconds(4), Seconds(6)], video.SegmentStarts);
		Assert.Equal(new TimeSpan(((UnixNow - 10) * TimeSpan.TicksPerSecond) + 111), GetWindow(manifest).Origin);
		Assert.Equal(-GetWindow(manifest).Origin, video.Periods[0].TimeOffset);
	}

	[Fact]
	public async Task AnUpdateMovesTheWindowOnAndKeepsTheTimesAndTheNamesOfTheSegments()
	{
		// Arrange
		using var broadcast = new Broadcast(CreateManifest(CreatePeriod(numberedTemplate), """timeShiftBufferDepth="PT10S" """));
		var manifest = await broadcast.OpenAsync();
		var before = manifest.Current.VideoTracks[0];
		var namesBefore = GetSegmentNames(before).Zip(before.SegmentStarts).ToDictionary(s => s.First, s => s.Second);

		// Act
		broadcast.Time.Advance(4);
		await manifest.UpdateAsync(CancellationToken.None);

		// Assert
		var after = manifest.Current.VideoTracks[0];
		var namesAfter = GetSegmentNames(after);
		Assert.Equal(before.SegmentsEnd + Seconds(4), after.SegmentsEnd);
		Assert.Equal(Seconds(4), GetWindow(manifest).Start);
		Assert.Equal(namesBefore.Keys.Skip(2), namesAfter.SkipLast(2));
		Assert.All(namesAfter.SkipLast(2).Zip(after.SegmentStarts), s => Assert.Equal(namesBefore[s.First], s.Second));
		Assert.Equal(1, broadcast.Server.CountRequests(manifestUrl));
	}

	[Fact]
	public async Task ASegmentThatIsStillBeingMadeIsNotOffered()
	{
		// Arrange
		using var broadcast = new Broadcast(CreateManifest(CreatePeriod(CreateTimeline($"""<S t="{UnixNow - 9}" d="4" r="-1" />""")), """timeShiftBufferDepth="PT1M" """));

		// Act
		var manifest = await broadcast.OpenAsync();
		var countAtOpening = manifest.Current.VideoTracks[0].SegmentCount;
		broadcast.Time.Advance(3);
		await manifest.UpdateAsync(CancellationToken.None);

		// Assert
		Assert.Equal((2, 3), (countAtOpening, manifest.Current.VideoTracks[0].SegmentCount));
	}

	[Fact]
	public async Task TheManifestIsDownloadedAgainOnlyWhenThatIsDue()
	{
		// Arrange
		using var broadcast = new Broadcast(CreateManifest(CreatePeriod(numberedTemplate), """timeShiftBufferDepth="PT10S" minimumUpdatePeriod="PT30S" """));
		var manifest = await broadcast.OpenAsync();

		// Act
		broadcast.Time.Advance(29);
		await manifest.UpdateAsync(CancellationToken.None);
		var requestsBefore = broadcast.Server.CountRequests(manifestUrl);
		broadcast.Time.Advance(1);
		await manifest.UpdateAsync(CancellationToken.None);

		// Assert
		Assert.Equal((1, 2), (requestsBefore, broadcast.Server.CountRequests(manifestUrl)));
		Assert.Equal(Seconds(2), manifest.UpdateInterval);
	}

	[Fact]
	public async Task NewSegmentsOfATimelineComeWithTheNextManifest()
	{
		// Arrange
		const string attributes = """timeShiftBufferDepth="PT6S" minimumUpdatePeriod="PT0S" """;
		using var broadcast = new Broadcast(CreateManifest(CreatePeriod(CreateTimeline($"""<S t="{UnixNow - 7}" d="2" r="2" />""")), attributes));
		var manifest = await broadcast.OpenAsync();

		// Act
		broadcast.Time.Advance(4);
		broadcast.Server.Manifest = CreateManifest(CreatePeriod(CreateTimeline($"""<S t="{UnixNow - 3}" d="2" r="2" />""")), attributes);
		await manifest.UpdateAsync(CancellationToken.None);

		// Assert
		Assert.Equal([Seconds(4), Seconds(6), Seconds(8)], manifest.Current.VideoTracks[0].SegmentStarts);
		Assert.Equal(Seconds(1), manifest.UpdateInterval);
	}

	[Theory]
	[InlineData("404")]
	[InlineData("<html />")]
	[InlineData("""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="dynamic" availabilityStartTime="1970-01-01T00:00:00Z" />""")]
	[InlineData("""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="dynamic" availabilityStartTime="1970-01-01T00:00:00Z"><Period start="PT0S"><AdaptationSet contentType="video"><SegmentTemplate duration="x" initialization="i.mp4" media="$Number$.m4s" /><Representation id="v" /></AdaptationSet></Period></MPD>""")]
	public async Task ABroadcastGoesOnWithWhatIsKnownAfterAnUpdateThatFails(string answer)
	{
		// Arrange
		var goodManifest = CreateManifest(CreatePeriod(numberedTemplate), """timeShiftBufferDepth="PT10S" minimumUpdatePeriod="PT2S" """);
		using var broadcast = new Broadcast(goodManifest);
		var manifest = await broadcast.OpenAsync();
		var endAtOpening = GetWindow(manifest).End;

		// Act
		broadcast.Time.Advance(2);
		broadcast.Server.Answers[manifestUrl] = () => answer is "404" ? new HttpResponseMessage(HttpStatusCode.NotFound) : BroadcastServer.CreateAnswer(answer);
		await manifest.UpdateAsync(CancellationToken.None);
		var endAfterTheFailure = GetWindow(manifest).End;
		broadcast.Time.Advance(2);
		broadcast.Server.Manifest = goodManifest;
		await manifest.UpdateAsync(CancellationToken.None);

		// Assert
		Assert.Equal((Seconds(2), Seconds(4)), (endAfterTheFailure - endAtOpening, GetWindow(manifest).End - endAtOpening));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task AnOlderManifestThanTheKnownOneIsNotUsed(bool hasPublishTime)
	{
		// Arrange
		using var broadcast = new Broadcast(CreateTimelineManifest(3, now));
		var manifest = await broadcast.OpenAsync();
		var known = manifest.Current.VideoTracks[0].SegmentStarts;

		// Act
		broadcast.Time.Advance(2);
		broadcast.Server.Manifest = CreateTimelineManifest(2, now.AddSeconds(-2));
		await manifest.UpdateAsync(CancellationToken.None);

		// Assert
		Assert.Equal(2, broadcast.Server.CountRequests(manifestUrl));
		Assert.Equal(known, manifest.Current.VideoTracks[0].SegmentStarts);

		string CreateTimelineManifest(int segmentCount, DateTimeOffset publishTime) => CreateManifest(
			CreatePeriod(CreateTimeline($"""<S t="{UnixNow - 7}" d="2" r="{segmentCount - 1}" />""")),
			"""timeShiftBufferDepth="PT1M" minimumUpdatePeriod="PT2S" """ + (hasPublishTime ? $"""publishTime="{FormatTime(publishTime)}" """ : string.Empty));
	}

	[Fact]
	public async Task AnUpdateComesFromTheLocationThatTheManifestNames()
	{
		// Arrange
		const string location = "https://edge.example/session/7.mpd";
		var content = CreateManifest(CreatePeriod(numberedTemplate), """timeShiftBufferDepth="PT10S" minimumUpdatePeriod="PT2S" """, $"<Location>{location}</Location>");
		using var broadcast = new Broadcast(content);
		broadcast.Server.Answers[location] = () => BroadcastServer.CreateAnswer(content);
		var manifest = await broadcast.OpenAsync();

		// Act
		broadcast.Time.Advance(2);
		await manifest.UpdateAsync(CancellationToken.None);

		// Assert
		Assert.Equal(new[] { (manifestUrl, HttpMethod.Get, (string?)"Bearer token", (string?)"42"), (location, HttpMethod.Get, null, "42") }, broadcast.Server.Requests);
		Assert.Equal(new Uri(location), manifest.Current.Url);
	}

	[Theory]
	[InlineData("urn:mpeg:dash:utc:http-xsdate:2014", "GET")]
	[InlineData("urn:mpeg:dash:utc:http-iso:2014", "GET")]
	[InlineData("urn:mpeg:dash:utc:http-head:2014", "HEAD")]
	[InlineData("urn:mpeg:dash:utc:direct:2014", "")]
	[InlineData("", "")]
	public async Task TheTimeOfTheServerCountsNotThatOfThePC(string timeScheme, string expectedMethod)
	{
		// Arrange
		const string brokenTimeUrl = "https://broken.example/";
		const string timeUrl = "https://time.example/?iso";
		var value = timeScheme.Contains("direct", StringComparison.Ordinal) ? FormatTime(now) : $"{brokenTimeUrl} {timeUrl}";
		var timing = timeScheme.Length is 0 ? string.Empty : $"""<UTCTiming schemeIdUri="urn:mpeg:dash:utc:ntp:2014" value="ntp.example" /><UTCTiming schemeIdUri="{timeScheme}" value="{value}" />""";
		var content = CreateManifest(CreatePeriod(numberedTemplate), """timeShiftBufferDepth="PT10S" """, timing);
		using var broadcast = new Broadcast(content, now.AddMinutes(-7));
		broadcast.Server.Answers[manifestUrl] = () =>
		{
			var answer = BroadcastServer.CreateAnswer(content);

			// Only without a time server does the time of the manifest count: here 30 seconds ago, for 30 seconds in a cache
			answer.Headers.Date = timeScheme.Length is 0 ? now.AddSeconds(-30) : now.AddMinutes(9);
			answer.Headers.Age = Seconds(timeScheme.Length is 0 ? 30 : 0);
			return answer;
		};
		broadcast.Server.Answers[timeUrl] = () =>
		{
			var answer = BroadcastServer.CreateAnswer(FormatTime(now) + "\n");
			answer.Headers.Date = now;
			return answer;
		};

		// Act
		var manifest = await broadcast.OpenAsync();

		// Assert
		Assert.Equal(Seconds(UnixNow / 2 * 2), GetWindow(manifest).Origin + GetWindow(manifest).End);
		var timeRequests = broadcast.Server.Requests.Where(r => r.Url != manifestUrl).ToList();
		Assert.Equal(expectedMethod.Length is 0 ? [] : [brokenTimeUrl, timeUrl], timeRequests.Select(r => r.Url));
		Assert.All(timeRequests, r => Assert.Equal((expectedMethod, null, null), (r.Method.Method, r.Authorization, r.Custom)));
	}

	[Theory]
	[InlineData("", 6)]
	[InlineData("""minBufferTime="PT9S" """, 9)]
	[InlineData("""suggestedPresentationDelay="PT12S" """, 12)]
	[InlineData("""suggestedPresentationDelay="PT1S" """, 5)]
	[InlineData("""suggestedPresentationDelay="PT5M" """, 61)]
	public async Task TheLivePositionIsBehindTheNewestSegment(string attributes, int expectedDelay)
	{
		// Arrange: the newest segment ends one second ago
		using var broadcast = new Broadcast(CreateManifest(CreatePeriod(CreateTimeline($"""<S t="{UnixNow - 61}" d="2" r="29" />""")), """timeShiftBufferDepth="PT1M" """ + attributes));

		// Act
		var manifest = await broadcast.OpenAsync();

		// Assert
		var window = GetWindow(manifest);
		var expected = Seconds(UnixNow - expectedDelay) - window.Origin;
		Assert.Equal(expected > window.Start ? expected : window.Start, window.LivePosition);
	}

	[Fact]
	public async Task TheWindowEndsWhereTheAudioAndTheVideoBothHaveSegments()
	{
		// Arrange
		var audio = $"""<AdaptationSet contentType="audio" codecs="mp4a.40.2">{CreateTimeline($"""<S t="{(UnixNow - 9) * 10 + 5}" d="20" r="2" />""", 10)}<Representation id="a" /></AdaptationSet>""";
		using var broadcast = new Broadcast(CreateManifest(CreatePeriod(CreateTimeline($"""<S t="{UnixNow - 9}" d="2" r="3" />"""), otherSets: audio), """timeShiftBufferDepth="PT1M" """));

		// Act
		var manifest = await broadcast.OpenAsync();

		// Assert
		var window = GetWindow(manifest);
		Assert.Equal((Seconds(UnixNow - 9), Seconds(0.5), Seconds(6.5)), (window.Origin, window.Start, window.End));
	}

	[Fact]
	public async Task ANewPeriodJoinsWhenItHasSegmentsAndAnOldOneLeavesWithTheWindow()
	{
		// Arrange
		const string attributes = """timeShiftBufferDepth="PT8S" minimumUpdatePeriod="PT2S" """;
		var change = UnixNow + 1;
		var periods = CreatePeriod(numberedTemplate, $"""id="1" start="PT{change - 20}S" """, CreateAudioSets())
			+ CreatePeriod($"""<SegmentTemplate duration="2" startNumber="500" presentationTimeOffset="7" initialization="i.mp4" media="$Number$.m4s" />""", $"""id="2" start="PT{change}S" """, CreateAudioSets())
			+ """<Period id="3" />""";
		using var broadcast = new Broadcast(CreateManifest(periods, attributes));
		var manifest = await broadcast.OpenAsync();
		var opened = manifest.Current;

		// Act
		broadcast.Time.Advance(2);
		await manifest.UpdateAsync(CancellationToken.None);
		var beforeTheFirstSegment = manifest.Current;
		broadcast.Time.Advance(2);
		await manifest.UpdateAsync(CancellationToken.None);
		var withBoth = manifest.Current;
		broadcast.Time.Advance(10);
		await manifest.UpdateAsync(CancellationToken.None);
		var withTheNewOne = manifest.Current;

		// Assert
		Assert.Equal([1, 1, 2, 1], new[] { opened, beforeTheFirstSegment, withBoth, withTheNewOne }.Select(m => m.VideoTracks[0].Periods.Count));
		Assert.Equal(["8", "9", "500"], GetSegmentNames(withBoth.VideoTracks[0])[^3..]);
		Assert.All(GetSegmentNames(withTheNewOne.VideoTracks[0]), name => Assert.StartsWith("50", name, StringComparison.Ordinal));
		Assert.All(new[] { beforeTheFirstSegment, withBoth, withTheNewOne }, m => Assert.Equal(opened.AudioTracks.Select(t => t.Label), m.AudioTracks.Select(t => t.Label)));
		var newPeriod = withBoth.VideoTracks[0].Periods[1];
		Assert.Equal(Seconds(change) - GetWindow(manifest).Origin, newPeriod.Start);
		Assert.Equal(newPeriod.Start, newPeriod.SegmentStarts[0]);
		Assert.Equal(newPeriod.Start - Seconds(7), newPeriod.TimeOffset);

		static string CreateAudioSets() => string.Concat(new[] { "en", "fr" }.Select(language =>
			$"""<AdaptationSet contentType="audio" lang="{language}" codecs="mp4a.40.2">{numberedTemplate}<Representation id="{language}" /></AdaptationSet>"""));
	}

	[Fact]
	public async Task APeriodWhoseSecondLanguageHasNoSegmentsYetWaitsForThem()
	{
		// Arrange
		const string attributes = """timeShiftBufferDepth="PT1M" minimumUpdatePeriod="PT2S" """;
		var start = UnixNow - 9;
		var firstPeriod = CreateLanguagePeriod(start, 3, 3);
		using var broadcast = new Broadcast(CreateManifest(firstPeriod, attributes));
		var manifest = await broadcast.OpenAsync();

		// Act
		broadcast.Time.Advance(2);
		broadcast.Server.Manifest = CreateManifest(firstPeriod + CreateLanguagePeriod(start + 6, 1, 0), attributes);
		await manifest.UpdateAsync(CancellationToken.None);
		var periodCountsBefore = manifest.Current.AudioTracks.Select(t => t.Periods.Count).ToList();
		broadcast.Time.Advance(2);
		broadcast.Server.Manifest = CreateManifest(firstPeriod + CreateLanguagePeriod(start + 6, 2, 1), attributes);
		await manifest.UpdateAsync(CancellationToken.None);

		// Assert
		Assert.Equal([1, 1], periodCountsBefore);
		Assert.Equal(["en, en", "fr, fr"], manifest.Current.AudioTracks.Select(t => string.Join(", ", t.Periods.Select(p => p.Language))));

		static string CreateLanguagePeriod(long start, int segmentCount, int frenchSegmentCount) => CreatePeriod(
			CreateSegments(segmentCount), $"""start="PT{start}S" """, CreateAudioSet("en", segmentCount) + CreateAudioSet("fr", frenchSegmentCount));

		static string CreateAudioSet(string language, int segmentCount) =>
			$"""<AdaptationSet contentType="audio" lang="{language}" codecs="mp4a.40.2">{CreateSegments(segmentCount)}<Representation id="{language}" /></AdaptationSet>""";

		static string CreateSegments(int count) => CreateTimeline(count is 0 ? string.Empty : $"""<S t="0" d="2" r="{count - 1}" />""");
	}

	[Fact]
	public async Task TheTracksOfTheOpeningGoOnInAnAdvertisement()
	{
		// Arrange
		const string attributes = """timeShiftBufferDepth="PT4S" minimumUpdatePeriod="PT2S" """;
		var captions = $"""<AdaptationSet contentType="text" lang="en" codecs="wvtt">{numberedTemplate}<Representation id="c" /></AdaptationSet>""";
		using var broadcast = new Broadcast(CreateManifest(CreatePeriod(numberedTemplate, $"""start="PT{UnixNow - 60}S" """, captions), attributes));
		var manifest = await broadcast.OpenAsync();
		var advertisement = $"""
			<Period start="PT{UnixNow + 1}S"><AdaptationSet contentType="video">{numberedTemplate}
			  <Representation id="ad-hevc" codecs="hvc1.2.4.L120.90" bandwidth="100000" height="360" /><Representation id="ad" codecs="avc1.640028" bandwidth="900000" height="720" />
			</AdaptationSet></Period>
			""";

		// Act
		broadcast.Time.Advance(11);
		broadcast.Server.Manifest = CreateManifest(advertisement, attributes);
		await manifest.UpdateAsync(CancellationToken.None);

		// Assert
		var video = Assert.Single(manifest.Current.VideoTracks);
		Assert.Equal((300_000, 360), (video.Bandwidth, video.Height));
		Assert.Equal(900_000, Assert.Single(video.Periods).Bandwidth);
		var caption = Assert.Single(manifest.Current.CaptionTracks);
		Assert.Empty(caption.Periods);
		Assert.Equal(TimeSpan.Zero, caption.SegmentsEnd);
	}

	[Fact]
	public async Task ABroadcastThatEndsBecomesMediaWithoutFurtherUpdates()
	{
		// Arrange
		const string attributes = """timeShiftBufferDepth="PT10S" minimumUpdatePeriod="PT2S" """;
		var start = FormatTime(now.AddSeconds(-101));
		using var broadcast = new Broadcast(CreateManifest(CreatePeriod(numberedTemplate), attributes, availabilityStart: start));
		var manifest = await broadcast.OpenAsync();
		var opened = GetWindow(manifest);

		// Act: the last segment is shorter than the clock promised
		broadcast.Time.Advance(2);
		broadcast.Server.Manifest = CreateManifest(CreatePeriod(numberedTemplate), """mediaPresentationDuration="PT99S" """, type: "static", availabilityStart: start);
		await manifest.UpdateAsync(CancellationToken.None);
		var requestCount = broadcast.Server.Requests.Count;
		broadcast.Time.Advance(60);
		await manifest.UpdateAsync(CancellationToken.None);

		// Assert
		var window = GetWindow(manifest);
		Assert.True(window.IsEnded);
		Assert.Equal((opened.Origin, opened.Start, Seconds(99) - opened.Origin), (window.Origin, window.Start, window.End));
		Assert.Equal("49", GetSegmentNames(manifest.Current.VideoTracks[0])[^1]);
		Assert.True(manifest.Current.VideoTracks[0].Periods[0].IsLastSegmentEstimated);
		Assert.Equal(requestCount, broadcast.Server.Requests.Count);
	}

	[Fact]
	public async Task ABroadcastWithAKnownEndIsOverOnceItsLastSegmentExists()
	{
		// Arrange
		using var broadcast = new Broadcast(CreateManifest(CreatePeriod(numberedTemplate), """timeShiftBufferDepth="PT1M" mediaPresentationDuration="PT103S" """, availabilityStart: FormatTime(now.AddSeconds(-101))));
		var manifest = await broadcast.OpenAsync();
		var wasEnded = GetWindow(manifest).IsEnded;

		// Act
		broadcast.Time.Advance(2);
		await manifest.UpdateAsync(CancellationToken.None);

		// Assert
		Assert.False(wasEnded);
		Assert.True(GetWindow(manifest).IsEnded);
		Assert.Equal("51", GetSegmentNames(manifest.Current.VideoTracks[0])[^1]);
	}

	[Theory]
	[InlineData(5, "", "The broadcast has not started yet.")]
	[InlineData(-1, "", "The broadcast has no segments yet.")]
	[InlineData(-600, """mediaPresentationDuration="PT100S" """, "The broadcast is over.")]
	public async Task ABroadcastWithNothingToPlayDoesNotOpenAndSaysWhy(int startInSeconds, string attributes, string expectedMessage)
	{
		// Arrange
		using var broadcast = new Broadcast(CreateManifest(CreatePeriod(numberedTemplate), """timeShiftBufferDepth="PT1M" """ + attributes, availabilityStart: FormatTime(now.AddSeconds(startInSeconds))));

		// Act & Assert
		var exception = await Assert.ThrowsAsync<InvalidOperationException>(broadcast.OpenAsync);
		Assert.Equal(expectedMessage, exception.Message);
	}

	[Theory]
	[InlineData(0, 50, false, 20)]
	[InlineData(30, 50, false, 30)]
	[InlineData(3600, 30, false, 48)]
	[InlineData(3600, 51, false, 51)]
	[InlineData(3600, 70, false, 48)]
	[InlineData(3600, 51, true, 60)]
	public void ASeekInABroadcastStaysWithinWhatTheServerOffersAndDoesNotGoBackFromLive(int positionSeconds, int currentSeconds, bool isEnded, int expectedSeconds)
	{
		// Arrange
		var window = new DashLiveWindow { Origin = TimeSpan.Zero, Start = Seconds(20), End = Seconds(60), LivePosition = Seconds(48), SegmentDuration = Seconds(4), IsEnded = isEnded };

		// Act
		var position = BroadcastFollower.ClampToTheWindow(Seconds(positionSeconds), Seconds(currentSeconds), window);

		// Assert
		Assert.Equal(Seconds(expectedSeconds), position);
	}

	[Fact]
	public async Task ABroadcastThatDoesNotSayHowLongItKeepsItsSegmentsOffersTheLastHours()
	{
		// Arrange
		using var broadcast = new Broadcast(CreateManifest(CreatePeriod(numberedTemplate)));

		// Act
		var manifest = await broadcast.OpenAsync();

		// Assert
		Assert.InRange(GetWindow(manifest).End, TimeSpan.FromHours(6) - Seconds(2), TimeSpan.FromHours(6) + Seconds(2));
	}
}
