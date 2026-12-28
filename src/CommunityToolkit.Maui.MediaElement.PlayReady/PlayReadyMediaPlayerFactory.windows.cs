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

		// Its Media Foundation CDM (IMFContentDecryptionModuleFactory) came with Windows 10 version 2004
		if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
		{
			throw new PlatformNotSupportedException("PlayReady playback needs Windows 10 version 2004 (10.0.19041) or later.");
		}

		if (!PlayReadyNativePlayer.IsAvailable)
		{
			throw new InvalidOperationException("PlayReady is unavailable: its native component (CommunityToolkit.Maui.MediaElement.PlayReady.Native.dll) could not be loaded.");
		}

		if (request.DrmConfiguration.LicenseServerUrl is not Uri licenseServerUrl)
		{
			throw new InvalidOperationException($"PlayReady needs the {nameof(DrmConfiguration.LicenseServerUrl)} of the {nameof(DrmConfiguration)}.");
		}

		DashManifest manifest;
		try
		{
			using var httpClient = new HttpClient();
			foreach (var (name, value) in request.HttpHeaders)
			{
				httpClient.DefaultRequestHeaders.TryAddWithoutValidation(name, value);
			}

			// Resumes on the UI thread: the player creates XAML objects
			manifest = await DashManifest.LoadAsync(request.Source, httpClient, token);
		}
		catch (NotSupportedException ex)
		{
			throw new NotSupportedException($"The PlayReady player for Windows cannot play this media. {ex.Message}", ex);
		}
		// HttpClient reports its own timeout as a TaskCanceledException: only the caller's cancellation is not a failure
		catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
		{
			// The host only: the path and the query of the URL can carry the app's tokens
			throw new InvalidOperationException($"The DASH manifest from {request.Source.Host} could not be read: {ex.Message}", ex);
		}

		var openRequest = new PlayReadyOpenRequest
		{
			InitUrl = manifest.Video.InitUrl.ToString(),
			SegmentBaseUrl = manifest.Video.SegmentBaseUrl,
			SegmentPrefix = manifest.Video.SegmentPrefix,
			SegmentSuffix = manifest.Video.SegmentSuffix,
			StartNumber = manifest.Video.StartNumber,
			SegmentCount = manifest.Video.SegmentCount,
			Duration = manifest.Duration,
			LicenseServerUrl = licenseServerUrl,
			// A copy: the license is requested on a native thread while the app may change its configuration
			LicenseRequestHeaders = new Dictionary<string, string>(request.DrmConfiguration.LicenseRequestHeaders),
			SegmentRequestHeaders = request.HttpHeaders.ToDictionary(),
		};

		return PlayReadyMediaPlayer.Start(openRequest, manifest.AudioTracks, manifest.CaptionTracks, host);
	}
}
