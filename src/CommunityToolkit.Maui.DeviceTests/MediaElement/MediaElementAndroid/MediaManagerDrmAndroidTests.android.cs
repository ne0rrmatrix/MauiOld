using CommunityToolkit.Maui.Core;
using CommunityToolkit.Maui.DeviceTests.Runners;
using CommunityToolkit.Maui.Views;

namespace CommunityToolkit.Maui.DeviceTests;

// Media3 plays media that it cannot decrypt without an error, black and silent to its end: a DRM scheme that Android or the device does not
// support must fail the source before anything is loaded. Clear media keeps the tests free of a license server and of the network.
[Category(TestCategory.MediaElementAndroid)]
[Collection(TestCollections.DisableParallelization)]
public class MediaManagerDrmAndroidTests : MediaElementAndroidTestBase
{
	static readonly Java.Util.UUID widevineUuid = Java.Util.UUID.FromString("edef8ba9-79d6-4ace-a3c8-27dcd51d21ed")!;
	static readonly Java.Util.UUID playReadyUuid = Java.Util.UUID.FromString("9a04f079-9840-4286-ab92-e65be0885f95")!;

	[Fact]
	public async Task FairPlaySourceFailsInsteadOfPlaying()
	{
		await AssertSchemeFailsTheSourceAsync(DrmScheme.FairPlay, "FairPlay is not supported on Android");
	}

	[Fact]
	public async Task PlayReadySourceFailsOnADeviceWithoutPlayReady()
	{
		Skip.If(Android.Media.MediaDrm.IsCryptoSchemeSupported(playReadyUuid), "This device can decrypt PlayReady.");

		await AssertSchemeFailsTheSourceAsync(DrmScheme.PlayReady, "PlayReady is not supported on this device");
	}

	[Fact]
	public async Task WidevineSourceWithClearMediaPlays()
	{
		Skip.IfNot(Android.Media.MediaDrm.IsCryptoSchemeSupported(widevineUuid), "This device cannot decrypt Widevine.");

		using var server = new LoopbackHttpServer(new Dictionary<string, (byte[], string)> { ["/tone.wav"] = (await ReadAssetAsync(toneAsset), "audio/wav") });
		SetupProbeBuilder();
		var mediaElement = await CreateMediaElementAsync(element => element.Source = CreateSource(server, DrmScheme.Widevine));
		using var recorder = new MediaElementRecorder(mediaElement);

		await HostAsync(mediaElement, async _ =>
		{
			await WaitUntilLoadedAsync(mediaElement, recorder);

			Assert.Equal(toneDuration, mediaElement.Duration);
			Assert.Empty(recorder.FailureMessages);
		});
	}

	async Task AssertSchemeFailsTheSourceAsync(DrmScheme scheme, string expectedMessage)
	{
		using var server = new LoopbackHttpServer(new Dictionary<string, (byte[], string)> { ["/tone.wav"] = (await ReadAssetAsync(toneAsset), "audio/wav") });
		SetupProbeBuilder();
		var mediaElement = await CreateMediaElementAsync(element => element.Source = CreateSource(server, scheme));
		using var recorder = new MediaElementRecorder(mediaElement);

		await HostAsync(mediaElement, async _ =>
		{
			await WaitUntilAsync(() => recorder.FailureMessages.Count > 0, "MediaFailed was never raised.");

			Assert.Contains(expectedMessage, recorder.FailureMessages[0]);
			Assert.Equal(MediaElementState.Failed, mediaElement.CurrentState);
			Assert.Equal(0, recorder.OpenedCount);
			Assert.False(server.HasRequest("GET", "/tone.wav"));
		});
	}

	static UriMediaSource CreateSource(LoopbackHttpServer server, DrmScheme scheme) => new()
	{
		Uri = server.GetUri("/tone.wav"),
		DrmConfiguration = new DrmConfiguration
		{
			Scheme = scheme,
			LicenseServerUrl = server.GetUri("/license"),
		},
	};
}
