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
			manifest = await DashManifest.LoadAsync(request.Source, httpClient).WaitAsync(token);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			throw new InvalidOperationException($"The DASH manifest '{request.Source}' could not be read: {ex.Message}", ex);
		}

		return PlayReadyMediaPlayer.Start(new PlayReadyOpenRequest
		{
			InitUrl = manifest.Video.InitUrl.ToString(),
			SegmentBaseUrl = manifest.Video.SegmentBaseUrl,
			SegmentPrefix = manifest.Video.SegmentPrefix,
			SegmentSuffix = manifest.Video.SegmentSuffix,
			StartNumber = manifest.Video.StartNumber,
			SegmentCount = manifest.Video.SegmentCount,
			AudioInitUrl = manifest.Audio.InitUrl.ToString(),
			AudioSegmentBaseUrl = manifest.Audio.SegmentBaseUrl,
			AudioSegmentPrefix = manifest.Audio.SegmentPrefix,
			AudioSegmentSuffix = manifest.Audio.SegmentSuffix,
			LicenseServerUrl = licenseServerUrl,
			LicenseRequestHeaders = request.DrmConfiguration.LicenseRequestHeaders,
			SegmentRequestHeaders = request.HttpHeaders.ToDictionary(),
		}, host);
	}
}
