namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// What the media of a <see cref="PlayReadyPlayerElement"/> does.
/// </summary>
enum PlayReadyPlaybackState
{
	/// <summary>No media is open.</summary>
	None,

	/// <summary>The media opens.</summary>
	Opening,

	/// <summary>The media should play, but waits for the part that comes next.</summary>
	Buffering,

	/// <summary>The media plays.</summary>
	Playing,

	/// <summary>The media is paused.</summary>
	Paused,

	/// <summary>The media was stopped, or has ended.</summary>
	Stopped,

	/// <summary>The media failed, and does not play any more.</summary>
	Failed,
}
