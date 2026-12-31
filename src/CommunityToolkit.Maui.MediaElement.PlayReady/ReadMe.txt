.NET MAUI Community Toolkit MediaElement PlayReady

Plays PlayReady-protected DASH media in MediaElement on Windows. On Windows, MediaElement shows its media in a MediaPlayerElement, which cannot render protected media, so this package plays it with the PlayReady CDM of Media Foundation and shows the video, with its own transport controls, in place of the MediaPlayerElement.

On Android, iOS and Mac Catalyst the package does nothing: MediaElement plays protected media there by itself.

## Initializing

Call `UseMauiCommunityToolkitMediaElementPlayReady` after `UseMauiCommunityToolkitMediaElement` in your `MauiProgram.cs` file:

```csharp
using CommunityToolkit.Maui;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.UseMauiCommunityToolkitMediaElement(isAndroidForegroundServiceEnabled: false);

		// Plays PlayReady-protected media on Windows, which needs Windows 10 version 2004 (10.0.19041). An app whose Windows
		// minimum is 10.0.19041 or later can call it without the check.
		if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
		{
			builder.UseMauiCommunityToolkitMediaElementPlayReady();
		}

		return builder.Build();
	}
}
```

Without it, a PlayReady source on Windows raises MediaFailed with a message that names this package.

## Playing protected media

Give the MediaElement a `UriMediaSource` whose `DrmConfiguration` has the PlayReady scheme and the URL of the license server:

```csharp
using CommunityToolkit.Maui.Core;
using CommunityToolkit.Maui.Views;

var drmConfiguration = new DrmConfiguration
{
	Scheme = DrmScheme.PlayReady,
	LicenseServerUrl = new Uri("https://license.example.com/playready"),
};

// Sent with every license request, for example the token of your DRM provider
drmConfiguration.LicenseRequestHeaders["X-AxDRM-Message"] = licenseToken;

var source = new UriMediaSource
{
	Uri = new Uri("https://media.example.com/video/manifest.mpd"),
	DrmConfiguration = drmConfiguration,
};

// Sent with the request for the manifest and with every segment request, to every server that the manifest names. When one of them
// belongs to another company, such as a server for advertisements, sign the URLs instead of sending a token.
// When the request for the manifest is redirected to another server, that server gets every header except Authorization.
source.HttpHeaders["Authorization"] = "Bearer " + accessToken;

mediaElement.Source = source;
```

Play, Pause, Stop, SeekTo, Speed, Volume, ShouldMute, ShouldLoopPlayback, ShouldShowPlaybackControls and Aspect work as they do for other media, and MediaElement reports the state, position, duration and size of the video, MediaOpened, MediaEnded and MediaFailed. Windows plays protected media at speeds from 0.25 to 3.

As for other media, the transport controls have a captions button when the media has captions, and an audio button when it has more than one audio track. Captions are off until the user selects them, and selecting the same captions again turns them off. They are shown in the user's caption style (Windows Settings, Accessibility, Captions). Another audio track opens the media again at the same position, so playback pauses for a few seconds and the state is Buffering meanwhile.

## Playing a protected broadcast

A DASH manifest of a live stream (`type="dynamic"`) opens like any other source. It starts a few seconds behind live and plays until the broadcast ends, which raises MediaEnded.

- Duration is zero. Position counts from the oldest point that the server offered when the media opened, and goes on from there.
- SeekTo stays within what the server still offers: `SeekTo(TimeSpan.Zero)` goes to the oldest point, and a position in the future goes to live.
- Play after a pause goes on from there. When the server has deleted that part meanwhile, it goes to live.
- The transport controls have a LIVE button, which goes back to live and shows with a filled or an open circle whether the viewer is there. The slider covers the part that can still be watched, and the time says how far behind live the viewer is. The texts of the LIVE button are in English.

## Full screen and picture-in-picture

Full screen and picture-in-picture (ShouldAllowPictureInPicture) also work as they do for other media, and a playlist can change between protected and other media in both.

## Requirements

- Windows 10 version 2004 (10.0.19041) or later, x64 or ARM64: on an older version a protected source fails with MediaFailed, and `UseMauiCommunityToolkitMediaElementPlayReady` is marked `[SupportedOSPlatform("windows10.0.19041.0")]`. The PlayReady CDM is part of Windows; the N editions need the Media Feature Pack.
- Apps that use the package from NuGet need nothing else. Building the package from source needs Visual Studio 2022 or later with the "Desktop development with C++" workload, which builds its native component. Without it a build warns with CTMPLAYREADY002 and leaves the component out, so protected media fails with MediaFailed; packing fails with CTMPLAYREADY001, and needs the ARM64 C++ tools (component Microsoft.VisualStudio.Component.VC.Tools.ARM64) as well.

- CommunityToolkit.Maui.MediaElement in the same version as this package. Update both together: a different version can fail protected media.

## Limitations

- Video must be H.264 or HEVC and audio AAC, encrypted with `cenc` or `cbcs`, and the audio and the video with the same one. Other codecs, such as AV1 or Dolby Digital Plus, are not supported. HEVC needs a decoder, which not every PC has: the HEVC Video Extensions from the Microsoft Store. When the media offers both codecs, H.264 plays. HEVC with 8 and with 10 bits per color has been tested, but HDR has not. When the media offers both kinds of encryption, `cenc` plays. For `cbcs` the license server must issue licenses for AES-CBC. Media that the player cannot play raises MediaFailed with a message that says why.
- The player asks for a license for software DRM (security level SL2000) first. When the license server refuses it, the player asks again for hardware DRM (SL3000), which needs a graphics device and a driver that support it. So a server gets two requests for each license that it refuses, and media that has qualities for SL2000 plays in those only, also on a PC with hardware DRM. Without hardware DRM the media fails with MediaFailed.
- Hardware DRM protects only the video. The audio needs a key of its own whose license allows SL2000, or no encryption: with one key for both, the media fails with MediaFailed. On the PC where hardware DRM was tested (an NVIDIA RTX 5080 with a preview version of Windows 11), Windows never starts media with audio encrypted with `cenc`, in Microsoft Edge neither, and does not play HEVC with 10 bits per color. The player then raises MediaFailed, for the audio after 15 seconds. H.264 and 8-bit HEVC video, and audio encrypted with `cbcs`, play there.
- An expired license, a license that the server refuses (with the reason that the server gives) and a display that the license does not allow raise MediaFailed with a message that says so and ends with the error code of Windows. A license can require HDCP, but not HDCP type 1, which also failed with hardware DRM, and only a license with the play enabler for unknown outputs plays on the display of a virtual machine or a remote session. With software DRM, media plays on when its license expires during playback. With hardware DRM, Windows stops it: a broadcast then opens again with a new license, and other media raises MediaFailed.
- When the license allows only the lower qualities of the video, because the better ones have too many pixels for it or need a protection that the display does not have, the media does not fail: it stops for a few seconds, plays on in the lowest quality, and then uses the better ones up to the next lower size (1080p, 720p or SD). With a license for output protection level 270, Windows shows the video with less detail on a display without HDCP.
- On some connections between the PC and the display, screens go black for a moment again and again when protected media opens, and for some minutes afterwards. This was seen on a PC whose two 4K TVs are connected through a KVM switch, where Microsoft Edge does the same with the same media.
- After the first protected video, a process of Windows (mfpmp.exe), which takes about 60 MB, stays until the app ends. The app uses it again for the next videos, but not after a video that failed or whose license allows only the lower qualities: each of those leaves one more process until the app ends. Protected videos that play at the same time need one each.
- Only DASH manifests that address their segments with a SegmentTemplate (`$Number$` or `$Time$`, also with a number format such as `$Number%05d$`, and with a SegmentTimeline or a duration) are supported. Media in one file (SegmentBase) is not. The audio and the video can be cut at different times. The video opens with the Representation of the lowest bandwidth and then adapts to the speed of the connection, among the Representations whose segments start at the same times, of its AdaptationSet and of those that the manifest marks as switchable with it (`urn:mpeg:dash:adaptation-set-switching:2016`). The first Representation of the selected audio AdaptationSet plays. HLS and Smooth Streaming are not supported.
- The audio, the video, each quality and each Period can have a key of its own, and the key can change during the media (key rotation). The player requests a license for each key when it downloads the first segment with it, unless an earlier license included the key. The request contains the PlayReady header of the media or, when that has none for the key, the one in the manifest (`cenc:pssh` or `mspr:pro`), unless it names another key or the algorithm of the other kind of encryption. Without either, the player makes a header with the address of the license server that the app gives. When the license server refuses the key of a better quality, the video plays on in the quality that it has. When it refuses another key, the media plays up to the part that needs it and then fails with MediaFailed. A license is not renewed before it expires.
- When the network or a server fails, what is buffered (about half a minute) plays on while the player asks again. After that the state is Buffering, and the media plays on from there once the network is back. It fails with MediaFailed when it has waited for 30 seconds, or for about 10 to 20 seconds while it opens. A request for a segment that gets no answer for 10 seconds, or one for a license for 15 seconds, counts as failed. The manifest of media that is not live is requested once, and fails the media after 30 seconds. A segment that the server does not have (such as status 404) is asked for four times; without a video segment the media then fails when it gets there, and without an audio segment it plays on without sound. The last segment of a Period without a SegmentTimeline is an exception: its number follows from durations that packagers round, so the media plays on without it.
- A broadcast that gets nothing new for a minute fails with MediaFailed, also when its server still answers. One that starts without encryption, for example in an advertisement, and becomes encrypted later opens again at that point: playback pauses for a few seconds, and the state is Buffering meanwhile. Low-latency streaming (segments that are sent while they are made), licenses inside the stream (scalable key rotation) and manifest patches are not supported; a broadcast that offers low latency or patches also plays without them. Broadcasts have been tested with the public live simulator of the DASH Industry Forum and with a test server that repeats public test media.
- When Windows loses the graphics device (a driver that fails or is updated), or resets hardware DRM because the PC slept or a display was connected, the media opens again at the same position, and the state is Buffering meanwhile. After three times within a minute it fails with MediaFailed. This has only been tested with a simulated loss.
- Media can have several Periods, such as a movie with advertisements, and some or all of them can be unencrypted, as can the start of an encrypted one. Either every Period has audio or none has. Every Period must offer the video in the same codec. The qualities and the audio tracks are those of the longest Period; the other Periods play with what is most like them: the video with the same height or else a similar bandwidth, and the audio with the same name or language. Periods that the manifest only links to (`xlink:href`) are not supported.
- Captions must be WebVTT in fragmented MP4 segments (`wvtt`), not encrypted. TTML (`stpp`) and captions in a single `.vtt` file are not offered in the menu. Their text is shown without the position and the styles of the WebVTT cue.
- The transport controls have no Cast button.
- A license that the server marks as persistent is requested twice each time the media opens, because the player only learns this from the first license. It is removed again when the media closes, or, when the app ended during playback, the next time an app opens protected media: nothing can be played offline. The PlayReady data is kept in %LOCALAPPDATA%\CommunityToolkit.Maui\PlayReady, which all unpackaged apps of a user share.
- It has been tested on x64 and ARM64, also inside MediaElement, with public PlayReady test vectors of Axinom and Microsoft: H.264 and HEVC video, `cenc` and `cbcs` encryption, one key and several, persistent and non-persistent licenses, expired and refused ones, one that requires HDCP and one that limits the size of the video. HDCP itself has only been tested on x64.

## Third-party notice

The native component is adapted from fluent-gpu by Christos Karapasias, under the MIT License. Its notice is in the package, in LICENSE-fluent-gpu.txt.

## Further information

For more information please visit:

- Our documentation site: https://docs.microsoft.com/dotnet/communitytoolkit/maui

- Our GitHub repository: https://github.com/CommunityToolkit/Maui
