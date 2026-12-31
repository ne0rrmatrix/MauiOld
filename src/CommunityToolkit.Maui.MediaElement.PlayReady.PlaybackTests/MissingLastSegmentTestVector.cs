using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <summary>
/// The stream of <see cref="AxinomTestVector"/> cut into two Periods whose stated duration is a little longer than their segments, as packagers
/// write it that round the duration of a segment: the last segment that follows from it does not exist in either Period.
/// </summary>
sealed partial class MissingLastSegmentTestVector : TestVector
{
	public const double PeriodSeconds = segmentCount * segmentSeconds + 0.1;

	const int segmentSeconds = 4;
	const int segmentCount = 4;
	const int periodCount = 2;

	// The upstream server has no segment with this number either, and answers so
	const int missingSegmentNumber = 999_999;

	readonly AxinomTestVector licensedVector = new();

	public override string Name => licensedVector.Name;

	public override Uri ManifestUrl => licensedVector.ManifestUrl;

	public override Uri LicenseServerUrl => licensedVector.LicenseServerUrl;

	public override IReadOnlyDictionary<string, string> LicenseRequestHeaders => licensedVector.LicenseRequestHeaders;

	public override byte[] ManifestOverride { get; } = Encoding.UTF8.GetBytes($"""
		<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" xmlns:cenc="urn:mpeg:cenc:2013" type="static">
		  {string.Concat(Enumerable.Range(0, periodCount).Select(CreatePeriod))}
		</MPD>
		""");

	public override (string Track, int Number)? FindSegment(string name) =>
		SegmentNameRegex().Match(name) is { Success: true } match
			? (match.Groups["track"].Value, GetNumber(match, "period") * (segmentCount + 1) + GetNumber(match, "number"))
			: null;

	public override IReadOnlyList<Uri> GetUpstreamUrls(string name)
	{
		if (SegmentNameRegex().Match(name) is not { Success: true } match)
		{
			return licensedVector.GetUpstreamUrls(name);
		}

		var number = GetNumber(match, "number");
		var upstreamNumber = number > segmentCount ? missingSegmentNumber : GetNumber(match, "period") * segmentCount + number;
		return licensedVector.GetUpstreamUrls($"{match.Groups["track"].Value}_{upstreamNumber}.m4s");
	}

	static int GetNumber(Match match, string group) => int.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

	static string CreatePeriod(int index)
	{
		var template = $"""<SegmentTemplate timescale="1000" duration="{segmentSeconds * 1000}" presentationTimeOffset="{index * segmentCount * segmentSeconds * 1000}" initialization="$RepresentationID$_init.mp4" media="$RepresentationID$_p{index}_$Number$.m4s" />""";
		const string protection = """<ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cenc" cenc:default_KID="4060a865-8878-4267-9cbf-91ae5bae1e72" />""";
		return $"""
			<Period duration="PT{PeriodSeconds.ToString(CultureInfo.InvariantCulture)}S">
			  <AdaptationSet contentType="video" mimeType="video/mp4" codecs="avc1.640028">
			    {protection}{template}
			    <Representation id="video-H264-288-400k" width="512" height="288" bandwidth="513226" />
			  </AdaptationSet>
			  <AdaptationSet contentType="audio" mimeType="audio/mp4" codecs="mp4a.40.2" lang="en">
			    {protection}{template}
			    <Representation id="audio-en" bandwidth="140428" />
			  </AdaptationSet>
			</Period>
			""";
	}

	[GeneratedRegex(@"^(?<track>.+)_p(?<period>[0-9])_(?<number>[0-9]+)\.m4s$")]
	private static partial Regex SegmentNameRegex();
}
