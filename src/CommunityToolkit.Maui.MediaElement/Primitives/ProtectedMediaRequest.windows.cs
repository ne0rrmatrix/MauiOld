using System.Diagnostics.CodeAnalysis;

namespace CommunityToolkit.Maui.Core;

/// <summary>
/// Protected (DRM) media that an <see cref="IProtectedMediaPlayerFactory"/> opens.
/// </summary>
/// <param name="Source">The address of the media, for example a DASH manifest.</param>
/// <param name="DrmConfiguration">How the media is protected and where its licenses come from.</param>
/// <param name="HttpHeaders">The HTTP headers of the requests for the media.</param>
/// <remarks>
/// <para>Experimental (CTMPROTECTEDMEDIA001): it can change in any release while the CommunityToolkit.Maui.MediaElement.PlayReady package is in preview.</para>
/// </remarks>
[Experimental("CTMPROTECTEDMEDIA001", UrlFormat = "https://github.com/CommunityToolkit/Maui/issues/3488")]
public sealed record ProtectedMediaRequest(Uri Source, DrmConfiguration DrmConfiguration, IReadOnlyDictionary<string, string> HttpHeaders);
