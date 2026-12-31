using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <summary>
/// The HEVC video of Axinom's public "v7-MultiDRM-SingleKey" vector (https://github.com/Axinom/public-test-vectors/blob/master/TestVectors-v7-v8.md):
/// 10 bits per color, the parameter sets also in the segments (<c>hev1</c>), and qualities that are cut at the same times. Its own manifest offers
/// H.264 too, which the player would prefer. Axinom's license server no longer accepts the token of this vector, so Microsoft's test server
/// issues the license, for the key that Axinom publishes.
/// </summary>
/// <param name="licenseConfiguration">The rights of the license, for example <c>persist:false</c>.</param>
sealed partial class AxinomTenBitTestVector(string licenseConfiguration) : TestVector
{
	// Axinom publishes this test key with the vector
	const string contentKey = "FmY0xnWCPCNaSpRG+tUuTQ==";

	const string audioName = "15";

	const string protection = """<ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cenc" cenc:default_KID="9eb4050d-e44b-4802-932e-27d75083e266" />""";

	public override string Name => "Axinom 10-bit H.265";

	public override bool IsHevc => true;

	public override Uri ManifestUrl { get; } = new("https://media.axprod.net/TestVectors/v7-MultiDRM-SingleKey/Manifest.mpd");

	public override Uri LicenseServerUrl { get; } = new($"https://test.playready.microsoft.com/service/rightsmanager.asmx?cfg=(kid:header,contentkey:{contentKey},{licenseConfiguration})");

	public override byte[] ManifestOverride { get; } = Encoding.UTF8.GetBytes($"""
		<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" xmlns:cenc="urn:mpeg:cenc:2013" type="static" mediaPresentationDuration="PT734S">
		  <Period>
		    <AdaptationSet contentType="video" mimeType="video/mp4">
		      {protection}
		      <SegmentTemplate timescale="1200000" duration="4799983" initialization="$RepresentationID$/init.mp4" media="$RepresentationID$/$Number%04d$.m4s" />
		      <Representation id="8" codecs="hev1.2.4.L63.90" width="512" height="288" bandwidth="399100" />
		      <Representation id="11" codecs="hev1.2.4.L93.90" width="1280" height="720" bandwidth="1477551" />
		      <Representation id="12" codecs="hev1.2.4.L120.90" width="1920" height="1080" bandwidth="1970907" />
		    </AdaptationSet>
		    <AdaptationSet contentType="audio" mimeType="audio/mp4" codecs="mp4a.40.29" lang="en">
		      {protection}
		      <SegmentTemplate timescale="24000" duration="95232" initialization="$RepresentationID$/init.mp4" media="$RepresentationID$/$Number%04d$.m4s" />
		      <Representation id="{audioName}" bandwidth="134642" />
		    </AdaptationSet>
		  </Period>
		</MPD>
		""");

	public override (string Track, int Number)? FindSegment(string name) => SegmentNameRegex().Match(name) is { Success: true } match
		? (match.Groups["representation"].Value is audioName ? "audio" : "video", int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture))
		: null;

	[GeneratedRegex(@"^(?<representation>[0-9]+)/(?<number>[0-9]+)\.m4s$")]
	private static partial Regex SegmentNameRegex();
}
