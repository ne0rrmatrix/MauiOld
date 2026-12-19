using AndroidX.Media3.Common;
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
	// Player.STATE_READY
	const int readyState = 3;

	static readonly Java.Util.UUID playReadyUuid = Java.Util.UUID.FromString("9a04f079-9840-4286-ab92-e65be0885f95")!;

	[Fact]
	public async Task FairPlaySourceFailsInsteadOfPlaying()
	{
		// Act & Assert
		await AssertSchemeFailsTheSourceAsync(DrmScheme.FairPlay, "FairPlay is not supported on Android");
	}

	[Fact]
	public async Task PlayReadySourceFailsOnADeviceWithoutPlayReady()
	{
		// Arrange
		Skip.If(Android.Media.MediaDrm.IsCryptoSchemeSupported(playReadyUuid), "This device can decrypt PlayReady.");

		// Act & Assert
		await AssertSchemeFailsTheSourceAsync(DrmScheme.PlayReady, "PlayReady is not supported on this device");
	}

	[Fact]
	public async Task WidevineSourceWithClearMediaPlays()
	{
		// Arrange
		Skip.IfNot(Android.Media.MediaDrm.IsCryptoSchemeSupported(widevineUuid), "This device cannot decrypt Widevine.");

		using var server = new LoopbackHttpServer(new Dictionary<string, (byte[], string)> { ["/tone.wav"] = (await ReadAssetAsync(toneAsset), "audio/wav") });
		SetupProbeBuilder();
		var mediaElement = await CreateMediaElementAsync(element => element.Source = CreateSource(server, DrmScheme.Widevine));
		using var recorder = new MediaElementRecorder(mediaElement);

		await HostAsync(mediaElement, async _ =>
		{
			// Act
			await WaitUntilLoadedAsync(mediaElement, recorder);

			// Assert
			Assert.Equal(toneDuration, mediaElement.Duration);
			Assert.Empty(recorder.FailureMessages);
		});
	}

	[Theory]
	[InlineData(MimeTypes.AudioAac, "audio")]
	[InlineData(MimeTypes.VideoH264, "video")]
	public async Task EncryptedMediaWithoutADrmConfigurationFailsInsteadOfPlayingBlackAndSilent(string mimeType, string expectedTrackType)
	{
		// Act & Assert
		await AssertUndecryptableTrackFailsTheSourceAsync(server => new UriMediaSource { Uri = server.GetUri("/tone.wav") }, mimeType,
			$"The {expectedTrackType} of the media is encrypted, and the source has no {nameof(DrmConfiguration)}");
	}

	[Fact]
	public async Task MediaThatItsDrmSchemeCannotDecryptFailsInsteadOfPlayingBlackAndSilent()
	{
		// Arrange
		Skip.IfNot(Android.Media.MediaDrm.IsCryptoSchemeSupported(widevineUuid), "This device cannot decrypt Widevine.");

		// Act & Assert
		await AssertUndecryptableTrackFailsTheSourceAsync(server => CreateSource(server, DrmScheme.Widevine), MimeTypes.VideoH264,
			"The video of the media is encrypted and cannot be decrypted with the Widevine DRM scheme");
	}

	// An adaptive source often has a quality that the device cannot decrypt (one that needs a hardware DRM level) next to ones that it can
	[Fact]
	public async Task MediaWithATrackThatTheDeviceCanDecryptPlaysDespiteOneThatItCannot()
	{
		// Arrange
		using var server = new LoopbackHttpServer(new Dictionary<string, (byte[], string)> { ["/tone.wav"] = (await ReadAssetAsync(toneAsset), "audio/wav") });
		var heldResponse = server.HoldResponses("/tone.wav");
		SetupProbeBuilder();
		var mediaElement = await CreateMediaElementAsync(element => element.Source = MediaSource.FromUri(server.GetUri("/tone.wav")));
		using var recorder = new MediaElementRecorder(mediaElement);

		await HostAsync(mediaElement, async handler =>
		{
			await WaitUntilAsync(() => server.HasRequest("GET", "/tone.wav"), "The media was never requested.");

			// Act
			handler.Manager!.OnTracksChanged(CreateTracks(MimeTypes.VideoH264, C.FormatUnsupportedDrm, C.FormatHandled));
			heldResponse.SetResult();
			await WaitUntilLoadedAsync(mediaElement, recorder);

			// Assert
			Assert.Equal(toneDuration, mediaElement.Duration);
			Assert.Empty(recorder.FailureMessages);
		});
	}

	// The test hands the manager the tracks that Media3 reports for encrypted media while the response is held, so the media never opens by itself
	async Task AssertUndecryptableTrackFailsTheSourceAsync(Func<LoopbackHttpServer, UriMediaSource> createSource, string mimeType, string expectedMessage)
	{
		using var server = new LoopbackHttpServer(new Dictionary<string, (byte[], string)> { ["/tone.wav"] = (await ReadAssetAsync(toneAsset), "audio/wav") });
		server.HoldResponses("/tone.wav");
		SetupProbeBuilder();
		var mediaElement = await CreateMediaElementAsync(element => element.Source = createSource(server));
		using var recorder = new MediaElementRecorder(mediaElement);

		await HostAsync(mediaElement, async handler =>
		{
			await WaitUntilAsync(() => server.HasRequest("GET", "/tone.wav"), "The media was never requested.");
			var manager = handler.Manager!;

			manager.OnTracksChanged(CreateTracks(mimeType, C.FormatUnsupportedDrm));

			Assert.Contains(expectedMessage, Assert.Single(recorder.FailureMessages));
			Assert.Equal(MediaElementState.Failed, mediaElement.CurrentState);
			Assert.Equal(0, GetPlayer(mediaElement).MediaItemCount);

			// Media3 can report the ready state that it queued together with the tracks after the manager stopped the player
			manager.OnPlayerStateChanged(false, readyState);

			Assert.Equal(MediaElementState.Failed, mediaElement.CurrentState);
			Assert.Equal(0, recorder.OpenedCount);

			mediaElement.Source = MediaSource.FromResource(toneAsset);

			await WaitUntilAsync(() => mediaElement.Duration == toneDuration, "A valid source after the encrypted one was never loaded.");
			Assert.Equal(1, recorder.OpenedCount);
			Assert.Single(recorder.FailureMessages);
		});
	}

	static Tracks CreateTracks(string mimeType, params int[] trackSupport)
	{
		var formats = trackSupport.Select((_, index) => new Format.Builder().SetId(index)!.SetSampleMimeType(mimeType)!.Build()!).ToArray();
		return new Tracks([new Tracks.Group(new TrackGroup(formats), false, trackSupport, new bool[trackSupport.Length])]);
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
