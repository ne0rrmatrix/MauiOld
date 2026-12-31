using System.Diagnostics.CodeAnalysis;

namespace CommunityToolkit.Maui.Core;

/// <summary>
/// The MediaElement that an <see cref="IProtectedMediaPlayer"/> plays for. The player calls it on the UI thread; once the
/// MediaElement has replaced or disposed of the player, the calls do nothing.
/// </summary>
/// <remarks>
/// <para>Experimental (CTMPROTECTEDMEDIA001): it can change in any release while the CommunityToolkit.Maui.MediaElement.PlayReady package is in preview.</para>
/// </remarks>
[Experimental("CTMPROTECTEDMEDIA001", UrlFormat = "https://github.com/CommunityToolkit/Maui/issues/3488")]
public interface IProtectedMediaPlayerHost
{
	/// <summary>
	/// Gets the style of the MediaElement's transport controls, for transport controls that look the same.
	/// </summary>
	Microsoft.UI.Xaml.Style? TransportControlsStyle { get; }

	/// <summary>
	/// Gets the name and tooltip of the play button while the media does not play, in the language of the other transport controls.
	/// </summary>
	string PlayText { get; }

	/// <summary>
	/// Gets the name and tooltip of the play button while the media plays, in the language of the other transport controls.
	/// </summary>
	string PauseText { get; }

	/// <summary>
	/// Gets the name and tooltip of the mute button while the media is not muted, in the language of the other transport controls.
	/// </summary>
	string MuteText { get; }

	/// <summary>
	/// Gets the name and tooltip of the mute button while the media is muted, in the language of the other transport controls.
	/// </summary>
	string UnmuteText { get; }

	/// <summary>
	/// Gets the name and tooltip of the full-screen button while the view is in the page, in the language of the other transport controls.
	/// </summary>
	string EnterFullScreenText { get; }

	/// <summary>
	/// Gets the name and tooltip of the full-screen button while the view is shown full screen, in the language of the other transport controls.
	/// </summary>
	string ExitFullScreenText { get; }

	/// <summary>
	/// Gets the name and tooltip of the picture-in-picture button while the view is not in picture-in-picture, in the language of the other transport controls.
	/// </summary>
	string EnterPictureInPictureText { get; }

	/// <summary>
	/// Gets the name and tooltip of the picture-in-picture button while the view is in picture-in-picture, in the language of the other transport controls.
	/// </summary>
	string ExitPictureInPictureText { get; }

	/// <summary>
	/// Reports that the playback state changed.
	/// </summary>
	/// <param name="state">The new state.</param>
	void ReportStateChanged(MediaElementState state);

	/// <summary>
	/// Reports that the media opened.
	/// </summary>
	/// <param name="width">The width of the video, in pixels.</param>
	/// <param name="height">The height of the video, in pixels.</param>
	/// <param name="duration">The duration of the media.</param>
	void ReportMediaOpened(int width, int height, TimeSpan duration);

	/// <summary>
	/// Reports the playback position.
	/// </summary>
	/// <param name="position">The playback position.</param>
	/// <param name="duration">The duration of the media, or <see cref="TimeSpan.Zero"/> while it is not known.</param>
	void ReportPosition(TimeSpan position, TimeSpan duration);

	/// <summary>
	/// Reports that playback reached the end of the media.
	/// </summary>
	void ReportMediaEnded();

	/// <summary>
	/// Reports that the media failed to play.
	/// </summary>
	/// <param name="message">What failed.</param>
	void ReportMediaFailed(string message);

	/// <summary>
	/// Reports that the user changed the volume in the player's transport controls.
	/// </summary>
	/// <param name="volume">The volume, from 0 to 1.</param>
	void ReportVolumeChanged(double volume);

	/// <summary>
	/// Reports that the user muted or unmuted the player in its transport controls.
	/// </summary>
	/// <param name="isMuted">Whether the player is muted.</param>
	void ReportMuteChanged(bool isMuted);

	/// <summary>
	/// Shows the player's view full screen, or leaves full screen.
	/// </summary>
	void ToggleFullScreen();

	/// <summary>
	/// Shows the player's view in picture-in-picture, or leaves picture-in-picture.
	/// </summary>
	void TogglePictureInPicture();
}
