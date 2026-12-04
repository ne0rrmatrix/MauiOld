using AVFoundation;
using CoreFoundation;
using Foundation;
using Microsoft.Extensions.Logging;

namespace CommunityToolkit.Maui.Core;

/// <summary>
/// Provides helper methods for configuring FairPlay Streaming (FPS) DRM
/// using the modern <see cref="AVContentKeySession"/> API (iOS 11.2+).
/// </summary>
static class FairPlayHelper
{
	/// <summary>
	/// Creates an <see cref="AVContentKeySession"/> configured for FairPlay Streaming
	/// and sets up the delegate for SPC/CKC exchange.
	/// </summary>
	/// <param name="licenseServerUri">The FairPlay license server URL (KSM).</param>
	/// <param name="certificateUri">The URL of the FairPlay application certificate.</param>
	/// <param name="licenseRequestHeaders">Custom HTTP headers for license requests.</param>
	/// <param name="logger">Logs the failures of the key exchange.</param>
	/// <param name="delegate">When this method returns, contains the created delegate
	/// that should be disposed when playback ends.</param>
	/// <returns>A configured <see cref="AVContentKeySession"/> ready for playback.</returns>
	/// <remarks>
	/// The returned session's <see cref="AVContentKeySession.ContentProtectionSessionIdentifier"/>
	/// must be passed as the <c>AVURLAssetContentProtectionSessionIdentifierKey</c> option
	/// when creating the <see cref="AVUrlAsset"/>. This tells AVFoundation which key session
	/// to use for decrypting FairPlay-protected content.
	/// </remarks>
	public static AVContentKeySession CreateFairPlayKeySession(
		Uri licenseServerUri,
		Uri certificateUri,
		IDictionary<string, string> licenseRequestHeaders,
		ILogger logger,
		out FairPlayContentKeySessionDelegate @delegate)
	{
		// AVFoundation writes the reports of FairPlay errors here
		var storagePath = Path.Combine(Path.GetTempPath(), "CommunityToolkitMaui", "FairPlayReports");
		Directory.CreateDirectory(storagePath);

		var session = AVContentKeySession.Create(AVContentKeySystem.FairPlayStreaming, NSUrl.FromFilename(storagePath));

		@delegate = new FairPlayContentKeySessionDelegate(licenseServerUri, certificateUri, licenseRequestHeaders, logger);
		session.SetDelegate(@delegate, new DispatchQueue("CommunityToolkit.Maui.MediaElement.FairPlayKeySession"));

		return session;
	}
}