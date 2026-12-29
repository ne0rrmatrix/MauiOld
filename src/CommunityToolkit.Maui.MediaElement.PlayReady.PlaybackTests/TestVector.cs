using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <summary>A public PlayReady test stream and the license server that unlocks it. A <see cref="SegmentProxy"/> serves its files.</summary>
abstract class TestVector
{
	public abstract string Name { get; }

	public abstract Uri ManifestUrl { get; }

	/// <summary>The manifests of the streams that it is made of, which tell whether their servers are up.</summary>
	public virtual IEnumerable<Uri> UpstreamManifestUrls => [ManifestUrl];

	public abstract Uri LicenseServerUrl { get; }

	public virtual IReadOnlyDictionary<string, string> LicenseRequestHeaders { get; } = new Dictionary<string, string>();

	/// <summary>Whether the media needs the HEVC decoder, which not every PC has.</summary>
	public virtual bool IsHevc => false;

	/// <summary>The manifest that the player reads, when it is not the one at <see cref="ManifestUrl"/>.</summary>
	public virtual byte[]? ManifestOverride => null;

	/// <summary>Where the file is that the player requests as <paramref name="name"/>, or the files that are joined to make it.</summary>
	public virtual IReadOnlyList<Uri> GetUpstreamUrls(string name) => [new(ManifestUrl, name)];

	/// <summary>The track and the number of the media segment that the player requests as <paramref name="name"/>, counted from the
	/// track's start number, or <see langword="null"/> for any other file.</summary>
	public virtual (string Track, int Number)? FindSegment(string name) => null;
}

/// <summary>
/// Axinom's public "DASH H.264 Single Key" vector (https://github.com/Axinom/public-test-vectors), which the Sample plays on Windows, or the
/// "DASH H.265 Single Key" one.
/// </summary>
sealed partial class AxinomTestVector(bool isHevc = false) : TestVector
{
	// Axinom publishes these tokens with the vectors; each only unlocks the test key of its vector
	const string h264LicenseToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.ewogICJ2ZXJzaW9uIjogMSwKICAiY29tX2tleV9pZCI6ICI2OWU1NDA4OC1lOWUwLTQ1MzAtOGMxYS0xZWI2ZGNkMGQxNGUiLAogICJtZXNzYWdlIjogewogICAgInR5cGUiOiAiZW50aXRsZW1lbnRfbWVzc2FnZSIsCiAgICAidmVyc2lvbiI6IDIsCiAgICAibGljZW5zZSI6IHsKICAgICAgImFsbG93X3BlcnNpc3RlbmNlIjogdHJ1ZQogICAgfSwKICAgICJjb250ZW50X2tleXNfc291cmNlIjogewogICAgICAiaW5saW5lIjogWwogICAgICAgIHsKICAgICAgICAgICJpZCI6ICI0MDYwYTg2NS04ODc4LTQyNjctOWNiZi05MWFlNWJhZTFlNzIiLAogICAgICAgICAgImVuY3J5cHRlZF9rZXkiOiAid3QzRW51dVI1UkFybjZBRGYxNkNCQT09IiwKICAgICAgICAgICJ1c2FnZV9wb2xpY3kiOiAiUG9saWN5IEEiCiAgICAgICAgfQogICAgICBdCiAgICB9LAogICAgImNvbnRlbnRfa2V5X3VzYWdlX3BvbGljaWVzIjogWwogICAgICB7CiAgICAgICAgIm5hbWUiOiAiUG9saWN5IEEiLAogICAgICAgICJwbGF5cmVhZHkiOiB7CiAgICAgICAgICAibWluX2RldmljZV9zZWN1cml0eV9sZXZlbCI6IDE1MCwKICAgICAgICAgICJwbGF5X2VuYWJsZXJzIjogWwogICAgICAgICAgICAiNzg2NjI3RDgtQzJBNi00NEJFLThGODgtMDhBRTI1NUIwMUE3IgogICAgICAgICAgXQogICAgICAgIH0KICAgICAgfQogICAgXQogIH0KfQ.l8PnZznspJ6lnNmfAE9UQV532Ypzt1JXQkvrk8gFSRw";
	const string hevcLicenseToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJ2ZXJzaW9uIjogMSwKImNvbV9rZXlfaWQiOiAiZjM0ZjgzZWMtZTQyNS00OTYzLWExODMtYjRkNDAwYmNlNDQ0IiwKIm1lc3NhZ2UiOiB7CiAgInR5cGUiOiAiZW50aXRsZW1lbnRfbWVzc2FnZSIsCiAgInZlcnNpb24iOiAyLAogICJsaWNlbnNlIjogewogICAgImFsbG93X3BlcnNpc3RlbmNlIjogdHJ1ZQogIH0sCiAgImNvbnRlbnRfa2V5c19zb3VyY2UiOiB7CiAgICAiaW5saW5lIjogWwogICAgICB7CiAgICAgICAgImlkIjogIjlmZDM4NWQ1LWYzODktNDhiNS1iN2MzLWIxODYzZWUxMDg4OCIsCiAgICAgICAgImVuY3J5cHRlZF9rZXkiOiAiWUh6dUxSdXFkQmw4cVJOdVhBRTJKZz09IiwKICAgICAgICAiaXYiOiAiY0tPd21BUmVMQjJIZlFsSlZmcHRIQT09IiwKICAgICAgICAidXNhZ2VfcG9saWN5IjogIlBvbGljeSBBIgogICAgICB9CiAgICBdCiAgfSwKICAiY29udGVudF9rZXlfdXNhZ2VfcG9saWNpZXMiOiBbCiAgICB7CiAgICAgICJuYW1lIjogIlBvbGljeSBBIiwKICAgICAgInBsYXlyZWFkeSI6IHsKICAgICAgICAibWluX2RldmljZV9zZWN1cml0eV9sZXZlbCI6IDE1MCwKICAgICAgICAicGxheV9lbmFibGVycyI6IFsKICAgICAgICAgICI3ODY2MjdEOC1DMkE2LTQ0QkUtOEY4OC0wOEFFMjU1QjAxQTciCiAgICAgICAgXQogICAgICB9CiAgICB9CiAgXQp9fQ.6Fpqw_KsZeIjEcibTDnncui5vwl5AlqwXQJKDbNTLrI";

	public override string Name => isHevc ? "Axinom H.265" : "Axinom";

	public override bool IsHevc => isHevc;

	public override Uri ManifestUrl { get; } = new(isHevc
		? "https://media.axprod.net/TestVectors/H265/protected_dash_1080p_h265_singlekey/manifest.mpd"
		: "https://media.axprod.net/TestVectors/Dash/protected_dash_1080p_h264_singlekey/manifest.mpd");

	public override Uri LicenseServerUrl { get; } = new("https://drm-playready-licensing.axprod.net/AcquireLicense");

	public override IReadOnlyDictionary<string, string> LicenseRequestHeaders { get; } = new Dictionary<string, string> { ["X-AxDRM-Message"] = isHevc ? hevcLicenseToken : h264LicenseToken };

	public override (string Track, int Number)? FindSegment(string name) => SegmentNameRegex().Match(name) is { Success: true } match
		? (match.Groups["track"].Value, int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture))
		: null;

	[GeneratedRegex(@"^(?<track>audio-[a-z]+|video-[^_]+)_(?<number>[0-9]+)\.m4s$")]
	private static partial Regex SegmentNameRegex();
}

/// <summary>
/// Microsoft's "Tears of Steel" vector and its public test license server, which issues the license that the URL describes
/// (https://learn.microsoft.com/playready/advanced/testservers/query-string-syntax). Its manifest addresses the segments by $Time$, and its
/// audio is cut at other times than its video.
/// </summary>
/// <param name="licenseConfiguration">The rights of the license, for example <c>persist:false</c>.</param>
sealed partial class MicrosoftTestVector(string licenseConfiguration) : TestVector
{
	// In units of 100 ns: a video segment is 2 s, an audio segment 94 AAC frames of 1024 samples at 48 kHz
	const double videoSegmentDuration = 20_000_000;
	const double audioSegmentDuration = 94 * 1024 * 10_000_000d / 48_000;

	public override string Name => "Microsoft";

	public override Uri ManifestUrl { get; } = new("https://test.playready.microsoft.com/media/profficialsite/tearsofsteel_4k.ism/manifest.mpd");

	public override Uri LicenseServerUrl { get; } = new($"https://test.playready.microsoft.com/service/rightsmanager.asmx?cfg=({licenseConfiguration})");

	public override (string Track, int Number)? FindSegment(string name)
	{
		if (SegmentNameRegex().Match(name) is not { Success: true } match)
		{
			return null;
		}

		var isAudio = match.Groups["track"].Value is not "video";
		var time = double.Parse(match.Groups["time"].Value, CultureInfo.InvariantCulture);
		return (isAudio ? "audio" : "video", 1 + (int)Math.Round(time / (isAudio ? audioSegmentDuration : videoSegmentDuration)));
	}

	[GeneratedRegex(@"^QualityLevels\([0-9]+\)/Fragments\((?<track>video|aac_UND_2_128)=(?<time>[0-9]+),")]
	private static partial Regex SegmentNameRegex();
}

/// <summary>
/// Axinom's public "v9 Multi-Format" vector (https://github.com/Axinom/public-test-vectors/blob/master/TestVectors-v9.md). The same media exists
/// encrypted with cbcs and with cenc.
/// </summary>
/// <param name="scheme"><c>Cbcs</c> or <c>Cenc</c>.</param>
sealed partial class AxinomMultiFormatTestVector(string scheme) : TestVector
{
	// Axinom publishes this token with the vector; it only unlocks the vector's test key
	const string licenseToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJ2ZXJzaW9uIjoxLCJjb21fa2V5X2lkIjoiNjllNTQwODgtZTllMC00NTMwLThjMWEtMWViNmRjZDBkMTRlIiwibWVzc2FnZSI6eyJ0eXBlIjoiZW50aXRsZW1lbnRfbWVzc2FnZSIsInZlcnNpb24iOjIsImxpY2Vuc2UiOnsiYWxsb3dfcGVyc2lzdGVuY2UiOnRydWV9LCJjb250ZW50X2tleXNfc291cmNlIjp7ImlubGluZSI6W3siaWQiOiJmOGM4MGMyNS02OTBmLTQ3MzYtODEzMi00MzBlNWM2OTk0Y2UiLCJlbmNyeXB0ZWRfa2V5IjoiaVhxNDlaODlzOGRDajBqbTJBN1h6UT09IiwidXNhZ2VfcG9saWN5IjoiUG9saWN5IEEifV19LCJjb250ZW50X2tleV91c2FnZV9wb2xpY2llcyI6W3sibmFtZSI6IlBvbGljeSBBIiwicGxheXJlYWR5Ijp7Im1pbl9kZXZpY2Vfc2VjdXJpdHlfbGV2ZWwiOjE1MCwicGxheV9lbmFibGVycyI6WyI3ODY2MjdEOC1DMkE2LTQ0QkUtOEY4OC0wOEFFMjU1QjAxQTciXX19XX19.k9OlwW0rUwuf5d5Eb0iO98AFR3qp7qKdFzSbg2PQj78";

	const int videoQualityCount = 5;

	public override string Name => $"Axinom {scheme}";

	public override Uri ManifestUrl { get; } = new($"https://media.axprod.net/TestVectors/v9-MultiFormat/Encrypted_{scheme}/Manifest_1080p.mpd");

	public override Uri LicenseServerUrl { get; } = new("https://drm-playready-licensing.axprod.net/AcquireLicense");

	public override IReadOnlyDictionary<string, string> LicenseRequestHeaders { get; } = new Dictionary<string, string> { ["X-AxDRM-Message"] = licenseToken };

	public override (string Track, int Number)? FindSegment(string name) => SegmentNameRegex().Match(name) is { Success: true } match
		? (int.Parse(match.Groups["representation"].Value, CultureInfo.InvariantCulture) <= videoQualityCount ? "video" : "audio", int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture))
		: null;

	[GeneratedRegex(@"^(?<representation>[0-9]+)/(?<number>[0-9]+)\.m4s$")]
	private static partial Regex SegmentNameRegex();
}
