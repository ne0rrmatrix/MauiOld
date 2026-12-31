namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// Says what the error codes of the native PlayReady component mean.
/// </summary>
static class PlayReadyError
{
	// MF_E_NET_READ: the native component could not download a part of the media, even after retrying
	const int mediaDownloadFailed = unchecked((int)0xC00D426A);

	// MF_E_NETWORK_RESOURCE_FAILURE: the license server gave no answer, even after asking again
	const int licenseServerNotReached = unchecked((int)0xC00D4268);

	// MF_E_UNSUPPORTED_FORMAT: the native component cannot play what the media's initialization segment describes
	const int mediaFormatNotSupported = unchecked((int)0xC00D3E98);

	// MF_E_LICENSE_REQUIRED: the media was not encrypted when it opened, but is now
	const int mediaBecameEncrypted = unchecked((int)0xC00D714A);

	// MF_E_INVALID_FORMAT: with hardware DRM, what HEVC with 10 bits per color fails with
	const int mediaFormatInvalid = unchecked((int)0xC00D3E8C);

	// MF_E_TOPO_CODEC_NOT_FOUND
	const int decoderMissing = unchecked((int)0xC00D5212);

	// MF_TYPE_ERR: the content decryption module did not accept the license
	const int licenseRejected = unchecked((int)0x80704005);

	// DRM_E_LICENSE_NOT_FOUND: the license that the server gave does not have the key that was asked for
	const int licenseMissing = unchecked((int)0x80041103);

	// E_FAIL: the native component could not start, and LastLicenseError says why
	const int nativePlayerMissing = unchecked((int)0x80004005);

	// DRM_E_LICENSE_EXPIRED and DRM_E_LICENSE_REALTIME_EXPIRED
	const int licenseExpired = unchecked((int)0x8004C009);
	const int licenseExpiredDuringPlayback = unchecked((int)0x8004C084);

	// DRM_E_INVALID_LICENSE: also what a license with an output protection that Windows does not know fails with
	const int licenseInvalid = unchecked((int)0x8004C006);

	// The errors of Windows' output protection manager (ERROR_GRAPHICS_OPM_...). ERROR_GRAPHICS_OPM_NOT_SUPPORTED, the first one, is what a license
	// without the play enabler for unknown outputs fails with on every display that Windows cannot identify, also when it asks for no protection
	const int firstOutputProtectionError = unchecked((int)0xC0262500);
	const int lastOutputProtectionError = unchecked((int)0xC02625FF);

	// MF_E_POLICY_UNSUPPORTED: the display does not have the version of HDCP that the license requires
	const int outputPolicyNotSupported = unchecked((int)0xC00D7159);

	// MF_E_TRANSFORM_STREAM_INVALID_RESOLUTION: the video has more pixels than the license allows to decode
	const int resolutionNotAllowed = unchecked((int)0xC00D6D79);

	// DRM_E_TEE_OUTPUT_PROTECTION_REQUIREMENTS_NOT_MET: the same with hardware DRM
	const int hardwareOutputProtectionNotSupported = unchecked((int)0x8004CD22);

	// MSPR_E_HWDRM_NOT_SUPPORTED: the server refused the license for software DRM, and this PC has no hardware DRM
	const int hardwareDrmMissing = unchecked((int)0x8004B8CE);

	// MSPR_E_CERTIFICATE_SECURITY_LEVEL_TOO_LOW: with hardware DRM, what audio whose license requires SL3000 fails with
	const int securityLevelTooLow = unchecked((int)0x8004B821);

	// HRESULT_FROM_WIN32(ERROR_TIMEOUT): the native component saw no picture of media that plays with hardware DRM
	const int hardwareDrmStalled = unchecked((int)0x800705B4);

	static bool IsOutputProtectionError(int errorCode) => errorCode is (>= firstOutputProtectionError and <= lastOutputProtectionError) or outputPolicyNotSupported or hardwareOutputProtectionNotSupported;

	/// <summary>Whether a license allows less than the video or its display has: another quality of the video can still play.</summary>
	public static bool IsRestrictionOfALicense(int errorCode) => errorCode is resolutionNotAllowed or licenseInvalid || IsOutputProtectionError(errorCode);

	/// <summary>Whether a broadcast that opened without encryption, for example in an advertisement, goes on encrypted. Windows only adds the decryption when media opens.</summary>
	public static bool HasBroadcastBecomeEncrypted(int errorCode) => errorCode is mediaBecameEncrypted;

	/// <summary>Whether the license has expired. Software DRM plays on then, hardware DRM stops.</summary>
	public static bool IsLicenseExpired(int errorCode) => errorCode is licenseExpired or licenseExpiredDuringPlayback;

	/// <summary>Gets the text for the app: why the license server refused the license, when that failed the media, or else what the error code means.</summary>
	public static string GetMessage(int errorCode, string? licenseError) => (errorCode, licenseError) switch
	{
		(hardwareDrmMissing, string error) => $"{error.TrimEnd('.')}. If the license requires hardware DRM (SL3000): this PC does not support it.",
		(licenseRejected or licenseServerNotReached or nativePlayerMissing, string error) => error,
		// The server can have refused the license for a better quality long before, which does not fail the media
		_ => GetMessage(errorCode),
	};

	/// <summary>Gets the text for the app, with the error code, which says exactly what Windows reported.</summary>
	public static string GetMessage(int errorCode) => $"{Describe(errorCode)} (0x{unchecked((uint)errorCode):X8})";

	static string Describe(int errorCode) => errorCode switch
	{
		mediaDownloadFailed => "A part of the media could not be downloaded.",
		licenseServerNotReached => "The PlayReady license server could not be reached.",
		mediaFormatNotSupported => "The PlayReady player for Windows cannot play this media. It plays H.264 and HEVC video and AAC audio that are encrypted with cenc or cbcs.",
		mediaFormatInvalid => "Windows does not accept the format of the media. HEVC video with 10 bits per color is known to fail with hardware DRM (SL3000) on some PCs.",
		decoderMissing => "Windows has no decoder for the media. HEVC video needs the HEVC Video Extensions from the Microsoft Store.",
		licenseRejected => "Windows did not accept the PlayReady license of the media.",
		licenseMissing => "The license server gave no PlayReady license for one of the keys of the media.",
		licenseExpired or licenseExpiredDuringPlayback => "The PlayReady license of the media has expired.",
		licenseInvalid => "The PlayReady license of the media is not valid, or it requires a protection that Windows does not support, such as HDCP type 1.",
		resolutionNotAllowed => "The PlayReady license of the media does not allow a video of this size, and the media has no smaller one.",
		hardwareDrmMissing => "The PlayReady license of the media requires hardware DRM (SL3000), which this PC does not support.",
		securityLevelTooLow => "The PlayReady license of the media requires a higher security level than Windows has for it. Hardware DRM (SL3000) protects only the video: the audio needs a key of its own, whose license allows software DRM (SL2000).",
		GraphicsDeviceRecovery.HardwareDrmReset or GraphicsDeviceRecovery.HardwareDrmResetByAmdDriver => "Windows reset the hardware DRM of the graphics device, for example because the PC slept or a display was connected. Open the media again.",
		_ when GraphicsDeviceRecovery.IsDeviceLost(errorCode) => "Windows lost the graphics device that plays the media, for example because its driver failed or was updated. Open the media again.",
		hardwareDrmStalled => "Windows accepted the PlayReady license for hardware DRM (SL3000), but does not play the media. This is known to happen on some PCs when the audio is encrypted with cenc.",
		_ when IsOutputProtectionError(errorCode) => "The PlayReady license of the media does not allow it to play on this display, because Windows cannot protect the video on its way there. The display may not support HDCP, or it may be the display of a virtual machine or a remote session.",
		_ => "The native PlayReady component failed. It writes its diagnostics to the debugger output.",
	};
}
