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
/// <item><description><b>Windows:</b> PlayReady, with the CommunityToolkit.Maui.MediaElement.PlayReady package. It plays MPEG-DASH with
/// H.264 or HEVC video and AAC audio encrypted with <c>cenc</c> or <c>cbcs</c>, with the limits that the package's ReadMe lists, and needs <see cref="LicenseServerUrl"/>.</description></item>
/// <item><description><b>Android:</b> Widevine, and PlayReady on devices that support it (most phones support only Widevine), through
/// ExoPlayer: DASH and HLS. Without <see cref="LicenseServerUrl"/> the license server that the content names is used.
/// Video that needs a secure decoder (Widevine L1) is only shown in a SurfaceView: set MediaElement.AndroidViewType to
/// <c>AndroidViewType.SurfaceView</c> for it. One license is requested for the media: when its tracks have several keys, the license
/// must contain them all, and media whose keys change while it plays is not supported.</description></item>
/// <item><description><b>iOS / Mac Catalyst:</b> FairPlay Streaming through <c>AVContentKeySession</c>: HLS, with
/// <see cref="LicenseServerUrl"/> and <see cref="FairPlayCertificateUrl"/>. FairPlay does not play in the iOS simulator.</description></item>
/// </list>
/// <para>A scheme that the platform or the device does not support fails the source with MediaElement.MediaFailed, as does a license
/// request that the server refuses. <see cref="LicenseRequestHeaders"/> are sent with the license requests only: the headers of the
/// requests for the media are UriMediaSource.HttpHeaders.</para>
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
	/// <item><description><see cref="DrmScheme.PlayReady"/>: Windows, and Android devices that support it</description></item>
	/// <item><description><see cref="DrmScheme.Widevine"/>: Android</description></item>
	/// <item><description><see cref="DrmScheme.FairPlay"/>: iOS, Mac Catalyst</description></item>
	/// </list>
	/// </remarks>
	public DrmScheme Scheme { get; set; } = DrmScheme.Unknown;

	/// <summary>
	/// Gets or sets the license server URL for acquiring DRM content keys.
	/// </summary>
	/// <remarks>
	/// <para>The platform's DRM subsystem will POST license challenges to this URL, also when the content names a license server of its own.
	/// The server must respond with the appropriate license/key response blob
	/// for the configured <see cref="Scheme"/>. It is required on Windows, iOS and Mac Catalyst.</para>
	/// <para>For FairPlay, the Server Playback Context (SPC) is POSTed as the raw request body (<c>application/octet-stream</c>) with
	/// <see cref="LicenseRequestHeaders"/>, and the response must be the raw Content Key Context (CKC), not base64 or a JSON or XML
	/// wrapper. The content ID is the <c>skd://</c> URI of the key without its scheme.</para>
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
	/// Gets or sets the FairPlay application certificate URL (iOS and Mac Catalyst only).
	/// </summary>
	/// <remarks>
	/// Required for FairPlay DRM on Apple platforms: without it the source fails. The certificate, which the
	/// FairPlay provider issues, is downloaded and used to generate the Server Playback Context (SPC) for license acquisition.
	/// The URL must return the DER-encoded certificate itself, not base64. It is requested with GET and without
	/// <see cref="LicenseRequestHeaders"/>, once per source.
	/// </remarks>
	[TypeConverter(typeof(UriTypeConverter))]
	public Uri? FairPlayCertificateUrl { get; set; }
}