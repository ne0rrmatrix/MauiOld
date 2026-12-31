using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <summary>
/// A broadcast on this PC: parts of public streams, offered as if they were made at this moment, one segment of 4 s after the other. After the last
/// part, the first one comes again. It starts with the first request, as if it had been on air for <see cref="SecondsOnAirAtStart"/>.
/// </summary>
sealed partial class BroadcastTestVector : TestVector
{
	public const int SegmentSeconds = 4;

	const string timeName = "time";

	// The server of the broadcast has another time than this PC, on which the player must not rely
	static readonly TimeSpan clockDifference = TimeSpan.FromMinutes(-10);

	// All of Axinom's stream but its end, whose last segment is short
	static readonly PeriodCut wholeStream = new(PeriodSource.Protected, 0, 720);

	readonly Lock startLock = new();
	readonly IReadOnlyList<PeriodCut> parts;
	readonly int secondsOfAllParts;

	DateTimeOffset? start;
	int? endSeconds;

	/// <param name="parts">What it broadcasts, or nothing for Axinom's stream. Every part starts and ends with a segment.</param>
	public BroadcastTestVector(params IReadOnlyList<PeriodCut> parts)
	{
		this.parts = parts.Count > 0 ? parts : [wholeStream];
		if (this.parts.Any(p => p.From % SegmentSeconds is not 0 || p.Duration % SegmentSeconds is not 0))
		{
			throw new ArgumentException("A part of the broadcast does not start and end with a segment.", nameof(parts));
		}

		secondsOfAllParts = this.parts.Sum(p => p.Duration);
	}

	/// <summary>Creates the stream whose license server has the keys of the broadcast, for every license request: a license can end some time after it.</summary>
	public Func<TestVector> CreateLicensedVector { get; init; } = static () => new AxinomTestVector();

	public int SecondsOnAirAtStart { get; init; } = 120;

	/// <summary>How long the server keeps a segment.</summary>
	public int WindowSeconds { get; init; } = 60;

	/// <summary>How far behind the broadcast the manifest asks the player to be, or <see langword="null"/> when it leaves that to the player.</summary>
	public int? DelaySeconds { get; init; }

	/// <summary>Whether the manifest lists the segments. Otherwise the player calculates from the clock which ones there are.</summary>
	public bool HasTimeline { get; init; }

	/// <summary>How much later than the manifest says the server has each segment.</summary>
	public int LateSeconds { get; set; }

	/// <summary>The HTTP status of a segment that the server does not have yet.</summary>
	public int StatusOfLateSegment { get; init; } = 404;

	/// <summary>How many requests for a segment of a better quality than the lowest are answered as if the segment were late.</summary>
	public int LateBetterSegmentCount { get; set; }

	/// <summary>How much earlier than the manifest says the server deletes each segment.</summary>
	public int DeletedEarlySeconds { get; set; }

	/// <summary>Whether every request for the manifest fails.</summary>
	public bool IsManifestDown { get; set; }

	/// <summary>How many times the manifest was requested.</summary>
	public int ManifestRequestCount { get; private set; }

	/// <summary>How long the broadcast has been on air.</summary>
	public double SecondsOnAir
	{
		get
		{
			// First, because the first request starts the broadcast
			var startTime = StartTime;
			return (DateTimeOffset.UtcNow - startTime).TotalSeconds;
		}
	}

	public override string Name => "Axinom broadcast";

	public override Uri ManifestUrl => CreateLicensedVector().ManifestUrl;

	public override IEnumerable<Uri> UpstreamManifestUrls => parts.Select(p => p.Source.ManifestUrl).Distinct();

	public override bool NeedsHardwareDrm => CreateLicensedVector().NeedsHardwareDrm;

	public override Uri LicenseServerUrl => CreateLicensedVector().LicenseServerUrl;

	public override IReadOnlyDictionary<string, string> LicenseRequestHeaders => CreateLicensedVector().LicenseRequestHeaders;

	public override byte[] ManifestOverride
	{
		get
		{
			ManifestRequestCount++;
			return Encoding.UTF8.GetBytes(CreateManifest());
		}
	}

	DateTimeOffset StartTime
	{
		get
		{
			lock (startLock)
			{
				return start ??= DateTimeOffset.UtcNow.AddSeconds(-SecondsOnAirAtStart);
			}
		}
	}

	/// <summary>Ends the broadcast with the last segment that is complete.</summary>
	/// <returns>How long it was on air, in seconds.</returns>
	public int End()
	{
		endSeconds ??= (int)SecondsOnAir / SegmentSeconds * SegmentSeconds;
		return endSeconds.Value;
	}

	public override IReadOnlyList<Uri> GetUpstreamUrls(string name)
	{
		var (partIndex, file) = SplitName(name);
		return [new(GetPart(partIndex).Source.ManifestUrl, file)];
	}

	// Without it, a long broadcast would keep each repetition in memory
	public override string GetCacheKey(string name) =>
		SegmentNameRegex().IsMatch(name) || name.Contains('/', StringComparison.Ordinal)
			? $"{SplitName(name).PartIndex % parts.Count}/{SplitName(name).File}"
			: name;

	public override byte[]? FindContent(string name) => name is timeName
		? Encoding.UTF8.GetBytes(FormatTime(DateTimeOffset.UtcNow + clockDifference))
		: null;

	public override int? FindErrorStatus(string name)
	{
		const int notFound = 404, serverError = 500;
		if (name.EndsWith(".mpd", StringComparison.Ordinal))
		{
			return IsManifestDown ? serverError : null;
		}

		if (FindSegment(name) is not (string track, int number))
		{
			return null;
		}

		if (LateBetterSegmentCount > 0 && track.StartsWith("video", StringComparison.Ordinal) && !track.EndsWith(parts[0].Source.Qualities[0].Name, StringComparison.Ordinal))
		{
			LateBetterSegmentCount--;
			return StatusOfLateSegment;
		}

		var segmentEnd = (number + 1) * SegmentSeconds;
		if (segmentEnd > endSeconds)
		{
			return notFound;
		}

		if (segmentEnd + LateSeconds > SecondsOnAir)
		{
			return StatusOfLateSegment;
		}

		// A manifest can be a moment old when the player requests the first segment in it
		return segmentEnd + WindowSeconds + SegmentSeconds - DeletedEarlySeconds < (endSeconds ?? SecondsOnAir) ? notFound : null;
	}

	// Numbered from 0 since the start of the broadcast
	public override (string Track, int Number)? FindSegment(string name)
	{
		if (SegmentNameRegex().Match(name) is not { Success: true } match)
		{
			return null;
		}

		var partIndex = int.Parse(match.Groups["part"].Value, CultureInfo.InvariantCulture);
		var numberInSource = int.Parse(match.Groups["number"].Value, CultureInfo.InvariantCulture);
		return (GetTrack(GetPart(partIndex).Source, match.Groups["name"].Value), ((GetStart(partIndex) - GetPart(partIndex).From) / SegmentSeconds) + numberInSource - 1);
	}

	static string GetTrack(PeriodSource source, string name) =>
		name == source.AudioName || source.OtherAudioNames.Contains(name) ? $"audio {name}" : name == source.CaptionName ? $"captions {name}" : $"video {name}";

	static (int PartIndex, string File) SplitName(string name)
	{
		var separator = name.IndexOf('/', StringComparison.Ordinal);
		return (int.Parse(name.AsSpan(0, separator), CultureInfo.InvariantCulture), name[(separator + 1)..]);
	}

	static string FormatTime(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

	PeriodCut GetPart(int index) => parts[index % parts.Count];

	int GetStart(int partIndex) => (partIndex / parts.Count * secondsOfAllParts) + parts.Take(partIndex % parts.Count).Sum(p => p.Duration);

	string CreateManifest()
	{
		var availableSeconds = endSeconds ?? (int)SecondsOnAir;
		var windowStart = Math.Max(0, availableSeconds - WindowSeconds);
		var periods = new StringBuilder();
		for (var i = 0; GetStart(i) < availableSeconds; i++)
		{
			if (GetStart(i + 1) > windowStart)
			{
				periods.Append(CreatePeriod(i, windowStart, availableSeconds));
			}
		}

		var attributes = endSeconds is int seconds
			? $"""type="static" mediaPresentationDuration="PT{seconds}S" """
			: $"""type="dynamic" minimumUpdatePeriod="PT{SegmentSeconds}S" timeShiftBufferDepth="PT{WindowSeconds}S" {(DelaySeconds is int delay ? $"suggestedPresentationDelay=\"PT{delay}S\"" : string.Empty)} """;
		return $"""
			<MPD xmlns="urn:mpeg:dash:schema:mpd:2011" xmlns:cenc="urn:mpeg:cenc:2013" {attributes} availabilityStartTime="{FormatTime(StartTime + clockDifference)}" publishTime="{FormatTime(DateTimeOffset.UtcNow + clockDifference)}" minBufferTime="PT2S">
			  {periods}
			  <UTCTiming schemeIdUri="urn:mpeg:dash:utc:http-iso:2014" value="{timeName}" />
			</MPD>
			""";
	}

	string CreatePeriod(int index, int windowStart, int availableSeconds)
	{
		var part = GetPart(index);
		var start = GetStart(index);
		var firstInSource = part.From / SegmentSeconds;
		var skippedCount = HasTimeline ? Math.Max(0, windowStart - start) / SegmentSeconds : 0;
		var availableCount = Math.Min(part.Duration, availableSeconds - start) / SegmentSeconds;
		var segments = (firstInSource + skippedCount, availableCount - skippedCount);
		return $"""
			<Period id="{index}" start="PT{start}S">
			  <BaseURL>{index}/</BaseURL>
			  {MultiPeriodTestVector.CreateAdaptationSets(part, segments, segments, HasTimeline)}
			</Period>
			""";
	}

	[GeneratedRegex(@"^(?<part>[0-9]+)/(?<name>.+)[_/](?<number>[0-9]+)\.m4s$")]
	private static partial Regex SegmentNameRegex();
}
