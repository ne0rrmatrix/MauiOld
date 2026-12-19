using CommunityToolkit.Maui.Core;
using CommunityToolkit.Maui.Views;
using Xunit;

namespace CommunityToolkit.Maui.UnitTests.Views;

public class UriMediaSourceDrmTests
{
	[Fact]
	public void UriMediaSource_DrmConfigurationDefaultsToNull()
	{
		// Act
		var source = new UriMediaSource();

		// Assert
		Assert.Null(source.DrmConfiguration);
	}

	[Fact]
	public void UriMediaSource_CanSetDrmConfiguration()
	{
		// Act
		var source = new UriMediaSource
		{
			Uri = new Uri("https://example.com/video.mp4"),
			DrmConfiguration = new DrmConfiguration
			{
				Scheme = DrmScheme.Widevine,
				LicenseServerUrl = new Uri("https://license.example.com/wv"),
			}
		};

		// Assert
		Assert.NotNull(source.DrmConfiguration);
		Assert.Equal(DrmScheme.Widevine, source.DrmConfiguration.Scheme);
		Assert.Equal("https://license.example.com/wv", source.DrmConfiguration.LicenseServerUrl?.AbsoluteUri);
	}

	[Fact]
	public void UriMediaSource_DrmConfigurationCanIncludeCustomHeaders()
	{
		// Arrange
		var source = new UriMediaSource
		{
			Uri = new Uri("https://example.com/encrypted.mpd"),
			DrmConfiguration = new DrmConfiguration
			{
				Scheme = DrmScheme.PlayReady,
				LicenseServerUrl = new Uri("https://license.example.com/pr"),
			}
		};

		// Act
		source.DrmConfiguration.LicenseRequestHeaders["Authorization"] = "Bearer token123";

		// Assert
		Assert.Single(source.DrmConfiguration.LicenseRequestHeaders);
		Assert.Equal("Bearer token123", source.DrmConfiguration.LicenseRequestHeaders["Authorization"]);
	}

	[Fact]
	public void UriMediaSource_DrmConfigurationTriggersSourceChanged()
	{
		// Arrange
		var source = new UriMediaSource
		{
			Uri = new Uri("https://example.com/video.mp4"),
		};

		var sourceChangedCount = 0;
		source.SourceChanged += (_, _) => sourceChangedCount++;

		// Act
		source.DrmConfiguration = new DrmConfiguration
		{
			Scheme = DrmScheme.PlayReady,
			LicenseServerUrl = new Uri("https://license.example.com/pr"),
		};

		// Assert
		Assert.Equal(1, sourceChangedCount);
	}

	[Fact]
	public void UriMediaSource_DrmConfigurationSettingToNullTriggersSourceChanged()
	{
		// Arrange
		var source = new UriMediaSource
		{
			Uri = new Uri("https://example.com/video.mp4"),
			DrmConfiguration = new DrmConfiguration
			{
				Scheme = DrmScheme.Widevine,
			}
		};

		var sourceChangedCount = 0;
		source.SourceChanged += (_, _) => sourceChangedCount++;

		// Act
		source.DrmConfiguration = null;

		// Assert
		Assert.Equal(1, sourceChangedCount);
	}

	[Fact]
	public void UriMediaSource_DrmConfigurationCanBeSetFromXaml()
	{
		// Arrange
		const string xaml = """
			<toolkit:UriMediaSource xmlns:toolkit="http://schemas.microsoft.com/dotnet/2022/maui/toolkit"
			                        Uri="https://cdn.example.com/movie/manifest.mpd">
			    <toolkit:UriMediaSource.DrmConfiguration>
			        <toolkit:DrmConfiguration Scheme="Widevine" LicenseServerUrl="https://license.example.com/" />
			    </toolkit:UriMediaSource.DrmConfiguration>
			</toolkit:UriMediaSource>
			""";

		// Act
		var source = Microsoft.Maui.Controls.Xaml.Extensions.LoadFromXaml(new UriMediaSource(), xaml);

		// Assert
		Assert.Equal(new Uri("https://cdn.example.com/movie/manifest.mpd"), source.Uri);
		var drmConfiguration = Assert.IsType<DrmConfiguration>(source.DrmConfiguration);
		Assert.Equal(DrmScheme.Widevine, drmConfiguration.Scheme);
		Assert.Equal(new Uri("https://license.example.com/"), drmConfiguration.LicenseServerUrl);
	}
}