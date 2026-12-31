namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// The part of a <see cref="DashTrack"/> in one Period of the manifest: one Representation, with the URL and the time of each of its segments.
/// </summary>
sealed record DashTrackPeriod
{
	public required Uri InitUrl { get; init; }

	public required DashUrlTemplate SegmentUrlTemplate { get; init; }

	/// <summary>The <c>$Number$</c> of the first segment.</summary>
	public required long StartNumber { get; init; }

	/// <summary>The <c>$Time$</c> of each segment, in the units of the manifest's timescale.</summary>
	public required List<long> SegmentTimes { get; init; }

	/// <summary>When each segment starts in the presentation, in ascending order.</summary>
	public required List<TimeSpan> SegmentStarts { get; init; }

	/// <summary>When the last segment ends in the presentation.</summary>
	public required TimeSpan SegmentsEnd { get; init; }

	/// <summary>
	/// Whether the number of segments was calculated from the duration of the media and of a segment. The packager rounds both, so the last segment
	/// can be missing.
	/// </summary>
	public bool IsLastSegmentEstimated { get; init; }

	/// <summary>When the Period starts in the presentation.</summary>
	public TimeSpan Start { get; init; }

	/// <summary>What to add to a time in the segments to get the time in the presentation.</summary>
	public TimeSpan TimeOffset { get; init; }

	/// <summary>The PlayReady header that the manifest has for the media, in a <c>pssh</c> box, or empty.</summary>
	public byte[] PlayReadyPssh { get; init; } = [];

	/// <summary>The bits per second that the manifest states, or 0.</summary>
	public int Bandwidth { get; init; }

	/// <summary>The size of a video that the manifest states, or 0.</summary>
	public int Width { get; init; }

	public int Height { get; init; }

	/// <summary>The language that the manifest states.</summary>
	public string? Language { get; init; }

	/// <summary>The name in the transport controls' menu.</summary>
	public required string Label { get; init; }

	public Uri GetSegmentUrl(int index) => SegmentUrlTemplate.GetUrl(StartNumber + index, SegmentTimes[index]);
}

/// <summary>
/// A video quality, an audio track or a caption track, from the start of the media to its end. Each track has its own segments: those of the
/// audio often start at other times than those of the video.
/// </summary>
/// <param name="mainPeriod">
/// The part that the track is named after. A broadcast can offer it no longer: it is then not one of <paramref name="periods"/>.
/// </param>
/// <param name="periods">The parts of the track, in the order in which they play. The captions of a broadcast can have none at the moment.</param>
sealed class DashTrack(DashTrackPeriod mainPeriod, IReadOnlyList<DashTrackPeriod> periods)
{
	public DashTrackPeriod MainPeriod { get; } = mainPeriod;

	public IReadOnlyList<DashTrackPeriod> Periods { get; } = periods;

	/// <summary>When each segment starts, in ascending order.</summary>
	public List<TimeSpan> SegmentStarts { get; } = [.. periods.SelectMany(p => p.SegmentStarts)];

	/// <summary>When the last segment ends.</summary>
	public TimeSpan SegmentsEnd => Periods.Count > 0 ? Periods[^1].SegmentsEnd : TimeSpan.Zero;

	public int Bandwidth => MainPeriod.Bandwidth;

	public int Width => MainPeriod.Width;

	public int Height => MainPeriod.Height;

	/// <summary>The name of the track in the transport controls' menu.</summary>
	public string Label => MainPeriod.Label;

	public int SegmentCount => SegmentStarts.Count;

	/// <summary>The Period that has segment <paramref name="index"/> of the track, and the index of the segment in that Period.</summary>
	public (DashTrackPeriod Period, int IndexInPeriod) FindSegment(int index)
	{
		foreach (var period in Periods)
		{
			if (index < period.SegmentStarts.Count)
			{
				return (period, index);
			}

			index -= period.SegmentStarts.Count;
		}

		throw new ArgumentOutOfRangeException(nameof(index));
	}

	/// <summary>The index of the segment that contains <paramref name="position"/>.</summary>
	public int GetSegmentIndex(TimeSpan position)
	{
		var index = SegmentStarts.BinarySearch(position);
		return Math.Max(0, index >= 0 ? index : ~index - 1);
	}
}
