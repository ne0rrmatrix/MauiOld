using System.Xml;
using System.Xml.Linq;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>The XML of a DASH manifest, as the server sent it.</summary>
/// <param name="Root">The <c>MPD</c> element.</param>
/// <param name="Url">The address that the manifest came from, after any redirect. The segments are beside it, not beside the address that the app has.</param>
/// <param name="ServerTime">The time of the server when it answered, or <see langword="null"/> when it does not say.</param>
sealed record DashManifestDocument(XElement Root, Uri Url, DateTimeOffset? ServerTime)
{
	/// <summary>Whether the manifest is that of a broadcast that still goes on.</summary>
	public bool IsLive => (string?)Root.Attribute("type") is "dynamic";

	/// <param name="url">The address of the manifest.</param>
	/// <param name="http">The client that downloads it.</param>
	/// <param name="headers">The headers to send with the request, besides those that <paramref name="http"/> always sends.</param>
	/// <param name="token">Cancels the download.</param>
	/// <exception cref="NotSupportedException">It is not a DASH manifest.</exception>
	public static async Task<DashManifestDocument> DownloadAsync(Uri url, HttpClient http, MediaRequestHeaders? headers, CancellationToken token)
	{
		using var request = new HttpRequestMessage(HttpMethod.Get, url);
		foreach (var (name, value) in headers?.GetHeadersFor(url) ?? [])
		{
			request.Headers.TryAddWithoutValidation(name, value);
		}

		using var response = await http.SendAsync(request, token).ConfigureAwait(false);
		response.EnsureSuccessStatusCode();

		// A stream, not a string: XML states its own encoding, and HttpClient refuses the charset 'utf8' that some servers name
		var root = ParseMpd(await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false));

		// A cache between the server and the player sends the old time again, and says how old it is
		return new(root, response.RequestMessage?.RequestUri ?? url, response.Headers.Date + (response.Headers.Age ?? TimeSpan.Zero));
	}

	static XElement ParseMpd(Stream xml)
	{
		XElement? root = null;
		try
		{
			root = XDocument.Load(xml).Root;
		}
		catch (XmlException)
		{
			// An HLS playlist, for example, is not XML
		}

		return root?.Name.LocalName is "MPD"
			? root
			: throw new NotSupportedException("It is not a DASH manifest. HLS and Smooth Streaming are not supported.");
	}
}
