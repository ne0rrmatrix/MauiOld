using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <summary>
/// The stream of <see cref="AxinomTestVector"/> with every two of its segments joined to one, which then has two fragments (<c>moof</c> and
/// <c>mdat</c>), as low-latency encoders write them.
/// </summary>
sealed partial class SeveralFragmentsTestVector : TestVector
{
	public const int FragmentSeconds = 4;

	public const int SegmentSeconds = FragmentSeconds * fragmentsPerSegment;

	const int fragmentsPerSegment = 2;
	const int segmentCount = 5;

	static readonly string segmentTemplate = $"""<SegmentTemplate duration="{SegmentSeconds}" initialization="$RepresentationID$_init.mp4" media="$RepresentationID$_$Number$.m4s" />""";

	readonly AxinomTestVector licensedVector = new();

	public override string Name => licensedVector.Name;

	public override Uri ManifestUrl => licensedVector.ManifestUrl;

	public override Uri LicenseServerUrl => licensedVector.LicenseServerUrl;

	public override IReadOnlyDictionary<string, string> LicenseRequestHeaders => licensedVector.LicenseRequestHeaders;

	public override byte[] ManifestOverride { get; } = Encoding.UTF8.GetBytes($"""
		<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" xmlns:cenc="urn:mpeg:cenc:2013" type="static" mediaPresentationDuration="PT{segmentCount * SegmentSeconds}S">
		  <Period>
		    <AdaptationSet contentType="video" mimeType="video/mp4" codecs="avc1.640028">
		      <ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cenc" cenc:default_KID="4060a865-8878-4267-9cbf-91ae5bae1e72" />
		      {segmentTemplate}
		      <Representation id="video-H264-288-400k" width="512" height="288" bandwidth="513226" />
		    </AdaptationSet>
		    <AdaptationSet contentType="audio" mimeType="audio/mp4" codecs="mp4a.40.2" lang="en">
		      <ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cenc" cenc:default_KID="4060a865-8878-4267-9cbf-91ae5bae1e72" />
		      {segmentTemplate}
		      <Representation id="audio-en" bandwidth="140428" />
		    </AdaptationSet>
		  </Period>
		</MPD>
		""");

	public override (string Track, int Number)? FindSegment(string name) => licensedVector.FindSegment(name);

	public override IReadOnlyList<Uri> GetUpstreamUrls(string name)
	{
		if (SegmentNameRegex().Match(name) is not { Success: true } match)
		{
			return licensedVector.GetUpstreamUrls(name);
		}

		var number = int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture);
		var firstFragment = (number - 1) * fragmentsPerSegment + 1;
		return [.. Enumerable.Range(firstFragment, fragmentsPerSegment).SelectMany(fragment => licensedVector.GetUpstreamUrls($"{match.Groups["track"].Value}_{fragment}.m4s"))];
	}

	[GeneratedRegex(@"^(?<track>.+)_(?<number>[0-9]+)\.m4s$")]
	private static partial Regex SegmentNameRegex();
}
