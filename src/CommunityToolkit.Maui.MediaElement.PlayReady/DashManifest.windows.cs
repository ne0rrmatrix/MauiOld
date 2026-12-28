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

	/// <summary>When each segment starts, in ascending order.</summary>
	public required List<TimeSpan> SegmentStarts { get; init; }

	/// <summary>The name of the track in the transport controls' menu.</summary>
	public required string Label { get; init; }

	public int SegmentCount => SegmentStarts.Count;

	public string GetSegmentUrl(int index) =>
		string.Create(CultureInfo.InvariantCulture, $"{SegmentBaseUrl}{SegmentPrefix}{StartNumber + index}{SegmentSuffix}");

	/// <summary>The index of the segment that contains <paramref name="position"/>.</summary>
	public int GetSegmentIndex(TimeSpan position)
	{
		var index = SegmentStarts.BinarySearch(position);
		return Math.Max(0, index >= 0 ? index : ~index - 1);
	}
}

/// <summary>Parses the <c>SegmentTemplate</c> of a DASH MPD's video, audio and caption tracks into the fields the native PlayReady
/// player's open request and <see cref="CaptionTrackReader"/> need. Unlike the previous WebView2/dash.js path — where dash.js parsed the manifest
/// itself in JS — the native player has no manifest parser of its own, so this is done here in managed code.</summary>
sealed partial class DashManifest
{
	const string numberToken = "$Number$";

	public required DashTrack Video { get; init; }

	/// <summary>The audio tracks, of which the first plays unless the user selects another one. Empty for a manifest without audio (the video then plays without sound).</summary>
	public IReadOnlyList<DashTrack> AudioTracks { get; init; } = [];

	/// <summary>The caption and subtitle tracks that <see cref="CaptionTrackReader"/> can read: unencrypted WebVTT in fragmented MP4.</summary>
	public IReadOnlyList<DashTrack> CaptionTracks { get; init; } = [];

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

		var videoRep = videoSet.Elements(ns + "Representation")
			.OrderBy(r => (int?)r.Attribute("bandwidth") ?? int.MaxValue)
			.FirstOrDefault()
			?? throw new InvalidOperationException("video AdaptationSet has no Representation");

		var periodBase = ResolveBaseUrl(ResolveBaseUrl(mpdUri, doc.Root, ns), period, ns);

		return new DashManifest
		{
			Video = BuildTrack("video", videoSet, videoRep, ns, periodBase, periodDuration),
			AudioTracks = [.. GetAudioSets(adaptationSets, ns)
				.Select((a, index) => BuildTrack("audio", a.Set, a.Representation, ns, periodBase, periodDuration, index))],
			CaptionTracks = [.. GetFirstRepresentations(adaptationSets, ns)
				.Where(a => HasCodec(a.Set, a.Representation, "wvtt") && !IsEncrypted(a.Set, a.Representation, ns) && HasNumberedSegments(a.Set, a.Representation, ns))
				.Select((a, index) => BuildTrack("caption", a.Set, a.Representation, ns, periodBase, periodDuration, index))],
			Duration = periodDuration,
		};
	}

	static IEnumerable<(XElement Set, XElement Representation)> GetFirstRepresentations(IEnumerable<XElement> adaptationSets, XNamespace ns) =>
		from set in adaptationSets
		let representation = set.Element(ns + "Representation")
		where representation is not null
		select (set, representation);

	// The native player decodes AAC only. When no set is known to play, the first one is tried, so that its failure is reported.
	static List<(XElement Set, XElement Representation)> GetAudioSets(IEnumerable<XElement> adaptationSets, XNamespace ns)
	{
		var audioSets = GetFirstRepresentations(adaptationSets.Where(a => IsContentType(a, ns, "audio")), ns).ToList();
		var playableSets = audioSets
			.Where(a => (GetCodecs(a.Set, a.Representation) is null || HasCodec(a.Set, a.Representation, "mp4a")) && HasNumberedSegments(a.Set, a.Representation, ns))
			.ToList();

		return playableSets.Count > 0 ? playableSets : [.. audioSets.Take(1)];
	}

	static string? GetCodecs(XElement adaptationSet, XElement representation) =>
		(string?)representation.Attribute("codecs") ?? (string?)adaptationSet.Attribute("codecs");

	static bool HasCodec(XElement adaptationSet, XElement representation, string codec) =>
		GetCodecs(adaptationSet, representation)?.StartsWith(codec, StringComparison.OrdinalIgnoreCase) is true;

	static bool IsEncrypted(XElement adaptationSet, XElement representation, XNamespace ns) =>
		adaptationSet.Element(ns + "ContentProtection") is not null || representation.Element(ns + "ContentProtection") is not null;

	static XElement? GetSegmentTemplate(XElement adaptationSet, XElement representation, XNamespace ns) =>
		representation.Element(ns + "SegmentTemplate") ?? adaptationSet.Element(ns + "SegmentTemplate");

	// Whether BuildTrack can address the segments: a track that is only offered in a menu is left out instead of failing the media
	static bool HasNumberedSegments(XElement adaptationSet, XElement representation, XNamespace ns) =>
		GetSegmentTemplate(adaptationSet, representation, ns) is XElement template
		&& template.Attribute("initialization") is not null
		&& ((string?)template.Attribute("media"))?.Contains(numberToken, StringComparison.Ordinal) is true
		&& (template.Element(ns + "SegmentTimeline") is not null || template.Attribute("duration") is not null);

	static string GetLabel(XElement adaptationSet, XNamespace ns, int trackIndex)
	{
		var label = (string?)adaptationSet.Attribute("label") ?? (string?)adaptationSet.Element(ns + "Label");
		if (!string.IsNullOrWhiteSpace(label))
		{
			return label.Trim();
		}

		if ((string?)adaptationSet.Attribute("lang") is not string language || string.IsNullOrWhiteSpace(language))
		{
			return (trackIndex + 1).ToString(CultureInfo.CurrentCulture);
		}

		try
		{
			return CultureInfo.GetCultureInfo(language).DisplayName;
		}
		catch (CultureNotFoundException)
		{
			return language;
		}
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

	static DashTrack BuildTrack(string kind, XElement adaptationSet, XElement representation, XNamespace ns, Uri periodBase, TimeSpan periodDuration, int trackIndex = 0)
	{
		var template = GetSegmentTemplate(adaptationSet, representation, ns)
			?? throw new InvalidOperationException($"{kind} Representation has no SegmentTemplate");

		var initialization = SubstituteRepresentationTokens((string?)template.Attribute("initialization")
			?? throw new InvalidOperationException($"{kind} SegmentTemplate has no initialization attribute"), representation);
		var media = SubstituteRepresentationTokens((string?)template.Attribute("media")
			?? throw new InvalidOperationException($"{kind} SegmentTemplate has no media attribute"), representation);
		var startNumber = (int?)template.Attribute("startNumber") ?? 1;
		var timescale = (uint?)template.Attribute("timescale") ?? 1;

		var segmentStarts = new List<TimeSpan>();
		var timeline = template.Element(ns + "SegmentTimeline");
		if (timeline is not null)
		{
			var startTicks = 0L;
			foreach (var s in timeline.Elements(ns + "S"))
			{
				startTicks = (long?)s.Attribute("t") ?? startTicks;
				var repeat = (int?)s.Attribute("r") ?? 0;
				for (var i = 0; i <= repeat; i++)
				{
					segmentStarts.Add(TimeSpan.FromSeconds(startTicks / (double)timescale));
					startTicks += (long?)s.Attribute("d") ?? 0;
				}
			}
		}
		else
		{
			var segDuration = (uint?)template.Attribute("duration")
				?? throw new InvalidOperationException($"{kind} SegmentTemplate has neither SegmentTimeline nor duration");
			var totalTicks = periodDuration.TotalSeconds * timescale;
			var segmentCount = (int)Math.Ceiling(totalTicks / segDuration);
			var firstStartTicks = (long?)template.Attribute("presentationTimeOffset") ?? 0;
			segmentStarts.AddRange(Enumerable.Range(0, segmentCount).Select(i => TimeSpan.FromSeconds((firstStartTicks + (long)i * segDuration) / (double)timescale)));
		}

		if (segmentStarts.Count is 0)
		{
			throw new InvalidOperationException($"The number of {kind} segments could not be determined: the MPD states no presentation duration.");
		}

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
			SegmentStarts = segmentStarts,
			Label = GetLabel(adaptationSet, ns, trackIndex),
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
