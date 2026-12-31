using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>Parses the <c>SegmentTemplate</c> of a DASH MPD's video, audio and caption tracks into the fields the native PlayReady
/// player's open request and <see cref="CaptionTrackReader"/> need. Unlike the previous WebView2/dash.js path — where dash.js parsed the manifest
/// itself in JS — the native player has no manifest parser of its own, so this is done here in managed code.</summary>
sealed class DashManifest
{
	const string encryptionSchemeUri = "urn:mpeg:dash:mp4protection:2011";
	const string trickModeSchemeUri = "http://dashif.org/guidelines/trickmode";
	const string setSwitchingSchemeUri = "urn:mpeg:dash:adaptation-set-switching:2016";
	const string roleSchemeUri = "urn:mpeg:dash:role:2011";
	const string emptyRemotePeriodUri = "urn:mpeg:dash:resolve-to-zero:2013";

	// More than eleven days of segments of one second. A manifest that asks for billions would use up the memory.
	const int maximumSegmentCount = 1_000_000;

	// In the order of preference: every PlayReady license server can issue a license for cenc, but only newer ones for cbcs
	static readonly string[] supportedEncryptionSchemes = ["cenc", "cbcs"];

	// In the order of preference: every PC with Media Foundation decodes H.264, but not every one HEVC
	static readonly VideoCodec[] supportedVideoCodecs = [new("H.264", ["avc1", "avc3"]), new("HEVC", ["hvc1", "hev1"])];

	static readonly XName remoteElementAttribute = XName.Get("href", "http://www.w3.org/1999/xlink");

	sealed record VideoCodec(string Name, string[] SampleEntries);

	// The duration is Zero when the manifest does not state it, which only the last Period may do
	sealed record Period(XElement Element, Uri BaseUrl, TimeSpan Start, TimeSpan Duration, bool IsLast);

	/// <summary>The address that the manifest came from, after any redirect.</summary>
	public required Uri Url { get; init; }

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
		using var response = await http.GetAsync(mpdUri, token).ConfigureAwait(false);
		response.EnsureSuccessStatusCode();

		// The segments are beside the manifest that a redirect led to, not beside the address that the app has
		var url = response.RequestMessage?.RequestUri ?? mpdUri;

		// A stream, not a string: XML states its own encoding, and HttpClient refuses the charset 'utf8' that some servers name
		var root = ParseMpd(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false));
		var ns = root.Name.Namespace;

		if ((string?)root.Attribute("type") is "dynamic")
		{
			throw new NotSupportedException("Live DASH streams are not supported.");
		}

		var periods = GetPeriods(root, ResolveBaseUrl(url, root, ns), ns);
		var setsByPeriod = periods.ConvertAll(p => p.Element.Elements(ns + "AdaptationSet").ToList());
		var videoByPeriod = SelectPlayableVideo(setsByPeriod.ConvertAll(sets => GetVideoRepresentations(sets, ns)), ns);
		var adaptationSets = periods.Select((p, i) => (Period: p, Sets: setsByPeriod[i], Video: videoByPeriod[i])).ToList();

		// The tracks are those of the longest Period: the others are often advertisements
		var mainIndex = periods.IndexOf(periods.MaxBy(p => p.Duration) ?? periods[0]);

		return new DashManifest
		{
			Url = url,
			VideoTracks = JoinVideoTracks(adaptationSets.ConvertAll(p => BuildVideoTracks(p.Video, ns, p.Period)), mainIndex),
			AudioTracks = JoinAudioTracks(adaptationSets.ConvertAll(p => BuildAudioTracks(GetAudioSets(p.Sets, p.Video[0], ns), ns, p.Period)), mainIndex),
			CaptionTracks = JoinCaptionTracks(adaptationSets.ConvertAll(p => BuildPlayableTracks("caption", GetFirstRepresentations(p.Sets, ns)
				.Where(a => HasCodec(a.Set, a.Representation, "wvtt") && !IsEncrypted(a.Set, a.Representation, ns) && HasAddressableSegments(a.Set, a.Representation, ns)), ns, p.Period))),
			Duration = periods[^1].Duration > TimeSpan.Zero ? periods[^1].Start + periods[^1].Duration : TimeSpan.Zero,
		};
	}

	static List<Period> GetPeriods(XElement root, Uri baseUrl, XNamespace ns)
	{
		// A remote Period without content is what a server without an advertisement to insert leaves behind
		var elements = root.Elements(ns + "Period")
			.Where(p => (string?)p.Attribute(remoteElementAttribute) is not emptyRemotePeriodUri && GetDuration(p) != TimeSpan.Zero)
			.ToList();
		if (elements.Count is 0)
		{
			throw new InvalidOperationException("MPD has no Period element");
		}

		if (elements.Any(p => p.Attribute(remoteElementAttribute) is not null))
		{
			throw new NotSupportedException("DASH media with a remote Period (xlink:href) is not supported.");
		}

		var starts = new List<TimeSpan>();
		for (var i = 0; i < elements.Count; i++)
		{
			starts.Add(ParseIsoDuration((string?)elements[i].Attribute("start"))
				?? (i is 0 ? TimeSpan.Zero : starts[i - 1] + GetDuration(elements[i - 1]))
				?? throw new InvalidOperationException("MPD has a Period without a start after one without a duration"));
		}

		var mediaEnd = ParseIsoDuration((string?)root.Attribute("mediaPresentationDuration"))
			?? starts[^1] + GetDuration(elements[^1])
			?? starts[^1];
		var periods = new List<Period>();
		for (var i = 0; i < elements.Count; i++)
		{
			var isLast = i == elements.Count - 1;
			var duration = (isLast ? mediaEnd : starts[i + 1]) - starts[i];
			if (duration < TimeSpan.Zero || (duration == TimeSpan.Zero && !isLast))
			{
				throw new InvalidOperationException("MPD has Periods that do not start one after the other");
			}

			periods.Add(new(elements[i], ResolveBaseUrl(baseUrl, elements[i], ns), starts[i], duration, isLast));
		}

		return periods;

		static TimeSpan? GetDuration(XElement period) => ParseIsoDuration((string?)period.Attribute("duration"));
	}

	// Each quality of the main Period goes on in the other Periods in the same size, or else in the best quality that needs no more bandwidth
	static List<DashTrack> JoinVideoTracks(List<List<DashTrackPeriod>> qualitiesByPeriod, int mainIndex)
	{
		return qualitiesByPeriod[mainIndex].ConvertAll(quality =>
			new DashTrack(quality, [.. qualitiesByPeriod.Select((qualities, i) => i == mainIndex ? quality : FindQuality(qualities, quality))]));

		static DashTrackPeriod FindQuality(List<DashTrackPeriod> qualities, DashTrackPeriod wanted) =>
			qualities.Where(q => q.Height > 0 && q.Height == wanted.Height).MinBy(q => Math.Abs((long)q.Bandwidth - wanted.Bandwidth))
			?? qualities.LastOrDefault(q => q.Bandwidth <= wanted.Bandwidth)
			?? qualities[0];
	}

	static List<DashTrack> JoinAudioTracks(List<List<DashTrackPeriod>> tracksByPeriod, int mainIndex)
	{
		if (tracksByPeriod.Any(t => t.Count is 0) && tracksByPeriod.Any(t => t.Count > 0))
		{
			throw new NotSupportedException("DASH media that has audio in only some of its Periods is not supported.");
		}

		var mainTracks = tracksByPeriod[mainIndex];
		return [.. mainTracks.Select((track, trackIndex) =>
			new DashTrack(track, [.. tracksByPeriod.Select((tracks, i) => i == mainIndex ? track : FindTrack(tracks, track, CountEarlierSameLabels(mainTracks, trackIndex)))]))];

		// Without labels, the main audio and an audio description of the same language have the same one: only their order tells them apart
		static DashTrackPeriod FindTrack(List<DashTrackPeriod> tracks, DashTrackPeriod wanted, int sameLabelCount) =>
			tracks.Where(t => t.Label == wanted.Label).ElementAtOrDefault(sameLabelCount)
			?? tracks.Find(t => t.Label == wanted.Label)
			?? tracks.Find(t => t.Language is not null && string.Equals(t.Language, wanted.Language, StringComparison.OrdinalIgnoreCase))
			?? tracks[0];
	}

	// An advertisement often has no captions: a caption track then has nothing to show there
	static List<DashTrack> JoinCaptionTracks(List<List<DashTrackPeriod>> tracksByPeriod) =>
		[.. tracksByPeriod
			.SelectMany(tracks => tracks.Select((track, i) => (Track: track, SameLabelCount: CountEarlierSameLabels(tracks, i))))
			.GroupBy(t => (t.Track.Label, t.SameLabelCount), t => t.Track)
			.Select(sameTrack => new DashTrack(sameTrack.First(), [.. sameTrack]))];

	static int CountEarlierSameLabels(List<DashTrackPeriod> tracks, int index) => tracks.Take(index).Count(t => t.Label == tracks[index].Label);

	static XElement ParseMpd(Stream xml)
	{
		XElement? root = null;
		try
		{
			root = XDocument.Load(xml).Root;
		}
		catch (XmlException)
		{
			// An HLS playlist, for example, is not XML
		}

		return root?.Name.LocalName is "MPD"
			? root
			: throw new NotSupportedException("It is not a DASH manifest. HLS and Smooth Streaming are not supported.");
	}

	static List<(XElement Set, XElement Representation)> GetVideoRepresentations(IEnumerable<XElement> adaptationSets, XNamespace ns)
	{
		// A trick mode set has only the pictures for fast forward, at the lowest bandwidth
		var videoRepresentations = adaptationSets
			.Where(a => IsContentType(a, ns, "video") && !a.Elements(ns + "EssentialProperty").Any(p => (string?)p.Attribute("schemeIdUri") is trickModeSchemeUri))
			.SelectMany(a => a.Elements(ns + "Representation"), (set, representation) => (Set: set, Representation: representation))
			.ToList();
		return videoRepresentations.Count > 0
			? videoRepresentations
			: throw new InvalidOperationException("MPD has no video Representation");
	}

	// The representations of each Period that the native player can play. A manifest often offers the same video in several codecs, in any
	// order, and an advertisement in fewer of them than the movie. Windows does not change the decoder during playback.
	static List<List<(XElement Set, XElement Representation)>> SelectPlayableVideo(List<List<(XElement Set, XElement Representation)>> videoByPeriod, XNamespace ns)
	{
		var unsupportedVideo = videoByPeriod.Find(video => !supportedVideoCodecs.Any(codec => HasVideo(video, codec)));
		if (unsupportedVideo is not null)
		{
			throw new NotSupportedException($"The video is encoded as {JoinCodecs(unsupportedVideo)}. Only {JoinNames(supportedVideoCodecs.Select(c => c.Name))} are supported.");
		}

		var commonCodec = supportedVideoCodecs.FirstOrDefault(codec => videoByPeriod.TrueForAll(video => HasVideo(video, codec)))
			?? throw new NotSupportedException($"The Periods have no video codec in common: {string.Join(" and ", videoByPeriod.Select(JoinCodecs).Distinct())}.");
		return videoByPeriod.ConvertAll(video => SelectMainVideo(SelectPlayableEncryption(video.FindAll(v => IsEncodedAs(v, commonCodec)), ns), ns));

		static bool HasVideo(List<(XElement Set, XElement Representation)> video, VideoCodec codec) => video.Exists(v => IsEncodedAs(v, codec));

		// A representation that does not name its codec counts as H.264: the native player reads the codec from the media
		static bool IsEncodedAs((XElement Set, XElement Representation) video, VideoCodec codec) =>
			GetCodecs(video.Set, video.Representation) is null
				? codec == supportedVideoCodecs[0]
				: Array.Exists(codec.SampleEntries, entry => HasCodec(video.Set, video.Representation, entry));
	}

	static List<(XElement Set, XElement Representation)> SelectPlayableEncryption(List<(XElement Set, XElement Representation)> video, XNamespace ns)
	{
		foreach (var scheme in supportedEncryptionSchemes)
		{
			var representations = video.FindAll(v => (GetEncryptionScheme(v, ns) ?? supportedEncryptionSchemes[0]) == scheme);
			if (representations.Count > 0)
			{
				return representations;
			}
		}

		throw new NotSupportedException($"The video is encrypted with {GetEncryptionScheme(video[0], ns)}. Only {JoinNames(supportedEncryptionSchemes)} encryption are supported.");
	}

	// A Period can also have other pictures than the movie, such as a sign language interpreter or another camera, often at a lower bandwidth
	static List<(XElement Set, XElement Representation)> SelectMainVideo(List<(XElement Set, XElement Representation)> video, XNamespace ns)
	{
		var mainVideo = video.FindAll(v => IsMainContent(v.Set, ns));
		return mainVideo.Count > 0 ? mainVideo : video;
	}

	static bool IsMainContent(XElement adaptationSet, XNamespace ns)
	{
		var roles = adaptationSet.Elements(ns + "Role")
			.Where(r => (string?)r.Attribute("schemeIdUri") is roleSchemeUri)
			.Select(r => (string?)r.Attribute("value"))
			.ToList();
		return roles.Count is 0 || roles.Contains("main", StringComparer.Ordinal);
	}

	static string JoinNames(IEnumerable<string> names) => string.Join(" and ", names);

	// The player switches between representations that show the same content, when their segments start at the same times: those of one
	// AdaptationSet, and of the sets that the manifest names as switchable with it. Services put qualities with different keys in different sets.
	static List<DashTrackPeriod> BuildVideoTracks(List<(XElement Set, XElement Representation)> representations, XNamespace ns, Period period)
	{
		var ascending = representations.OrderBy(v => (int?)v.Representation.Attribute("bandwidth") ?? int.MaxValue).ToList();
		var (firstSet, firstRepresentation) = ascending[0];
		var first = BuildTrack("video", firstSet, firstRepresentation, ns, period);

		var others = ascending.Skip(1)
			.Where(v => (v.Set == firstSet || IsSwitchable(firstSet, v.Set) || IsSwitchable(v.Set, firstSet)) && HasAddressableSegments(v.Set, v.Representation, ns))
			.Select(v => BuildTrack("video", v.Set, v.Representation, ns, period))
			.Where(t => t.Bandwidth > first.Bandwidth && t.SegmentStarts.SequenceEqual(first.SegmentStarts));
		return [first, .. others];

		bool IsSwitchable(XElement from, XElement to) =>
			(string?)to.Attribute("id") is string id
			&& from.Elements(ns + "SupplementalProperty")
				.Where(p => (string?)p.Attribute("schemeIdUri") is setSwitchingSchemeUri)
				.Any(p => ((string?)p.Attribute("value") ?? string.Empty).Split(',', StringSplitOptions.TrimEntries).Contains(id, StringComparer.Ordinal));
	}

	// Media whose sound cannot play fails, with the reason of the first track
	static List<DashTrackPeriod> BuildAudioTracks(List<(XElement Set, XElement Representation)> audioSets, XNamespace ns, Period period)
	{
		var tracks = BuildPlayableTracks("audio", audioSets, ns, period);
		return tracks.Count > 0 || audioSets.Count is 0
			? tracks
			: [BuildTrack("audio", audioSets[0].Set, audioSets[0].Representation, ns, period)];
	}

	// A track that is only offered in a menu is left out when it cannot play, for example without segments in this Period, instead of failing the media
	static List<DashTrackPeriod> BuildPlayableTracks(string kind, IEnumerable<(XElement Set, XElement Representation)> sets, XNamespace ns, Period period)
	{
		List<DashTrackPeriod> tracks = [];
		foreach (var (set, representation) in sets)
		{
			try
			{
				tracks.Add(BuildTrack(kind, set, representation, ns, period, tracks.Count));
			}
			catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
			{
				System.Diagnostics.Trace.WriteLine($"[playready] a track of the {kind} is left out: {ex.Message}");
			}
		}

		return tracks;
	}

	// The scheme that the manifest names, or null when it names none, also for media that is not encrypted
	static string? GetEncryptionScheme((XElement Set, XElement Representation) track, XNamespace ns) =>
		track.Set.Elements(ns + "ContentProtection").Concat(track.Representation.Elements(ns + "ContentProtection"))
			.Where(p => string.Equals((string?)p.Attribute("schemeIdUri"), encryptionSchemeUri, StringComparison.OrdinalIgnoreCase))
			.Select(p => ((string?)p.Attribute("value"))?.ToLowerInvariant())
			.FirstOrDefault();

	static IEnumerable<(XElement Set, XElement Representation)> GetFirstRepresentations(IEnumerable<XElement> adaptationSets, XNamespace ns) =>
		from set in adaptationSets
		let representation = set.Element(ns + "Representation")
		where representation is not null
		select (set, representation);

	// Media without sound is valid, but media whose sound cannot play fails: playing it silently would look like a bug of the app
	static List<(XElement Set, XElement Representation)> GetAudioSets(IEnumerable<XElement> adaptationSets, (XElement Set, XElement Representation) video, XNamespace ns)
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

		// One license unlocks the video and the audio, and a license is for one scheme
		var videoScheme = GetEncryptionScheme(video, ns);
		var sameSchemeSets = aacSets.Where(a => videoScheme is null || GetEncryptionScheme(a, ns) is not string audioScheme || audioScheme == videoScheme).ToList();
		if (sameSchemeSets.Count is 0)
		{
			throw new NotSupportedException($"The audio is encrypted with {GetEncryptionScheme(aacSets[0], ns)}, and the video with {videoScheme}. Both must be encrypted with the same scheme.");
		}

		// When none has segments that it can address, building the first track throws the exception that says so
		var playableSets = sameSchemeSets.Where(a => HasAddressableSegments(a.Set, a.Representation, ns)).ToList();
		return playableSets.Count > 0 ? playableSets : [.. sameSchemeSets.Take(1)];
	}

	static string JoinCodecs(IEnumerable<(XElement Set, XElement Representation)> representations) =>
		string.Join(", ", representations.Select(r => GetCodecs(r.Set, r.Representation)).Distinct());

	static string? GetCodecs(XElement adaptationSet, XElement representation) =>
		(string?)representation.Attribute("codecs") ?? (string?)adaptationSet.Attribute("codecs");

	static bool HasCodec(XElement adaptationSet, XElement representation, string codec) =>
		GetCodecs(adaptationSet, representation)?.StartsWith(codec, StringComparison.OrdinalIgnoreCase) is true;

	static bool IsEncrypted(XElement adaptationSet, XElement representation, XNamespace ns) =>
		adaptationSet.Element(ns + "ContentProtection") is not null || representation.Element(ns + "ContentProtection") is not null;

	// The Period, the AdaptationSet and the Representation can each state a part of the template, and the innermost one wins
	static XElement? GetSegmentTemplate(XElement adaptationSet, XElement representation, XNamespace ns)
	{
		var templates = new[] { representation, adaptationSet, adaptationSet.Parent }
			.Select(element => element?.Element(ns + "SegmentTemplate"))
			.OfType<XElement>()
			.ToList();
		if (templates.Count < 2)
		{
			return templates.FirstOrDefault();
		}

		var merged = new XElement(templates[0]);
		foreach (var outer in templates.Skip(1))
		{
			// The segments are timed by a duration or by a timeline: the one that an inner template states replaces both
			var isTimed = merged.Attribute("duration") is not null || merged.Element(ns + "SegmentTimeline") is not null;
			if (!isTimed && outer.Element(ns + "SegmentTimeline") is XElement timeline)
			{
				merged.Add(timeline);
			}

			foreach (var attribute in outer.Attributes().Where(a => !a.IsNamespaceDeclaration && merged.Attribute(a.Name) is null).ToList())
			{
				merged.Add(attribute);
			}
		}

		return merged;
	}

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

	static DashTrackPeriod BuildTrack(string kind, XElement adaptationSet, XElement representation, XNamespace ns, Period period, int trackIndex = 0)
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
		var timeOffset = (long?)template.Attribute("presentationTimeOffset") ?? 0;
		var periodEnd = timeOffset + (long)Math.Round(period.Duration.TotalSeconds * timescale);
		var (segmentTimes, endTime) = GetSegmentTimes(kind, template, ns, timeOffset, periodEnd);

		// The manifest can list segments that are not in the Period, for example when an advertisement cuts the media in two
		var skippedCount = Math.Max(0, segmentTimes.FindLastIndex(time => time <= timeOffset));
		segmentTimes.RemoveRange(0, skippedCount);
		if (!period.IsLast)
		{
			segmentTimes.RemoveAll(time => time >= periodEnd);
			endTime = Math.Min(endTime, periodEnd);
		}

		if (segmentTimes.Count is 0)
		{
			throw new InvalidOperationException(period.Duration == TimeSpan.Zero
				? $"The number of {kind} segments could not be determined: the MPD states no presentation duration."
				: $"A Period of the MPD has no {kind} segments");
		}

		var trackBase = ResolveBaseUrl(ResolveBaseUrl(period.BaseUrl, adaptationSet, ns), representation, ns);
		var bandwidth = (int?)representation.Attribute("bandwidth") ?? 0;
		var startNumber = ((int?)template.Attribute("startNumber") ?? 1) + skippedCount;
		var segmentUrlTemplate = NewUrlTemplate(media);

		// The other segment URLs are only made when the media plays
		_ = GetValidUrl(segmentUrlTemplate, media, startNumber, segmentTimes[0]);

		return new DashTrackPeriod
		{
			InitUrl = GetValidUrl(NewUrlTemplate(initialization), initialization),
			SegmentUrlTemplate = segmentUrlTemplate,
			StartNumber = startNumber,
			SegmentTimes = segmentTimes,
			SegmentStarts = segmentTimes.ConvertAll(ToPresentationTime),
			SegmentsEnd = ToPresentationTime(endTime),
			IsLastSegmentEstimated = template.Element(ns + "SegmentTimeline") is null,
			Start = period.Start,
			TimeOffset = period.Start - TimeSpan.FromSeconds(timeOffset / (double)timescale),
			PlayReadyPssh = PlayReadyPsshReader.Read(adaptationSet, representation, ns),
			Bandwidth = bandwidth,
			Width = GetSize("width"),
			Height = GetSize("height"),
			Label = GetLabel(adaptationSet, ns, trackIndex),
			Language = (string?)adaptationSet.Attribute("lang"),
		};

		DashUrlTemplate NewUrlTemplate(string urlTemplate) => new(trackBase, urlTemplate, (string?)representation.Attribute("id") ?? string.Empty, bandwidth);

		Uri GetValidUrl(DashUrlTemplate urlTemplate, string attribute, long number = 0, long time = 0)
		{
			try
			{
				return urlTemplate.GetUrl(number, time);
			}
			catch (UriFormatException ex)
			{
				throw new InvalidOperationException($"The {kind} SegmentTemplate has '{attribute}', which does not give a valid URL: {ex.Message}", ex);
			}
		}

		// A segment that starts before its Period plays from the start of the Period
		TimeSpan ToPresentationTime(long time) => period.Start + TimeSpan.FromSeconds(Math.Max(0, time - timeOffset) / (double)timescale);

		int GetSize(string attribute) => (int?)representation.Attribute(attribute) ?? (int?)adaptationSet.Attribute(attribute) ?? 0;
	}

	// The start of each segment and the end of the last one, in units of the timescale
	static (List<long> Times, long End) GetSegmentTimes(string kind, XElement template, XNamespace ns, long periodStart, long periodEnd)
	{
		if (template.Element(ns + "SegmentTimeline") is not XElement timeline)
		{
			var segmentDuration = (long?)template.Attribute("duration") ?? 0;
			if (segmentDuration <= 0)
			{
				throw new InvalidOperationException($"{kind} SegmentTemplate has neither SegmentTimeline nor duration");
			}

			var segmentCount = CountUntil(periodEnd, periodStart, segmentDuration);
			ThrowIfTooMany(segmentCount);
			return ([.. GetRepeatedTimes(periodStart, segmentDuration, segmentCount)], periodEnd);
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
			ThrowIfTooMany(timelineTimes.Count + count);
			timelineTimes.AddRange(GetRepeatedTimes(time, duration, count));
			time += count * duration;
		}

		return (timelineTimes, time);

		void ThrowIfTooMany(long segmentCount)
		{
			if (segmentCount > maximumSegmentCount)
			{
				throw new InvalidOperationException($"The {kind} has more than {maximumSegmentCount} segments");
			}
		}

		static long CountUntil(long end, long start, long duration) => Math.Max(0, (end - start + duration - 1) / duration);

		static IEnumerable<long> GetRepeatedTimes(long start, long duration, long count)
		{
			for (var i = 0L; i < count; i++)
			{
				yield return start + (i * duration);
			}
		}
	}

	static TimeSpan? ParseIsoDuration(string? value)
	{
		if (value is null)
		{
			return null;
		}

		try
		{
			return XmlConvert.ToTimeSpan(value.Trim());
		}
		catch (Exception ex) when (ex is FormatException or OverflowException)
		{
			return null;
		}
	}
}
