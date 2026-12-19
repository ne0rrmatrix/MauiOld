# PlayReady harness (CI spike)

Drives the native PlayReady player of `CommunityToolkit.Maui.MediaElement.PlayReady` without a UI against Axinom's public DASH
test vector (https://github.com/Axinom/public-test-vectors), through a localhost proxy that logs every segment request. This branch
only runs it on GitHub's Windows runners, to find out whether PlayReady plays there. It is not meant to merge.

- `bin\Release\...\CommunityToolkit.Maui.DeviceTests.exe list` lists the scenarios; `all` runs each in its own process.
- The assembly is named `CommunityToolkit.Maui.DeviceTests` because PlayReady's `InternalsVisibleTo` lists it.
