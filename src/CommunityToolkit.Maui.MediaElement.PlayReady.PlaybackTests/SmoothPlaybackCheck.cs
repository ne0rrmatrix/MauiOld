namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <summary>
/// Checks that media plays on as a viewer expects while no seek is made: its position never goes back, and new pictures keep coming.
/// The position alone does not tell, because it moves on with the sound while the picture stands still.
/// </summary>
sealed class SmoothPlaybackCheck
{
	const long longestStandstillMs = 1_500;

	// The clock of Media Foundation follows the sound, and corrects itself by a few milliseconds
	const long clockCorrectionMs = 100;

	long lastPositionMs;
	uint lastFrameCount;
	long lastFrameTickCount = Environment.TickCount64;

	/// <exception cref="InvalidOperationException">The media did not play on.</exception>
	public void Update(in PlayReadyNativeQualitySnapshot snapshot)
	{
		var positionMs = snapshot.Snapshot.PositionMs;
		PlaybackSession.AssertTrue(positionMs >= lastPositionMs - clockCorrectionMs, $"the position went back from {lastPositionMs} ms to {positionMs} ms");
		lastPositionMs = positionMs;

		if (snapshot.RenderedFrameCount != lastFrameCount)
		{
			lastFrameCount = snapshot.RenderedFrameCount;
			lastFrameTickCount = Environment.TickCount64;
		}

		var standstillMs = Environment.TickCount64 - lastFrameTickCount;
		PlaybackSession.AssertTrue(standstillMs <= longestStandstillMs, $"the picture stood still for {standstillMs} ms at {positionMs} ms, after {lastFrameCount} frames");
	}
}
