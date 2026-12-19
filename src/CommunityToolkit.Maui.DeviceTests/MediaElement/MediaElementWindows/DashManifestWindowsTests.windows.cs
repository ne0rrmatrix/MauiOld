using System.Net;
using System.Text;
using CommunityToolkit.Maui.PlayReady;

namespace CommunityToolkit.Maui.DeviceTests;

// The MPD parser of the CommunityToolkit.Maui.MediaElement.PlayReady package: what it hands its native player for each kind of manifest.
// The manifest comes from a fake HttpMessageHandler, so no network is needed.
[Category(TestCategory.ProtectedMediaWindows)]
public class DashManifestWindowsTests
{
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

		Assert.Equal(new Uri("https://cdn.example/movies/42/v-low/init.mp4"), parsed.Video.InitUrl);
		Assert.Equal("https://cdn.example/movies/42/", parsed.Video.SegmentBaseUrl);
		Assert.Equal("v-low/", parsed.Video.SegmentPrefix);
		Assert.Equal(".m4s", parsed.Video.SegmentSuffix);
		Assert.Equal(1, parsed.Video.StartNumber);
		Assert.Equal(23, parsed.Video.SegmentCount);

		var audio = Assert.IsType<DashTrack>(parsed.Audio);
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
		Assert.Equal(5, parsed.Video.SegmentCount);
		Assert.Equal(5, parsed.Video.StartNumber);
		Assert.Equal("chunk_", parsed.Video.SegmentPrefix);
		Assert.Null(parsed.Audio);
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
		Assert.Equal(new Uri("https://segments.example/root/period1/video/init.mp4"), parsed.Video.InitUrl);
		Assert.Equal("https://segments.example/root/period1/video/", parsed.Video.SegmentBaseUrl);
		Assert.Equal(2, parsed.Video.SegmentCount);
	}

	[Theory]
	[InlineData("""<AdaptationSet contentType="audio"><Representation id="a" bandwidth="1"><SegmentTemplate duration="4" initialization="i.mp4" media="$Number$.m4s" /></Representation></AdaptationSet>""", "no video AdaptationSet")]
	[InlineData("""<AdaptationSet contentType="video"><Representation id="v" bandwidth="1"><SegmentTemplate duration="4" initialization="i.mp4" media="$Time$.m4s" /></Representation></AdaptationSet>""", "$Number$")]
	public async Task AManifestThePlayerCannotPlayFailsWithAMessageThatSaysWhy(string adaptationSet, string expectedMessagePart)
	{
		// Arrange
		var manifest = $"""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT8S"><Period>{adaptationSet}</Period></MPD>""";

		// Act
		var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => LoadAsync(manifest));

		// Assert
		Assert.Contains(expectedMessagePart, exception.Message, StringComparison.Ordinal);
	}
}
