using System.Diagnostics.CodeAnalysis;

namespace CommunityToolkit.Maui.Core;

/// <summary>
/// Creates the players that play protected (DRM) media for a <see cref="IMediaElement"/> on Windows, where
/// <see cref="Microsoft.UI.Xaml.Controls.MediaPlayerElement"/> cannot.
/// </summary>
/// <remarks>
/// A MediaElement whose <see cref="CommunityToolkit.Maui.Views.UriMediaSource.DrmConfiguration"/> has a <see cref="DrmConfiguration.Scheme"/> plays it
/// with the factory registered in the app's services, such as the one that
/// <c>UseMauiCommunityToolkitMediaElementPlayReady</c> of the <c>CommunityToolkit.Maui.MediaElement.PlayReady</c> package registers.
/// Without a factory that can play the scheme, the source fails.
/// <para>Experimental (CTMPROTECTEDMEDIA001): it can change in any release while the CommunityToolkit.Maui.MediaElement.PlayReady package is in preview.</para>
/// </remarks>
[Experimental("CTMPROTECTEDMEDIA001", UrlFormat = "https://github.com/CommunityToolkit/Maui/issues/3488")]
public interface IProtectedMediaPlayerFactory
{
	/// <summary>
	/// Gets whether the players of this factory can play media protected with <paramref name="scheme"/>.
	/// </summary>
	/// <param name="scheme">The DRM scheme of the media.</param>
	/// <returns><see langword="true"/> if the players of this factory can play the media.</returns>
	bool CanPlay(DrmScheme scheme);

	/// <summary>
	/// Creates a player that opens <paramref name="request"/> and reports to <paramref name="host"/>. Runs on the UI thread.
	/// </summary>
	/// <param name="request">The media to play.</param>
	/// <param name="host">The MediaElement that the player reports to.</param>
	/// <param name="token">
	/// Cancels the creation when the source changes or the MediaElement is disposed. It is valid only until the returned task completes.
	/// </param>
	/// <returns>
	/// The player, which the MediaElement shows and disposes of. Once the task completes, the MediaElement sets the player's screen state, aspect,
	/// volume, mute, speed, looping, and whether its transport controls and their picture-in-picture button are shown, then calls <see cref="IProtectedMediaPlayer.Play"/> or <see cref="IProtectedMediaPlayer.Pause"/>: the player should not
	/// start playing before that.
	/// </returns>
	/// <exception cref="OperationCanceledException"><paramref name="token"/> was cancelled: the MediaElement reports no failure.</exception>
	/// <exception cref="Exception">The media cannot be opened: the MediaElement reports the message as a failure of the source.</exception>
	Task<IProtectedMediaPlayer> CreateAsync(ProtectedMediaRequest request, IProtectedMediaPlayerHost host, CancellationToken token);
}
