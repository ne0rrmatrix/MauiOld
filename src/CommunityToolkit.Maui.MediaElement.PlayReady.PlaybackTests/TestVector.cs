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

	/// <summary>Whether the media plays only with hardware DRM, which not every PC has.</summary>
	public virtual bool NeedsHardwareDrm => false;

	/// <summary>Whether the player gets the files from the proxy. A broadcast of another server does not need it, and changes all the time.</summary>
	public virtual bool IsBehindProxy => true;

	/// <summary>The manifest that the player reads, when it is not the one at <see cref="ManifestUrl"/>.</summary>
	public virtual byte[]? ManifestOverride => null;

	/// <summary>The content of a small file besides the manifest that the test makes itself, or <see langword="null"/> for any other file.</summary>
	public virtual byte[]? FindContent(string name) => null;

	/// <summary>Where the file is that the player requests as <paramref name="name"/>, or the files that are joined to make it.</summary>
	public virtual IReadOnlyList<Uri> GetUpstreamUrls(string name) => [new(ManifestUrl, name)];

	/// <summary>Files with the same key are the same: the proxy downloads them once.</summary>
	public virtual string GetCacheKey(string name) => name;

	/// <summary>The HTTP status of a file that the server does not give now, or <see langword="null"/> when it does.</summary>
	public virtual int? FindErrorStatus(string name) => null;

	/// <summary>Changes a downloaded file before the player gets it.</summary>
	public virtual void Edit(string name, Span<byte> content)
	{
	}

	/// <summary>The track and the number of the media segment that the player requests as <paramref name="name"/>, counted from the
	/// track's start number, or <see langword="null"/> for any other file.</summary>
	public virtual (string Track, int Number)? FindSegment(string name) => null;
}

/// <summary>
/// Axinom's public "DASH H.264 Single Key" vector (https://github.com/Axinom/public-test-vectors), which the Sample plays on Windows, or the
/// "DASH H.265 Single Key" one, or one of the "Multi Key" ones.
/// </summary>
/// <param name="hasSeveralKeys">Whether the audio, the video up to 480p and the better video each have another key.</param>
sealed partial class AxinomTestVector(bool isHevc = false, bool hasSeveralKeys = false) : TestVector
{
	// Axinom publishes these tokens with the vectors; each only unlocks the test keys of its vector
	const string h264LicenseToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJ2ZXJzaW9uIjogMSwKImNvbV9rZXlfaWQiOiAiZjM0ZjgzZWMtZTQyNS00OTYzLWExODMtYjRkNDAwYmNlNDQ0IiwKIm1lc3NhZ2UiOiB7CiAgInR5cGUiOiAiZW50aXRsZW1lbnRfbWVzc2FnZSIsCiAgInZlcnNpb24iOiAyLAogICJsaWNlbnNlIjogewogICAgImFsbG93X3BlcnNpc3RlbmNlIjogdHJ1ZQogIH0sCiAgImNvbnRlbnRfa2V5c19zb3VyY2UiOiB7CiAgICAiaW5saW5lIjogWwogICAgICB7CiAgICAgICAgImlkIjogIjQwNjBhODY1LTg4NzgtNDI2Ny05Y2JmLTkxYWU1YmFlMWU3MiIsCiAgICAgICAgImVuY3J5cHRlZF9rZXkiOiAieE5LNVNvRzRseGdHbGpRY2ZMOVRXQT09IiwKICAgICAgICAiaXYiOiAiTkJOYUpPcGI3MnNTYzBkSXFJejJQdz09IiwKICAgICAgICAidXNhZ2VfcG9saWN5IjogIlBvbGljeSBBIgogICAgICB9CiAgICBdCiAgfSwKICAiY29udGVudF9rZXlfdXNhZ2VfcG9saWNpZXMiOiBbCiAgICB7CiAgICAgICJuYW1lIjogIlBvbGljeSBBIiwKICAgICAgInBsYXlyZWFkeSI6IHsKICAgICAgICAibWluX2RldmljZV9zZWN1cml0eV9sZXZlbCI6IDE1MCwKICAgICAgICAicGxheV9lbmFibGVycyI6IFsKICAgICAgICAgICI3ODY2MjdEOC1DMkE2LTQ0QkUtOEY4OC0wOEFFMjU1QjAxQTciCiAgICAgICAgXQogICAgICB9CiAgICB9CiAgXQp9fQ.3Ti5rkzgw77GOXIpZWqNBUX16DXvph_NiJPCejrDStA";
	const string hevcLicenseToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJ2ZXJzaW9uIjogMSwKImNvbV9rZXlfaWQiOiAiZjM0ZjgzZWMtZTQyNS00OTYzLWExODMtYjRkNDAwYmNlNDQ0IiwKIm1lc3NhZ2UiOiB7CiAgInR5cGUiOiAiZW50aXRsZW1lbnRfbWVzc2FnZSIsCiAgInZlcnNpb24iOiAyLAogICJsaWNlbnNlIjogewogICAgImFsbG93X3BlcnNpc3RlbmNlIjogdHJ1ZQogIH0sCiAgImNvbnRlbnRfa2V5c19zb3VyY2UiOiB7CiAgICAiaW5saW5lIjogWwogICAgICB7CiAgICAgICAgImlkIjogIjlmZDM4NWQ1LWYzODktNDhiNS1iN2MzLWIxODYzZWUxMDg4OCIsCiAgICAgICAgImVuY3J5cHRlZF9rZXkiOiAiWUh6dUxSdXFkQmw4cVJOdVhBRTJKZz09IiwKICAgICAgICAiaXYiOiAiY0tPd21BUmVMQjJIZlFsSlZmcHRIQT09IiwKICAgICAgICAidXNhZ2VfcG9saWN5IjogIlBvbGljeSBBIgogICAgICB9CiAgICBdCiAgfSwKICAiY29udGVudF9rZXlfdXNhZ2VfcG9saWNpZXMiOiBbCiAgICB7CiAgICAgICJuYW1lIjogIlBvbGljeSBBIiwKICAgICAgInBsYXlyZWFkeSI6IHsKICAgICAgICAibWluX2RldmljZV9zZWN1cml0eV9sZXZlbCI6IDE1MCwKICAgICAgICAicGxheV9lbmFibGVycyI6IFsKICAgICAgICAgICI3ODY2MjdEOC1DMkE2LTQ0QkUtOEY4OC0wOEFFMjU1QjAxQTciCiAgICAgICAgXQogICAgICB9CiAgICB9CiAgXQp9fQ.6Fpqw_KsZeIjEcibTDnncui5vwl5AlqwXQJKDbNTLrI";
	const string h264SeveralKeysLicenseToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJ2ZXJzaW9uIjogMSwKImNvbV9rZXlfaWQiOiAiZjM0ZjgzZWMtZTQyNS00OTYzLWExODMtYjRkNDAwYmNlNDQ0IiwKIm1lc3NhZ2UiOiB7CiAgInR5cGUiOiAiZW50aXRsZW1lbnRfbWVzc2FnZSIsCiAgInZlcnNpb24iOiAyLAogICJsaWNlbnNlIjogewogICAgImFsbG93X3BlcnNpc3RlbmNlIjogdHJ1ZQogIH0sCiAgImNvbnRlbnRfa2V5c19zb3VyY2UiOiB7CiAgICAiaW5saW5lIjogWwogICAgICB7CiAgICAgICAgImlkIjogIjQyNmQxYTMyLTc4ZmQtNGYyMi04NzMwLTY4ZGIzOTc0ZGRhOSIsCiAgICAgICAgImVuY3J5cHRlZF9rZXkiOiAiQUV5ZHo3M1M0K2FTSTYxTlRvNGs0QT09IiwKICAgICAgICAiaXYiOiAiN1AreXhaVWFnMlBDelpod0JyWjF5UT09IiwKICAgICAgICAidXNhZ2VfcG9saWN5IjogIlBvbGljeSBBIgogICAgICB9LAogICAgICB7CiAgICAgICAgImlkIjogIjlkYzhlODBhLWNiZmEtNDFjMy05ODRmLWI2MDQzNDQwMzkxYSIsCiAgICAgICAgImVuY3J5cHRlZF9rZXkiOiAiMVVxQmN1b0FORy9mMG5RTVpodUhuUT09IiwKICAgICAgICAiaXYiOiAiN1AreXhaVWFnMlBDelpod0JyWjF5UT09IiwKICAgICAgICAidXNhZ2VfcG9saWN5IjogIlBvbGljeSBBIgogICAgICB9LAogICAgICB7CiAgICAgICAgImlkIjogIjQxYmFhNTk5LTY5MDUtNGZjMC1hOGM2LTM1NWRjZDFhYjM5ZiIsCiAgICAgICAgImVuY3J5cHRlZF9rZXkiOiAiRzBpQkNjLzZvMGlnelVzWXJvUVk0Zz09IiwKICAgICAgICAiaXYiOiAiN1AreXhaVWFnMlBDelpod0JyWjF5UT09IiwKICAgICAgICAidXNhZ2VfcG9saWN5IjogIlBvbGljeSBBIgogICAgICB9CiAgICBdCiAgfSwKICAiY29udGVudF9rZXlfdXNhZ2VfcG9saWNpZXMiOiBbCiAgICB7CiAgICAgICJuYW1lIjogIlBvbGljeSBBIiwKICAgICAgInBsYXlyZWFkeSI6IHsKICAgICAgICAibWluX2RldmljZV9zZWN1cml0eV9sZXZlbCI6IDE1MCwKICAgICAgICAicGxheV9lbmFibGVycyI6IFsKICAgICAgICAgICI3ODY2MjdEOC1DMkE2LTQ0QkUtOEY4OC0wOEFFMjU1QjAxQTciCiAgICAgICAgXQogICAgICB9CiAgICB9CiAgXQp9fQ.yZVqNE912eMqxptT71DbQ8kFKMCgdwQgiaSUw0EriOM";
	const string hevcSeveralKeysLicenseToken = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJ2ZXJzaW9uIjogMSwKImNvbV9rZXlfaWQiOiAiZjM0ZjgzZWMtZTQyNS00OTYzLWExODMtYjRkNDAwYmNlNDQ0IiwKIm1lc3NhZ2UiOiB7CiAgInR5cGUiOiAiZW50aXRsZW1lbnRfbWVzc2FnZSIsCiAgInZlcnNpb24iOiAyLAogICJsaWNlbnNlIjogewogICAgImFsbG93X3BlcnNpc3RlbmNlIjogdHJ1ZQogIH0sCiAgImNvbnRlbnRfa2V5c19zb3VyY2UiOiB7CiAgICAiaW5saW5lIjogWwogICAgICB7CiAgICAgICAgImlkIjogIjMxYmI2NWI0LTU4MzEtNGMzNC05MTE0LTI1NTkxYmFlNDA2NiIsCiAgICAgICAgImVuY3J5cHRlZF9rZXkiOiAiVDNGamxEbTlaZFJFWUVoaERjTk1zUT09IiwKICAgICAgICAiaXYiOiAiVk9BdThBUFc5N2pYaitCY2VIWVhHQT09IiwKICAgICAgICAidXNhZ2VfcG9saWN5IjogIlBvbGljeSBBIgogICAgICB9LAogICAgICB7CiAgICAgICAgImlkIjogImQ1ZTNmMzY3LWZjOTctNDY4NS1hYzNkLTJjY2FiNGUwMTQ4YSIsCiAgICAgICAgImVuY3J5cHRlZF9rZXkiOiAiZVZNZklEZG16Yk96Nlora20zZ1JFdz09IiwKICAgICAgICAiaXYiOiAiVk9BdThBUFc5N2pYaitCY2VIWVhHQT09IiwKICAgICAgICAidXNhZ2VfcG9saWN5IjogIlBvbGljeSBBIgogICAgICB9LAogICAgICB7CiAgICAgICAgImlkIjogIjk4MjkzYWE1LWE2M2QtNDA1Ni1hZWI1LWI4ZWJmMmIyMjM3MCIsCiAgICAgICAgImVuY3J5cHRlZF9rZXkiOiAiSWJHNHJIUi8wK3Azd1BiL3RweE95UT09IiwKICAgICAgICAiaXYiOiAiVk9BdThBUFc5N2pYaitCY2VIWVhHQT09IiwKICAgICAgICAidXNhZ2VfcG9saWN5IjogIlBvbGljeSBBIgogICAgICB9CiAgICBdCiAgfSwKICAiY29udGVudF9rZXlfdXNhZ2VfcG9saWNpZXMiOiBbCiAgICB7CiAgICAgICJuYW1lIjogIlBvbGljeSBBIiwKICAgICAgInBsYXlyZWFkeSI6IHsKICAgICAgICAibWluX2RldmljZV9zZWN1cml0eV9sZXZlbCI6IDE1MCwKICAgICAgICAicGxheV9lbmFibGVycyI6IFsKICAgICAgICAgICI3ODY2MjdEOC1DMkE2LTQ0QkUtOEY4OC0wOEFFMjU1QjAxQTciCiAgICAgICAgXQogICAgICB9CiAgICB9CiAgXQp9fQ.H48E51W59gMoQ0HhChBMFIu0fp6YXDDo9jiFgQ6d9do";

	public override string Name => (isHevc ? "Axinom H.265" : "Axinom") + (hasSeveralKeys ? " with several keys" : string.Empty);

	public override bool IsHevc => isHevc;

	public override Uri ManifestUrl { get; } = new("https://media.axprod.net/TestVectors/" + (isHevc, hasSeveralKeys) switch
	{
		(false, false) => "Dash/protected_dash_1080p_h264_singlekey/manifest.mpd",
		(false, true) => "MultiKey/Dash_h264_1080p_cenc/manifest.mpd",
		(true, false) => "H265/protected_dash_1080p_h265_singlekey/manifest.mpd",
		(true, true) => "H265/protected_dash_1080p_h265_multikey/manifest.mpd",
	});

	public override Uri LicenseServerUrl { get; } = new("https://drm-playready-licensing.axprod.net/AcquireLicense");

	public override IReadOnlyDictionary<string, string> LicenseRequestHeaders { get; } = new Dictionary<string, string> { ["X-AxDRM-Message"] = hasSeveralKeys
		? isHevc ? hevcSeveralKeysLicenseToken : h264SeveralKeysLicenseToken
		: isHevc ? hevcLicenseToken : h264LicenseToken };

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
