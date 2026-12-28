using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// One Representation of a video, audio or caption AdaptationSet, with the URL and the time of each of its segments. Each track has its own
/// segments: those of the audio often start at other times than those of the video.
/// </summary>
sealed record DashTrack
{
	public required Uri InitUrl { get; init; }

	public required DashUrlTemplate SegmentUrlTemplate { get; init; }

	/// <summary>The <c>$Number$</c> of the first segment.</summary>
	public required int StartNumber { get; init; }

	/// <summary>The <c>$Time$</c> of each segment, in the units of the manifest's timescale.</summary>
	public required List<long> SegmentTimes { get; init; }

	/// <summary>When each segment starts, in ascending order.</summary>
	public required List<TimeSpan> SegmentStarts { get; init; }

	/// <summary>When the last segment ends.</summary>
	public required TimeSpan SegmentsEnd { get; init; }

	/// <summary>The bits per second that the manifest states, or 0.</summary>
	public int Bandwidth { get; init; }

	/// <summary>The size of a video track that the manifest states, or 0.</summary>
	public int Width { get; init; }

	public int Height { get; init; }

	/// <summary>The name of the track in the transport controls' menu.</summary>
	public required string Label { get; init; }

	public int SegmentCount => SegmentStarts.Count;

	public Uri GetSegmentUrl(int index) => SegmentUrlTemplate.GetUrl((long)StartNumber + index, SegmentTimes[index]);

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
	const string trickModeSchemeUri = "http://dashif.org/guidelines/trickmode";

	/// <summary>The qualities of the video, from the lowest bandwidth to the highest. The first one opens.</summary>
	public required IReadOnlyList<DashTrack> VideoTracks { get; init; }

	/// <summary>The audio tracks, of which the first plays unless the user selects another one. Empty for a manifest without audio (the video then plays without sound).</summary>
	public IReadOnlyList<DashTrack> AudioTracks { get; init; } = [];

	/// <summary>The caption and subtitle tracks that <see cref="CaptionTrackReader"/> can read: unencrypted WebVTT in fragmented MP4.</summary>
	public IReadOnlyList<DashTrack> CaptionTracks { get; init; } = [];

	/// <summary>The presentation duration, <see cref="TimeSpan.Zero"/> when the manifest has none.</summary>
	public TimeSpan Duration { get; init; }

	/// <exception cref="NotSupportedException">The player cannot play the media; the message says why.</exception>
	/// <exception cref="InvalidOperationException">The manifest is not valid.</exception>
	public static async Task<DashManifest> LoadAsync(Uri mpdUri, HttpClient http, CancellationToken token)
	{
		var xml = await http.GetStringAsync(mpdUri, token).ConfigureAwait(false);
		var root = ParseMpd(xml);
		var ns = root.Name.Namespace;

		if ((string?)root.Attribute("type") is "dynamic")
		{
			throw new NotSupportedException("Live DASH streams are not supported.");
		}

		var period = root.Elements(ns + "Period").Take(2).ToList() switch
		{
			[] => throw new InvalidOperationException("MPD has no Period element"),
			[var onlyPeriod] => onlyPeriod,
			_ => throw new NotSupportedException("DASH media with more than one Period is not supported."),
		};

		var periodDuration = ParseIsoDuration(
			root.Attribute("mediaPresentationDuration")?.Value
			?? period.Attribute("duration")?.Value
			?? "PT0S");

		var adaptationSets = period.Elements(ns + "AdaptationSet").ToList();

		var periodBase = ResolveBaseUrl(ResolveBaseUrl(mpdUri, root, ns), period, ns);

		return new DashManifest
		{
			VideoTracks = BuildVideoTracks(GetVideoRepresentations(adaptationSets, ns), ns, periodBase, periodDuration),
			AudioTracks = [.. GetAudioSets(adaptationSets, ns)
				.Select((a, index) => BuildTrack("audio", a.Set, a.Representation, ns, periodBase, periodDuration, index))],
			CaptionTracks = [.. GetFirstRepresentations(adaptationSets, ns)
				.Where(a => HasCodec(a.Set, a.Representation, "wvtt") && !IsEncrypted(a.Set, a.Representation, ns) && HasAddressableSegments(a.Set, a.Representation, ns))
				.Select((a, index) => BuildTrack("caption", a.Set, a.Representation, ns, periodBase, periodDuration, index))],
			Duration = periodDuration,
		};
	}

	static XElement ParseMpd(string xml)
	{
		XElement? root = null;
		try
		{
			root = XDocument.Parse(xml).Root;
		}
		catch (XmlException)
		{
			// An HLS playlist, for example, is not XML
		}

		return root?.Name.LocalName is "MPD"
			? root
			: throw new NotSupportedException("It is not a DASH manifest. HLS and Smooth Streaming are not supported.");
	}

	// The representations the native player can decode. A manifest often offers the same video in several codecs, in any order.
	static List<(XElement Set, XElement Representation)> GetVideoRepresentations(IEnumerable<XElement> adaptationSets, XNamespace ns)
	{
		// A trick mode set has only the pictures for fast forward, at the lowest bandwidth
		var videoRepresentations = adaptationSets
			.Where(a => IsContentType(a, ns, "video") && !a.Elements(ns + "EssentialProperty").Any(p => (string?)p.Attribute("schemeIdUri") is trickModeSchemeUri))
			.SelectMany(a => a.Elements(ns + "Representation"), (set, representation) => (Set: set, Representation: representation))
			.ToList();
		if (videoRepresentations.Count is 0)
		{
			throw new InvalidOperationException("MPD has no video Representation");
		}

		var h264Representations = videoRepresentations.Where(v => GetCodecs(v.Set, v.Representation) is null || HasCodec(v.Set, v.Representation, "avc1") || HasCodec(v.Set, v.Representation, "avc3")).ToList();
		if (h264Representations.Count is 0)
		{
			throw new NotSupportedException($"The video is encoded as {JoinCodecs(videoRepresentations)}. Only H.264 is supported.");
		}

		var cencRepresentations = h264Representations.Where(v => !IsEncryptedWithCbcs(v.Set, v.Representation, ns)).ToList();
		return cencRepresentations.Count > 0
			? cencRepresentations
			: throw new NotSupportedException("The video is encrypted with cbcs. Only cenc encryption is supported.");
	}

	// The player switches between the representations of one AdaptationSet, which show the same content, when their segments start at the same times
	static List<DashTrack> BuildVideoTracks(List<(XElement Set, XElement Representation)> representations, XNamespace ns, Uri periodBase, TimeSpan periodDuration)
	{
		var ascending = representations.OrderBy(v => (int?)v.Representation.Attribute("bandwidth") ?? int.MaxValue).ToList();
		var (firstSet, firstRepresentation) = ascending[0];
		var first = BuildTrack("video", firstSet, firstRepresentation, ns, periodBase, periodDuration);

		var others = ascending.Skip(1)
			.Where(v => v.Set == firstSet && HasAddressableSegments(v.Set, v.Representation, ns))
			.Select(v => BuildTrack("video", v.Set, v.Representation, ns, periodBase, periodDuration))
			.Where(t => t.Bandwidth > first.Bandwidth && t.SegmentStarts.SequenceEqual(first.SegmentStarts));
		return [first, .. others];
	}

	static bool IsEncryptedWithCbcs(XElement adaptationSet, XElement representation, XNamespace ns) =>
		adaptationSet.Elements(ns + "ContentProtection").Concat(representation.Elements(ns + "ContentProtection"))
			.Any(p => string.Equals((string?)p.Attribute("value"), "cbcs", StringComparison.OrdinalIgnoreCase));

	static IEnumerable<(XElement Set, XElement Representation)> GetFirstRepresentations(IEnumerable<XElement> adaptationSets, XNamespace ns) =>
		from set in adaptationSets
		let representation = set.Element(ns + "Representation")
		where representation is not null
		select (set, representation);

	// Media without sound is valid, but media whose sound cannot play fails: playing it silently would look like a bug of the app
	static List<(XElement Set, XElement Representation)> GetAudioSets(IEnumerable<XElement> adaptationSets, XNamespace ns)
	{
		var audioSets = GetFirstRepresentations(adaptationSets.Where(a => IsContentType(a, ns, "audio")), ns).ToList();
		if (audioSets.Count is 0)
		{
			return audioSets;
		}

		var aacSets = audioSets.Where(a => GetCodecs(a.Set, a.Representation) is null || HasCodec(a.Set, a.Representation, "mp4a")).ToList();
		if (aacSets.Count is 0)
		{
			throw new NotSupportedException($"The audio is encoded as {JoinCodecs(audioSets)}. Only AAC is supported.");
		}

		var cencSets = aacSets.Where(a => !IsEncryptedWithCbcs(a.Set, a.Representation, ns)).ToList();
		if (cencSets.Count is 0)
		{
			throw new NotSupportedException("The audio is encrypted with cbcs. Only cenc encryption is supported.");
		}

		// When none has segments that it can address, building the first track throws the exception that says so
		var playableSets = cencSets.Where(a => HasAddressableSegments(a.Set, a.Representation, ns)).ToList();
		return playableSets.Count > 0 ? playableSets : [.. cencSets.Take(1)];
	}

	static string JoinCodecs(IEnumerable<(XElement Set, XElement Representation)> representations) =>
		string.Join(", ", representations.Select(r => GetCodecs(r.Set, r.Representation)).Distinct());

	static string? GetCodecs(XElement adaptationSet, XElement representation) =>
		(string?)representation.Attribute("codecs") ?? (string?)adaptationSet.Attribute("codecs");

	static bool HasCodec(XElement adaptationSet, XElement representation, string codec) =>
		GetCodecs(adaptationSet, representation)?.StartsWith(codec, StringComparison.OrdinalIgnoreCase) is true;

	static bool IsEncrypted(XElement adaptationSet, XElement representation, XNamespace ns) =>
		adaptationSet.Element(ns + "ContentProtection") is not null || representation.Element(ns + "ContentProtection") is not null;

	static XElement? GetSegmentTemplate(XElement adaptationSet, XElement representation, XNamespace ns) =>
		representation.Element(ns + "SegmentTemplate") ?? adaptationSet.Element(ns + "SegmentTemplate");

	// Whether BuildTrack can address the segments: a track that is only offered in a menu is left out instead of failing the media
	static bool HasAddressableSegments(XElement adaptationSet, XElement representation, XNamespace ns) =>
		GetSegmentTemplate(adaptationSet, representation, ns) is XElement template
		&& template.Attribute("initialization") is not null
		&& (string?)template.Attribute("media") is string media
		&& DashUrlTemplate.CanAddressSegments(media)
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
			?? throw new NotSupportedException($"The {kind} segments are not addressed by a SegmentTemplate. Only a SegmentTemplate is supported.");

		var initialization = (string?)template.Attribute("initialization")
			?? throw new InvalidOperationException($"{kind} SegmentTemplate has no initialization attribute");
		var media = (string?)template.Attribute("media")
			?? throw new InvalidOperationException($"{kind} SegmentTemplate has no media attribute");
		if (!DashUrlTemplate.CanAddressSegments(media))
		{
			throw new NotSupportedException($"The {kind} segments are addressed by '{media}'. Only a SegmentTemplate with $Number$ or $Time$ is supported.");
		}

		var timescale = (uint?)template.Attribute("timescale") ?? 1;
		var (segmentTimes, endTime) = GetSegmentTimes(kind, template, ns, periodDuration, timescale);
		if (segmentTimes.Count is 0)
		{
			throw new InvalidOperationException($"The number of {kind} segments could not be determined: the MPD states no presentation duration.");
		}

		var trackBase = ResolveBaseUrl(ResolveBaseUrl(periodBase, adaptationSet, ns), representation, ns);
		var bandwidth = (int?)representation.Attribute("bandwidth") ?? 0;
		return new DashTrack
		{
			InitUrl = NewUrlTemplate(initialization).GetUrl(),
			SegmentUrlTemplate = NewUrlTemplate(media),
			StartNumber = (int?)template.Attribute("startNumber") ?? 1,
			SegmentTimes = segmentTimes,
			SegmentStarts = segmentTimes.ConvertAll(ToTimeSpan),
			SegmentsEnd = ToTimeSpan(endTime),
			Bandwidth = bandwidth,
			Width = GetSize("width"),
			Height = GetSize("height"),
			Label = GetLabel(adaptationSet, ns, trackIndex),
		};

		DashUrlTemplate NewUrlTemplate(string urlTemplate) => new(trackBase, urlTemplate, (string?)representation.Attribute("id") ?? string.Empty, bandwidth);

		TimeSpan ToTimeSpan(long time) => TimeSpan.FromSeconds(time / (double)timescale);

		int GetSize(string attribute) => (int?)representation.Attribute(attribute) ?? (int?)adaptationSet.Attribute(attribute) ?? 0;
	}

	// The start of each segment and the end of the last one, in units of the timescale
	static (List<long> Times, long End) GetSegmentTimes(string kind, XElement template, XNamespace ns, TimeSpan periodDuration, uint timescale)
	{
		var periodStart = (long?)template.Attribute("presentationTimeOffset") ?? 0;
		var periodEnd = periodStart + (long)Math.Round(periodDuration.TotalSeconds * timescale);

		if (template.Element(ns + "SegmentTimeline") is not XElement timeline)
		{
			var segmentDuration = (long?)template.Attribute("duration") ?? 0;
			if (segmentDuration <= 0)
			{
				throw new InvalidOperationException($"{kind} SegmentTemplate has neither SegmentTimeline nor duration");
			}

			return ([.. GetRepeatedTimes(periodStart, segmentDuration, CountUntil(periodEnd, periodStart, segmentDuration))], periodEnd);
		}

		List<long> timelineTimes = [];
		var time = 0L;
		var runs = timeline.Elements(ns + "S").ToList();
		for (var i = 0; i < runs.Count; i++)
		{
			time = (long?)runs[i].Attribute("t") ?? time;
			var duration = (long?)runs[i].Attribute("d") ?? 0;
			if (duration <= 0)
			{
				throw new InvalidOperationException($"The {kind} SegmentTimeline has a segment without a duration");
			}

			// A negative repeat count lasts until the next run, or until the end of the period
			var repeatCount = (int?)runs[i].Attribute("r") ?? 0;
			var count = repeatCount >= 0
				? repeatCount + 1L
				: CountUntil((long?)runs.ElementAtOrDefault(i + 1)?.Attribute("t") ?? periodEnd, time, duration);
			timelineTimes.AddRange(GetRepeatedTimes(time, duration, count));
			time += count * duration;
		}

		return (timelineTimes, time);

		static long CountUntil(long end, long start, long duration) => Math.Max(0, (end - start + duration - 1) / duration);

		static IEnumerable<long> GetRepeatedTimes(long start, long duration, long count)
		{
			for (var i = 0L; i < count; i++)
			{
				yield return start + (i * duration);
			}
		}
	}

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
