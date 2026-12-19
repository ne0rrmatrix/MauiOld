using CommunityToolkit.Maui.Core;
using Xunit;

namespace CommunityToolkit.Maui.UnitTests.Views;

public class DrmSchemeTests
{
	[Fact]
	public void DrmScheme_UnknownIsZero()
	{
		// Act
		var value = (int)default(DrmScheme);

		// Assert
		Assert.Equal(0, value);
		Assert.Equal(DrmScheme.Unknown, default);
	}

	[Theory]
	[InlineData(DrmScheme.Unknown, 0)]
	[InlineData(DrmScheme.Widevine, 1)]
	[InlineData(DrmScheme.PlayReady, 2)]
	[InlineData(DrmScheme.FairPlay, 3)]
	public void DrmScheme_EachSchemeKeepsItsNumber(DrmScheme scheme, int expectedNumber)
	{
		// Act
		var number = (int)scheme;

		// Assert
		Assert.Equal(expectedNumber, number);
	}

	[Fact]
	public void DrmScheme_CountIsFour()
	{
		// Act
		var values = Enum.GetValues<DrmScheme>();

		// Assert
		Assert.Equal(4, values.Length);
	}

	[Theory]
	[InlineData("Unknown", DrmScheme.Unknown)]
	[InlineData("Widevine", DrmScheme.Widevine)]
	[InlineData("PlayReady", DrmScheme.PlayReady)]
	[InlineData("FairPlay", DrmScheme.FairPlay)]
	public void DrmScheme_XamlNamesParseToTheirScheme(string name, DrmScheme expectedScheme)
	{
		// Act
		var scheme = Enum.Parse<DrmScheme>(name);

		// Assert
		Assert.Equal(expectedScheme, scheme);
	}
}