namespace CommunityToolkit.Maui.PlayReady;

/// <summary>The HTTP headers that the app gives for its media.</summary>
/// <param name="appUrl">The address of the media that the app gives.</param>
/// <param name="headers">The headers.</param>
sealed class MediaRequestHeaders(Uri appUrl, IReadOnlyDictionary<string, string> headers)
{
	/// <summary>
	/// Gets the headers to send to <paramref name="url"/>, where a redirect or the manifest led to. A token is for the server that the app names:
	/// another one does not get it. HttpClient and the native component also leave it out when they follow a redirect.
	/// </summary>
	public Dictionary<string, string> GetHeadersFor(Uri url)
	{
		var isOnTheSameServer = Uri.Compare(appUrl, url, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) is 0;
		return headers
			.Where(header => isOnTheSameServer || !string.Equals(header.Key, "Authorization", StringComparison.OrdinalIgnoreCase))
			.ToDictionary();
	}
}
