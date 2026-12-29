using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <summary>
/// The start of Axinom's public "v7-MultiDRM-SingleKey" vector (https://github.com/Axinom/public-test-vectors/blob/master/TestVectors-v7-v8.md) with
/// another key ID every 8 s, as in a recorded broadcast. The segments name their key in a sample group, and the test writes another ID there. The
/// key itself stays the same: Microsoft's test server issues the licenses, for the ID of the request and the key that Axinom publishes.
/// </summary>
/// <param name="licenseConfiguration">The rights of the licenses, for example <c>persist:false</c>.</param>
/// <param name="licensedKeyCount">The server only has a license for this many of the keys, or for all when <see langword="null"/>.</param>
sealed partial class KeyRotationTestVector(string licenseConfiguration, int? licensedKeyCount = null) : TestVector
{
	const int segmentsPerKey = 2;
	const string video = "1";
	const string audio = "15";
	const string firstKeyId = "9eb4050d-e44b-4802-932e-27d75083e266";

	// Axinom publishes this test key with the vector
	const string contentKey = "FmY0xnWCPCNaSpRG+tUuTQ==";

	const string protection = $"""<ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cenc" cenc:default_KID="{firstKeyId}" />""";

	public override string Name => "Axinom with key rotation";

	public override Uri ManifestUrl { get; } = new("https://media.axprod.net/TestVectors/v7-MultiDRM-SingleKey/Manifest_1080p.mpd");

	public override Uri LicenseServerUrl { get; } = new("https://test.playready.microsoft.com/service/rightsmanager.asmx?cfg=" + (licensedKeyCount is int count
		? string.Join(',', Enumerable.Range(0, count).Select(index => $"(kid:{GetKeyId(index)},contentkey:{contentKey},{licenseConfiguration})"))
		: $"(kid:header,contentkey:{contentKey},{licenseConfiguration})"));

	public override byte[] ManifestOverride { get; } = Encoding.UTF8.GetBytes($"""
		<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" xmlns:cenc="urn:mpeg:cenc:2013" type="static" mediaPresentationDuration="PT40S">
		  <Period>
		    <AdaptationSet contentType="video" mimeType="video/mp4">
		      {protection}
		      <SegmentTemplate timescale="24" duration="96" initialization="$RepresentationID$/init.mp4" media="$RepresentationID$/$Number%04d$.m4s" />
		      <Representation id="{video}" codecs="avc1.64001f" width="512" height="288" bandwidth="386437" />
		    </AdaptationSet>
		    <AdaptationSet contentType="audio" mimeType="audio/mp4" codecs="mp4a.40.29" lang="en">
		      {protection}
		      <SegmentTemplate timescale="24000" duration="95232" initialization="$RepresentationID$/init.mp4" media="$RepresentationID$/$Number%04d$.m4s" />
		      <Representation id="{audio}" bandwidth="131351" />
		    </AdaptationSet>
		  </Period>
		</MPD>
		""");

	public override (string Track, int Number)? FindSegment(string name) => SegmentNameRegex().Match(name) is { Success: true } match
		? (match.Groups["representation"].Value is audio ? "audio" : "video", int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture))
		: null;

	public override void Edit(string name, Span<byte> content)
	{
		if (FindSegment(name) is not (_, int number))
		{
			return;
		}

		// After the type of the box: version and flags, grouping type, length and count of the entries (4 bytes each), and 4 bytes of the entry
		const int keyIdOffset = 24;
		var box = content[content.IndexOf("sgpd"u8)..];
		var keyId = box.Slice(keyIdOffset, 16);
		PlaybackSession.AssertTrue(new Guid(keyId, bigEndian: true) == new Guid(firstKeyId), $"the segment {name} does not name its key as expected");
		GetKeyId((number - 1) / segmentsPerKey).TryWriteBytes(keyId, bigEndian: true, out _);
	}

	static Guid GetKeyId(int index) => index is 0 ? new(firstKeyId) : new(index, 0x4B45, 0x5949, 1, 2, 3, 4, 5, 6, 7, 8);

	[GeneratedRegex(@"^(?<representation>[0-9]+)/(?<number>[0-9]+)\.m4s$")]
	private static partial Regex SegmentNameRegex();
}
