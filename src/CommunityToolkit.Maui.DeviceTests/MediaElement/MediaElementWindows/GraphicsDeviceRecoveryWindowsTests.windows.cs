using CommunityToolkit.Maui.PlayReady;

namespace CommunityToolkit.Maui.DeviceTests;

[Category(TestCategory.ProtectedMediaWindows)]
public class GraphicsDeviceRecoveryWindowsTests
{
	const int deviceRemoved = unchecked((int)0x887A0005);

	readonly GraphicsDeviceRecovery recovery = new();

	[Theory]
	[InlineData(0x887A0005, true)]
	[InlineData(0x887A0006, true)]
	[InlineData(0x887A0007, true)]
	[InlineData(0x887A0020, true)]
	[InlineData(0x8004CD12, true)]
	[InlineData(0x8004DD2E, true)]
	[InlineData(0xC00D426A, false)]
	[InlineData(0x80704005, false)]
	public void MediaOpensAgainOnlyWhenTheGraphicsDeviceWasLost(uint errorCode, bool isExpected)
	{
		// Act
		var shouldOpenAgain = recovery.TryBeginAttempt(unchecked((int)errorCode), 100_000);

		// Assert
		Assert.Equal(isExpected, shouldOpenAgain);
	}

	[Fact]
	public void ADeviceThatIsLostAgainAndAgainFailsTheMediaAfterThreeAttempts()
	{
		// Act
		var attempts = Enumerable.Range(0, 5).Select(index => recovery.TryBeginAttempt(deviceRemoved, 100_000 + (index * 4_000))).ToList();

		// Assert
		Assert.Equal([true, true, true, false, false], attempts);
	}

	[Fact]
	public void LossesThatAreFarApartAreEachRecoveredFrom()
	{
		// Act
		var attempts = Enumerable.Range(0, 6).Select(index => recovery.TryBeginAttempt(deviceRemoved, 100_000 + (index * 61_000))).ToList();

		// Assert
		Assert.All(attempts, Assert.True);
	}
}
