using CommunityToolkit.Maui.PlayReady;

namespace CommunityToolkit.Maui.DeviceTests;

// How the CommunityToolkit.Maui.MediaElement.PlayReady package chooses the quality of the video from the downloads its native player measured
[Category(TestCategory.ProtectedMediaWindows)]
public class VideoQualitySelectorWindowsTests
{
	[Theory]
	[InlineData(5, new[] { 5 })]
	[InlineData(4, new[] { 3, 4, 5 })]
	[InlineData(2, new[] { 2, 3, 4, 5 })]
	public void AfterTheLicenseDidNotAllowAQualityTheOnesAboveTheNextLowerTierAreAvoided(int failedIndex, int[] expectedIndices)
	{
		// Arrange
		(int, int)[] sizes = [(640, 268), (1024, 428), (1280, 536), (1600, 670), (1920, 804), (3840, 1608)];

		// Act
		var indices = AdaptiveVideoQuality.GetIndicesToAvoid(sizes, failedIndex);

		// Assert
		Assert.Equal(expectedIndices, indices);
	}

	[Fact]
	public void QualitiesWithoutASizeAreAvoidedFromTheOneThatTheLicenseDidNotAllow()
	{
		// Arrange
		(int, int)[] sizes = [(0, 0), (0, 0), (0, 0), (0, 0)];

		// Act
		var indices = AdaptiveVideoQuality.GetIndicesToAvoid(sizes, failedIndex: 2);

		// Assert
		Assert.Equal([2, 3], indices);
	}

	static readonly TimeSpan largeBuffer = TimeSpan.FromSeconds(30);
	static readonly TimeSpan smallBuffer = TimeSpan.FromSeconds(3);

	readonly VideoQualitySelector selector = new([500_000, 1_000_000, 2_000_000, 4_000_000]);
	ulong downloadedBytes;
	ulong downloadMilliseconds;

	// Downloads for one second at this speed, and returns the quality that plays next
	int GetNextIndex(int currentIndex, int bitsPerSecond, TimeSpan buffered)
	{
		downloadedBytes += (ulong)bitsPerSecond / 8;
		downloadMilliseconds += 1000;
		return selector.TryGetNextIndex(currentIndex, downloadedBytes, downloadMilliseconds, buffered, out var nextIndex) ? nextIndex : currentIndex;
	}

	[Theory]
	[InlineData(20_000_000, 3)]
	[InlineData(3_000_000, 2)]
	[InlineData(1_500_000, 1)]
	[InlineData(600_000, 0)]
	public void AFastConnectionPlaysTheBestQualityItCarriesWithRoomToSpare(int bitsPerSecond, int expectedIndex)
	{
		// Act
		var nextIndex = GetNextIndex(0, bitsPerSecond, largeBuffer);

		// Assert
		Assert.Equal(expectedIndex, nextIndex);
	}

	[Fact]
	public void ABetterQualityWaitsUntilEnoughIsBuffered()
	{
		// Act
		var indexWithASmallBuffer = GetNextIndex(0, 20_000_000, smallBuffer);
		var indexWithALargeBuffer = GetNextIndex(0, 20_000_000, largeBuffer);

		// Assert
		Assert.Equal(0, indexWithASmallBuffer);
		Assert.Equal(3, indexWithALargeBuffer);
	}

	[Theory]
	[InlineData(6, 4, 1)]
	[InlineData(6, 2, 0)]
	[InlineData(30, 4, 0)]
	public void ABroadcastThatPlaysCloseToLiveGetsABetterQualityWithLessBuffered(int liveDelaySeconds, int bufferedSeconds, int expectedIndex)
	{
		// Arrange
		var broadcastSelector = new VideoQualitySelector([500_000, 1_000_000], TimeSpan.FromSeconds(liveDelaySeconds));

		// Act
		var hasNextIndex = broadcastSelector.TryGetNextIndex(0, 2_500_000, 1000, TimeSpan.FromSeconds(bufferedSeconds), out var nextIndex);

		// Assert
		Assert.Equal(expectedIndex is not 0, hasNextIndex);
		Assert.Equal(expectedIndex, nextIndex);
	}

	[Fact]
	public void AConnectionThatBecomesSlowKeepsTheQualityOnlyWhileMuchIsBuffered()
	{
		// Arrange
		GetNextIndex(3, 20_000_000, largeBuffer);

		// Act
		var indexWithALargeBuffer = GetNextIndex(3, 1_000_000, largeBuffer);
		var indexWithASmallBuffer = GetNextIndex(3, 1_000_000, smallBuffer);

		// Assert
		Assert.Equal(3, indexWithALargeBuffer);
		Assert.Equal(0, indexWithASmallBuffer);
	}

	[Fact]
	public void AConnectionThatStillCarriesTheQualityKeepsIt()
	{
		// Act
		var nextIndex = GetNextIndex(2, 2_200_000, smallBuffer);

		// Assert
		Assert.Equal(2, nextIndex);
	}

	[Fact]
	public void OneFastSecondOnASlowConnectionDoesNotRaiseTheQualityToTheBest()
	{
		// Arrange
		GetNextIndex(0, 600_000, largeBuffer);

		// Act
		var nextIndex = GetNextIndex(0, 10_000_000, largeBuffer);

		// Assert
		Assert.Equal(2, nextIndex);
	}

	[Fact]
	public void ARefusedQualityIsNotChosenAgain()
	{
		// Arrange
		selector.Refuse(3);

		// Act
		var nextIndex = GetNextIndex(0, 20_000_000, largeBuffer);

		// Assert
		Assert.Equal(2, nextIndex);
	}

	[Fact]
	public void ANewSessionThatCountsFromZeroIsMeasuredAgain()
	{
		// Arrange
		GetNextIndex(3, 20_000_000, largeBuffer);
		downloadedBytes = downloadMilliseconds = 0;

		// Act
		var nextIndex = GetNextIndex(3, 600_000, smallBuffer);

		// Assert
		Assert.Equal(0, nextIndex);
	}
}
