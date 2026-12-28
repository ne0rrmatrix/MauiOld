using System.Net;
using System.Text;
using CommunityToolkit.Maui.PlayReady;

namespace CommunityToolkit.Maui.DeviceTests;

// The MPD parser of the CommunityToolkit.Maui.MediaElement.PlayReady package: what it hands its native player for each kind of manifest.
// The manifest comes from a fake HttpMessageHandler, so no network is needed.
[Category(TestCategory.ProtectedMediaWindows)]
public class DashManifestWindowsTests
{
	const string h264Set = """<AdaptationSet contentType="video" codecs="avc1.640028"><Representation id="v"><SegmentTemplate duration="4" initialization="i.mp4" media="$Number$.m4s" /></Representation></AdaptationSet>""";

	static readonly Uri manifestUri = new("https://cdn.example/movies/42/manifest.mpd");

	sealed class ManifestHandler(string manifest) : HttpMessageHandler
	{
		public List<Uri> RequestedUris { get; } = [];

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			RequestedUris.Add(request.RequestUri ?? throw new InvalidOperationException("A request without a URI."));
			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
			{
				Content = new StringContent(manifest, Encoding.UTF8, "application/dash+xml"),
			});
		}
	}

	static async Task<DashManifest> LoadAsync(string manifest)
	{
		using var handler = new ManifestHandler(manifest);
		using var httpClient = new HttpClient(handler);
		var loaded = await DashManifest.LoadAsync(manifestUri, httpClient, CancellationToken.None);

		Assert.Equal(manifestUri, Assert.Single(handler.RequestedUris));
		return loaded;
	}

	[Fact]
	public async Task ADurationTemplateGivesTheLowestBandwidthVideoTheFirstAudioAndTheirSegmentCounts()
	{
		// Arrange
		const string manifest = """
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT1M30.5S">
			  <Period>
			    <AdaptationSet contentType="video">
			      <Representation id="v-high" bandwidth="3000000">
			        <SegmentTemplate timescale="1000" duration="4000" startNumber="1" initialization="$RepresentationID$/init.mp4" media="$RepresentationID$/$Number$.m4s" />
			      </Representation>
			      <Representation id="v-low" bandwidth="400000">
			        <SegmentTemplate timescale="1000" duration="4000" startNumber="1" initialization="$RepresentationID$/init.mp4" media="$RepresentationID$/$Number$.m4s" />
			      </Representation>
			    </AdaptationSet>
			    <AdaptationSet contentType="audio">
			      <SegmentTemplate timescale="48000" duration="192000" startNumber="0" initialization="audio/$Bandwidth$/init.mp4" media="audio/$Bandwidth$/seg-$Number$.m4s" />
			      <Representation id="a-en" bandwidth="128000" />
			      <Representation id="a-de" bandwidth="96000" />
			    </AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal(TimeSpan.FromSeconds(90.5), parsed.Duration);

		Assert.Equal(new Uri("https://cdn.example/movies/42/v-low/init.mp4"), parsed.VideoTracks[0].InitUrl);
		Assert.Equal("https://cdn.example/movies/42/", parsed.VideoTracks[0].SegmentBaseUrl);
		Assert.Equal("v-low/", parsed.VideoTracks[0].SegmentPrefix);
		Assert.Equal(".m4s", parsed.VideoTracks[0].SegmentSuffix);
		Assert.Equal(1, parsed.VideoTracks[0].StartNumber);
		Assert.Equal(23, parsed.VideoTracks[0].SegmentCount);

		var audio = Assert.Single(parsed.AudioTracks);
		Assert.Equal(new Uri("https://cdn.example/movies/42/audio/128000/init.mp4"), audio.InitUrl);
		Assert.Equal("audio/128000/seg-", audio.SegmentPrefix);
		Assert.Equal(".m4s", audio.SegmentSuffix);
		Assert.Equal(0, audio.StartNumber);
		Assert.Equal(23, audio.SegmentCount);
	}

	[Fact]
	public async Task ASegmentTimelineCountsEverySegmentWithItsRepeats()
	{
		// Arrange
		const string manifest = """
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT20S">
			  <Period>
			    <AdaptationSet mimeType="video/mp4">
			      <Representation id="video" bandwidth="1000000">
			        <SegmentTemplate timescale="90000" startNumber="5" initialization="init.mp4" media="chunk_$Number$.m4s">
			          <SegmentTimeline>
			            <S t="0" d="360000" r="3" />
			            <S d="180000" />
			          </SegmentTimeline>
			        </SegmentTemplate>
			      </Representation>
			    </AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal(5, parsed.VideoTracks[0].SegmentCount);
		Assert.Equal(5, parsed.VideoTracks[0].StartNumber);
		Assert.Equal("chunk_", parsed.VideoTracks[0].SegmentPrefix);
		Assert.Empty(parsed.AudioTracks);
	}

	[Fact]
	public async Task BaseUrlElementsMoveTheSegmentsRelativeToTheirParents()
	{
		// Arrange
		const string manifest = """
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT8S">
			  <BaseURL>https://segments.example/root/</BaseURL>
			  <Period>
			    <BaseURL>period1/</BaseURL>
			    <AdaptationSet contentType="video">
			      <BaseURL>video/</BaseURL>
			      <Representation id="v" bandwidth="1">
			        <SegmentTemplate timescale="1" duration="4" initialization="init.mp4" media="$Number$.m4s" />
			      </Representation>
			    </AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal(new Uri("https://segments.example/root/period1/video/init.mp4"), parsed.VideoTracks[0].InitUrl);
		Assert.Equal("https://segments.example/root/period1/video/", parsed.VideoTracks[0].SegmentBaseUrl);
		Assert.Equal(2, parsed.VideoTracks[0].SegmentCount);
	}

	[Theory]
	[InlineData("""type="static" """, """<Period><AdaptationSet contentType="audio"><Representation id="a" bandwidth="1"><SegmentTemplate duration="4" initialization="i.mp4" media="$Number$.m4s" /></Representation></AdaptationSet></Period>""", "no video Representation")]
	[InlineData("""type="static" """, "", "no Period")]
	public async Task AnInvalidManifestFailsWithAMessageThatSaysWhy(string attributes, string periods, string expectedMessagePart)
	{
		// Arrange
		var manifest = $"""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" {attributes} mediaPresentationDuration="PT8S">{periods}</MPD>""";

		// Act
		var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => LoadAsync(manifest));

		// Assert
		Assert.Contains(expectedMessagePart, exception.Message, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData("""<AdaptationSet contentType="video"><Representation id="v"><SegmentTemplate duration="4" initialization="i.mp4" media="$Time$.m4s" /></Representation></AdaptationSet>""", "'$Time$.m4s'")]
	[InlineData("""<AdaptationSet contentType="video"><Representation id="v"><SegmentTemplate duration="4" initialization="i.mp4" media="$Number%05d$.m4s" /></Representation></AdaptationSet>""", "'$Number%05d$.m4s'")]
	[InlineData("""<AdaptationSet contentType="video"><Representation id="v"><BaseURL>v.mp4</BaseURL><SegmentBase indexRange="0-9" /></Representation></AdaptationSet>""", "SegmentTemplate")]
	[InlineData("""<AdaptationSet contentType="video" codecs="hvc1.2.4.L120.90"><Representation id="v" /></AdaptationSet><AdaptationSet contentType="video"><Representation id="w" codecs="av01.0.08M.10" /></AdaptationSet>""", "encoded as hvc1.2.4.L120.90, av01.0.08M.10")]
	[InlineData("""<AdaptationSet contentType="video" codecs="avc1.640028"><ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cbcs" /><Representation id="v" /></AdaptationSet>""", "video is encrypted with cbcs")]
	[InlineData(h264Set + """<AdaptationSet contentType="audio" codecs="ec-3"><Representation id="a" /></AdaptationSet>""", "encoded as ec-3")]
	[InlineData(h264Set + """<AdaptationSet contentType="audio" codecs="mp4a.40.2"><ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cbcs" /><Representation id="a" /></AdaptationSet>""", "audio is encrypted with cbcs")]
	[InlineData(h264Set + """<AdaptationSet contentType="audio" codecs="mp4a.40.2"><Representation id="a"><SegmentTemplate duration="4" initialization="i.mp4" media="$Time$.m4s" /></Representation></AdaptationSet>""", "audio segments are addressed by '$Time$.m4s'")]
	[InlineData(h264Set + """</Period><Period>""" + h264Set, "more than one Period")]
	public async Task MediaThePlayerCannotPlayIsNotSupportedWithAMessageThatSaysWhy(string adaptationSets, string expectedMessagePart)
	{
		// Arrange
		var manifest = $"""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT8S"><Period>{adaptationSets}</Period></MPD>""";

		// Act
		var exception = await Assert.ThrowsAsync<NotSupportedException>(() => LoadAsync(manifest));

		// Assert
		Assert.Contains(expectedMessagePart, exception.Message, StringComparison.Ordinal);
	}

	[Theory]
	[InlineData($"""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="dynamic"><Period>{h264Set}</Period></MPD>""", "Live")]
	[InlineData("#EXTM3U\n#EXT-X-VERSION:6", "HLS")]
	[InlineData("""<SmoothStreamingMedia MajorVersion="2" MinorVersion="0" Duration="80000000" />""", "Smooth Streaming")]
	public async Task AStreamOfAnotherKindIsNotSupportedWithAMessageThatSaysWhy(string manifest, string expectedMessagePart)
	{
		// Act
		var exception = await Assert.ThrowsAsync<NotSupportedException>(() => LoadAsync(manifest));

		// Assert
		Assert.Contains(expectedMessagePart, exception.Message, StringComparison.Ordinal);
	}

	[Fact]
	public async Task TheVideoTracksAreTheQualitiesWithTheSameSegmentsFromTheLowestToTheHighest()
	{
		// Arrange
		const string manifest = """
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT8S">
			  <Period>
			    <AdaptationSet contentType="video" codecs="avc1.640028">
			      <SegmentTemplate duration="4" initialization="$RepresentationID$.mp4" media="$Number$.m4s" />
			      <Representation id="1080" bandwidth="4000000" width="1920" height="1080" />
			      <Representation id="288" bandwidth="400000" width="512" height="288" />
			      <Representation id="720" bandwidth="2000000" width="1280" height="720" />
			      <Representation id="other-segments" bandwidth="3000000"><SegmentTemplate duration="2" initialization="i.mp4" media="$Number$.m4s" /></Representation>
			      <Representation id="time" bandwidth="3500000"><SegmentTemplate duration="4" initialization="i.mp4" media="$Time$.m4s" /></Representation>
			    </AdaptationSet>
			    <AdaptationSet contentType="video" codecs="avc1.640028">
			      <SegmentTemplate duration="4" initialization="$RepresentationID$.mp4" media="$Number$.m4s" />
			      <Representation id="other-camera" bandwidth="1000000" width="1920" height="1080" />
			    </AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal([(400000, 512, 288), (2000000, 1280, 720), (4000000, 1920, 1080)], parsed.VideoTracks.Select(t => (t.Bandwidth, t.Width, t.Height)));
	}

	[Fact]
	public async Task TheVideoThatCanPlayIsChosenAmongTheOthers()
	{
		// Arrange
		const string template = """<SegmentTemplate duration="4" initialization="$RepresentationID$.mp4" media="$Number$.m4s" />""";
		const string cbcs = """<ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cbcs" />""";
		const string manifest = $"""
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT8S">
			  <Period>
			    <AdaptationSet contentType="video" codecs="hvc1.2.4.L120.90">{template}<Representation id="hevc" bandwidth="1" /></AdaptationSet>
			    <AdaptationSet contentType="video" codecs="avc1.640028">{cbcs}{template}<Representation id="cbcs" bandwidth="2" /></AdaptationSet>
			    <AdaptationSet contentType="video" codecs="avc1.640028"><EssentialProperty schemeIdUri="http://dashif.org/guidelines/trickmode" value="1" />{template}<Representation id="trick-mode" bandwidth="3" /></AdaptationSet>
			    <AdaptationSet contentType="video" codecs="avc1.640028">{template}<Representation id="high" bandwidth="9" /><Representation id="low" bandwidth="4" /></AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal(new Uri("https://cdn.example/movies/42/low.mp4"), parsed.VideoTracks[0].InitUrl);
	}

	[Fact]
	public async Task OnlyTracksThatCanPlayAreOfferedWithTheirNames()
	{
		// Arrange
		const string template = """<SegmentTemplate timescale="1000" duration="4000" initialization="init.mp4" media="$Number$.m4s" />""";
		const string manifest = $"""
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT8S">
			  <Period>
			    <AdaptationSet contentType="video"><Representation id="v" bandwidth="1">{template}</Representation></AdaptationSet>
			    <AdaptationSet contentType="audio" lang="en" label="Surround"><Representation id="a1" codecs="ec-3">{template}</Representation></AdaptationSet>
			    <AdaptationSet contentType="audio" lang="en" label="Stereo"><Representation id="a2" codecs="mp4a.40.2">{template}</Representation></AdaptationSet>
			    <AdaptationSet contentType="audio" lang="en" codecs="mp4a.40.2"><Label>Commentary</Label><Representation id="a3">{template}</Representation></AdaptationSet>
			    <AdaptationSet contentType="audio"><Representation id="a4" codecs="mp4a.40.2">{template}</Representation></AdaptationSet>
			    <AdaptationSet contentType="text" lang="fr"><Representation id="t1" codecs="wvtt" mimeType="application/mp4">{template}</Representation></AdaptationSet>
			    <AdaptationSet contentType="text" lang="de" label="TTML"><Representation id="t2" codecs="stpp" mimeType="application/mp4">{template}</Representation></AdaptationSet>
			    <AdaptationSet contentType="text" lang="de" label="One file"><Representation id="t3" mimeType="text/vtt"><BaseURL>de.vtt</BaseURL></Representation></AdaptationSet>
			    <AdaptationSet contentType="text" lang="de" label="Encrypted"><ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" /><Representation id="t4" codecs="wvtt">{template}</Representation></AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal(["Stereo", "Commentary", "3"], parsed.AudioTracks.Select(t => t.Label));
		Assert.Equal([System.Globalization.CultureInfo.GetCultureInfo("fr").DisplayName], parsed.CaptionTracks.Select(t => t.Label));
	}

	[Theory]
	[InlineData(0, "sub_5.m4s")]
	[InlineData(3.9, "sub_5.m4s")]
	[InlineData(4, "sub_6.m4s")]
	[InlineData(9, "sub_7.m4s")]
	[InlineData(11, "sub_8.m4s")]
	[InlineData(60, "sub_8.m4s")]
	public async Task ACaptionPositionIsInTheSegmentThatTheTimelineGives(double positionSeconds, string expectedSegment)
	{
		// Arrange
		const string manifest = """
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT12S">
			  <Period>
			    <AdaptationSet contentType="video"><Representation id="v" bandwidth="1"><SegmentTemplate duration="4" initialization="init.mp4" media="$Number$.m4s" /></Representation></AdaptationSet>
			    <AdaptationSet contentType="text">
			      <Representation id="t" codecs="wvtt">
			        <SegmentTemplate timescale="1000" startNumber="5" initialization="sub_init.mp4" media="sub_$Number$.m4s">
			          <SegmentTimeline>
			            <S t="0" d="4000" r="1" />
			            <S d="2000" />
			            <S t="10000" d="2000" />
			          </SegmentTimeline>
			        </SegmentTemplate>
			      </Representation>
			    </AdaptationSet>
			  </Period>
			</MPD>
			""";
		var captionTrack = Assert.Single((await LoadAsync(manifest)).CaptionTracks);

		// Act
		var segmentIndex = captionTrack.GetSegmentIndex(TimeSpan.FromSeconds(positionSeconds));

		// Assert
		Assert.Equal("https://cdn.example/movies/42/" + expectedSegment, captionTrack.GetSegmentUrl(segmentIndex));
	}
}
