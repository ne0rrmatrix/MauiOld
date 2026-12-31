namespace CommunityToolkit.Maui.PlayReady;

/// <summary>Creates the clients for what the managed side downloads: manifests, captions and licenses.</summary>
static class DownloadClient
{
	// All of them are far smaller. HttpClient would take up to 2 GB into memory.
	const long maximumContentBytes = 64 * 1024 * 1024;

	public static HttpClient Create(TimeSpan timeout) => new() { Timeout = timeout, MaxResponseContentBufferSize = maximumContentBytes };
}
