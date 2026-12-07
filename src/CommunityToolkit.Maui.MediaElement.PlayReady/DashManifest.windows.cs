using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>A single AdaptationSet+Representation resolved into the SegmentTemplate parts the native PlayReady
/// player wants directly (BaseUrl+Prefix+Number+Suffix, no closure) — DASH $Number$-templated SegmentTemplate
/// only, the style Axinom's v10 DASH vectors use. $RepresentationID$ and $Bandwidth$ are substituted, and BaseURL
/// elements are resolved.</summary>
sealed class DashTrack
{
	public required Uri InitUrl { get; init; }
	public required string SegmentBaseUrl { get; init; }
	public required string SegmentPrefix { get; init; }
	public required string SegmentSuffix { get; init; }
	public required int StartNumber { get; init; }
	public required int SegmentCount { get; init; }
}

/// <summary>Parses a DASH MPD's video and audio <c>SegmentTemplate</c> into the fields the native PlayReady
/// player's open request needs. Unlike the previous WebView2/dash.js path — where dash.js parsed the manifest
/// itself in JS — the native player has no manifest parser of its own, so this is done here in managed code.</summary>
sealed partial class DashManifest
{
	public required DashTrack Video { get; init; }

	/// <summary>The audio track, <see langword="null"/> for a manifest without one (the video then plays without sound).</summary>
	public DashTrack? Audio { get; init; }

	/// <summary>The presentation duration, <see cref="TimeSpan.Zero"/> when the manifest has none.</summary>
	public TimeSpan Duration { get; init; }

	public static async Task<DashManifest> LoadAsync(Uri mpdUri, HttpClient http, CancellationToken token)
	{
		var xml = await http.GetStringAsync(mpdUri, token).ConfigureAwait(false);
		var doc = XDocument.Parse(xml);
		var ns = doc.Root?.Name.Namespace ?? throw new InvalidOperationException("MPD has no root element");

		var period = doc.Root.Element(ns + "Period")
			?? throw new InvalidOperationException("MPD has no Period element");

		var periodDuration = ParseIsoDuration(
			doc.Root.Attribute("mediaPresentationDuration")?.Value
			?? period.Attribute("duration")?.Value
			?? "PT0S");

		var adaptationSets = period.Elements(ns + "AdaptationSet").ToList();

		var videoSet = adaptationSets.FirstOrDefault(a => IsContentType(a, ns, "video"))
			?? throw new InvalidOperationException("MPD has no video AdaptationSet");
		var audioSet = adaptationSets.FirstOrDefault(a => IsContentType(a, ns, "audio"));

		var videoRep = videoSet.Elements(ns + "Representation")
			.OrderBy(r => (int?)r.Attribute("bandwidth") ?? int.MaxValue)
			.FirstOrDefault()
			?? throw new InvalidOperationException("video AdaptationSet has no Representation");
		var audioRep = audioSet?.Elements(ns + "Representation").FirstOrDefault();

		var periodBase = ResolveBaseUrl(ResolveBaseUrl(mpdUri, doc.Root, ns), period, ns);

		return new DashManifest
		{
			Video = BuildTrack("video", videoSet, videoRep, ns, periodBase, periodDuration),
			Audio = audioSet is not null && audioRep is not null ? BuildTrack("audio", audioSet, audioRep, ns, periodBase, periodDuration) : null,
			Duration = periodDuration,
		};
	}

	// Many packagers state the type only in mimeType ("video/mp4"), on the AdaptationSet or on its Representations
	static bool IsContentType(XElement adaptationSet, XNamespace ns, string contentType)
	{
		if ((string?)adaptationSet.Attribute("contentType") is string declared)
		{
			return string.Equals(declared, contentType, StringComparison.OrdinalIgnoreCase);
		}

		var mimeType = (string?)adaptationSet.Attribute("mimeType")
			?? (string?)adaptationSet.Element(ns + "Representation")?.Attribute("mimeType");

		return mimeType?.StartsWith(contentType + "/", StringComparison.OrdinalIgnoreCase) is true;
	}

	// A BaseURL element of the MPD, the Period, the AdaptationSet or the Representation moves the segments relative to its parent's base
	static Uri ResolveBaseUrl(Uri parentBase, XElement element, XNamespace ns) =>
		(string?)element.Element(ns + "BaseURL") is string baseUrl && baseUrl.Trim().Length > 0
			? new Uri(parentBase, baseUrl.Trim())
			: parentBase;

	static DashTrack BuildTrack(string kind, XElement adaptationSet, XElement representation, XNamespace ns, Uri periodBase, TimeSpan periodDuration)
	{
		var template = representation.Element(ns + "SegmentTemplate")
			?? adaptationSet.Element(ns + "SegmentTemplate")
			?? throw new InvalidOperationException($"{kind} Representation has no SegmentTemplate");

		var initialization = SubstituteRepresentationTokens((string?)template.Attribute("initialization")
			?? throw new InvalidOperationException($"{kind} SegmentTemplate has no initialization attribute"), representation);
		var media = SubstituteRepresentationTokens((string?)template.Attribute("media")
			?? throw new InvalidOperationException($"{kind} SegmentTemplate has no media attribute"), representation);
		var startNumber = (int?)template.Attribute("startNumber") ?? 1;
		var timescale = (uint?)template.Attribute("timescale") ?? 1;

		int segmentCount;
		var timeline = template.Element(ns + "SegmentTimeline");
		if (timeline is not null)
		{
			segmentCount = 0;
			foreach (var s in timeline.Elements(ns + "S"))
			{
				var repeat = (int?)s.Attribute("r") ?? 0;
				segmentCount += repeat + 1;
			}
		}
		else
		{
			var segDuration = (uint?)template.Attribute("duration")
				?? throw new InvalidOperationException($"{kind} SegmentTemplate has neither SegmentTimeline nor duration");
			var totalTicks = periodDuration.TotalSeconds * timescale;
			segmentCount = (int)Math.Ceiling(totalTicks / segDuration);
		}

		if (segmentCount <= 0)
		{
			throw new InvalidOperationException($"The number of {kind} segments could not be determined: the MPD states no presentation duration.");
		}

		const string numberToken = "$Number$";
		var tokenIndex = media.IndexOf(numberToken, StringComparison.Ordinal);
		if (tokenIndex < 0)
		{
			throw new InvalidOperationException($"{kind} SegmentTemplate media pattern has no $Number$ token: {media}");
		}
		var mediaPrefix = media[..tokenIndex];
		var mediaSuffix = media[(tokenIndex + numberToken.Length)..];

		var trackBase = ResolveBaseUrl(ResolveBaseUrl(periodBase, adaptationSet, ns), representation, ns);
		Uri baseUri = new(trackBase, ".");
		return new DashTrack
		{
			InitUrl = new Uri(trackBase, initialization),
			SegmentBaseUrl = baseUri.ToString(),
			SegmentPrefix = mediaPrefix,
			SegmentSuffix = mediaSuffix,
			StartNumber = startNumber,
			SegmentCount = segmentCount,
		};
	}

	static string SubstituteRepresentationTokens(string template, XElement representation) => template
		.Replace("$RepresentationID$", (string?)representation.Attribute("id") ?? string.Empty, StringComparison.Ordinal)
		.Replace("$Bandwidth$", (string?)representation.Attribute("bandwidth") ?? string.Empty, StringComparison.Ordinal);

	[GeneratedRegex(@"^P(?:(?<days>\d+)D)?(?:T(?:(?<hours>\d+)H)?(?:(?<minutes>\d+)M)?(?:(?<seconds>[\d.]+)S)?)?$")]
	private static partial Regex IsoDurationRegex();

	static TimeSpan ParseIsoDuration(string value)
	{
		var m = IsoDurationRegex().Match(value);
		if (!m.Success)
		{
			return TimeSpan.Zero;
		}

		var days = m.Groups["days"].Success ? double.Parse(m.Groups["days"].Value, CultureInfo.InvariantCulture) : 0;
		var hours = m.Groups["hours"].Success ? double.Parse(m.Groups["hours"].Value, CultureInfo.InvariantCulture) : 0;
		var minutes = m.Groups["minutes"].Success ? double.Parse(m.Groups["minutes"].Value, CultureInfo.InvariantCulture) : 0;
		var seconds = m.Groups["seconds"].Success ? double.Parse(m.Groups["seconds"].Value, CultureInfo.InvariantCulture) : 0;
		return TimeSpan.FromSeconds(days * 86400 + hours * 3600 + minutes * 60 + seconds);
	}
}
