namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// What the media of a <see cref="PlayReadyPlayerElement"/> does.
/// </summary>
enum PlayReadyPlaybackState
{
	/// <summary>No media is open.</summary>
	None = 0,

	/// <summary>The media opens.</summary>
	Opening = 1,

	/// <summary>The media should play, but waits for the part that comes next.</summary>
	Buffering = 2,

	/// <summary>The media plays.</summary>
	Playing = 3,

	/// <summary>The media is paused.</summary>
	Paused = 4,

	/// <summary>The media was stopped, or has ended.</summary>
	Stopped = 5,

	/// <summary>The media failed, and does not play any more.</summary>
	Failed = 6,
}
