using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <summary>
/// The start of both Periods of Axinom's public "v7-MultiDRM-MultiKey-MultiPeriod" vector
/// (https://github.com/Axinom/public-test-vectors/blob/master/TestVectors-v7-v8.md). The 720p video and the audio have other keys in the second
/// Period. Axinom's license server no longer accepts the token of this vector, so Microsoft's test server issues the licenses, for the keys that
/// Axinom publishes.
/// </summary>
/// <param name="licenseConfiguration">The rights of the licenses, for example <c>persist:false</c>.</param>
/// <param name="has288pVideo">Whether the media opens with a 288p video. Otherwise it only has the 720p one.</param>
/// <param name="licenseConfigurationOf720p">The rights of the licenses for the 720p video, or <see langword="null"/> when the server has none.</param>
/// <param name="licenseConfigurationOfAudio">The rights of the licenses for the audio, or <see langword="null"/> for media without audio.</param>
/// <param name="needsHardwareDrm">Whether the licenses are only for hardware DRM.</param>
sealed partial class AxinomKeyPerPeriodTestVector(string licenseConfiguration, bool has288pVideo, string? licenseConfigurationOf720p, string? licenseConfigurationOfAudio, bool needsHardwareDrm = false) : TestVector
{
	const double videoSegmentSeconds = 4;
	const double audioSegmentSeconds = 95_232 / 24_000d;

	const string small = "1-0872786e";
	static readonly string[] large = ["4-c14f0709", "4-914e69f4"];
	static readonly string[] audio = ["15-2d6e9387", "15-29f05e8f"];

	// Axinom publishes these test keys with the vector
	static readonly (string Representation, string KeyId, string ContentKey)[] keys =
	[
		(small, "0872786e-f9e7-465f-a3a2-4e5b0ef8fa45", "wyYRebq2Hu7JedLUBpURzw=="),
		(large[0], "c14f0709-f2b9-4427-916b-61b52586506a", "7fsXeXJHs8enQ0SEfkhTBQ=="),
		(large[1], "914e69f4-0ab3-4534-9e9f-9853615e26f6", "0DBllUYESc5WdSJMebqlBA=="),
		(audio[0], "2d6e9387-60ca-4145-aec2-c40837b4b026", "QtC/8bYPe+SfF9YDSE0MuQ=="),
		(audio[1], "29f05e8f-a1ae-46e4-80e9-22dcd44cd7a1", "BxGxfISpDLtBCXJkyQG3Mg=="),
	];

	// A switch to the 720p video needs segments that are not buffered yet
	readonly int periodSeconds = GetPeriodSeconds(has288pVideo);

	public override string Name => "Axinom with a key per Period";

	public override bool NeedsHardwareDrm => needsHardwareDrm;

	public override Uri ManifestUrl { get; } = new("https://media.axprod.net/TestVectors/v7-MultiDRM-MultiKey-MultiPeriod/Manifest_1080p.mpd");

	public override Uri LicenseServerUrl { get; } = new("https://test.playready.microsoft.com/service/rightsmanager.asmx?cfg=" + string.Join(',', keys
		.Select(k => (Key: k, Configuration: k.Representation is small ? licenseConfiguration : large.Contains(k.Representation) ? licenseConfigurationOf720p : licenseConfigurationOfAudio))
		.Where(l => l.Configuration is not null)
		.Select(l => $"(kid:{l.Key.KeyId},contentkey:{Uri.EscapeDataString(l.Key.ContentKey)},{l.Configuration})")));

	public override byte[] ManifestOverride { get; } = Encoding.UTF8.GetBytes($"""
		<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" xmlns:cenc="urn:mpeg:cenc:2013" type="static">
		  {string.Concat(Enumerable.Range(0, large.Length).Select(period => CreatePeriod(period, GetPeriodSeconds(has288pVideo), has288pVideo, hasAudio: licenseConfigurationOfAudio is not null)))}
		</MPD>
		""");

	public override IReadOnlyList<Uri> GetUpstreamUrls(string name) => [new(ManifestUrl, name[(name.IndexOf('/', StringComparison.Ordinal) + 1)..])];

	// Numbered from 1 through both Periods
	public override (string Track, int Number)? FindSegment(string name)
	{
		if (SegmentNameRegex().Match(name) is not { Success: true } match)
		{
			return null;
		}

		var isAudio = audio.Contains(match.Groups["representation"].Value);
		var periodIndex = int.Parse(match.Groups["period"].Value, CultureInfo.InvariantCulture);
		var segmentsPerPeriod = (int)Math.Ceiling(periodSeconds / (isAudio ? audioSegmentSeconds : videoSegmentSeconds));
		return (isAudio ? "audio" : "video", periodIndex * segmentsPerPeriod + int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture));
	}

	static int GetPeriodSeconds(bool has288pVideo) => has288pVideo ? 40 : 12;

	static string CreatePeriod(int index, int periodSeconds, bool has288pVideo, bool hasAudio) => $"""
		<Period duration="PT{periodSeconds}S">
		  <BaseURL>{index}/</BaseURL>
		  {(has288pVideo ? CreateSet(small, "video", """codecs="avc1.64001f" width="512" height="288" bandwidth="386437" """, 24, 96) : string.Empty)}
		  {CreateSet(large[index], "video", """codecs="avc1.640032" width="1280" height="720" bandwidth="1941893" """, 24, 96)}
		  {(hasAudio ? CreateSet(audio[index], "audio", """codecs="mp4a.40.29" bandwidth="131351" """, 24_000, 95_232) : string.Empty)}
		</Period>
		""";

	static string CreateSet(string representation, string contentType, string attributes, int timescale, int segmentDuration) => $"""
		<AdaptationSet id="{(representation == small ? 1 : 2)}" contentType="{contentType}" mimeType="{contentType}/mp4">
		  <ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cenc" cenc:default_KID="{keys.First(k => k.Representation == representation).KeyId}" />
		  <SupplementalProperty schemeIdUri="urn:mpeg:dash:adaptation-set-switching:2016" value="1,2" />
		  <SegmentTemplate timescale="{timescale}" duration="{segmentDuration}" initialization="$RepresentationID$/init.mp4" media="$RepresentationID$/$Number%04d$.m4s" />
		  <Representation id="{representation}" {attributes}/>
		</AdaptationSet>
		""";

	[GeneratedRegex(@"^(?<period>[0-9]+)/(?<representation>[^/]+)/(?<number>[0-9]+)\.m4s$")]
	private static partial Regex SegmentNameRegex();
}
