using CommunityToolkit.Maui.Core;
using Microsoft.Maui;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Stretch = Microsoft.UI.Xaml.Media.Stretch;
using Style = Microsoft.UI.Xaml.Style;
using Visibility = Microsoft.UI.Xaml.Visibility;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// Connects a <see cref="PlayReadyPlayerElement"/>, which plays PlayReady-protected DASH media, to the MediaElement.
/// </summary>
sealed partial class PlayReadyMediaPlayer : IProtectedMediaPlayer
{
	readonly PlayReadyPlayerElement element = new();

	public PlayReadyMediaPlayer(IProtectedMediaPlayerHost host)
	{
		element.Overlay.PlayText = host.PlayText;
		element.Overlay.PauseText = host.PauseText;
		element.Overlay.MuteText = host.MuteText;
		element.Overlay.UnmuteText = host.UnmuteText;
		element.Overlay.EnterFullScreenText = host.EnterFullScreenText;
		element.Overlay.ExitFullScreenText = host.ExitFullScreenText;
		element.Overlay.EnterPictureInPictureText = host.EnterPictureInPictureText;
		element.Overlay.ExitPictureInPictureText = host.ExitPictureInPictureText;
		if (host.TransportControlsStyle is Style style)
		{
			element.TransportControls.Style = style;
		}

		element.StateChanged += (_, _) => ReportState(host);
		element.MediaOpened += (_, _) => host.ReportMediaOpened(element.VideoWidth, element.VideoHeight, element.Duration);
		element.PositionChanged += (_, _) => host.ReportPosition(element.Position, element.Duration);
		element.MediaEnded += (_, _) => host.ReportMediaEnded();
		element.MediaFailed += (_, message) => host.ReportMediaFailed(message);
		element.VolumeChangedByUser += (_, _) => host.ReportVolumeChanged(element.Volume);
		element.IsMutedChangedByUser += (_, _) => host.ReportMuteChanged(element.IsMuted);
		element.FullScreenRequested += (_, _) => host.ToggleFullScreen();
		element.PictureInPictureRequested += (_, _) => host.TogglePictureInPicture();
	}

	public FrameworkElement View => element;

	/// <summary>Opens <paramref name="source"/>; the MediaElement then calls <see cref="Play"/> or <see cref="Pause"/>.</summary>
	public Task OpenAsync(PlayReadyMediaSource source, CancellationToken token) => element.OpenAsync(source, token);

	public void Play() => element.Play();

	public void Pause() => element.Pause();

	public void Stop() => element.Stop();

	public void Seek(TimeSpan position) => element.Seek(position);

	public void SetSpeed(double speed) => element.Speed = speed;

	public void SetVolume(double volume) => element.Volume = volume;

	public void SetIsMuted(bool isMuted) => element.IsMuted = isMuted;

	public void SetIsLooping(bool isLooping) => element.IsLooping = isLooping;

	public void SetAreTransportControlsShown(bool areTransportControlsShown) =>
		element.TransportControls.Visibility = areTransportControlsShown ? Visibility.Visible : Visibility.Collapsed;

	public void SetAspect(Aspect aspect) => element.Stretch = aspect switch
	{
		Aspect.AspectFill => Stretch.UniformToFill,
		Aspect.Fill => Stretch.Fill,
		_ => Stretch.Uniform,
	};

	public void SetScreenState(MediaElementScreenState screenState) => element.Presentation = screenState switch
	{
		MediaElementScreenState.FullScreen => AppWindowPresenterKind.FullScreen,
		MediaElementScreenState.PictureInPicture => AppWindowPresenterKind.CompactOverlay,
		_ => AppWindowPresenterKind.Default,
	};

	public void SetIsPictureInPictureButtonShown(bool isPictureInPictureButtonShown) => element.IsPictureInPictureButtonShown = isPictureInPictureButtonShown;

	public void Dispose() => element.Dispose();

	void ReportState(IProtectedMediaPlayerHost host)
	{
		MediaElementState? state = element.State switch
		{
			PlayReadyPlaybackState.Opening => MediaElementState.Opening,
			PlayReadyPlaybackState.Buffering => MediaElementState.Buffering,
			PlayReadyPlaybackState.Playing => MediaElementState.Playing,
			PlayReadyPlaybackState.Paused => MediaElementState.Paused,
			PlayReadyPlaybackState.Stopped => MediaElementState.Stopped,
			// ReportMediaFailed tells the MediaElement about a failure, and the MediaElement itself closes the media
			_ => null,
		};

		if (state is MediaElementState reportedState)
		{
			host.ReportStateChanged(reportedState);
		}
	}
}
