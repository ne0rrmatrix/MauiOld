using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <summary>A public PlayReady test stream and the license server that unlocks it. A <see cref="SegmentProxy"/> serves its files.</summary>
abstract class TestVector
{
	public abstract string Name { get; }

	public abstract Uri ManifestUrl { get; }

	public abstract Uri LicenseServerUrl { get; }

	public virtual IReadOnlyDictionary<string, string> LicenseRequestHeaders { get; } = new Dictionary<string, string>();

	/// <summary>The manifest that the player reads, when it is not the one at <see cref="ManifestUrl"/>.</summary>
	public virtual byte[]? ManifestOverride => null;

	/// <summary>Where the file is that the player requests as <paramref name="name"/>.</summary>
	public abstract Uri GetUpstreamUrl(string name);
}

/// <summary>Axinom's public "DASH H.264 Single Key" vector (https://github.com/Axinom/public-test-vectors), which the Sample plays on Windows.</summary>
sealed class AxinomTestVector : TestVector
{
	// Axinom publishes this token with the vector; it only unlocks the vector's test key
	const string licenseToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.ewogICJ2ZXJzaW9uIjogMSwKICAiY29tX2tleV9pZCI6ICI2OWU1NDA4OC1lOWUwLTQ1MzAtOGMxYS0xZWI2ZGNkMGQxNGUiLAogICJtZXNzYWdlIjogewogICAgInR5cGUiOiAiZW50aXRsZW1lbnRfbWVzc2FnZSIsCiAgICAidmVyc2lvbiI6IDIsCiAgICAibGljZW5zZSI6IHsKICAgICAgImFsbG93X3BlcnNpc3RlbmNlIjogdHJ1ZQogICAgfSwKICAgICJjb250ZW50X2tleXNfc291cmNlIjogewogICAgICAiaW5saW5lIjogWwogICAgICAgIHsKICAgICAgICAgICJpZCI6ICI0MDYwYTg2NS04ODc4LTQyNjctOWNiZi05MWFlNWJhZTFlNzIiLAogICAgICAgICAgImVuY3J5cHRlZF9rZXkiOiAid3QzRW51dVI1UkFybjZBRGYxNkNCQT09IiwKICAgICAgICAgICJ1c2FnZV9wb2xpY3kiOiAiUG9saWN5IEEiCiAgICAgICAgfQogICAgICBdCiAgICB9LAogICAgImNvbnRlbnRfa2V5X3VzYWdlX3BvbGljaWVzIjogWwogICAgICB7CiAgICAgICAgIm5hbWUiOiAiUG9saWN5IEEiLAogICAgICAgICJwbGF5cmVhZHkiOiB7CiAgICAgICAgICAibWluX2RldmljZV9zZWN1cml0eV9sZXZlbCI6IDE1MCwKICAgICAgICAgICJwbGF5X2VuYWJsZXJzIjogWwogICAgICAgICAgICAiNzg2NjI3RDgtQzJBNi00NEJFLThGODgtMDhBRTI1NUIwMUE3IgogICAgICAgICAgXQogICAgICAgIH0KICAgICAgfQogICAgXQogIH0KfQ.l8PnZznspJ6lnNmfAE9UQV532Ypzt1JXQkvrk8gFSRw";

	public override string Name => "Axinom";

	public override Uri ManifestUrl { get; } = new("https://media.axprod.net/TestVectors/Dash/protected_dash_1080p_h264_singlekey/manifest.mpd");

	public override Uri LicenseServerUrl { get; } = new("https://drm-playready-licensing.axprod.net/AcquireLicense");

	public override IReadOnlyDictionary<string, string> LicenseRequestHeaders { get; } = new Dictionary<string, string> { ["X-AxDRM-Message"] = licenseToken };

	public override Uri GetUpstreamUrl(string name) => new(ManifestUrl, name);
}

/// <summary>
/// Microsoft's "Tears of Steel" vector and its public test license server, which issues the license that the URL describes
/// (https://learn.microsoft.com/playready/advanced/testservers/query-string-syntax).
/// </summary>
/// <param name="licenseConfiguration">The rights of the license, for example <c>persist:false</c>.</param>
sealed partial class MicrosoftTestVector(string licenseConfiguration) : TestVector
{
	const int segmentCount = 367;
	const int videoBandwidth = 970010;
	const int audioBandwidth = 128003;

	public override string Name => "Microsoft";

	public override Uri ManifestUrl { get; } = new("https://test.playready.microsoft.com/media/profficialsite/tearsofsteel_4k.ism/manifest.mpd");

	public override Uri LicenseServerUrl { get; } = new($"https://test.playready.microsoft.com/service/rightsmanager.asmx?cfg=({licenseConfiguration})");

	// The vector's own manifest addresses its segments by $Time$, which the player does not support: this one numbers them
	public override byte[] ManifestOverride { get; } = Encoding.UTF8.GetBytes($"""
		<?xml version="1.0" encoding="utf-8"?>
		<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT12M14S">
		  <Period>
		    <AdaptationSet contentType="video" mimeType="video/mp4">
		      <SegmentTemplate timescale="1" duration="2" startNumber="0" initialization="video-ms_init.mp4" media="video-ms_$Number$.m4s" />
		      <Representation id="video" bandwidth="{videoBandwidth}" codecs="avc1.640015" width="640" height="288" />
		    </AdaptationSet>
		    <AdaptationSet contentType="audio" mimeType="audio/mp4">
		      <SegmentTemplate timescale="1" duration="2" startNumber="0" initialization="audio-ms_init.mp4" media="audio-ms_$Number$.m4s" />
		      <Representation id="audio" bandwidth="{audioBandwidth}" codecs="mp4a.40.2" />
		    </AdaptationSet>
		  </Period>
		</MPD>
		""");

	public override Uri GetUpstreamUrl(string name)
	{
		var match = FileNameRegex().Match(name);
		if (!match.Success)
		{
			throw new ArgumentException($"The manifest names no file '{name}'.", nameof(name));
		}

		var isAudio = match.Groups["track"].Value is "audio";
		var start = "i";
		if (match.Groups["number"].Success)
		{
			var number = long.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture);
			if (number >= segmentCount)
			{
				throw new ArgumentException($"The vector has no segment {number}.", nameof(name));
			}

			// Units of 100 ns: a video segment is 2 s, an audio segment 94 AAC frames of 1024 samples at 48 kHz
			start = (isAudio ? number * 94 * 1024 * 10_000_000 / 48_000 : number * 20_000_000).ToString(CultureInfo.InvariantCulture);
		}

		var bandwidth = isAudio ? audioBandwidth : videoBandwidth;
		var track = isAudio ? "aac_UND_2_128" : "video";
		return new Uri(ManifestUrl, $"QualityLevels({bandwidth})/Fragments({track}={start},format=mpd-time-csf)");
	}

	[GeneratedRegex(@"^(?<track>audio|video)-ms_(?:init\.mp4|(?<number>\d+)\.m4s)$")]
	private static partial Regex FileNameRegex();
}

/// <summary>
/// Microsoft's "Big Buck Bunny" vector, which is encrypted with cbcs although its manifest says cenc
/// (https://learn.microsoft.com/playready/advanced/testcontent/playready-4x-test-content).
/// </summary>
sealed class MicrosoftCbcsTestVector : TestVector
{
	const string directory = "https://test.playready.microsoft.com/media/dash/APPLEENC_CBCS_BBB_1080p/";

	public override string Name => "Microsoft cbcs";

	public override Uri ManifestUrl { get; } = new(directory + "1080p.mpd");

	// There is no such license server, so that a license request leaves an error behind: the media is refused before one is made
	public override Uri LicenseServerUrl { get; } = new("https://test.playready.microsoft.com/service/no-such-license-server");

	// The vector's own manifest also offers its audio, whose AC-3 codec would be refused before the video is read
	public override byte[] ManifestOverride { get; } = Encoding.UTF8.GetBytes("""
		<?xml version="1.0" encoding="utf-8"?>
		<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT8S">
		  <Period>
		    <AdaptationSet contentType="video" mimeType="video/mp4" codecs="avc1.640028">
		      <ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cenc" />
		      <SegmentTemplate timescale="1" duration="8" startNumber="1" initialization="video/bbb_sunflower_1080p_60fps_normal_VIDEO0.mp4" media="video/bbb_sunflower_1080p_60fps_normal_VIDEO$Number$.mp4" />
		      <Representation id="video" bandwidth="10646158" width="1920" height="1080" />
		    </AdaptationSet>
		  </Period>
		</MPD>
		""");

	public override Uri GetUpstreamUrl(string name) => new(ManifestUrl, name);
}
