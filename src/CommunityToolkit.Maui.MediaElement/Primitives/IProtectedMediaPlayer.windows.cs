using System.Diagnostics.CodeAnalysis;

namespace CommunityToolkit.Maui.Core;

/// <summary>
/// Plays protected (DRM) media for a <see cref="IMediaElement"/> on Windows. An <see cref="IProtectedMediaPlayerFactory"/> creates it.
/// </summary>
/// <remarks>
/// The MediaElement calls it on the UI thread, shows <see cref="View"/> in place of its
/// <see cref="Microsoft.UI.Xaml.Controls.MediaPlayerElement"/>, and disposes of it when the source changes or the MediaElement is disposed.
/// Right after creating it, the MediaElement sets its screen state, aspect, volume, mute, speed, looping, and whether its transport controls and their
/// picture-in-picture button are shown, then calls <see cref="Play"/> or <see cref="Pause"/>.
/// <para>Experimental (CTMPROTECTEDMEDIA001): it can change in any release while the CommunityToolkit.Maui.MediaElement.PlayReady package is in preview.</para>
/// </remarks>
[Experimental("CTMPROTECTEDMEDIA001", UrlFormat = "https://github.com/CommunityToolkit/Maui/issues/3488")]
public interface IProtectedMediaPlayer : IDisposable
{
	/// <summary>
	/// Gets the view that shows the video and the transport controls.
	/// </summary>
	Microsoft.UI.Xaml.FrameworkElement View { get; }

	/// <summary>
	/// Starts or resumes playback.
	/// </summary>
	void Play();

	/// <summary>
	/// Pauses playback.
	/// </summary>
	void Pause();

	/// <summary>
	/// Pauses playback and moves to the start of the media.
	/// </summary>
	void Stop();

	/// <summary>
	/// Moves playback to <paramref name="position"/>.
	/// </summary>
	/// <param name="position">The position to move to.</param>
	void Seek(TimeSpan position);

	/// <summary>
	/// Sets the playback rate. The MediaElement pauses instead of setting a rate of 0.
	/// </summary>
	/// <param name="speed">The playback rate, 1 for normal speed.</param>
	void SetSpeed(double speed);

	/// <summary>
	/// Sets the volume. The MediaElement keeps its volume while muted: it reports mute through <see cref="SetIsMuted"/>.
	/// </summary>
	/// <param name="volume">The volume, from 0 to 1.</param>
	void SetVolume(double volume);

	/// <summary>
	/// Mutes or unmutes the audio.
	/// </summary>
	/// <param name="isMuted">Whether the audio is muted.</param>
	void SetIsMuted(bool isMuted);

	/// <summary>
	/// Sets whether the media plays again from its start when it reaches its end while playing. A player that loops stays in the
	/// <see cref="MediaElementState.Playing"/> state there and does not call <see cref="IProtectedMediaPlayerHost.ReportMediaEnded"/>.
	/// </summary>
	/// <param name="isLooping">Whether the media loops.</param>
	void SetIsLooping(bool isLooping);

	/// <summary>
	/// Shows or hides the transport controls in <see cref="View"/>.
	/// </summary>
	/// <param name="areTransportControlsShown">Whether the transport controls are shown.</param>
	void SetAreTransportControlsShown(bool areTransportControlsShown);

	/// <summary>
	/// Sets how the video is scaled to the view.
	/// </summary>
	/// <param name="aspect">How the video is scaled.</param>
	void SetAspect(Aspect aspect);

	/// <summary>
	/// Tells the player where <see cref="View"/> is shown, for its full-screen and picture-in-picture buttons. The window can enter or leave
	/// full screen without the view doing so (F11, for example), so the player cannot tell this from the window.
	/// </summary>
	/// <param name="screenState">Whether the view is shown in the page, full screen or in picture-in-picture.</param>
	void SetScreenState(MediaElementScreenState screenState);

	/// <summary>
	/// Shows or hides the picture-in-picture button of the transport controls. The MediaElement shows it for a video while
	/// <see cref="IMediaElement.ShouldAllowPictureInPicture"/> is <see langword="true"/>, and always while picture-in-picture shows, so that the user can leave it.
	/// </summary>
	/// <param name="isPictureInPictureButtonShown">Whether the picture-in-picture button is shown.</param>
	void SetIsPictureInPictureButtonShown(bool isPictureInPictureButtonShown);
}
