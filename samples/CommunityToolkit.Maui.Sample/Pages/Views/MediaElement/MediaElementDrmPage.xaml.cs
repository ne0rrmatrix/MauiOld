using System.ComponentModel;
using CommunityToolkit.Maui.Core;
using CommunityToolkit.Maui.Sample.Models;
using CommunityToolkit.Maui.Sample.ViewModels.Views;
using CommunityToolkit.Maui.Views;
using Microsoft.Extensions.Logging;

namespace CommunityToolkit.Maui.Sample.Pages.Views;

public partial class MediaElementDrmPage : BasePage<MediaElementDrmViewModel>
{
	// ──────────────────────────────────────────────
	//  Axinom public test vectors — v10
	//  https://github.com/Axinom/public-test-vectors
	//  The license token carries its key inline. Axinom replaces its tokens now and then: if the license server refuses this one, take the new one from there.
	// ──────────────────────────────────────────────

	// DASH / HLS H.264 Single Key
	const string tokenDashH264SingleKey = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJ2ZXJzaW9uIjogMSwKImNvbV9rZXlfaWQiOiAiZjM0ZjgzZWMtZTQyNS00OTYzLWExODMtYjRkNDAwYmNlNDQ0IiwKIm1lc3NhZ2UiOiB7CiAgInR5cGUiOiAiZW50aXRsZW1lbnRfbWVzc2FnZSIsCiAgInZlcnNpb24iOiAyLAogICJsaWNlbnNlIjogewogICAgImFsbG93X3BlcnNpc3RlbmNlIjogdHJ1ZQogIH0sCiAgImNvbnRlbnRfa2V5c19zb3VyY2UiOiB7CiAgICAiaW5saW5lIjogWwogICAgICB7CiAgICAgICAgImlkIjogIjQwNjBhODY1LTg4NzgtNDI2Ny05Y2JmLTkxYWU1YmFlMWU3MiIsCiAgICAgICAgImVuY3J5cHRlZF9rZXkiOiAieE5LNVNvRzRseGdHbGpRY2ZMOVRXQT09IiwKICAgICAgICAiaXYiOiAiTkJOYUpPcGI3MnNTYzBkSXFJejJQdz09IiwKICAgICAgICAidXNhZ2VfcG9saWN5IjogIlBvbGljeSBBIgogICAgICB9CiAgICBdCiAgfSwKICAiY29udGVudF9rZXlfdXNhZ2VfcG9saWNpZXMiOiBbCiAgICB7CiAgICAgICJuYW1lIjogIlBvbGljeSBBIiwKICAgICAgInBsYXlyZWFkeSI6IHsKICAgICAgICAibWluX2RldmljZV9zZWN1cml0eV9sZXZlbCI6IDE1MCwKICAgICAgICAicGxheV9lbmFibGVycyI6IFsKICAgICAgICAgICI3ODY2MjdEOC1DMkE2LTQ0QkUtOEY4OC0wOEFFMjU1QjAxQTciCiAgICAgICAgXQogICAgICB9CiAgICB9CiAgXQp9fQ.3Ti5rkzgw77GOXIpZWqNBUX16DXvph_NiJPCejrDStA";

	// Windows: PlayReady + DASH
	static readonly DrmTestVector windowsTestVector = new(
		"DASH H.264 Single Key",
		"DASH",
		"H.264 | cenc | 1 key | 1080p | PlayReady",
		"https://media.axprod.net/TestVectors/Dash/protected_dash_1080p_h264_singlekey/manifest.mpd",
		"",
		tokenDashH264SingleKey);

	// Windows: PlayReady + DASH, live. The public live simulator of the DASH Industry Forum (https://github.com/Dash-Industry-Forum/livesim2), with the
	// test license server of EZDRM, which needs no token
	static readonly DrmTestVector windowsLiveTestVector = new(
		"DASH-IF Live Simulator",
		"DASH",
		"H.264 | cbcs | 1 key | live | PlayReady",
		"https://livesim2.dashif.org/livesim2/drm_EZDRM-1-key-cbcs/testpic_2s/Manifest.mpd",
		"",
		"");

	// Android: Widevine + DASH
	static readonly DrmTestVector androidTestVector = new(
		"DASH H.264 Single Key",
		"DASH",
		"H.264 | cenc | 1 key | 1080p | Widevine",
		"https://media.axprod.net/TestVectors/Dash/protected_dash_1080p_h264_singlekey/manifest.mpd",
		"",
		tokenDashH264SingleKey);

	// iOS / Mac Catalyst: FairPlay + HLS (not in the iOS simulator)
	static readonly DrmTestVector appleTestVector = new(
		"HLS H.264 Single Key",
		"HLS",
		"H.264 | 1 key | 1080p | FairPlay",
		"",
		"https://media.axprod.net/TestVectors/Hls/protected_hls_1080p_h264_singlekey/manifest.m3u8",
		tokenDashH264SingleKey);

	readonly ILogger logger;

	bool hasLoadedSource;
	bool isLiveStreamSelected;

	public MediaElementDrmPage(MediaElementDrmViewModel viewModel, ILogger<MediaElementDrmPage> logger) : base(viewModel)
	{
		InitializeComponent();

		this.logger = logger;
		MediaElement.PropertyChanged += OnMediaElementPropertyChanged;
	}

	protected override void OnAppearing()
	{
		base.OnAppearing();

		if (!hasLoadedSource)
		{
			hasLoadedSource = true;
			LoadDeviceSpecificDrmContent();
		}
	}

	protected override void OnNavigatedFrom(NavigatedFromEventArgs args)
	{
		base.OnNavigatedFrom(args);

		switch (args.NavigationType)
		{
			case NavigationType.Pop or NavigationType.PopToRoot or NavigationType.Remove:
				MediaElement.Stop();
				MediaElement.Handler?.DisconnectHandler();
				break;

			// The page stays in the navigation stack and can be shown again, when Shell comes back to it for example: a disconnected
			// handler would leave it without a player and the protected media would not load again, so the media only pauses
			default:
				MediaElement.Pause();
				break;
		}
	}

	void LoadDeviceSpecificDrmContent()
	{
		var (testVector, scheme) = GetDeviceSpecificContent();
		if (testVector is null)
		{
			logger.LogWarning("No DRM test vector available for this platform: {Platform}", DeviceInfo.Platform);
			DrmInfoLabel.Text = "Error: No DRM test vector available for this platform.";
			return;
		}
		var sourceUrl = scheme switch
		{
			DrmScheme.FairPlay => string.IsNullOrWhiteSpace(testVector.HlsManifestUrl)
				? testVector.DashManifestUrl
				: testVector.HlsManifestUrl,
			_ => string.IsNullOrWhiteSpace(testVector.DashManifestUrl)
				? testVector.HlsManifestUrl
				: testVector.DashManifestUrl,
		};

		if (string.IsNullOrWhiteSpace(sourceUrl) || !Uri.TryCreate(sourceUrl, UriKind.Absolute, out var sourceUri))
		{
			logger.LogWarning("Invalid source URL for DRM content: {Url}", sourceUrl);
			DrmInfoLabel.Text = "Error: Unable to resolve DRM content URL.";
			return;
		}

		var drmConfig = new DrmConfiguration
		{
			Scheme = scheme,
		};

		if (scheme is DrmScheme.FairPlay)
		{
			// Axinom evaluation certificate for public test vectors
			drmConfig.FairPlayCertificateUrl = new Uri("https://tools.axinom.com/FPScert/fairplay.cer");
		}

		if (scheme is not DrmScheme.Unknown)
		{
			var licenseUrl = scheme switch
			{
				DrmScheme.Widevine => "https://drm-widevine-licensing.axprod.net/AcquireLicense",
				DrmScheme.PlayReady when isLiveStreamSelected => "https://playready.ezdrm.com/cency/preauth.aspx?pX=274FF4",
				DrmScheme.PlayReady => "https://drm-playready-licensing.axprod.net/AcquireLicense",
				DrmScheme.FairPlay => "https://drm-fairplay-licensing.axprod.net/AcquireLicense",
				_ => "",
			};

			if (!string.IsNullOrWhiteSpace(licenseUrl) && Uri.TryCreate(licenseUrl, UriKind.Absolute, out var licenseUri))
			{
				drmConfig.LicenseServerUrl = licenseUri;
			}
		}

		if (!string.IsNullOrWhiteSpace(testVector.LicenseToken))
		{
			drmConfig.LicenseRequestHeaders["X-AxDRM-Message"] = testVector.LicenseToken;
		}

		var uriMediaSource = new UriMediaSource
		{
			Uri = sourceUri,
			DrmConfiguration = drmConfig,
		};

		logger.LogInformation(
			"Auto-loading device-specific DRM content — Vector: {Vector}, Scheme: {Scheme}, URL: {Url}, License: {LicenseUrl}",
			testVector.Name, scheme, sourceUri, drmConfig.LicenseServerUrl);

		DrmInfoLabel.Text = $"Platform: {DeviceInfo.Platform} | Scheme: {scheme} | Vector: {testVector.Name} | {testVector.Description}";

		MediaElement.Source = uriMediaSource;
	}

	(DrmTestVector? TestVector, DrmScheme Scheme) GetDeviceSpecificContent()
	{
		if (DeviceInfo.Platform == DevicePlatform.WinUI)
		{
			return (isLiveStreamSelected ? windowsLiveTestVector : windowsTestVector, DrmScheme.PlayReady);
		}

		if (DeviceInfo.Platform == DevicePlatform.Android)
		{
			return (androidTestVector, DrmScheme.Widevine);
		}

		if (DeviceInfo.Platform == DevicePlatform.iOS
			|| DeviceInfo.Platform == DevicePlatform.MacCatalyst)
		{
			return (appleTestVector, DrmScheme.FairPlay);
		}

		// No DRM test vector for this platform: the page shows that it has none
		return (null, DrmScheme.Unknown);
	}

	void OnMediaElementPropertyChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == MediaElement.DurationProperty.PropertyName)
		{
			logger.LogInformation("DRM Media — Duration: {NewDuration}", MediaElement.Duration);

			// A live stream has no duration that the slider could cover or the label could show
			PositionSlider.IsVisible = DurationText.IsVisible = MediaElement.Duration > TimeSpan.Zero;
			if (PositionSlider.IsVisible)
			{
				PositionSlider.Maximum = MediaElement.Duration.TotalSeconds;
			}
		}
	}

	void OnMediaOpened(object? sender, EventArgs? e)
	{
		logger.LogInformation("DRM Media opened.");
		DimensionsText.Text = $"{MediaElement.MediaWidth}x{MediaElement.MediaHeight}";
	}

	void OnStateChanged(object? sender, MediaStateChangedEventArgs e)
	{
		logger.LogInformation("DRM Media State Changed: {Previous} → {New}", e.PreviousState, e.NewState);
		StateText.Text = e.NewState.ToString();
	}

	void OnMediaFailed(object? sender, MediaFailedEventArgs e)
	{
		logger.LogError("DRM Media failed: {ErrorMessage}", e.ErrorMessage);
		DrmInfoLabel.Text = $"Playback failed: {e.ErrorMessage}";
	}

	void OnMediaEnded(object? sender, EventArgs? e) => logger.LogInformation("DRM Media ended.");

	void OnPositionChanged(object? sender, MediaPositionChangedEventArgs e)
	{
		PositionSlider.Value = e.Position.TotalSeconds;
	}

	void OnSeekCompleted(object? sender, EventArgs? e) => logger.LogInformation("Seek completed.");

	void OnPlayClicked(object? sender, EventArgs? e) => MediaElement.Play();

	void OnPauseClicked(object? sender, EventArgs? e) => MediaElement.Pause();

	void OnStopClicked(object? sender, EventArgs? e) => MediaElement.Stop();

	void OnLiveStreamClicked(object? sender, EventArgs? e)
	{
		isLiveStreamSelected = !isLiveStreamSelected;
		LiveStreamButton.Text = isLiveStreamSelected ? "Play Movie" : "Play Live Stream";
		LoadDeviceSpecificDrmContent();
	}

	void OnMuteClicked(object? sender, EventArgs? e) => MediaElement.ShouldMute = !MediaElement.ShouldMute;

	async void OnSliderDragCompleted(object? sender, EventArgs? e)
	{
		ArgumentNullException.ThrowIfNull(sender);

		var newValue = ((Slider)sender).Value;
		await MediaElement.SeekTo(TimeSpan.FromSeconds(newValue), CancellationToken.None);

		MediaElement.Play();
	}

	void OnSliderDragStarted(object? sender, EventArgs? e)
	{
		MediaElement.Pause();
	}
}