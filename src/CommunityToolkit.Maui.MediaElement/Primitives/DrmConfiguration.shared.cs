using System.ComponentModel;
using UriTypeConverter = Microsoft.Maui.Controls.UriTypeConverter;

namespace CommunityToolkit.Maui.Core;

/// <summary>
/// Configuration for Digital Rights Management (DRM) on a UriMediaSource.
/// Specifies the DRM scheme, the license server and the headers of license requests.
/// </summary>
/// <remarks>
/// <para>Assign an instance of this class to UriMediaSource.DrmConfiguration
/// to enable DRM-protected playback on all supported platforms:</para>
/// <list type="bullet">
/// <item><description><b>Windows:</b> PlayReady, with the CommunityToolkit.Maui.MediaElement.PlayReady package (Widevine is not supported on Windows)</description></item>
/// <item><description><b>Android:</b> Widevine / PlayReady via ExoPlayer <c>MediaItem.DrmConfiguration</c></description></item>
/// <item><description><b>iOS / macOS:</b> FairPlay Streaming via <c>AVContentKeySession</c></description></item>
/// </list>
/// <para>The platform player reads the configuration when the source is applied: a change to it, or to
/// <see cref="LicenseRequestHeaders"/>, takes effect when the configuration is assigned to UriMediaSource.DrmConfiguration again.
/// Setting MediaElement.Source to the source it already holds changes nothing.</para>
/// </remarks>
public sealed class DrmConfiguration
{
	/// <summary>
	/// Gets or sets the DRM scheme to use.
	/// </summary>
	/// <remarks>
	/// Must be set to a value other than <see cref="DrmScheme.Unknown"/> for DRM to be active.
	/// Platform support:
	/// <list type="bullet">
	/// <item><description><see cref="DrmScheme.PlayReady"/>: Windows, Android</description></item>
	/// <item><description><see cref="DrmScheme.Widevine"/>: Android only (not supported on Windows)</description></item>
	/// <item><description><see cref="DrmScheme.FairPlay"/>: iOS, macOS</description></item>
	/// </list>
	/// </remarks>
	public DrmScheme Scheme { get; set; } = DrmScheme.Unknown;

	/// <summary>
	/// Gets or sets the license server URL for acquiring DRM content keys.
	/// </summary>
	/// <remarks>
	/// The platform's DRM subsystem will POST license challenges to this URL, also when the content names a license server of its own.
	/// The server must respond with the appropriate license/key response blob
	/// for the configured <see cref="Scheme"/>.
	/// </remarks>
	[TypeConverter(typeof(UriTypeConverter))]
	public Uri? LicenseServerUrl { get; set; }

	/// <summary>
	/// Gets a collection of custom HTTP headers to include in license acquisition requests.
	/// </summary>
	/// <remarks>
	/// <para>Use this to supply authentication tokens or other required headers for
	/// the license server. Common use cases:</para>
	/// <list type="bullet">
	/// <item><description><c>Authorization: Bearer &lt;token&gt;</c> for token-based auth</description></item>
	/// <item><description><c>X-AxDRM-Message</c> for Axinom DRM</description></item>
	/// <item><description><c>CustomData</c> for additional license request payload</description></item>
	/// </list>
	/// <para>Mutating the dictionary after playback has started will NOT take effect
	/// until the configuration is assigned to UriMediaSource.DrmConfiguration again, which rebuilds the platform pipeline.</para>
	/// </remarks>
	public IDictionary<string, string> LicenseRequestHeaders { get; } = new Dictionary<string, string>();

	/// <summary>
	/// Gets or sets the FairPlay application certificate URL (iOS/macOS only).
	/// </summary>
	/// <remarks>
	/// Required for FairPlay DRM on Apple platforms: without it the source fails. The certificate, which the
	/// FairPlay provider issues, is downloaded and used to generate the Server Playback Context (SPC) for license acquisition.
	/// </remarks>
	[TypeConverter(typeof(UriTypeConverter))]
	public Uri? FairPlayCertificateUrl { get; set; }
}