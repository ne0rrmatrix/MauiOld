namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// Decides whether media that failed because Windows took its graphics device away should open again: after a driver update, a driver that hung,
/// a graphics card that was removed, or hardware DRM that was reset because the PC slept.
/// </summary>
sealed class GraphicsDeviceRecovery
{
	const int maximumAttempts = 3;

	// DXGI_ERROR_DEVICE_REMOVED, DXGI_ERROR_DEVICE_HUNG, DXGI_ERROR_DEVICE_RESET and DXGI_ERROR_DRIVER_INTERNAL_ERROR
	const int deviceRemoved = unchecked((int)0x887A0005);
	const int deviceHung = unchecked((int)0x887A0006);
	const int deviceReset = unchecked((int)0x887A0007);
	const int driverFailed = unchecked((int)0x887A0020);

	// DRM_E_TEE_INVALID_HWDRM_STATE
	internal const int HardwareDrmReset = unchecked((int)0x8004CD12);

	// DRM_OEM_E_ASD_ACTIVE_DISPLAY_FAIL: how old AMD drivers report the same when the PC sleeps or a display is connected
	internal const int HardwareDrmResetByAmdDriver = unchecked((int)0x8004DD2E);

	// A device that is lost again and again would otherwise open the media forever
	static readonly TimeSpan timeUntilALossIsForgotten = TimeSpan.FromMinutes(1);

	int attemptCount;
	long lastAttemptTickCount;

	/// <summary>Whether <paramref name="errorCode"/> says that the graphics device, and not the media, is the reason of a failure.</summary>
	public static bool IsDeviceLost(int errorCode) => errorCode is deviceRemoved or deviceHung or deviceReset or driverFailed or HardwareDrmReset or HardwareDrmResetByAmdDriver;

	/// <summary>Returns whether the media should open again now, and counts the attempt.</summary>
	/// <param name="errorCode">What the media failed with.</param>
	/// <param name="tickCount">The current time, as <see cref="Environment.TickCount64"/> gives it.</param>
	public bool TryBeginAttempt(int errorCode, long tickCount)
	{
		if (!IsDeviceLost(errorCode))
		{
			return false;
		}

		if (tickCount - lastAttemptTickCount > timeUntilALossIsForgotten.TotalMilliseconds)
		{
			attemptCount = 0;
		}

		if (attemptCount is maximumAttempts)
		{
			return false;
		}

		attemptCount++;
		lastAttemptTickCount = tickCount;
		return true;
	}
}
