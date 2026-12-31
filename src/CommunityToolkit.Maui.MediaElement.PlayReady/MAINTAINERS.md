# Maintaining CommunityToolkit.Maui.MediaElement.PlayReady

This guide is for toolkit maintainers who have to build, review, fix or release this package and did not write it. App developers need [ReadMe.txt](ReadMe.txt) instead, which also lists what the package can and cannot play.

The package plays PlayReady-protected DASH media in `MediaElement` on Windows, because `MediaPlayerElement` cannot. It is the only toolkit package with C++ code: a native DLL that uses the PlayReady client built into Windows. It contains no PlayReady SDK code, keys or certificates.

The code has three layers, and each one knows only the ones above it in this table:

| Layer | Folder | Knows about |
| --- | --- | --- |
| Native engine | `Native/` | Windows only |
| WinUI 3 control, `PlayReadyPlayerElement` | `WinUI/` | The engine and WinUI |
| MAUI adapter | The package folder itself | The control and `MediaElement` |

An app gets one package with all three. The engine and the control are internal: the toolkit has no WinUI 3 product. The layers keep the MAUI part small, and let the player move to another owner if the toolkit ever hands it over.

- [Build](#build)
- [How a video plays](#how-a-video-plays)
- [Code map](#code-map)
- [Rules for changes](#rules-for-changes)
- [Test](#test)
- [Debug](#debug)
- [Security](#security)
- [Release](#release)
- [Origin of the native code](#origin-of-the-native-code)

## Build

You need Windows and Visual Studio 2022 or later with the "Desktop development with C++" workload. Then build the package like any other:

```
dotnet build src/CommunityToolkit.Maui.MediaElement.PlayReady -c Release
```

The project file finds Visual Studio's MSBuild with `vswhere` and runs it on `Native/PlayReadyNative/PlayReadyNative.vcxproj`, because the .NET SDK's MSBuild cannot build C++ projects. A build makes the DLL for your PC's architecture only, always in Release. A pack makes it for x64 and ARM64, so it also needs the ARM64 C++ tools (`Microsoft.VisualStudio.Component.VC.Tools.ARM64`).

| Code | Meaning | What to do |
| --- | --- | --- |
| `CTMPLAYREADY001` (error) | Packing without the C++ tools | Install them |
| `CTMPLAYREADY002` (warning) | Building without the C++ tools: the DLL is left out, and protected media fails with `MediaFailed` | Install them, or ignore it if you don't work on this package |
| `CTMPLAYREADY003` (error) | Packing, and the DLL of one architecture did not build | Read the compiler errors above it. Usually the ARM64 tools are missing |

The Release DLL contains the Visual C++ runtime, so that it also loads on PCs without it. The link fails with unresolved externals if that changes. A security fix in that runtime therefore only reaches apps through a new version of this package, built with updated C++ tools.

Two properties change how the DLL is built:

- `PlayReadyNativeMSBuildPath`: the full path of the `MSBuild.exe` to use instead of the one that `vswhere` finds.
- `PlayReadyNativePackMode=HostOnly`: packs only the DLL for your PC. It is for checks such as `eng/trim-audit`. Never use it for a release.

## How a video plays

1. `MediaElement` gets a source with a `DrmConfiguration` and asks the registered `IProtectedMediaPlayerFactory` for a player.
2. `PlayReadyMediaPlayerFactory` creates a `PlayReadyMediaPlayer` with a `PlayReadyPlayerElement`, which downloads the DASH manifest. `DashManifest` turns it into a list of segment URLs and times for each track.
3. `PlayReadyNativePlayer` creates a native session and runs it on a thread of its own.
4. The session downloads the first segments and splits them into samples, which stay encrypted.
5. It creates a content decryption module (CDM), the part of Windows that holds the keys. The CDM produces a license request, C# sends it to the license server, and the answer goes back to the CDM. The request is for software DRM first. If the server refuses that license, the session tries hardware DRM.
6. A Media Foundation media engine takes the encrypted samples. Windows decrypts and decodes them in a protected process (`mfpmp.exe`), so neither the app nor our code sees a key or a decrypted frame.
7. The engine draws into a swap chain. `PlayReadyPlayerElement` shows it in a `SwapChainPanel`, with the captions and the transport controls on top.

### Threads

| Thread | What runs there |
| --- | --- |
| UI thread | `PlayReadyPlayerElement` and `PlayReadyPlayback`. A timer reads a snapshot of the native state every 100 ms, and `PlayReadyMediaPlayer` reports it to `MediaElement`. Calls such as play and seek only store a request in the session |
| Session thread (`maui-playready-native`) | `CtmPlayReadyRunEx`, which returns only when the session ends. It opens the media, then runs a loop every 80 ms that applies the stored requests |
| Feeder thread | Downloads the next segments, requests the licenses of new keys and switches the video quality |
| Windows' own threads | Callbacks of the CDM, the media engine and the media source. The license request to the server runs here |

### Several videos at once

Every player has its own session. These things are shared by all sessions of the app, or of the user:

- **CDMs.** Windows keeps the `mfpmp.exe` of each CDM that requested a license until the app ends. So the app keeps its CDMs and lends each to one session at a time (`BorrowKeptCdm`, `ReleaseCdm`). A new session first waits up to 5 seconds for one that is closing (`WaitForClosingSessions`), so that it can use that CDM. A session that failed drops its CDM (`ReleaseCdm`), and so does one that opens again in a lower quality because the license refused the better ones: each leaves one more `mfpmp.exe`. Keeping the CDM after such a refusal needs a playback test first.
- **The license store**, a folder under `%LOCALAPPDATA%\CommunityToolkit.Maui\PlayReady`. Opening it from two places at once makes one of them fail, so sessions and apps take turns (`DataStoreTurn`, a named mutex).

## Code map

### Native code (`Native/PlayReadyNative`)

| File | What it has |
| --- | --- |
| `PlayReadyNative.cpp` | The session: downloads, licenses, CDM, media engine, playback loop, and the functions that C# calls |
| `CencMediaSource.h` | The fragmented MP4 parser (namespace `cenc`), and the media source that hands the encrypted samples to Windows |
| `SegmentTimeline.h` | The segments of a track, as C# passes them in |

Where to start in `PlayReadyNative.cpp`:

| Look for | To change |
| --- | --- |
| `struct PlaybackSession` | The state of a session, and what its threads share |
| `PlaybackSession::Run` | Start and end of a session, and how exceptions become an error state |
| `PlaybackSession::RunCustomSourceAttempt` | Everything between them, in numbered steps: 1 first segments, 2 graphics device, 3 CDM and license, 4 media source, 4b feeder, then the engine and the playback loop |
| `PlaybackSession::ReconcileTransport` | Play, pause, seek, volume and speed |
| `HandleCdmKeyMessage`, `RequestLicense`, `EnsureKey` | License requests and which keys can be used |
| `ChooseInitData` (in `CencMediaSource.h`) | Which PlayReady header a license is requested with: that of the media, that of the manifest, or one that is built. Some license services choose the license by the address in it |
| `CreateAndPrepareCdm`, `DesktopPmpHostApp`, `MediaEngineProtectionManager` | The connection to Windows' protected process |
| `HttpGetBytes`, `FetchWithRetries` | Downloads, their size limit and retries |
| `Exports`, at the end | The functions that C# calls |

Where to start in `CencMediaSource.h`:

| Look for | To change |
| --- | --- |
| `ParseInit`, `ParseStsd`, `ReadAvcConfig`, `ReadHevcConfig`, `ParseEsds` | What is read from an init segment: codec, size, encryption |
| `ParseSegment`, `TryParseFragment` | What is read from a media segment: samples and their encryption |
| `PlaceOnTimeline` | The times of the samples, across Periods |
| `BuildVideoMediaType`, `BuildAacMediaType` | How the format is described to Windows |
| `CencMediaStream`, `CencMediaSource` | Buffering, seeking, quality switches, and the Media Foundation events |

### MAUI adapter (the package folder)

| File | What it has |
| --- | --- |
| `PlayReadyAppBuilderExtensions` | The only public API of the package |
| `PlayReadyMediaPlayerFactory`, `PlayReadyMediaPlayer` | The extension point of `MediaElement`, passed on to the control |

### WinUI 3 control (`WinUI/`)

| File | What it has |
| --- | --- |
| `PlayReadyPlayerElement` | The control: its view, properties and events |
| `PlayReadyPlayback` | One media of the control: state, seeking, and opening the media again |
| `PlayReadyMediaSource`, `PlayReadyPlaybackState` | The other types of the control's API |
| `PlayReadyError` | The error codes of Windows and their messages |
| `PlayReadyNativePlayer` | All calls into the DLL, the C# copies of its structs, and the license request |
| `DashManifest`, `DashTrack`, `DashUrlTemplate` | The DASH manifest |
| `PlayReadyPsshReader` | The PlayReady header in the manifest |
| `AdaptiveVideoQuality`, `VideoQualitySelector` | Which video quality plays |
| `CaptionTrackReader`, `WebVttSegmentReader` | Captions |
| `LicenseServerFaultReader` | The reason a license server gives for a refusal |
| `GraphicsDeviceRecovery` | When to open the media again after Windows lost the graphics device |
| `SwapChainPanelInterop`, `DrmTransportOverlay` | The swap chain in the view, and the transport controls |

The extension point itself is in the MediaElement package: `IProtectedMediaPlayer`, `IProtectedMediaPlayerFactory` and `IProtectedMediaPlayerHost` in `src/CommunityToolkit.Maui.MediaElement/Primitives`. It is marked experimental (`CTMPROTECTEDMEDIA001`), and both packages are released together, so it can still change.

## Rules for changes

**Keep .NET MAUI out of `WinUI/`.** The build does not check this, so look for MAUI types and namespaces in a review. Code that needs them belongs in the MAUI adapter.

**Keep the C++ and C# structs the same.** No tool checks them. Change both sides in one commit, with the same fields, types and order:

| C++ | C# (in `PlayReadyNativePlayer.windows.cs`) |
| --- | --- |
| `CtmPlayReadyOpenDesc` | `NativeOpenDesc` |
| `CtmPlayReadyTrack`, `CtmPlayReadyPeriod` | `NativeTrack`, `NativePeriod` |
| `CtmPlayReadySnapshot`, `CtmPlayReadySnapshotV2` | `PlayReadyNativeSnapshot`, `PlayReadyNativeQualitySnapshot` |
| The `state` numbers | `PlayReadyNativeState` |
| `kLicenseRefusedByServer`, `kLicenseServerNotReached` | `licenseRefusedByServer`, `licenseServerNotReached` |

The DLL refuses a `CtmPlayReadyOpenDesc` of another size, but fields of the same size in the wrong order go unnoticed.

**No exception may leave the DLL or one of its threads.** Either one ends the app. `Run`, `CtmPlayReadyCreateSession` and the feeder thread catch them, and a new export or thread that can throw must do the same.

**Report a failure with `SurfaceSessionError`.** After it, the session stays failed. Give a new error code that an app can act on a text in `PlayReadyError.Describe`.

**Treat every number in a media file as hostile.** Check a length or count against the bytes that are there before using it, and keep the limits at the top of `CencMediaSource.h`. Then run the parser tests and the fuzzer.

**Never write URLs, headers or licenses to the log or to an error message.** They can contain the app's tokens. The C# messages name the host only.

**Know the workarounds before removing them.** Many odd-looking steps avoid a failure in Windows, and the comment next to each says which one. The playback tests cover most of them.

## Test

| Test | Command | Needs |
| --- | --- | --- |
| Parser tests | `pwsh src/CommunityToolkit.Maui.MediaElement.PlayReady.NativeTests/run.ps1` | C++ tools |
| Parser fuzzer | The same, with `-FuzzSeconds 60` | x64, and Visual Studio's AddressSanitizer component (`VC.ASAN`) |
| Playback tests | `pwsh src/CommunityToolkit.Maui.MediaElement.PlayReady.PlaybackTests/run.ps1` | Network: they use the public test servers of Axinom, Microsoft, Akamai, EZDRM and the DASH Industry Forum |
| Device tests without a license | [Device tests](../../eng/devices/README.md) with the filter `Category=ProtectedMediaWindows` | Nothing more |
| Device tests with real licenses | The same, with the filter `Category=PlayReadyPlaybackWindows` | Network |

The device tests also hold the tests of the manifest, the captions and the quality selection.

What to run:

- **Any change under `Native/`:** the parser tests. After a change to the parser, also the fuzzer.
- **A change to downloads, playback, seeking or licenses:** the playback tests, and both device test categories.
- **A change to the view, the controls or the extension point:** both device test categories.

Useful to know:

- `run.ps1 -Scenarios list` prints the playback scenarios, and `-Scenarios stop,race` runs only those two.
- To check that a new playback scenario fails without your fix, set `CTM_PLAYREADY_NATIVE_DLL` to a DLL built before the fix. Its exports and `CtmPlayReadyOpenDesc` must match the C# code.
- When the fuzzer finds an input that breaks the parser, it saves it in `bin\fuzzer` of the test project. Run it again with `-FuzzInput <file>`, and turn it into a parser test with your fix.
- The playback tests skip the scenarios of a server that cannot be reached, with a warning. A green run can therefore have tested less than you think, so read its output.
- On a remote session or in a virtual machine, a license that requires output protection can fail because of the display.

CI runs the parser tests on every Windows build and fuzzes for 60 seconds on x64. The playback tests and the device tests with real licenses run on x64 and ARM64. Tag builds skip those two, so check them on the commit before you tag it.

## Debug

- **The log.** The DLL writes what it does to the debugger output and to stderr, for example `[cdm]` for licenses and `[cenc-feed]` for the feeder. In Visual Studio, turn on native code debugging for the app to see it. The playback tests print it to the console.
- **Step through the C++ code.** Build `PlayReadyNative.vcxproj` in Visual Studio with the Debug configuration, and point `CTM_PLAYREADY_NATIVE_DLL` at the result to use it in the playback tests. The apps always use the Release DLL.
- **Error codes.** `MediaFailed` ends with the code from Windows, such as `(0x8004B8CE)`. The constants at the top of `PlayReadyError.windows.cs` name the known ones.
- **Is it Windows or our code?** Play the same media in Microsoft Edge, which uses the same PlayReady client. If Edge fails in the same way, we can usually not fix it. Note it under Limitations in `ReadMe.txt`.

## Security

### What an attacker can reach

| Input | Who controls it | Read by |
| --- | --- | --- |
| Media segments (MP4) | The content server, or anyone who can change the download | C++, in the app's process. **This is the main risk** |
| Manifest, captions, license server errors | The same, and the license server | C# |
| Licenses | The license server | Windows |

What protects the C++ part: size limits on downloads and on parsed data, compiler hardening (SDL checks, Control Flow Guard, Spectre mitigation, and CET on x64), and the parser tests and fuzzer in CI. Don't remove one of these to fix a build.

Breaking PlayReady itself, such as getting keys or decrypted video out of Windows, is not something that we can fix. That goes to Microsoft.

### When someone reports a vulnerability

1. **Keep it private.** Don't open a public issue or pull request with the details, and don't ask the reporter to. If it was reported in public, don't add details there.
2. **Reproduce it.** Save the input and run it with `-FuzzInput`, or write a parser test. The fuzzer reads its own format (options byte, length of the init segment, init segment, media segment), described at the top of `ParserFuzzer.cpp`.
3. **Check for the same mistake elsewhere** in `CencMediaSource.h`.
4. **Fix it with a parser test,** then fuzz for longer than CI does, for example `-FuzzSeconds 3600`.
5. **Release the package soon.** Apps carry their own copy of the DLL, so they are only safe after they update.
6. **Publish an advisory** once the fixed package is out, with the affected versions.
7. **Tell fluent-gpu privately** if the mistake is in code that came from there.

### Who handles it

The package's author, `ne0rrmatrix`, maintains the package and its native code, and is the first contact for security fixes.

Three points are open. The core team should settle them before the first stable release:

- **A second person.** Nobody else has agreed to review the native code, or to handle a report when the author is away.
- **A private way to report.** The repository has no `SECURITY.md`, and GitHub's private vulnerability reporting is turned off (checked on 2026-12-30).
- **What happens if nobody can maintain the native code any more.** The package is separate so that it can be deprecated on NuGet without breaking `MediaElement` for other apps.

## Release

The package has the same version as `CommunityToolkit.Maui.MediaElement`, and the `-mediaelement` tag builds and publishes both. The steps are in [release-profile.md](../../.github/release-profile.md). For this package, also check:

1. The playback tests and the PlayReady device tests passed on x64 and ARM64 for the commit that you tag, and did not skip a server.
2. **The picture looks right.** Open the "MediaElement DRM" page of the Sample app on a real PC and watch it, in the page, full screen and in picture-in-picture. The tests check sizes, positions and frame counts, but not what is on the screen.
3. The package contains the DLL in `runtimes/win-x64/native` and in `runtimes/win-arm64/native`, both signed, and `LICENSE-fluent-gpu.txt`. The DLLs don't need `VCRUNTIME140.dll` or `MSVCP140.dll` (`dumpbin -dependents`).
4. `ReadMe.txt` still matches what the package does.

## Origin of the native code

`PlayReadyNative.cpp` and `CencMediaSource.h` are adapted from [christosk92/fluent-gpu](https://github.com/christosk92/fluent-gpu) (`ops/tools/playready-native`), under the MIT license. `LICENSE-fluent-gpu.txt` must stay in the package.

This is a copy that has changed a lot, not a mirror: files cannot be taken over from there as they are, and the revision that it was copied from is not recorded. To take a fix from there, read their change, apply it here by hand with a test, and name the commit in your commit message.
