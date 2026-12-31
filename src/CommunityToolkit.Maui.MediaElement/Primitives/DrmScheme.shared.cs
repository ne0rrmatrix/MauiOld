namespace CommunityToolkit.Maui.Core;

/// <summary>
/// Identifies the Digital Rights Management (DRM) system to use for protected media content.
/// </summary>
public enum DrmScheme
{
	/// <summary>No DRM / unknown scheme.</summary>
	Unknown = 0,

	/// <summary>Google Widevine (CENC). Used on Android.</summary>
	Widevine = 1,

	/// <summary>Microsoft PlayReady. Used on Windows, and on the Android devices that support it (Android TV and Fire OS devices, for example; most phones support only Widevine).</summary>
	PlayReady = 2,

	/// <summary>Apple FairPlay Streaming. Used on iOS and Mac Catalyst.</summary>
	FairPlay = 3,
}