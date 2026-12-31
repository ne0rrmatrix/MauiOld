using System.Globalization;
using System.Text.RegularExpressions;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <summary>
/// One minute from the DASH Industry Forum's public live simulator (https://github.com/Dash-Industry-Forum/livesim2), of a stream that has
/// ended, with EZDRM's public test license server. Only the manifest has a PlayReady header. The license server finds its own address and ID in
/// it, and issues a license that doesn't fit when the header has the address of another server.
/// </summary>
/// <param name="isLive">Whether it is the broadcast itself, which goes on, instead of that minute.</param>
sealed partial class EzdrmTestVector(bool isLive = false) : TestVector
{
	public override string Name => isLive ? "EZDRM broadcast" : "EZDRM";

	public override bool IsBehindProxy => !isLive;

	public override Uri ManifestUrl { get; } = new($"https://livesim2.dashif.org/livesim2/{(isLive ? string.Empty : "start_1700000000/stop_1700000060/")}drm_EZDRM-1-key-cbcs/testpic_2s/Manifest.mpd");

	public override Uri LicenseServerUrl { get; } = new("https://playready.ezdrm.com/cency/preauth.aspx?pX=274FF4");

	public override (string Track, int Number)? FindSegment(string name) => SegmentNameRegex().Match(name) is { Success: true } match
		? (match.Groups["track"].Value is "A" ? "audio" : "video", int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture))
		: null;

	[GeneratedRegex(@"^(?<track>[AV])[0-9]+/(?<number>[0-9]+)\.m4s$")]
	private static partial Regex SegmentNameRegex();
}
