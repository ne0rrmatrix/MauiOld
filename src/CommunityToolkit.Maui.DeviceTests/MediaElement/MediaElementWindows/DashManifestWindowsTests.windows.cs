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

	const string hevcSet = """<AdaptationSet contentType="video" codecs="hvc1.2.4.L120.90"><Representation id="h"><SegmentTemplate duration="4" initialization="h.mp4" media="h$Number$.m4s" /></Representation></AdaptationSet>""";

	const string aacSet = """<AdaptationSet contentType="audio" codecs="mp4a.40.2"><Representation id="a"><SegmentTemplate duration="4" initialization="a.mp4" media="a$Number$.m4s" /></Representation></AdaptationSet>""";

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
		var loaded = await DashManifest.LoadAsync(manifestUri, httpClient, null, CancellationToken.None);

		Assert.Equal(manifestUri, Assert.Single(handler.RequestedUris));
		return loaded;
	}

	static Uri GetInitUrl(DashTrack track) => track.Periods[0].InitUrl;

	static Uri GetSegmentUrl(DashTrack track, int index)
	{
		var (period, indexInPeriod) = track.FindSegment(index);
		return period.GetSegmentUrl(indexInPeriod);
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

		Assert.Equal(new Uri("https://cdn.example/movies/42/v-low/init.mp4"), GetInitUrl(parsed.VideoTracks[0]));
		Assert.Equal(new Uri("https://cdn.example/movies/42/v-low/1.m4s"), GetSegmentUrl(parsed.VideoTracks[0], 0));
		Assert.Equal(23, parsed.VideoTracks[0].SegmentCount);

		var audio = Assert.Single(parsed.AudioTracks);
		Assert.Equal(new Uri("https://cdn.example/movies/42/audio/128000/init.mp4"), GetInitUrl(audio));
		Assert.Equal(new Uri("https://cdn.example/movies/42/audio/128000/seg-0.m4s"), GetSegmentUrl(audio, 0));
		Assert.Equal(23, audio.SegmentCount);
		Assert.True(audio.Periods[0].IsLastSegmentEstimated);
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
		Assert.False(parsed.VideoTracks[0].Periods[0].IsLastSegmentEstimated);
		Assert.Equal(new Uri("https://cdn.example/movies/42/chunk_9.m4s"), GetSegmentUrl(parsed.VideoTracks[0], 4));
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
		Assert.Equal(new Uri("https://segments.example/root/period1/video/init.mp4"), GetInitUrl(parsed.VideoTracks[0]));
		Assert.Equal(new Uri("https://segments.example/root/period1/video/2.m4s"), GetSegmentUrl(parsed.VideoTracks[0], 1));
		Assert.Equal(2, parsed.VideoTracks[0].SegmentCount);
	}

	[Theory]
	[InlineData("""type="static" """, """<Period><AdaptationSet contentType="audio"><Representation id="a" bandwidth="1"><SegmentTemplate duration="4" initialization="i.mp4" media="$Number$.m4s" /></Representation></AdaptationSet></Period>""", "no video Representation")]
	[InlineData("""type="static" """, "", "no Period")]
	[InlineData("""type="static" """, $"""<Period>{h264Set}</Period><Period>{h264Set}</Period>""", "a Period without a start")]
	[InlineData("""type="static" """, $"""<Period start="PT5S">{h264Set}</Period><Period start="PT4S">{h264Set}</Period>""", "do not start one after the other")]
	[InlineData("""type="static" """, """<Period><AdaptationSet contentType="video"><Representation id="v"><SegmentTemplate duration="4" initialization="i.mp4" media="https://cdn.example.com:443x/$Number$.m4s" /></Representation></AdaptationSet></Period>""", "'https://cdn.example.com:443x/$Number$.m4s'")]
	[InlineData("""type="static" """, """<Period><AdaptationSet contentType="video"><Representation id="v"><SegmentTemplate duration="4" initialization="http://[i]/i.mp4" media="$Number$.m4s" /></Representation></AdaptationSet></Period>""", "'http://[i]/i.mp4'")]
	[InlineData("""type="static" """, """<Period><AdaptationSet contentType="video"><Representation id="v"><SegmentTemplate initialization="i.mp4" media="$Number$.m4s"><SegmentTimeline><S t="0" d="1" r="2147483646" /></SegmentTimeline></SegmentTemplate></Representation></AdaptationSet></Period>""", "more than 1000000 segments")]
	[InlineData("""type="static" """, """<Period><AdaptationSet contentType="video"><Representation id="v"><SegmentTemplate timescale="10000000" duration="1" initialization="i.mp4" media="$Number$.m4s" /></Representation></AdaptationSet></Period>""", "more than 1000000 segments")]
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
	[InlineData("""<AdaptationSet contentType="video"><Representation id="v"><SegmentTemplate duration="4" initialization="i.mp4" media="segment.m4s" /></Representation></AdaptationSet>""", "'segment.m4s'")]
	[InlineData("""<AdaptationSet contentType="video"><Representation id="v"><SegmentTemplate duration="4" initialization="i.mp4" media="$Number%5d$.m4s" /></Representation></AdaptationSet>""", "'$Number%5d$.m4s'")]
	[InlineData("""<AdaptationSet contentType="video"><Representation id="v"><BaseURL>v.mp4</BaseURL><SegmentBase indexRange="0-9" /></Representation></AdaptationSet>""", "SegmentTemplate")]
	[InlineData("""<AdaptationSet contentType="video" codecs="vp09.00.40.08"><Representation id="v" /></AdaptationSet><AdaptationSet contentType="video"><Representation id="w" codecs="av01.0.08M.10" /></AdaptationSet>""", "encoded as vp09.00.40.08, av01.0.08M.10")]
	[InlineData(hevcSet + """</Period><Period start="PT4S">""" + h264Set, "no video codec in common: hvc1.2.4.L120.90 and avc1.640028")]
	[InlineData("""<AdaptationSet contentType="video" codecs="avc1.640028"><ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cens" /><Representation id="v" /></AdaptationSet>""", "video is encrypted with cens")]
	[InlineData(h264Set + """<AdaptationSet contentType="audio" codecs="ec-3"><Representation id="a" /></AdaptationSet>""", "encoded as ec-3")]
	[InlineData("""<AdaptationSet contentType="video" codecs="avc1.640028"><ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cenc" /><Representation id="v"><SegmentTemplate duration="4" initialization="i.mp4" media="$Number$.m4s" /></Representation></AdaptationSet><AdaptationSet contentType="audio" codecs="mp4a.40.2"><ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cbcs" /><Representation id="a" /></AdaptationSet>""", "audio is encrypted with cbcs, and the video with cenc")]
	[InlineData(h264Set + """<AdaptationSet contentType="audio" codecs="mp4a.40.2"><Representation id="a"><SegmentTemplate duration="4" initialization="i.mp4" media="$Bandwidth$.m4s" /></Representation></AdaptationSet>""", "audio segments are addressed by '$Bandwidth$.m4s'")]
	[InlineData(h264Set + """</Period><Period xmlns:xlink="http://www.w3.org/1999/xlink" xlink:href="https://ads.example/period.xml">""", "remote Period")]
	[InlineData(h264Set + """</Period><Period start="PT4S">""" + h264Set + aacSet, "audio in only some of its Periods")]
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
			      <Representation id="one-file" bandwidth="3500000"><SegmentTemplate duration="4" initialization="i.mp4" media="all.m4s" /></Representation>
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

	[Theory]
	[InlineData("2, 4", "")]
	[InlineData("", "1")]
	public async Task TheVideoTracksIncludeTheQualitiesOfTheAdaptationSetsToSwitchTo(string switchableFromFirst, string switchableFromSecond)
	{
		// Arrange
		const string template = """<SegmentTemplate duration="4" initialization="$RepresentationID$.mp4" media="$Number$.m4s" />""";
		var manifest = $"""
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT8S">
			  <Period>
			    <AdaptationSet id="1" contentType="video" codecs="avc1.640028">{CreateSwitchingProperty(switchableFromFirst)}{template}<Representation id="sd" bandwidth="1" /></AdaptationSet>
			    <AdaptationSet id="2" contentType="video" codecs="avc1.640028">{CreateSwitchingProperty(switchableFromSecond)}{template}<Representation id="hd" bandwidth="3" /></AdaptationSet>
			    <AdaptationSet id="3" contentType="video" codecs="avc1.640028">{template}<Representation id="other-camera" bandwidth="2" /></AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal([1, 3], parsed.VideoTracks.Select(t => t.Bandwidth));

		static string CreateSwitchingProperty(string ids) =>
			$"""<SupplementalProperty schemeIdUri="urn:mpeg:dash:adaptation-set-switching:2016" value="{ids}" />""";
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
		Assert.Equal(new Uri("https://cdn.example/movies/42/low.mp4"), GetInitUrl(parsed.VideoTracks[0]));
	}

	[Theory]
	[InlineData("sign", "", "movie")]
	[InlineData("alternate", "main", "movie")]
	[InlineData("main", "alternate", "other")]
	[InlineData("alternate", "alternate", "other")]
	public async Task TheVideoOfTheMovieIsChosenAlsoWhenAnotherVideoNeedsLessBandwidth(string roleOfOther, string roleOfMovie, string expectedInitName)
	{
		// Arrange
		static string NewVideoSet(string id, int bandwidth, string role) => $"""
			<AdaptationSet contentType="video" codecs="avc1.640028">
			  {(role.Length is 0 ? string.Empty : $"""<Role schemeIdUri="urn:mpeg:dash:role:2011" value="{role}" />""")}
			  <SegmentTemplate duration="4" initialization="{id}.mp4" media="{id}$Number$.m4s" />
			  <Representation id="{id}" bandwidth="{bandwidth}" />
			</AdaptationSet>
			""";
		var manifest = $"""
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT8S">
			  <Period>{NewVideoSet("other", 1, roleOfOther)}{NewVideoSet("movie", 9, roleOfMovie)}</Period>
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal(expectedInitName, FormatPeriods(parsed.VideoTracks[0]));
	}

	[Theory]
	[InlineData(hevcSet, new[] { "h" })]
	[InlineData(hevcSet + h264Set, new[] { "i" })]
	[InlineData(hevcSet + h264Set + """</Period><Period start="PT4S">""" + h264Set, new[] { "i", "i" })]
	[InlineData(hevcSet + """</Period><Period start="PT4S">""" + h264Set + hevcSet, new[] { "h", "h" })]
	public async Task H264PlaysWhenEveryPeriodOffersItAndOtherwiseHevc(string adaptationSets, string[] expectedInitNames)
	{
		// Act
		var parsed = await LoadAsync($"""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT8S"><Period>{adaptationSets}</Period></MPD>""");

		// Assert
		Assert.Equal(expectedInitNames, Assert.Single(parsed.VideoTracks).Periods.Select(p => Path.GetFileNameWithoutExtension(p.InitUrl.AbsolutePath)));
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
	[InlineData("$Number$.m4s", "7.m4s", "8.m4s")]
	[InlineData("$Number%05d$.m4s", "00007.m4s", "00008.m4s")]
	[InlineData("$Number%01d$.m4s", "7.m4s", "8.m4s")]
	[InlineData("$Time$.m4s", "900000.m4s", "1260360.m4s")]
	[InlineData("$RepresentationID$/$Bandwidth%08d$/$Time%010d$.m4s", "v1/00400000/0000900000.m4s", "v1/00400000/0001260360.m4s")]
	[InlineData("Fragments(video=$Time$,format=mpd-time-csf)", "Fragments(video=900000,format=mpd-time-csf)", "Fragments(video=1260360,format=mpd-time-csf)")]
	[InlineData("$$$Number$.m4s", "$7.m4s", "$8.m4s")]
	public async Task ASegmentUrlHasTheNumberOrTheTimeInTheFormatOfTheTemplate(string media, string expectedFirst, string expectedSecond)
	{
		// Arrange
		var manifest = $"""
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT18S">
			  <Period>
			    <AdaptationSet contentType="video">
			      <SegmentTemplate timescale="90000" startNumber="7" initialization="$RepresentationID$-$Bandwidth%08d$.mp4" media="{media}">
			        <SegmentTimeline><S t="900000" d="360360" r="1" /></SegmentTimeline>
			      </SegmentTemplate>
			      <Representation id="v1" bandwidth="400000" />
			    </AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var video = Assert.Single((await LoadAsync(manifest)).VideoTracks);

		// Assert
		Assert.Equal(new Uri("https://cdn.example/movies/42/v1-00400000.mp4"), GetInitUrl(video));
		Assert.Equal([new Uri(manifestUri, expectedFirst), new Uri(manifestUri, expectedSecond)], [GetSegmentUrl(video, 0), GetSegmentUrl(video, 1)]);
	}

	[Fact]
	public async Task AudioAndVideoEachHaveTheirOwnSegmentTimes()
	{
		// Arrange
		const string manifest = """
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT5S">
			  <Period>
			    <AdaptationSet contentType="video">
			      <SegmentTemplate timescale="1000" duration="2000" initialization="v.mp4" media="v$Number$.m4s" />
			      <Representation id="v" bandwidth="1" />
			    </AdaptationSet>
			    <AdaptationSet contentType="audio">
			      <SegmentTemplate timescale="48000" initialization="a.mp4" media="a$Time$.m4s">
			        <SegmentTimeline><S t="0" d="144384" /><S d="95232" /></SegmentTimeline>
			      </SegmentTemplate>
			      <Representation id="a" bandwidth="1" />
			    </AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal([TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], parsed.VideoTracks[0].SegmentStarts);
		Assert.Equal(TimeSpan.FromSeconds(5), parsed.VideoTracks[0].SegmentsEnd);
		Assert.Equal([TimeSpan.Zero, TimeSpan.FromSeconds(3.008)], parsed.AudioTracks[0].SegmentStarts);
		Assert.Equal(TimeSpan.FromSeconds(4.992), parsed.AudioTracks[0].SegmentsEnd);
	}

	[Theory]
	[InlineData("""<S t="0" d="4000" r="-1" />""", new long[] { 0, 4000, 8000 })]
	[InlineData("""<S t="0" d="4000" r="-1" /><S t="8000" d="3000" />""", new long[] { 0, 4000, 8000 })]
	[InlineData("""<S t="0" d="3000" /><S d="4000" r="-1" />""", new long[] { 0, 3000, 7000 })]
	public async Task ANegativeRepeatCountLastsUntilTheNextRunOrTheEndOfTheMedia(string runs, long[] expectedTimes)
	{
		// Arrange
		var manifest = $"""
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT11S">
			  <Period>
			    <AdaptationSet contentType="video">
			      <SegmentTemplate timescale="1000" initialization="i.mp4" media="$Time$.m4s"><SegmentTimeline>{runs}</SegmentTimeline></SegmentTemplate>
			      <Representation id="v" bandwidth="1" />
			    </AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal(expectedTimes, parsed.VideoTracks[0].Periods[0].SegmentTimes);
	}

	[Theory]
	[InlineData("PT8.04S", "192960", 2)]
	[InlineData("PT8.05S", "192960", 3)]
	public async Task ADurationThatIsAWholeNumberOfSegmentsHasNoSegmentMore(string mediaDuration, string segmentDuration, int expectedCount)
	{
		// Arrange
		var manifest = $"""
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="{mediaDuration}">
			  <Period>
			    <AdaptationSet contentType="video">
			      <SegmentTemplate timescale="48000" duration="{segmentDuration}" initialization="i.mp4" media="$Number$.m4s" />
			      <Representation id="v" bandwidth="1" />
			    </AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal(expectedCount, parsed.VideoTracks[0].SegmentCount);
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
		Assert.Equal(new Uri("https://cdn.example/movies/42/" + expectedSegment), GetSegmentUrl(captionTrack, segmentIndex));
	}

	[Fact]
	public async Task ThePeriodsOfAMoviePlayOneAfterTheOther()
	{
		// Arrange: a movie that is cut at 6 s, in the middle of its second segment, for an advertisement of 4 s
		const string movie = """<SegmentTimeline><S t="100000" d="4000" r="3" /></SegmentTimeline>""";
		const string manifest = $"""
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static">
			  <Period duration="PT6S">
			    <AdaptationSet contentType="video"><Representation id="v"><SegmentTemplate timescale="1000" presentationTimeOffset="100000" initialization="i.mp4" media="$Number$.m4s">{movie}</SegmentTemplate></Representation></AdaptationSet>
			  </Period>
			  <Period duration="PT4S">
			    <BaseURL>ad/</BaseURL>
			    <AdaptationSet contentType="video"><Representation id="v"><SegmentTemplate duration="4" initialization="i.mp4" media="$Number$.m4s" /></Representation></AdaptationSet>
			  </Period>
			  <Period duration="PT10S">
			    <AdaptationSet contentType="video"><Representation id="v"><SegmentTemplate timescale="1000" presentationTimeOffset="106000" initialization="i.mp4" media="$Number$.m4s">{movie}</SegmentTemplate></Representation></AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		var video = Assert.Single(parsed.VideoTracks);
		Assert.Equal(TimeSpan.FromSeconds(20), parsed.Duration);
		Assert.Equal([0, 6, 10], video.Periods.Select(p => p.Start.TotalSeconds));
		Assert.Equal([-100, 6, -96], video.Periods.Select(p => p.TimeOffset.TotalSeconds));
		Assert.Equal([0, 4, 6, 10, 12, 16], video.SegmentStarts.Select(s => s.TotalSeconds));
		Assert.Equal(TimeSpan.FromSeconds(20), video.SegmentsEnd);
		Assert.Equal(["1.m4s", "2.m4s", "ad/1.m4s", "2.m4s", "3.m4s", "4.m4s"],
			Enumerable.Range(0, video.SegmentCount).Select(i => manifestUri.MakeRelativeUri(GetSegmentUrl(video, i)).ToString()));
	}

	[Theory]
	[InlineData("""<Period start="PT0S">{0}</Period><Period start="PT6S">{0}</Period>""", new double[] { 0, 6 })]
	[InlineData("""<Period duration="PT6S">{0}</Period><Period duration="PT0S">{0}</Period><Period>{0}</Period>""", new double[] { 0, 6 })]
	[InlineData("""<Period duration="PT6S">{0}</Period><Period xmlns:xlink="http://www.w3.org/1999/xlink" xlink:href="urn:mpeg:dash:resolve-to-zero:2013" /><Period>{0}</Period>""", new double[] { 0, 6 })]
	[InlineData("""<Period duration="P0Y0M0DT0H0M6.000S">{0}</Period><Period>{0}</Period>""", new double[] { 0, 6 })]
	public async Task APeriodStartsWhereTheManifestSaysOrWhereTheOneBeforeItEnds(string periods, double[] expectedStarts)
	{
		// Arrange
		var manifest = $"""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT10S">{periods.Replace("{0}", h264Set, StringComparison.Ordinal)}</MPD>""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal(expectedStarts, parsed.VideoTracks[0].Periods.Select(p => p.Start.TotalSeconds));
		Assert.Equal(TimeSpan.FromSeconds(10), parsed.VideoTracks[0].SegmentsEnd);
	}

	[Theory]
	[InlineData("""<SegmentTemplate timescale="1000" duration="4000" initialization="i.mp4" media="$Number$.m4s" startNumber="7" />""", "", "", 3)]
	[InlineData("""<SegmentTemplate timescale="1000" startNumber="7" />""", """<SegmentTemplate initialization="i.mp4" duration="4000" />""", """<SegmentTemplate media="$Number$.m4s" />""", 3)]
	[InlineData("""<SegmentTemplate timescale="1000" duration="4000" initialization="other.mp4" media="other$Number$.m4s" />""", """<SegmentTemplate initialization="i.mp4" startNumber="7" />""", """<SegmentTemplate media="$Number$.m4s" duration="2000" />""", 6)]
	[InlineData("", """<SegmentTemplate timescale="1000" initialization="i.mp4" startNumber="7"><SegmentTimeline><S t="0" d="6000" r="1" /></SegmentTimeline></SegmentTemplate>""", """<SegmentTemplate media="$Number$.m4s" />""", 2)]
	[InlineData("""<SegmentTemplate timescale="1000"><SegmentTimeline><S t="0" d="6000" r="1" /></SegmentTimeline></SegmentTemplate>""", "", """<SegmentTemplate initialization="i.mp4" media="$Number$.m4s" startNumber="7" duration="4000" />""", 3)]
	public async Task ASegmentTemplateTakesWhatItDoesNotStateFromTheOnesAroundIt(string templateOfPeriod, string templateOfSet, string templateOfRepresentation, int expectedCount)
	{
		// Arrange
		var manifest = $"""
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT12S">
			  <Period>
			    {templateOfPeriod}
			    <AdaptationSet contentType="video">
			      {templateOfSet}
			      <Representation id="v">{templateOfRepresentation}</Representation>
			    </AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var track = Assert.Single((await LoadAsync(manifest)).VideoTracks);

		// Assert
		Assert.Equal(new Uri("https://cdn.example/movies/42/i.mp4"), GetInitUrl(track));
		Assert.Equal(new Uri("https://cdn.example/movies/42/7.m4s"), GetSegmentUrl(track, 0));
		Assert.Equal(expectedCount, track.SegmentCount);
		Assert.Equal(TimeSpan.FromSeconds(12), track.SegmentsEnd);
	}

	[Fact]
	public async Task ATrackOfTheMenusWithoutSegmentsInAPeriodIsLeftOutThere()
	{
		// Arrange
		const string emptyTemplate = """<SegmentTemplate initialization="$RepresentationID$.mp4" media="$Number$.m4s"><SegmentTimeline /></SegmentTemplate>""";
		const string template = """<SegmentTemplate duration="4" initialization="$RepresentationID$.mp4" media="$Number$.m4s" />""";
		static string NewPeriod(string id, string templateOfCaptions, string templateOfDescription) => $"""
			<Period id="{id}" duration="PT8S">
			  <AdaptationSet contentType="video">{template}<Representation id="v{id}" /></AdaptationSet>
			  <AdaptationSet contentType="audio" label="Main">{template}<Representation id="a{id}" /></AdaptationSet>
			  <AdaptationSet contentType="audio" label="Description">{templateOfDescription}<Representation id="d{id}" /></AdaptationSet>
			  <AdaptationSet contentType="text" codecs="wvtt">{templateOfCaptions}<Representation id="c{id}" /></AdaptationSet>
			</Period>
			""";

		// Act
		var parsed = await LoadAsync($"""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static">{NewPeriod("1", template, template)}{NewPeriod("2", emptyTemplate, emptyTemplate)}</MPD>""");

		// Assert
		Assert.Equal("v1, v2", FormatPeriods(Assert.Single(parsed.VideoTracks)));
		Assert.Equal(["a1, a2", "d1, a2"], parsed.AudioTracks.Select(FormatPeriods));
		Assert.Equal("c1", FormatPeriods(Assert.Single(parsed.CaptionTracks)));
	}

	[Fact]
	public async Task AudioTracksWithTheSameNameGoOnInTheOtherPeriodsInTheirOrder()
	{
		// Arrange: the main audio and an audio description without labels, and an advertisement that has only one of them
		const string template = """<SegmentTemplate duration="4" initialization="$RepresentationID$.mp4" media="$Number$.m4s" />""";
		static string NewPeriod(int seconds, string audioSets) => $"""
			<Period duration="PT{seconds}S">
			  <AdaptationSet contentType="video">{template}<Representation id="v" /></AdaptationSet>
			  {audioSets}
			</Period>
			""";
		static string NewAudioSet(string id) => $"""<AdaptationSet contentType="audio" lang="en">{template}<Representation id="{id}" /></AdaptationSet>""";
		var manifest = $"""
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT36S">
			  {NewPeriod(8, NewAudioSet("main1") + NewAudioSet("description1"))}
			  {NewPeriod(4, NewAudioSet("ad"))}
			  {NewPeriod(16, NewAudioSet("main2") + NewAudioSet("description2"))}
			  {NewPeriod(8, NewAudioSet("main3") + NewAudioSet("description3"))}
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal(["main1, ad, main2, main3", "description1, ad, description2, description3"], parsed.AudioTracks.Select(FormatPeriods));
	}

	static string FormatPeriods(DashTrack track) => string.Join(", ", track.Periods.Select(p => Path.GetFileNameWithoutExtension(p.InitUrl.AbsolutePath)));

	[Fact]
	public async Task TheTracksOfTheLongestPeriodGoOnInTheOthersWithWhatIsMostLikeThem()
	{
		// Arrange
		const string template = """<SegmentTemplate duration="4" initialization="$RepresentationID$.mp4" media="$Number$.m4s" />""";
		const string manifest = $"""
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT28S">
			  <Period duration="PT8S">
			    <AdaptationSet contentType="video">{template}
			      <Representation id="ad-540" bandwidth="900000" height="540" /><Representation id="ad-720" bandwidth="2500000" height="720" />
			    </AdaptationSet>
			    <AdaptationSet contentType="audio" lang="de">{template}<Representation id="ad-de" /></AdaptationSet>
			    <AdaptationSet contentType="audio" lang="en">{template}<Representation id="ad-en" /></AdaptationSet>
			  </Period>
			  <Period>
			    <AdaptationSet contentType="video">{template}
			      <Representation id="288" bandwidth="400000" height="288" /><Representation id="720" bandwidth="2000000" height="720" /><Representation id="1080" bandwidth="4000000" height="1080" />
			    </AdaptationSet>
			    <AdaptationSet contentType="audio" lang="en" label="Stereo">{template}<Representation id="en" /></AdaptationSet>
			    <AdaptationSet contentType="audio" lang="fr">{template}<Representation id="fr" /></AdaptationSet>
			    <AdaptationSet contentType="text" lang="en">{template}<Representation id="sub-en" codecs="wvtt" /></AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal(["ad-540, 288", "ad-720, 720", "ad-720, 1080"], parsed.VideoTracks.Select(FormatPeriods));
		Assert.Equal(["ad-en, en", "ad-de, fr"], parsed.AudioTracks.Select(FormatPeriods));
		Assert.Equal(["Stereo", System.Globalization.CultureInfo.GetCultureInfo("fr").DisplayName], parsed.AudioTracks.Select(t => t.Label));
		Assert.Equal(["sub-en"], parsed.CaptionTracks.Select(FormatPeriods));
	}

	[Fact]
	public async Task AManifestWithTheCharsetUtf8WithoutADashLoads()
	{
		// Arrange
		var manifest = """<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT8S"><Period><AdaptationSet contentType="video" codecs="avc1.640028"><Representation id="v"><SegmentTemplate duration="4" initialization="i.mp4" media="$Number$.m4s" /></Representation></AdaptationSet></Period></MPD>""";
		await using var server = new WinMediaHttpServer { Handler = _ => WinMediaResponse.Text(manifest, "application/dash+xml; charset=utf8") }.Start();
		using var httpClient = new HttpClient();

		// Act
		var loaded = await DashManifest.LoadAsync(server.UriFor("movie.mpd"), httpClient, null, CancellationToken.None);

		// Assert
		Assert.Equal(2, loaded.VideoTracks[0].SegmentCount);
	}

	const string psshOfSet = "AAAAIXBzc2gAAAAAmgTweZhAQoarkuZb4IhflQAAAAEB";
	const string psshOfRepresentation = "AAAAIXBzc2gAAAAAmgTweZhAQoarkuZb4IhflQAAAAEC";
	const string widevinePssh = "AAAAIXBzc2gAAAAA7e+LqXnWSs6jyCfc1R0h7QAAAAEB";

	[Theory]
	[InlineData($"<cenc:pssh>{psshOfSet}</cenc:pssh>", "", psshOfSet)]
	[InlineData($"<cenc:pssh>\n  {psshOfSet}\n</cenc:pssh>", "", psshOfSet)]
	[InlineData($"<cenc:pssh>{psshOfSet}</cenc:pssh>", $"<cenc:pssh>{psshOfRepresentation}</cenc:pssh>", psshOfRepresentation)]
	[InlineData("<mspr:pro>AQ==</mspr:pro>", "", psshOfSet)]
	[InlineData($"<mspr:pro>Ag==</mspr:pro><cenc:pssh>{psshOfSet}</cenc:pssh>", "", psshOfSet)]
	[InlineData("<cenc:pssh>not base64</cenc:pssh><mspr:pro>AQ==</mspr:pro>", "", psshOfSet)]
	[InlineData($"<cenc:pssh>{widevinePssh}</cenc:pssh>", "", "")]
	[InlineData("<mspr:pro></mspr:pro>", "", "")]
	[InlineData("", "", "")]
	public async Task ThePlayReadyHeaderOfTheManifestIsReadIntoAPsshBox(string headersOfSet, string headersOfRepresentation, string expectedPssh)
	{
		// Arrange
		var manifest = $"""
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" xmlns:cenc="urn:mpeg:cenc:2013" xmlns:mspr="urn:microsoft:playready" type="static" mediaPresentationDuration="PT8S">
			  <Period>
			    <AdaptationSet contentType="video" codecs="avc1.640028">
			      <ContentProtection schemeIdUri="urn:uuid:edef8ba9-79d6-4ace-a3c8-27dcd51d21ed"><cenc:pssh>{widevinePssh}</cenc:pssh></ContentProtection>
			      <ContentProtection schemeIdUri="urn:uuid:9A04F079-9840-4286-AB92-E65BE0885F95">{headersOfSet}</ContentProtection>
			      <Representation id="v">
			        <ContentProtection schemeIdUri="urn:uuid:9a04f079-9840-4286-ab92-e65be0885f95">{headersOfRepresentation}</ContentProtection>
			        <SegmentTemplate duration="4" initialization="i.mp4" media="$Number$.m4s" />
			      </Representation>
			    </AdaptationSet>
			  </Period>
			</MPD>
			""";

		// Act
		var parsed = await LoadAsync(manifest);

		// Assert
		Assert.Equal(expectedPssh, Convert.ToBase64String(parsed.VideoTracks[0].Periods[0].PlayReadyPssh));
	}
}
