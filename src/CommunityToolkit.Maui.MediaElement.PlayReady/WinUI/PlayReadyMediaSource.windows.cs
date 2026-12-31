namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// The media that a <see cref="PlayReadyPlayerElement"/> opens.
/// </summary>
sealed record PlayReadyMediaSource
{
	/// <summary>Gets the address of the DASH manifest.</summary>
	public required Uri ManifestUrl { get; init; }

	/// <summary>Gets the address of the PlayReady license server.</summary>
	public required Uri LicenseServerUrl { get; init; }

	/// <summary>Gets the HTTP headers of the license requests, for example the token of the DRM provider.</summary>
	public IReadOnlyDictionary<string, string> LicenseRequestHeaders { get; init; } = new Dictionary<string, string>();

	/// <summary>Gets the HTTP headers of the requests for the manifest and the segments.</summary>
	public IReadOnlyDictionary<string, string> MediaRequestHeaders { get; init; } = new Dictionary<string, string>();
}
