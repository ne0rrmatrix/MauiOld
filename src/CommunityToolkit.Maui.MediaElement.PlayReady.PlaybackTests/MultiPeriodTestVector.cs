using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <param name="Name">What the URL calls it, with the bandwidth in kbit/s.</param>
sealed record StreamQuality(string Name, int Height, int Bandwidth);

/// <summary>A public stream that <see cref="MultiPeriodTestVector"/> cuts its Periods from. Its video segments are 4 s long.</summary>
/// <param name="SegmentPath">Where the segments of a quality or of the audio are, from <paramref name="ManifestUrl"/>: <c>{0}</c> is the name and
/// <c>{1}</c> the number, or the name of the init segment.</param>
/// <param name="AudioSegmentDuration">In samples.</param>
sealed record PeriodSource(string Provider, Uri ManifestUrl, bool IsEncrypted, string SegmentPath, string InitName, IReadOnlyList<StreamQuality> Qualities, string AudioName, int AudioSampleRate, int AudioSegmentDuration)
{
	const string axinomKeyId = "4060a865-8878-4267-9cbf-91ae5bae1e72";

	public string VideoCodec { get; private init; } = "avc1.640028";

	/// <summary>How the manifest writes the number of a segment.</summary>
	public string NumberFormat { get; private init; } = "$Number$";

	public string VideoKeyId { get; private init; } = axinomKeyId;

	public string AudioKeyId { get; private init; } = axinomKeyId;

	public bool HasAudio { get; init; } = true;

	/// <summary>The names of the other audio tracks, whose segments are as long as those of the first one.</summary>
	public IReadOnlyList<string> OtherAudioNames { get; private init; } = [];

	/// <summary>The name of the captions, whose segments are as long as those of the video, or <see langword="null"/> when there are none.</summary>
	public string? CaptionName { get; private init; }

	static readonly StreamQuality[] axinomQualities =
	[
		new("video-H264-288-400k", 288, 513_226),
		new("video-H264-720-2100k", 720, 2_700_008),
		new("video-H264-1080-3000k", 1080, 3_838_706),
	];

	/// <summary>The stream of <see cref="AxinomTestVector"/>.</summary>
	public static PeriodSource Protected { get; } = new("Axinom", new("https://media.axprod.net/TestVectors/Dash/protected_dash_1080p_h264_singlekey/manifest.mpd"), true, "{0}_{1}", "init", axinomQualities, "audio-en", 44_100, 176_400);

	/// <summary>The stream of the HEVC <see cref="AxinomTestVector"/>. Its video segments are up to 0.1 s shorter or longer than 4 s.</summary>
	public static PeriodSource ProtectedHevc { get; } = Protected with
	{
		ManifestUrl = new("https://media.axprod.net/TestVectors/H265/protected_dash_1080p_h265_singlekey/manifest.mpd"),
		Qualities = [new("video-H265-288-400k", 288, 506_786)],
		VideoCodec = "hvc1.1.6.L63.90",
		VideoKeyId = "9fd385d5-f389-48b5-b7c3-b1863ee10888",
		AudioKeyId = "9fd385d5-f389-48b5-b7c3-b1863ee10888",
	};

	/// <summary>The same as <see cref="Protected"/>, with other audio tracks and captions.</summary>
	public static PeriodSource ProtectedWithCaptions { get; } = Protected with { OtherAudioNames = ["audio-de"], CaptionName = "subtitle-en" };

	/// <summary>The two Periods of <see cref="AxinomKeyPerPeriodTestVector"/>, which have other keys. An audio segment is 0.03 s shorter than one of the video.</summary>
	public static IReadOnlyList<PeriodSource> WithAKeyPerPeriod { get; } =
	[
		CreateWithKeys("4-c14f0709", "c14f0709-f2b9-4427-916b-61b52586506a", "15-2d6e9387", "2d6e9387-60ca-4145-aec2-c40837b4b026"),
		CreateWithKeys("4-914e69f4", "914e69f4-0ab3-4534-9e9f-9853615e26f6", "15-29f05e8f", "29f05e8f-a1ae-46e4-80e9-22dcd44cd7a1"),
	];

	/// <summary>The HEVC video without encryption.</summary>
	public static PeriodSource ClearHevc { get; } = ProtectedHevc with { ManifestUrl = new("https://media.axprod.net/TestVectors/H265/clear_dash_1080p_h265/manifest.mpd"), IsEncrypted = false };

	/// <summary>The H.264 video without encryption.</summary>
	public static PeriodSource Clear { get; } = Protected with { ManifestUrl = new("https://media.axprod.net/TestVectors/Dash/not_protected_dash_1080p_h264/manifest.mpd"), IsEncrypted = false };

	/// <summary>Another video without encryption, whose audio has another sample rate and another profile (HE-AAC).</summary>
	public static PeriodSource ClearWithOtherAudio { get; } = new("Akamai", new("https://dash.akamaized.net/akamai/bbb_30fps/bbb_30fps.mpd"), false, "{0}/{0}_{1}", "0", [new("bbb_30fps_640x360_1000k", 360, 1_254_758)], "bbb_a64k", 48_000, 192_512);

	static PeriodSource CreateWithKeys(string videoName, string videoKeyId, string audioName, string audioKeyId) =>
		new("Axinom", new("https://media.axprod.net/TestVectors/v7-MultiDRM-MultiKey-MultiPeriod/Manifest_1080p.mpd"), true, "{0}/{1}", "init", [new(videoName, 720, 1_941_893)], audioName, 24_000, 95_232)
		{
			VideoCodec = "avc1.640032",
			NumberFormat = "$Number%04d$",
			VideoKeyId = videoKeyId,
			AudioKeyId = audioKeyId,
		};
}

/// <param name="From">Where it starts in <paramref name="Source"/>, in seconds.</param>
/// <param name="Duration">In seconds.</param>
sealed record PeriodCut(PeriodSource Source, int From, int Duration);

/// <summary>Media of several Periods, as a service makes it that puts advertisements into a movie: a manifest of parts of public streams.</summary>
sealed partial class MultiPeriodTestVector : TestVector
{
	const int videoSegmentSeconds = 4;

	readonly AxinomTestVector licensedVector;

	public MultiPeriodTestVector(params IReadOnlyList<PeriodCut> periods)
	{
		Periods = periods;
		licensedVector = new(periods.Any(p => p.Source == PeriodSource.ProtectedHevc));
		ManifestOverride = Encoding.UTF8.GetBytes(CreateManifest());
	}

	public IReadOnlyList<PeriodCut> Periods { get; }

	public override bool IsHevc => licensedVector.IsHevc;

	public override string Name => string.Join(" and ", Periods.Select(p => p.Source.Provider).Distinct()) + (IsHevc ? " H.265 Periods" : string.Empty);

	public override Uri ManifestUrl => licensedVector.ManifestUrl;

	public override IEnumerable<Uri> UpstreamManifestUrls => Periods.Select(p => p.Source.ManifestUrl).Distinct();

	public override Uri LicenseServerUrl => licensedVector.LicenseServerUrl;

	public override IReadOnlyDictionary<string, string> LicenseRequestHeaders => licensedVector.LicenseRequestHeaders;

	public override byte[] ManifestOverride { get; }

	public override IReadOnlyList<Uri> GetUpstreamUrls(string name)
	{
		var separator = name.IndexOf('/', StringComparison.Ordinal);
		return [new(Periods[int.Parse(name.AsSpan(0, separator), CultureInfo.InvariantCulture)].Source.ManifestUrl, name[(separator + 1)..])];
	}

	// Numbered from 1 through all Periods
	public override (string Track, int Number)? FindSegment(string name)
	{
		if (SegmentNameRegex().Match(name) is not { Success: true } match)
		{
			return null;
		}

		var isAudio = match.Groups["extension"].Value is "m4a" || match.Groups["file"].Value.StartsWith("audio", StringComparison.Ordinal);
		var periodIndex = int.Parse(match.Groups["period"].Value, CultureInfo.InvariantCulture);
		var numberInSource = int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture);
		return numberInSource is 0
			? null
			: (isAudio ? "audio" : "video", numberInSource - GetSegments(Periods[periodIndex], isAudio).First + Periods.Take(periodIndex).Sum(p => GetSegments(p, isAudio).Count));
	}

	// The segments that have a part of the Period: the first one often starts before it
	static (int First, int Count) GetSegments(PeriodCut period, bool isAudio)
	{
		var segmentSeconds = isAudio ? period.Source.AudioSegmentDuration / (double)period.Source.AudioSampleRate : videoSegmentSeconds;
		var first = (int)(period.From / segmentSeconds);
		return (first, (int)Math.Ceiling((period.From + period.Duration) / segmentSeconds) - first);
	}

	string CreateManifest()
	{
		var periods = string.Concat(Periods.Select((period, i) => $"""
			<Period id="{i}" duration="PT{period.Duration}S">
			  <BaseURL>{i}/</BaseURL>
			  {CreateAdaptationSets(period, GetSegments(period, isAudio: false), GetSegments(period, isAudio: true))}
			</Period>
			"""));
		return $"""<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" xmlns:cenc="urn:mpeg:cenc:2013" type="static">{periods}</MPD>""";
	}

	/// <summary>The video and the audio of a Period, with only the given segments of its source.</summary>
	/// <param name="hasTimeline">Whether the manifest lists the segments, or only says how long each one is.</param>
	public static string CreateAdaptationSets(PeriodCut period, (int First, int Count) video, (int First, int Count) audio, bool hasTimeline = true)
	{
		return $"""
			<AdaptationSet contentType="video" mimeType="video/mp4" codecs="{period.Source.VideoCodec}">
			  {CreateProtection(period, period.Source.VideoKeyId)}
			  {string.Concat(period.Source.Qualities.Select(q => CreateRepresentation(q.Name, $"""width="{q.Height * 16 / 9}" height="{q.Height}" """, q.Bandwidth, isAudio: false)))}
			</AdaptationSet>
			{(period.Source.HasAudio ? CreateAudio(period.Source.AudioName, "en") : string.Empty)}
			{string.Concat(period.Source.OtherAudioNames.Select(name => CreateAudio(name, name[^2..])))}
			{(period.Source.CaptionName is string captionName ? CreateCaptions(captionName) : string.Empty)}
			""";

		string CreateAudio(string name, string language) => $"""
			<AdaptationSet contentType="audio" mimeType="audio/mp4" codecs="mp4a.40.2" lang="{language}">
			  {CreateProtection(period, period.Source.AudioKeyId)}
			  {CreateRepresentation(name, string.Empty, 128_000, isAudio: true)}
			</AdaptationSet>
			""";

		string CreateCaptions(string name) => $"""
			<AdaptationSet contentType="text" mimeType="application/mp4" codecs="wvtt" lang="{name[^2..]}">
			  {CreateRepresentation(name, string.Empty, 1_000, isAudio: false)}
			</AdaptationSet>
			""";

		string CreateRepresentation(string name, string attributes, int bandwidth, bool isAudio)
		{
			var (first, count) = isAudio ? audio : video;
			var (timescale, duration) = isAudio ? (period.Source.AudioSampleRate, period.Source.AudioSegmentDuration) : (24, 24 * videoSegmentSeconds);
			var extension = period.Source == PeriodSource.ClearWithOtherAudio ? isAudio ? "m4a" : "m4v" : "m4s";
			var initExtension = extension is "m4s" ? "mp4" : extension;
			var initUrl = string.Format(CultureInfo.InvariantCulture, period.Source.SegmentPath, name, period.Source.InitName);
			var segmentUrl = string.Format(CultureInfo.InvariantCulture, period.Source.SegmentPath, name, period.Source.NumberFormat);
			var timeline = (hasTimeline, count) switch
			{
				(false, _) => string.Empty,
				(true, 0) => "<SegmentTimeline />",
				_ => $"""<SegmentTimeline><S t="{(long)first * duration}" d="{duration}" r="{count - 1}" /></SegmentTimeline>""",
			};
			return $"""
				<Representation id="{name}" bandwidth="{bandwidth}" {attributes}>
				  <SegmentTemplate timescale="{timescale}" presentationTimeOffset="{period.From * timescale}" startNumber="{first + 1}" {(hasTimeline ? string.Empty : $"duration=\"{duration}\"")} initialization="{initUrl}.{initExtension}" media="{segmentUrl}.{extension}">{timeline}</SegmentTemplate>
				</Representation>
				""";
		}
	}

	static string CreateProtection(PeriodCut period, string keyId) => period.Source.IsEncrypted
		? $"""<ContentProtection schemeIdUri="urn:mpeg:dash:mp4protection:2011" value="cenc" cenc:default_KID="{keyId}" />"""
		: string.Empty;

	[GeneratedRegex(@"^(?<period>[0-9]+)/(?<file>.+)_(?<number>[0-9]+)\.(?<extension>m4s|m4a|m4v)$")]
	private static partial Regex SegmentNameRegex();
}
