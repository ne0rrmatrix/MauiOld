using CommunityToolkit.Maui.Core;
using Xunit;

namespace CommunityToolkit.Maui.UnitTests.Views;

public class DrmConfigurationTests
{
	[Fact]
	public void DrmConfiguration_StartsWithTheUnknownSchemeAndWithoutUrlsOrHeaders()
	{
		// Act
		var config = new DrmConfiguration();

		// Assert
		Assert.Equal(DrmScheme.Unknown, config.Scheme);
		Assert.Null(config.LicenseServerUrl);
		Assert.Empty(config.LicenseRequestHeaders);
		Assert.Null(config.FairPlayCertificateUrl);
	}

	[Fact]
	public void DrmConfiguration_LicenseServerUrlKeepsTheUrlItIsGiven()
	{
		// Act
		var config = new DrmConfiguration
		{
			LicenseServerUrl = new Uri("https://license.example.com/wv/acquire")
		};

		// Assert
		Assert.NotNull(config.LicenseServerUrl);
		Assert.Equal("https://license.example.com/wv/acquire", config.LicenseServerUrl.AbsoluteUri);
	}

	[Theory]
	[InlineData(DrmScheme.Widevine)]
	[InlineData(DrmScheme.PlayReady)]
	[InlineData(DrmScheme.FairPlay)]
	public void DrmConfiguration_SchemeRoundTrip(DrmScheme scheme)
	{
		// Act
		var config = new DrmConfiguration { Scheme = scheme };

		// Assert
		Assert.Equal(scheme, config.Scheme);
	}

	[Fact]
	public void DrmConfiguration_LicenseRequestHeadersCanBeAdded()
	{
		// Arrange
		var config = new DrmConfiguration();

		// Act
		config.LicenseRequestHeaders["Authorization"] = "Bearer test-token";
		config.LicenseRequestHeaders["X-Custom-Header"] = "custom-value";

		// Assert
		Assert.Equal(2, config.LicenseRequestHeaders.Count);
		Assert.Equal("Bearer test-token", config.LicenseRequestHeaders["Authorization"]);
		Assert.Equal("custom-value", config.LicenseRequestHeaders["X-Custom-Header"]);
	}

	[Fact]
	public void DrmConfiguration_LicenseRequestHeadersIsEmptyByDefault()
	{
		// Act
		var config = new DrmConfiguration();

		// Assert
		Assert.Empty(config.LicenseRequestHeaders);
	}

	[Fact]
	public void DrmConfiguration_UrlsCanBeSetFromXaml()
	{
		// Arrange
		const string xaml = """
			<toolkit:DrmConfiguration xmlns:toolkit="http://schemas.microsoft.com/dotnet/2022/maui/toolkit"
			                          Scheme="FairPlay"
			                          LicenseServerUrl="https://license.example.com/"
			                          FairPlayCertificateUrl="https://license.example.com/fairplay.cer" />
			""";

		// Act
		var config = Microsoft.Maui.Controls.Xaml.Extensions.LoadFromXaml(new DrmConfiguration(), xaml);

		// Assert
		Assert.Equal(DrmScheme.FairPlay, config.Scheme);
		Assert.Equal(new Uri("https://license.example.com/"), config.LicenseServerUrl);
		Assert.Equal(new Uri("https://license.example.com/fairplay.cer"), config.FairPlayCertificateUrl);
	}
}