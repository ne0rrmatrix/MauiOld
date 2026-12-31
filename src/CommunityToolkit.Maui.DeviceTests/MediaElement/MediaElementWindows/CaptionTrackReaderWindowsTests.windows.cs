using System.Buffers.Binary;
using System.Net;
using System.Text;
using CommunityToolkit.Maui.PlayReady;

namespace CommunityToolkit.Maui.DeviceTests;

// The captions of the CommunityToolkit.Maui.MediaElement.PlayReady package: WebVTT in fragmented MP4, built here box by box and served by a
// fake HttpMessageHandler, so no network is needed.
[Category(TestCategory.ProtectedMediaWindows)]
public class CaptionTrackReaderWindowsTests : WinMediaTestBase
{
	const uint timescale = 1000;

	static byte[] Box(string type, params byte[][] contents)
	{
		var payload = contents.SelectMany(c => c).ToArray();
		return [.. UInt32((uint)payload.Length + 8), .. Encoding.ASCII.GetBytes(type), .. payload];
	}

	static byte[] UInt32(params uint[] values)
	{
		var bytes = new byte[values.Length * 4];
		for (var i = 0; i < values.Length; i++)
		{
			BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(i * 4), values[i]);
		}

		return bytes;
	}

	static byte[] NewInitializationSegment() =>
		Box("moov", Box("trak", Box("mdia", Box("mdhd", UInt32(0, 0, 0, timescale, 0, 0)))));

	static byte[] NewCue(string text) => Box("vttc", Box("sttg", Encoding.UTF8.GetBytes("line:80%")), Box("payl", Encoding.UTF8.GetBytes(text)));

	// Each sample is a duration and its boxes: one vttc for each caption, or vtte for none
	static byte[] NewMediaSegment(uint startTime, params (uint Duration, byte[] Boxes)[] samples)
	{
		byte[] NewMovieFragment(uint dataOffset) => Box("moof", Box("mfhd", UInt32(0, 1)), Box("traf",
			Box("tfhd", UInt32(0x020022, 1, 1, 0)),
			Box("tfdt", UInt32(0, startTime)),
			Box("trun", UInt32([0x000301, (uint)samples.Length, dataOffset, .. samples.SelectMany(s => new[] { s.Duration, (uint)s.Boxes.Length })]))));

		var dataOffset = (uint)NewMovieFragment(0).Length + 8;
		return [.. Box("styp", UInt32(0)), .. NewMovieFragment(dataOffset), .. Box("mdat", [.. samples.Select(s => s.Boxes)])];
	}

	static DashTrack NewTrack()
	{
		var period = NewPeriod("sub_$Number$.m4s", 0, 4, 8) with { SegmentsEnd = TimeSpan.FromSeconds(12) };
		return new DashTrack(period, [period]);
	}

	static DashTrackPeriod NewPeriod(string media, params int[] segmentStartSeconds) => new()
	{
		InitUrl = new Uri("https://cdn.example/init.mp4"),
		SegmentUrlTemplate = new DashUrlTemplate(new Uri("https://cdn.example/"), media, "sub", 0),
		StartNumber = 1,
		SegmentTimes = [.. segmentStartSeconds],
		SegmentStarts = [.. segmentStartSeconds.Select(s => TimeSpan.FromSeconds(s))],
		SegmentsEnd = TimeSpan.FromSeconds(segmentStartSeconds[^1] + 4),
		Label = "English",
	};

	sealed class SegmentHandler(Func<string, byte[]?> getSegment) : HttpMessageHandler
	{
		public List<string> RequestedNames { get; } = [];

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var name = Path.GetFileName(request.RequestUri?.AbsolutePath) ?? string.Empty;
			RequestedNames.Add(name);
			return Task.FromResult(getSegment(name) is byte[] segment
				? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(segment) }
				: new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
		}
	}

	[Fact]
	public void ASegmentGivesTheTimeAndTheTextOfEveryCaption()
	{
		// Arrange
		var timing = WebVttSegmentReader.ReadTiming(NewInitializationSegment());
		var segment = NewMediaSegment(44_000,
			(1000, Box("vtte")),
			(1500, NewCue("<v Thom>Whatever &amp; <i>done</i>")),
			(500, [.. NewCue("- One"), .. NewCue("- Two\nlines")]));

		// Act
		var cues = WebVttSegmentReader.ReadCues(segment, timing);

		// Assert
		Assert.Equal(
			[
				new CaptionCue(TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(46.5), "Whatever & done"),
				new CaptionCue(TimeSpan.FromSeconds(46.5), TimeSpan.FromSeconds(47), "- One\n- Two\nlines"),
			],
			cues);
	}

	[Fact]
	public void ASegmentThatClaimsBillionsOfSamplesIsRefused()
	{
		// Arrange: the samples have no sizes of their own, so nothing else limits their number
		var timing = WebVttSegmentReader.ReadTiming(NewInitializationSegment());
		byte[] segment = [.. Box("moof", Box("traf", Box("tfhd", UInt32(0x020000, 1)), Box("trun", UInt32(0, uint.MaxValue)))), .. Box("mdat")];

		// Act & Assert
		Assert.Throws<InvalidDataException>(() => WebVttSegmentReader.ReadCues(segment, timing));
	}

	[Fact]
	public async Task TheCaptionAtThePositionIsShownAndTheNextSegmentIsLoadedAhead()
	{
		// Arrange
		using var handler = new SegmentHandler(name => name switch
		{
			"init.mp4" => NewInitializationSegment(),
			"sub_1.m4s" => NewMediaSegment(0, (1000, Box("vtte")), (1000, NewCue("First")), (2000, Box("vtte"))),
			_ => NewMediaSegment(4000, (4000, NewCue("Second"))),
		});
		using var httpClient = new HttpClient(handler);
		using var reader = new CaptionTrackReader(NewTrack(), httpClient);

		// Act
		await WaitUntilOnUiAsync(() => reader.GetText(TimeSpan.FromSeconds(1.5)).Length > 0 && handler.RequestedNames.Contains("sub_2.m4s"), "The captions never loaded.");

		// Assert
		await InvokeOnMainThreadAsync(() =>
		{
			Assert.Equal(string.Empty, reader.GetText(TimeSpan.FromSeconds(0.5)));
			Assert.Equal("First", reader.GetText(TimeSpan.FromSeconds(1.5)));
			Assert.Equal(string.Empty, reader.GetText(TimeSpan.FromSeconds(2)));
			Assert.Equal("Second", reader.GetText(TimeSpan.FromSeconds(4)));
		});
		Assert.Equal(["init.mp4", "sub_1.m4s", "sub_2.m4s"], handler.RequestedNames.Take(3));
	}

	[Fact]
	public async Task ASegmentThatFailsToLoadIsLoadedAgain()
	{
		// Arrange
		var isServerAvailable = false;
		using var handler = new SegmentHandler(name => name is "init.mp4"
			? NewInitializationSegment()
			: isServerAvailable ? NewMediaSegment(0, (4000, NewCue("First"))) : null);
		using var httpClient = new HttpClient(handler);
		using var reader = new CaptionTrackReader(NewTrack(), httpClient);
		await WaitUntilOnUiAsync(() => reader.GetText(TimeSpan.Zero).Length is 0 && handler.RequestedNames.Contains("sub_1.m4s"), "The first segment was never requested.");

		// Act
		isServerAvailable = true;

		// Assert
		await WaitUntilOnUiAsync(() => reader.GetText(TimeSpan.Zero) is "First", "The segment was never loaded again.");
	}

	[Fact]
	public async Task TheCaptionsOfABroadcastGoOnWithTheSegmentsThatItsServerOffersLater()
	{
		// Arrange: segment n starts at 4 (n - 1) s
		var atOpening = NewPeriod("sub_$Number$.m4s", 0, 4);
		var later = NewPeriod("sub_$Number$.m4s", 4, 8) with { StartNumber = 2 };
		using var handler = new SegmentHandler(name => name switch
		{
			"init.mp4" => NewInitializationSegment(),
			"sub_1.m4s" => NewMediaSegment(0, (4000, NewCue("First"))),
			"sub_2.m4s" => NewMediaSegment(4000, (4000, NewCue("Second"))),
			"sub_3.m4s" => NewMediaSegment(8000, (4000, NewCue("Third"))),
			_ => null,
		});
		using var httpClient = new HttpClient(handler);
		using var reader = new CaptionTrackReader(new DashTrack(atOpening, [atOpening]), httpClient);
		await WaitUntilOnUiAsync(() => reader.GetText(TimeSpan.FromSeconds(4)) is "Second", "The captions never loaded.");

		// Act
		await InvokeOnMainThreadAsync(() => reader.UpdateTrack(new DashTrack(atOpening, [later])));

		// Assert
		await WaitUntilOnUiAsync(() => reader.GetText(TimeSpan.FromSeconds(8)) is "Third", "The new segment never loaded.");
		await InvokeOnMainThreadAsync(() => Assert.Equal("Second", reader.GetText(TimeSpan.FromSeconds(7))));
		Assert.Single(handler.RequestedNames, "sub_2.m4s");
	}

	[Fact]
	public async Task ABroadcastThatHasNoCaptionsAtTheMomentShowsNone()
	{
		// Arrange
		using var handler = new SegmentHandler(_ => null);
		using var httpClient = new HttpClient(handler);
		using var reader = new CaptionTrackReader(new DashTrack(NewPeriod("sub_$Number$.m4s", 0), []), httpClient);

		// Act
		var text = await InvokeOnMainThreadAsync(() => reader.GetText(TimeSpan.FromSeconds(1)));

		// Assert
		Assert.Equal(string.Empty, text);
		Assert.Empty(handler.RequestedNames);
	}

	[Fact]
	public async Task TheCaptionsOfEveryPeriodShowWhereItPlaysAndNotInOneWithoutCaptions()
	{
		// Arrange: a movie that is cut at 3 s, in the middle of its first segment, for an advertisement of 10 s
		var beforeAdvertisement = NewPeriod("sub_$Number$.m4s", 0) with { SegmentsEnd = TimeSpan.FromSeconds(3) };
		var afterAdvertisement = NewPeriod("sub_$Number$.m4s", 13) with { SegmentsEnd = TimeSpan.FromSeconds(14), Start = TimeSpan.FromSeconds(13), TimeOffset = TimeSpan.FromSeconds(10) };
		using var handler = new SegmentHandler(name => name is "init.mp4" ? NewInitializationSegment() : NewMediaSegment(0, (2000, Box("vtte")), (2000, NewCue("First"))));
		using var httpClient = new HttpClient(handler);
		using var reader = new CaptionTrackReader(new DashTrack(beforeAdvertisement, [beforeAdvertisement, afterAdvertisement]), httpClient);

		// Act
		await WaitUntilOnUiAsync(() => reader.GetText(TimeSpan.FromSeconds(2)).Length > 0, "The captions of the first Period never loaded.");
		await WaitUntilOnUiAsync(() => reader.GetText(TimeSpan.FromSeconds(13)).Length > 0, "The captions of the last Period never loaded.");

		// Assert
		await InvokeOnMainThreadAsync(() =>
		{
			Assert.Equal("First", reader.GetText(TimeSpan.FromSeconds(2.9)));
			Assert.Equal(string.Empty, reader.GetText(TimeSpan.FromSeconds(3.5)));
			Assert.Equal(string.Empty, reader.GetText(TimeSpan.FromSeconds(12.5)));
			Assert.Equal("First", reader.GetText(TimeSpan.FromSeconds(13)));
		});
	}
}
