using AVFoundation;
using Foundation;
using Microsoft.Extensions.Logging;

namespace CommunityToolkit.Maui.Core;

/// <summary>
/// Delegate for <see cref="AVContentKeySession"/> that handles FairPlay Streaming
/// SPC/CKC key exchange using the modern <c>AVContentKeySession</c> API (iOS 11.2+).
/// </summary>
/// <remarks>
/// The exchange follows the common FairPlay key server protocol: the application certificate is downloaded (GET, DER) once per
/// source, and each SPC is POSTed raw as <c>application/octet-stream</c> with the license request headers. The response is the raw CKC.
/// </remarks>
sealed class FairPlayContentKeySessionDelegate(
	Uri licenseServerUri,
	Uri certificateUri,
	IReadOnlyDictionary<string, string> licenseRequestHeaders,
	ILogger logger) : AVContentKeySessionDelegate
{
	const string errorDomain = "CommunityToolkit.Maui.MediaElement.FairPlay";

	readonly HttpClient httpClient = new();
	readonly Lock certificateLock = new();

	// Every key request of the source (one per key, and each renewal) needs the same certificate: it is downloaded once. A download that
	// failed is not kept, so the next key request tries again.
	Task<byte[]>? certificateTask;
	volatile bool isDisposed;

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
			var certificate = await GetCertificateAsync().ConfigureAwait(false);

			// The content ID is the key request's identifier without its skd:// scheme
			var identifier = keyRequest.Identifier?.ToString() ?? string.Empty;
			var contentId = identifier.StartsWith("skd://", StringComparison.OrdinalIgnoreCase) ? identifier["skd://".Length..] : identifier;

			var spc = await RequestSpcAsync(keyRequest, NSData.FromArray(certificate), string.IsNullOrEmpty(contentId) ? null : NSData.FromString(contentId, NSStringEncoding.UTF8)).ConfigureAwait(false);

			using var content = new ByteArrayContent(spc);
			content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
			using var licenseRequest = new HttpRequestMessage(HttpMethod.Post, licenseServerUri) { Content = content };
			foreach (var (name, value) in licenseRequestHeaders)
			{
				// Content headers, such as the Content-Type that some key servers require, belong to the content of the request. Remove
				// throws for a name that the content does not take, which NonValidated.Contains never does
				if (licenseRequest.Headers.TryAddWithoutValidation(name, value))
				{
					continue;
				}

				if (content.Headers.NonValidated.Contains(name))
				{
					content.Headers.Remove(name);
				}

				if (!content.Headers.TryAddWithoutValidation(name, value))
				{
					logger.LogWarning("The FairPlay license request header {HeaderName} is left out: it is not a valid request or content header", name);
				}
			}

			var ckc = await SendAndReadBytesAsync(licenseRequest, "the FairPlay license (CKC)").ConfigureAwait(false);
			keyRequest.Process(AVContentKeyResponse.Create(NSData.FromArray(ckc)));
		}
		catch (Exception) when (isDisposed)
		{
			// The source was replaced or the handler disconnected during the exchange: the key session is gone and nothing waits for this key
			logger.LogDebug("A FairPlay key exchange ended because its source was released");
		}
		catch (Exception ex)
		{
			FailKeyRequest(keyRequest, ex);
		}
	}

	Task<byte[]> GetCertificateAsync()
	{
		lock (certificateLock)
		{
			if (certificateTask is null || certificateTask.IsFaulted || certificateTask.IsCanceled)
			{
				certificateTask = DownloadCertificateAsync();
			}

			return certificateTask;
		}

		async Task<byte[]> DownloadCertificateAsync()
		{
			using var certificateRequest = new HttpRequestMessage(HttpMethod.Get, certificateUri);
			return await SendAndReadBytesAsync(certificateRequest, "the FairPlay application certificate").ConfigureAwait(false);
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
			// The path, query and user information of a license or certificate URL can carry a token: the message, which is logged and
			// reaches MediaFailed, names the server only
			var server = request.RequestUri is Uri uri ? $"{uri.Scheme}://{uri.Authority}" : null;
			throw new HttpRequestException($"{server} answered {(int)response.StatusCode} {response.ReasonPhrase} to the request for {what}.", null, response.StatusCode);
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
			isDisposed = true;
			httpClient.Dispose();
		}

		base.Dispose(disposing);
	}
}