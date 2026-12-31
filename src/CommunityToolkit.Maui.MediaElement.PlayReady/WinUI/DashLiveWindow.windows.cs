namespace CommunityToolkit.Maui.PlayReady;

/// <summary>The part of a broadcast that its server offers. It moves on while the broadcast goes on.</summary>
sealed record DashLiveWindow
{
	/// <summary>What the times of the tracks count from, as a time in the manifest: the oldest point offered when the media was opened.</summary>
	public required TimeSpan Origin { get; init; }

	/// <summary>Where the oldest segments start that every track has.</summary>
	public required TimeSpan Start { get; init; }

	/// <summary>Where the newest segments end that every track has.</summary>
	public required TimeSpan End { get; init; }

	/// <summary>Where a viewer sees the broadcast live: behind <see cref="End"/>, so that a late segment does not stop the media.</summary>
	public required TimeSpan LivePosition { get; init; }

	/// <summary>How long the newest segment of the video is.</summary>
	public required TimeSpan SegmentDuration { get; init; }

	/// <summary>Whether the broadcast is over: no more segments follow.</summary>
	public required bool IsEnded { get; init; }
}
