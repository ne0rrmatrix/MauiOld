using AVFoundation;
using Foundation;
using Microsoft.Extensions.Logging;

namespace CommunityToolkit.Maui.Core;

/// <summary>
/// Delegate for <see cref="AVContentKeySession"/> that handles FairPlay Streaming
/// SPC/CKC key exchange using the modern <c>AVContentKeySession</c> API (iOS 11.2+).
/// </summary>
sealed class FairPlayContentKeySessionDelegate(
	Uri licenseServerUri,
	Uri certificateUri,
	IDictionary<string, string> licenseRequestHeaders,
	ILogger logger) : AVContentKeySessionDelegate
{
	const string errorDomain = "CommunityToolkit.Maui.MediaElement.FairPlay";

	readonly HttpClient httpClient = new();

	// AVFoundation calls these overrides on the key session's dispatch queue and waits for no result, so async void is the only way to await the
	// key exchange here. HandleKeyRequestAsync catches every exception: none can reach the queue.

	/// <summary>
	/// Called when the content key session needs a new content key.
	/// Performs the SPC/CKC handshake.
	/// </summary>
	public override async void DidProvideContentKeyRequest(
		AVContentKeySession session,
		AVContentKeyRequest keyRequest) => await HandleKeyRequestAsync(keyRequest).ConfigureAwait(false);

	/// <summary>
	/// Called when a content key needs to be renewed.
	/// </summary>
	public override async void DidProvideRenewingContentKeyRequest(
		AVContentKeySession session,
		AVContentKeyRequest keyRequest) => await HandleKeyRequestAsync(keyRequest).ConfigureAwait(false);

	async Task HandleKeyRequestAsync(AVContentKeyRequest keyRequest)
	{
		try
		{
			using var certificateRequest = new HttpRequestMessage(HttpMethod.Get, certificateUri);
			var certificate = await SendAndReadBytesAsync(certificateRequest, "the FairPlay application certificate").ConfigureAwait(false);

			// The content ID is the key request's identifier without its skd:// scheme
			var identifier = keyRequest.Identifier?.ToString() ?? string.Empty;
			var contentId = identifier.StartsWith("skd://", StringComparison.OrdinalIgnoreCase) ? identifier["skd://".Length..] : identifier;

			var spc = await RequestSpcAsync(keyRequest, NSData.FromArray(certificate), string.IsNullOrEmpty(contentId) ? null : NSData.FromString(contentId, NSStringEncoding.UTF8)).ConfigureAwait(false);

			using var content = new ByteArrayContent(spc);
			content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
			using var licenseRequest = new HttpRequestMessage(HttpMethod.Post, licenseServerUri) { Content = content };
			foreach (var (name, value) in licenseRequestHeaders)
			{
				licenseRequest.Headers.TryAddWithoutValidation(name, value);
			}

			var ckc = await SendAndReadBytesAsync(licenseRequest, "the FairPlay license (CKC)").ConfigureAwait(false);
			keyRequest.Process(AVContentKeyResponse.Create(NSData.FromArray(ckc)));
		}
		catch (Exception ex)
		{
			FailKeyRequest(keyRequest, ex);
		}
	}

	static Task<byte[]> RequestSpcAsync(AVContentKeyRequest keyRequest, NSData certificate, NSData? contentId)
	{
		var spcSource = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

		keyRequest.MakeStreamingContentKeyRequestData(certificate, contentId, null, (spc, error) =>
		{
			if (error is null && spc is not null)
			{
				spcSource.TrySetResult(spc.ToArray());
			}
			else
			{
				spcSource.TrySetException(new InvalidOperationException($"FairPlay could not create the license request (SPC): {error?.LocalizedDescription ?? "no data"}"));
			}
		});

		return spcSource.Task;
	}

	async Task<byte[]> SendAndReadBytesAsync(HttpRequestMessage request, string what)
	{
		using var response = await httpClient.SendAsync(request).ConfigureAwait(false);
		if (!response.IsSuccessStatusCode)
		{
			throw new HttpRequestException($"{request.RequestUri} answered {(int)response.StatusCode} {response.ReasonPhrase} to the request for {what}.", null, response.StatusCode);
		}

		return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
	}

	// A key request that gets no response leaves the item waiting for its key: the error fails the item, which the MediaElement reports as MediaFailed
	void FailKeyRequest(AVContentKeyRequest keyRequest, Exception exception)
	{
		logger.LogError(exception, "The FairPlay key exchange failed: {Message}", exception.Message);

		try
		{
			var userInfo = NSDictionary.FromObjectAndKey(new NSString(exception.Message), NSError.LocalizedDescriptionKey);
			// Process(NSError) is processContentKeyResponseError:
			keyRequest.Process(new NSError(new NSString(errorDomain), 0, userInfo));
		}
		catch (Exception ex)
		{
			logger.LogError(ex, "The failure of the FairPlay key exchange could not be reported to AVFoundation");
		}
	}

	/// <inheritdoc/>
	protected override void Dispose(bool disposing)
	{
		if (disposing)
		{
			httpClient.Dispose();
		}

		base.Dispose(disposing);
	}
}