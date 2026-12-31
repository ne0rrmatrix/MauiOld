using CommunityToolkit.Maui.Core;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// Creates the <see cref="PlayReadyMediaPlayer"/> of PlayReady-protected DASH media.
/// </summary>
sealed class PlayReadyMediaPlayerFactory : IProtectedMediaPlayerFactory
{
	public bool CanPlay(DrmScheme scheme) => scheme is DrmScheme.PlayReady;

	public async Task<IProtectedMediaPlayer> CreateAsync(ProtectedMediaRequest request, IProtectedMediaPlayerHost host, CancellationToken token)
	{
		ArgumentNullException.ThrowIfNull(request);
		ArgumentNullException.ThrowIfNull(host);

		if (request.DrmConfiguration.LicenseServerUrl is not Uri licenseServerUrl)
		{
			throw new InvalidOperationException($"PlayReady needs the {nameof(DrmConfiguration.LicenseServerUrl)} of the {nameof(DrmConfiguration)}.");
		}

		if (!licenseServerUrl.IsAbsoluteUri || (licenseServerUrl.Scheme != Uri.UriSchemeHttps && licenseServerUrl.Scheme != Uri.UriSchemeHttp))
		{
			throw new InvalidOperationException($"The {nameof(DrmConfiguration.LicenseServerUrl)} of the {nameof(DrmConfiguration)} must be an absolute URL that starts with https:// or http://.");
		}

		var source = new PlayReadyMediaSource
		{
			ManifestUrl = request.Source,
			LicenseServerUrl = licenseServerUrl,
			// A copy: the license is requested on a native thread while the app may change its configuration
			LicenseRequestHeaders = new Dictionary<string, string>(request.DrmConfiguration.LicenseRequestHeaders),
			MediaRequestHeaders = request.HttpHeaders,
		};

		var player = new PlayReadyMediaPlayer(host);
		try
		{
			await player.OpenAsync(source, token);
			return player;
		}
		catch
		{
			player.Dispose();
			throw;
		}
	}
}
