using System.Diagnostics;

namespace CommunityToolkit.Maui.PlayReady.PlaybackTests;

/// <param name="Name">The name to run it by on the command line.</param>
/// <param name="Description">What it checks.</param>
/// <param name="RunAsync">Plays the scenario and throws if the player did not behave as expected.</param>
/// <param name="SegmentLimit">Plays only the first segments of the media, or the whole media when <see langword="null"/>.</param>
sealed record PlaybackScenario(string Name, string Description, Func<PlaybackSession, Task> RunAsync, int? SegmentLimit = null)
{
	/// <summary>The stream it plays.</summary>
	public TestVector Vector { get; init; } = new AxinomTestVector();

	/// <summary>The streams that it plays at the same time as <see cref="Vector"/>.</summary>
	public IReadOnlyList<TestVector> OtherVectors { get; init; } = [];

	/// <summary>Whether it opens with the best quality of the video instead of the lowest.</summary>
	public bool OpensBestQuality { get; init; }

	/// <summary>Whether the license requests go through the proxy, so that a <see cref="SegmentProxy.Fault"/> reaches them.</summary>
	public bool IsLicenseServerBehindProxy { get; init; }

	/// <summary>Whether it keeps its licenses in a folder that no other scenario uses, so that it can count them.</summary>
	public bool HasOwnLicenseStore { get; init; }
}

static class PlaybackScenarios
{
	// Few enough that the startup burst loads the whole media: no feeder runs, and only the session tick can apply a seek
	const int shortMediaSegmentCount = 4;

	// The play enabler for unknown outputs, which the license of the Axinom vector has as well: without it Windows refuses to play on a
	// display that it cannot identify, such as the virtual one of a CI runner
	const string allowUnknownOutputs = "playenablers:(786627D8-C2A6-44BE-8F88-08AE255B01A7)";

	const string unrestrictedLicense = $"persist:false,sl:150,{allowUnknownOutputs}";

	const string hardwareLicense = $"persist:false,sl:3000,{allowUnknownOutputs}";

	const string storedLicense = $"persist:true,sl:150,{allowUnknownOutputs}";

	const string storedLicenseScenarioName = "persistent";

	const string cbcsScenarioName = "cbcs";

	// Enough to open the media first, which takes a few seconds
	static readonly TimeSpan timeUntilExpiration = TimeSpan.FromSeconds(25);

	// An advertisement between two parts of a movie, which is cut in the middle of a segment
	static readonly MultiPeriodTestVector movieWithAdvertisement = new(new(PeriodSource.Protected, 0, 10), new(PeriodSource.Clear, 100, 10), new(PeriodSource.Protected, 10, 30));

	public static IReadOnlyList<PlaybackScenario> All { get; } =
	[
		new("play", "opens, gets a license and plays 8 s", ProtectedMedia_GetsALicenseAndPlays),
		new("stop", "Stop (Pause and a seek to 0), then Play, plays from the start", StopThenPlay_PlaysFromTheStart),
		new("pausestop", "Pause, then Stop, then Play plays from the start", PauseThenStopThenPlay_PlaysFromTheStart),
		new("back", "a seek back into the buffer plays from there and fetches no earlier segment again", SeekBackIntoTheBuffer_PlaysOnWithoutFetchingEarlierSegmentsAgain),
		new("race", "a buffered seek that cancels an audio request fetches that audio again before more video", BufferedSeekThatCancelsAnAudioRequest_FetchesThatAudioAgainBeforeMoreVideo),
		new("end", "plays to the end, fetching both last segments, then Play restarts from 0", PlayToTheEndThenPlay_FetchesBothLastSegmentsAndRestartsFromTheStart),
		new("endseek", "at the end, a seek back into the buffer fetches no segment again and ends again", SeekBackIntoTheBufferAtTheEnd_FetchesNoSegmentAgainAndEndsAgain),
		new("raceend", "the same race near the end: the last audio segment is still fetched and the media ends", BufferedSeekThatCancelsAnAudioRequestNearTheEnd_StillFetchesTheLastAudioSegmentAndEnds),
		new("stopbuffered", "Stop at 4 s is served from the buffer: no segment is fetched again", StopEarly_IsServedFromTheBufferWithoutFetchingAgain),
		new("shortstop", "media of 4 segments: Stop, then Play, plays from the start", StopThenPlay_PlaysFromTheStart, shortMediaSegmentCount),
		new("shortnearend", "media of 4 segments: a seek to 13 s is applied and the media ends", session => SeekAndPlayOn_IsAppliedAndTheMediaEnds(session, TimeSpan.FromSeconds(13)), shortMediaSegmentCount),
		new("shortend", "media of 4 segments: a seek to 16 s, where the last sample ends, is applied and the media ends", session => SeekAndPlayOn_IsAppliedAndTheMediaEnds(session, TimeSpan.FromSeconds(16)), shortMediaSegmentCount),
		new("shortduration", "media of 4 segments: a seek to the reported duration is applied and the media ends", session => SeekAndPlayOn_IsAppliedAndTheMediaEnds(session, session.Duration), shortMediaSegmentCount),
		new("shortpast", "media of 4 segments: skipping 30 s forward from 4 s is applied and the media ends", session => SeekAndPlayOn_IsAppliedAndTheMediaEnds(session, TimeSpan.FromSeconds(34)), shortMediaSegmentCount),
		new("longpast", "the whole media: a seek 15 s past its end is applied and the media ends", session => SeekAndPlayOn_IsAppliedAndTheMediaEnds(session, session.Duration + TimeSpan.FromSeconds(15))),
		new("audiotrack", "another audio track, selected at 6 s, plays on from there", AnotherAudioTrack_PlaysOnFromTheSamePosition),
		new("shortreplay", "media of 4 segments: Play at the end plays from the start again", PlayAtTheEnd_PlaysFromTheStartAgain, shortMediaSegmentCount),
		new("speed", "media plays at the speed it is given, also after a seek and a pause", Speed_IsTheSpeedOfTheMediaAlsoAfterASeekAndAPause),
		new("reopenlevels", "media that is opened again keeps its speed, and stays paused when it was paused", MediaOpenedAgain_KeepsItsSpeedAndStaysPaused) { Vector = CreateClearVideo() },
		new("reopen", "media that is opened again and again plays, and leaves almost nothing behind", MediaOpenedAgainAndAgain_LeavesAlmostNoHandlesBehind),
		new("hardwarereopen", "video for hardware DRM only that is opened again and again plays, and leaves almost nothing behind", MediaOpenedAgainAndAgain_LeavesAlmostNoHandlesBehind) { Vector = CreateHardwareDrmVideo(has288pVideo: true) },
		new("temporary", "a license that may not be stored plays 8 s", ProtectedMedia_GetsALicenseAndPlays) { Vector = new MicrosoftTestVector(unrestrictedLicense) },
		new(storedLicenseScenarioName, "a license that may be stored plays 8 s", ProtectedMedia_GetsALicenseAndPlays) { Vector = new MicrosoftTestVector(storedLicense) },
		new("storedreopen", "media whose license may be stored leaves no license behind when it closes", MediaWithAStoredLicense_LeavesNoLicenseBehindWhenItCloses) { Vector = new MicrosoftTestVector(storedLicense), HasOwnLicenseStore = true },
		new("storedleft", "licenses that a process left behind, because it ended during playback, are deleted by the next one", LicensesLeftByAnotherProcess_AreDeletedByTheNextOne) { Vector = new MicrosoftTestVector(storedLicense) },
		new("qualityup", "on a fast connection the video becomes 1080p without standing still", FastConnection_PlaysTheBestQuality),
		new("qualityseek", "after the video became 1080p, a seek to 10 min plays on from there without standing still", SeekAfterTheQualityChanged_PlaysOnFromThere),
		new("qualitydown", "when the connection becomes slow, 1080p video becomes small enough to play on without standing still", ConnectionThatBecomesSlow_PlaysALowerQuality) { OpensBestQuality = true },
		new("qualitylate", "when the connection becomes slow while the first better video downloads, the video plays on without standing still", ConnectionThatBecomesSlowDuringASwitch_PlaysOn),
		new("qualityaudio", "another audio track keeps the 1080p video", AnotherAudioTrack_KeepsTheQuality),
		new("together", "six processes that open protected media at the same time all play it", SeveralProcesses_AllPlay, shortMediaSegmentCount),
		CreateSimultaneousScenario("two", "two protected videos with different keys play at the same time, and closing one does not disturb the other", new AxinomTestVector(), new MicrosoftTestVector(unrestrictedLicense)),
		CreateSimultaneousScenario("twoclear", "two videos that are not encrypted play at the same time, and closing one does not disturb the other", CreateClearVideo(), CreateClearVideo()),
		CreateSimultaneousScenario("twostored", "two videos with the same stored license play at the same time, and closing one leaves the license of the other", new MicrosoftTestVector(storedLicense), new MicrosoftTestVector(storedLicense)) with { HasOwnLicenseStore = true },
		CreateSimultaneousScenario("twohardware", "two videos for hardware DRM only play at the same time, and closing one does not disturb the other", CreateHardwareDrmVideo(has288pVideo: true), CreateHardwareDrmVideo(has288pVideo: true)),
		CreateSimultaneousScenario("four", "four protected videos play at the same time, and closing three does not disturb the other", new AxinomTestVector(), new MicrosoftTestVector(unrestrictedLicense), new AxinomTestVector(hasSeveralKeys: true), new AxinomMultiFormatTestVector("Cbcs")),
		new(cbcsScenarioName, "media encrypted with cbcs gets a license and plays 8 s", ProtectedMedia_GetsALicenseAndPlays) { Vector = new AxinomMultiFormatTestVector("Cbcs") },
		new("cbcsseek", "media encrypted with cbcs: a seek to 10 min fetches the segments that contain it and plays on", SeekFarAhead_FetchesTheSegmentsOfBothTracksThatContainIt) { Vector = new AxinomMultiFormatTestVector("Cbcs") },
		new("cbcsquality", "media encrypted with cbcs: the video becomes 1080p without standing still", FastConnection_PlaysTheBestQuality) { Vector = new AxinomMultiFormatTestVector("Cbcs") },
		new("schemes", "media encrypted with cenc, and then the same media with the same key encrypted with cbcs, both play", MediaEncryptedWithCencAndThenWithCbcs_BothPlay) { Vector = new AxinomMultiFormatTestVector("Cenc") },
		new("manifestheader", "media whose license service needs the PlayReady header of the manifest plays 8 s when the app sends the license requests to its own server", ProtectedMedia_GetsALicenseAndPlays) { Vector = new EzdrmTestVector(), IsLicenseServerBehindProxy = true },
		new("hevc", "HEVC video gets a license and plays 8 s", ProtectedMedia_GetsALicenseAndPlays) { Vector = new AxinomTestVector(isHevc: true) },
		new("hevcseek", "HEVC video: a seek to 10 min fetches the segments that contain it and plays on", SeekFarAhead_FetchesTheSegmentsOfBothTracksThatContainIt) { Vector = new AxinomTestVector(isHevc: true) },
		new("hevcquality", "HEVC video with 10 bits per color becomes 1080p without standing still", FastConnection_PlaysTheBestQuality) { Vector = new AxinomTenBitTestVector(unrestrictedLicense) },
		new("hevcperiods", "HEVC video with a clear Period between two protected ones: plays through all of them, each in time, and ends", SeveralPeriods_PlayOneAfterTheOther) { Vector = new MultiPeriodTestVector(new(PeriodSource.ProtectedHevc, 0, 10), new(PeriodSource.ClearHevc, 100, 10), new(PeriodSource.ProtectedHevc, 10, 10)) },
		new("keys", "media whose audio and video have different keys plays 8 s", ProtectedMedia_GetsALicenseAndPlays) { Vector = new AxinomTestVector(hasSeveralKeys: true) },
		new("keysseek", "media whose audio and video have different keys: a seek to 10 min fetches the segments that contain it and plays on", SeekFarAhead_FetchesTheSegmentsOfBothTracksThatContainIt) { Vector = new AxinomTestVector(hasSeveralKeys: true) },
		new("keysquality", "media whose 1080p video has another key than the video that opens becomes 1080p without standing still", FastConnection_PlaysTheBestQuality) { Vector = new AxinomTestVector(hasSeveralKeys: true) },
		new("clear", "media that is not encrypted plays without a license", ProtectedMedia_GetsALicenseAndPlays) { Vector = CreateClearVideo() },
		new("keysperiods", "media whose second Period has other keys plays through both, each in time, and ends", SeveralPeriods_PlayOneAfterTheOther) { Vector = new AxinomKeyPerPeriodTestVector(unrestrictedLicense, has288pVideo: false, unrestrictedLicense, unrestrictedLicense) },
		new("keysrefused", "when the license server refuses the key of a better quality, the video plays on as it is", BetterQualityWithoutALicense_IsNotPlayed) { Vector = new AxinomKeyPerPeriodTestVector(unrestrictedLicense, has288pVideo: true, licenseConfigurationOf720p: null, unrestrictedLicense) },
		new("keyrotation", "media whose key changes every 8 s plays to its end", KeyRotation_PlaysToTheEnd) { Vector = new KeyRotationTestVector(unrestrictedLicense) },
		new("keymissing", "when the license server has no license for a later key of the media, it fails with a message that says so", LaterKeyWithoutALicense_FailsWithAMessageThatSaysSo) { Vector = new KeyRotationTestVector(unrestrictedLicense, licensedKeyCount: 3) },
		new("timeseek", "audio and video that are cut at different times: a seek to 10 min fetches the segments that contain it and plays on", SeekFarAhead_FetchesTheSegmentsOfBothTracksThatContainIt) { Vector = new MicrosoftTestVector(unrestrictedLicense) },
		new("timeend", "audio and video that are cut at different times: plays to the end, fetching both last segments, then Play restarts from 0", PlayToTheEndThenPlay_FetchesBothLastSegmentsAndRestartsFromTheStart) { Vector = new MicrosoftTestVector(unrestrictedLicense) },
		new("timequality", "audio and video that are cut at different times: the video becomes sharper without standing still", FastConnection_PlaysABetterQuality) { Vector = new MicrosoftTestVector(unrestrictedLicense) },
		new("periods", "a clear Period between two protected ones: plays through all of them, each in time, and ends", SeveralPeriods_PlayOneAfterTheOther) { Vector = movieWithAdvertisement },
		new("periodsclear", "a clear Period first: the license is requested for the protected one after it, and both play", SeveralPeriods_PlayOneAfterTheOther) { Vector = new MultiPeriodTestVector(new(PeriodSource.Clear, 100, 10), new(PeriodSource.Protected, 0, 10)) },
		new("periodscut", "a first Period that starts in the middle of a segment plays from its start", SeveralPeriods_PlayOneAfterTheOther) { Vector = new MultiPeriodTestVector(new(PeriodSource.Protected, 10, 10), new(PeriodSource.Clear, 100, 10)) },
		new("periodsaudio", "Periods whose audio and video are encoded differently play one after the other", SeveralPeriods_PlayOneAfterTheOther) { Vector = new MultiPeriodTestVector(new(PeriodSource.Protected, 0, 10), new(PeriodSource.ClearWithOtherAudio, 100, 10), new(PeriodSource.Protected, 10, 10)) },
		new("periodsseek", "seeks into another Period and back play on from there", SeekIntoAnotherPeriodAndBack_PlaysOnFromThere) { Vector = movieWithAdvertisement },
		new("periodsquality", "the video of media with several Periods becomes 1080p without standing still", FastConnection_PlaysTheBestQuality) { Vector = movieWithAdvertisement },
		new("fragments", "segments with several fragments: a seek into the last fragment of a segment plays on from there, and the media ends", SeekIntoTheLastFragmentOfASegment_PlaysOnFromThere) { Vector = new SeveralFragmentsTestVector() },
		new("missinglast", "Periods whose last segment does not exist play one after the other, and the media ends, also after a seek past its last picture", PeriodsWithoutTheirLastSegment_PlayAndEnd) { Vector = new MissingLastSegmentTestVector() },
		new("networkblip", "a network that is down for 15 s, less than what is buffered, is not noticed", NetworkThatIsDownWhileTheBufferLasts_IsNotNoticed),
		new("networkstall", "a network that is down until the buffer has run dry stops the media, which plays on from there afterwards", NetworkThatIsDownLongerThanTheBufferLasts_StopsTheMediaUntilItIsBack),
		new("networksilent", "media without sound also stands still while it waits for the network, and skips nothing", NetworkThatIsDownLongerThanTheBufferLasts_StopsTheMediaUntilItIsBack) { Vector = new AxinomKeyPerPeriodTestVector(unrestrictedLicense, has288pVideo: true, unrestrictedLicense, licenseConfigurationOfAudio: null) },
		new("networklost", "a network that stays down fails the media after what is buffered has played, with a message that says so", NetworkThatStaysDown_FailsTheMediaAfterWhatIsBufferedHasPlayed),
		new("networkseek", "a seek while the network is down is applied once it is back", SeekWhileTheNetworkIsDown_IsAppliedOnceItIsBack),
		new("unanswered", "a server that never answers the first request is asked again, and the media opens", FirstRequestThatIsNeverAnswered_IsMadeAgain),
		new("keylate", "a license server that is down when the media needs the next key is asked again, and the media plays on", LicenseServerThatIsDownForALaterKey_IsAskedAgain) { Vector = new KeyRotationTestVector(unrestrictedLicense), IsLicenseServerBehindProxy = true },
		new("refusedseek", "a seek right after a better quality was refused is applied, and the media plays on", SeekRightAfterABetterQualityWasRefused_PlaysOnFromThere) { Vector = new AxinomKeyPerPeriodTestVector(unrestrictedLicense, has288pVideo: true, licenseConfigurationOf720p: null, unrestrictedLicense) },
		new("expired", "a license that has expired fails with a message that says so", ExpiredLicense_FailsWithAMessageThatSaysSo) { Vector = new MicrosoftTestVector("begindate:20170101,expiration:20170201") },
		new("expiring", "a license that expires during playback plays on or fails with a message that says so", LicenseThatExpiresDuringPlayback_PlaysOnOrFailsWithAMessageThatSaysSo) { Vector = new MicrosoftTestVector($"expiration:{DateTime.UtcNow + timeUntilExpiration:yyyyMMddHHmmss},realtime:true,{allowUnknownOutputs}") },
		new("hardwareexpiring", "a license for hardware DRM only that expires during playback plays on or fails with a message that says so", LicenseThatExpiresDuringPlayback_PlaysOnOrFailsWithAMessageThatSaysSo) { Vector = new AxinomKeyPerPeriodTestVector($"{hardwareLicense},expiration:{DateTime.UtcNow + timeUntilExpiration:yyyyMMddHHmmss},realtime:true", has288pVideo: true, licenseConfigurationOf720p: null, licenseConfigurationOfAudio: null, needsHardwareDrm: true) },
		new("revoked", "a license server that refuses a revoked device fails the media with the server's reason", session => RefusedLicense_FailsWithTheReasonOfTheServer(session, "Device Certificate Revoked. (0x8004c065)")) { Vector = new MicrosoftTestVector("revoked:true") },
		new("hardware", "video whose license is for hardware DRM only (SL3000) plays 8 s", ProtectedMedia_GetsALicenseAndPlays) { Vector = CreateHardwareDrmVideo(has288pVideo: true) },
		new("hardwarequality", "video for hardware DRM only becomes sharper, with another key, without standing still", FastConnection_PlaysABetterQuality) { Vector = CreateHardwareDrmVideo(has288pVideo: true) },
		new("hardwareperiods", "video for hardware DRM only whose second Period has another key plays through both, each in time, and ends", SeveralPeriods_PlayOneAfterTheOther) { Vector = CreateHardwareDrmVideo(has288pVideo: false) },
		new("hardwareseek", "video for hardware DRM only: seeks into another Period and back play on from there", SeekIntoAnotherPeriodAndBack_PlaysOnFromThere) { Vector = CreateHardwareDrmVideo(has288pVideo: true) },
		new("hardwareaudio", "video for hardware DRM only, with encrypted audio, plays, or fails with a message that says that Windows does not play it", HardwareDrmWithAudio_PlaysOrFailsWithAMessageThatSaysSo) { Vector = new AxinomKeyPerPeriodTestVector(hardwareLicense, has288pVideo: true, hardwareLicense, $"persist:false,sl:2000,{allowUnknownOutputs}", needsHardwareDrm: true) },
		new("hardwareonly", "audio and video with one key for hardware DRM only fail with a message that names the security level", LicenseForHardwareDrmOnly_FailsWithAMessageThatNamesTheSecurityLevel) { Vector = new MicrosoftTestVector(hardwareLicense) },
		new("output", "a license that requires HDCP plays, or fails with a message that names the display", LicenseThatRequiresHdcp_PlaysOrFailsWithAMessageThatNamesTheDisplay) { Vector = new MicrosoftTestVector("ucvopl:300") },
		new("outputsize", "a license that allows fewer pixels than the smallest video fails with a message that says so", session => LicenseWithARestriction_FailsWithAMessageThatNamesIt(session, "a video of this size")) { Vector = new MicrosoftTestVector($"maxres:320x180,{allowUnknownOutputs}") },
		new("outputtype", "a license that requires HDCP type 1, which Windows does not support, fails with a message that says so", session => LicenseWithARestriction_FailsWithAMessageThatNamesIt(session, "HDCP type 1")) { Vector = new MicrosoftTestVector($"dvop:(guid:ABB2C6F1-E663-4625-A945-972D17B231E7,data:AAAAAQ==),{allowUnknownOutputs}") },
		new("live", "a broadcast opens a few seconds behind live and plays 40 s, longer than its server keeps the segments, without standing still", Broadcast_PlaysOnAsLateAsItOpened) { Vector = new BroadcastTestVector { WindowSeconds = 32 } },
		new("livetimeline", "a broadcast whose manifest lists the segments plays 40 s without standing still", Broadcast_PlaysOnAsLateAsItOpened) { Vector = new BroadcastTestVector { HasTimeline = true } },
		new("liveend", "a broadcast that ends plays to its last segment, and the media ends", BroadcastThatEnds_PlaysToItsLastSegment) { Vector = new BroadcastTestVector() },
		new("livedashif", "a public broadcast plays 40 s without standing still", Broadcast_PlaysOnAsLateAsItOpened) { Vector = new EzdrmTestVector(isLive: true) },
		new("liveads", "a broadcast goes on into an advertisement that is not encrypted and back without standing still", Broadcast_PlaysOnAsLateAsItOpened) { Vector = new BroadcastTestVector(new PeriodCut(PeriodSource.Protected, 0, 40), new PeriodCut(PeriodSource.Clear, 100, 12)) { SecondsOnAirAtStart = 38 } },
		new("livekeys", "a broadcast whose keys change plays on without standing still", Broadcast_PlaysOnAsLateAsItOpened) { Vector = new BroadcastTestVector([.. PeriodSource.WithAKeyPerPeriod.Select(source => new PeriodCut(source, 0, 40))]) { SecondsOnAirAtStart = 38, HasTimeline = true, CreateLicensedVector = static () => new AxinomKeyPerPeriodTestVector(unrestrictedLicense, has288pVideo: false, unrestrictedLicense, unrestrictedLicense) } },
		new("livelate", "a broadcast whose server has each segment 3 s late, and says until then that it does not exist, plays on without standing still", Broadcast_PlaysOnAsLateAsItOpened) { Vector = new BroadcastTestVector { LateSeconds = 3 } },
		new("liveearly", "a broadcast whose server has each segment 3 s late, and says until then that it is too early, plays on without standing still", Broadcast_PlaysOnAsLateAsItOpened) { Vector = new BroadcastTestVector { LateSeconds = 3, StatusOfLateSegment = 425 } },
		new("livelatequality", "a broadcast whose better video is late when the player first switches to it becomes 1080p later", Broadcast_PlaysOnAsLateAsItOpened) { Vector = new BroadcastTestVector { LateBetterSegmentCount = 1 } },
		new("liveslow", "when the connection becomes slow, a broadcast plays on in a lower quality without standing still, and in the best one when it is fast again", BroadcastOnASlowConnection_PlaysOnInALowerQuality) { Vector = new BroadcastTestVector(), OpensBestQuality = true },
		new("livestall", "a broadcast waits for a network that is down longer than the buffer lasts, and plays on from there", BroadcastWithoutANetwork_PlaysOnFromThere) { Vector = new BroadcastTestVector() },
		new("livegap", "a broadcast plays on after the deleted part when the network was down until the server had deleted the next segments", BroadcastWithoutANetworkForLong_PlaysOnAfterTheDeletedPart) { Vector = new BroadcastTestVector { WindowSeconds = 24 } },
		new("livedeleted", "a seek to a segment that the server deleted earlier than its manifest says plays on live", SeekToASegmentThatWasDeletedEarly_PlaysOnLive) { Vector = new BroadcastTestVector { DeletedEarlySeconds = 40 } },
		new("livemanifest", "a broadcast waits for a manifest that cannot be updated for a while, and plays on from there", BroadcastWithoutAManifest_PlaysOnFromThere) { Vector = new BroadcastTestVector { HasTimeline = true } },
		new("livesilent", "a broadcast whose server has no new segments, although its manifest says so, is given up after a minute", BroadcastWithoutNewSegments_IsGivenUp) { Vector = new BroadcastTestVector() },
	];

	// A viewer who joins a broadcast sees it a few seconds late, and stays as late: neither the position nor the server gets away from the other
	static async Task Broadcast_PlaysOnAsLateAsItOpened(PlaybackSession session)
	{
		var clock = Stopwatch.StartNew();
		await session.PlayFromStartAsync();
		var firstPosition = session.Position;
		var firstTime = clock.Elapsed;
		PlaybackSession.AssertTrue(firstPosition >= session.Window.Start, $"it plays at {firstPosition}, before what the server offers: {session.Window}");

		await session.PlaySmoothlyToAsync((long)firstPosition.TotalMilliseconds + 40_000, TimeSpan.FromSeconds(60), "it did not play 40 s");
		var drift = clock.Elapsed - firstTime - (session.Position - firstPosition);
		Console.WriteLine($"  at {session.Position}, {drift.TotalMilliseconds:F0} ms later than it opened; {session.Window}");
		PlaybackSession.AssertTrue(drift.Duration() < TimeSpan.FromSeconds(1), $"it is {drift.TotalSeconds:F1} s later than it opened");
		PlaybackSession.AssertTrue(session.Player.TryGetSnapshot(out var snapshot) && snapshot.DurationMs is 0, $"a broadcast has no duration, but this one has {snapshot.DurationMs} ms");
		if (session.Proxy.Vector is BroadcastTestVector broadcast)
		{
			var behind = TimeSpan.FromSeconds(broadcast.SecondsOnAir) - session.Window.Origin - session.Position;
			Console.WriteLine($"  {behind.TotalSeconds:F1} s behind the broadcast, and it took {firstTime.TotalSeconds:F1} s to open");
			// Three segments, of which the newest one is not complete yet, and the time that the opening took
			PlaybackSession.AssertTrue(behind - firstTime < TimeSpan.FromSeconds(4 * BroadcastTestVector.SegmentSeconds), $"it is {behind.TotalSeconds:F1} s behind the broadcast");
			PlaybackSession.AssertTrue(session.Player.TryGetQualitySnapshot(out var quality) && quality.VideoTrackIndex == session.VideoTracks.Count - 1, $"it plays quality {quality.VideoTrackIndex} instead of the best one");
			session.AssertNoSegmentIsMissing();
		}
	}

	static async Task BroadcastThatEnds_PlaysToItsLastSegment(PlaybackSession session)
	{
		await session.PlayFromStartAsync();
		await Task.Delay(TimeSpan.FromSeconds(10));
		var endSeconds = ((BroadcastTestVector)session.Proxy.Vector).End();
		var end = TimeSpan.FromSeconds(endSeconds) - session.Window.Origin;
		Console.WriteLine($"  it ends at {end}, and plays at {session.Position}");

		await session.PlaySmoothlyToAsync((long)end.TotalMilliseconds - 500, TimeSpan.FromSeconds(30), "it did not play to its end");
		await session.WaitForEndAsync(TimeSpan.FromSeconds(5));
		PlaybackSession.AssertTrue((session.Position - end).Duration() < TimeSpan.FromSeconds(1), $"it ended at {session.Position} instead of {end}");
		session.AssertNoSegmentIsMissing();
		var lastNumber = (endSeconds / BroadcastTestVector.SegmentSeconds) - 1;
		foreach (var track in new[] { "video", "audio" })
		{
			PlaybackSession.AssertTrue(session.GetHighestFetchedNumber(track) == lastNumber, $"the last {track} segment was {session.GetHighestFetchedNumber(track)} instead of {lastNumber}");
		}
	}

	static async Task BroadcastOnASlowConnection_PlaysOnInALowerQuality(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();

		// Act & Assert
		session.Proxy.BitsPerSecond = 1_500_000;
		await session.PlayUntilDecodedHeightAsync(height => height is > 0 and <= 288, TimeSpan.FromSeconds(40), "the video never became smaller");

		// Act & Assert
		session.Proxy.BitsPerSecond = null;
		await session.PlayUntilDecodedHeightAsync(height => height is 1080, TimeSpan.FromSeconds(40), "the video never became 1080p again");
	}

	static Task BroadcastWithoutANetwork_PlaysOnFromThere(PlaybackSession session) =>
		BroadcastThatStandsStill_PlaysOnFromThere(session, isDown => session.Proxy.Fault = isDown ? NetworkFault.ConnectionLost : null);

	static Task BroadcastWithoutAManifest_PlaysOnFromThere(PlaybackSession session) =>
		BroadcastThatStandsStill_PlaysOnFromThere(session, isDown => ((BroadcastTestVector)session.Proxy.Vector).IsManifestDown = isDown);

	static async Task BroadcastThatStandsStill_PlaysOnFromThere(PlaybackSession session, Action<bool> setIsDown)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await Task.Delay(TimeSpan.FromSeconds(3));

		// Act
		setIsDown(true);
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Buffering, TimeSpan.FromSeconds(40), "it never stood still");
		var position = session.Position;
		await Task.Delay(TimeSpan.FromSeconds(5));
		setIsDown(false);

		// Assert
		await session.WaitUntilAsync(s => s.PositionMs > position.TotalMilliseconds + 500, TimeSpan.FromSeconds(20), "it did not play on");
		PlaybackSession.AssertTrue(session.Position < position + TimeSpan.FromSeconds(2), $"it played on at {session.Position} instead of {position}");
		await session.PlaySmoothlyToAsync((long)position.TotalMilliseconds + 12_000, TimeSpan.FromSeconds(20), "it did not play on smoothly");
		session.AssertNoSegmentIsMissing();
	}

	static async Task BroadcastWithoutANetworkForLong_PlaysOnAfterTheDeletedPart(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();

		// Act
		session.Proxy.Fault = NetworkFault.ConnectionLost;
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Buffering, TimeSpan.FromSeconds(40), "it never stood still");
		var position = session.Position;
		await Task.Delay(TimeSpan.FromSeconds(22));
		session.Proxy.Fault = null;

		// Assert: where it was live while the network was still down
		await PlayOnAsync(session, position, longestDistanceToLive: TimeSpan.FromSeconds(24));
	}

	static async Task SeekToASegmentThatWasDeletedEarly_PlaysOnLive(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		var position = session.Position;

		// Act
		session.Player.Seek(session.Window.Start + TimeSpan.FromSeconds(BroadcastTestVector.SegmentSeconds));

		// Assert
		await PlayOnAsync(session, position, longestDistanceToLive: TimeSpan.FromSeconds(8));
	}

	static async Task PlayOnAsync(PlaybackSession session, TimeSpan positionBefore, TimeSpan longestDistanceToLive)
	{
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs > positionBefore.TotalMilliseconds + 3_000 && Math.Abs(s.PositionMs - session.Window.LivePosition.TotalMilliseconds) < longestDistanceToLive.TotalMilliseconds,
			TimeSpan.FromSeconds(30), $"it did not play on within {longestDistanceToLive.TotalSeconds} s of live");
		Console.WriteLine($"  it plays at {session.Position}; {session.Window}");
		await session.PlaySmoothlyToAsync((long)session.Position.TotalMilliseconds + 8_000, TimeSpan.FromSeconds(15), "it did not play on smoothly");
	}

	static async Task BroadcastWithoutNewSegments_IsGivenUp(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();

		// Act
		((BroadcastTestVector)session.Proxy.Vector).LateSeconds = 3600;
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Buffering, TimeSpan.FromSeconds(40), "it never stood still");
		var clock = Stopwatch.StartNew();
		await session.WaitUntilOrTimeoutAsync(() => session.HasWaitedTooLong || session.HasFailed, TimeSpan.FromSeconds(90));

		// Assert
		session.PrintState();
		PlaybackSession.AssertTrue(session.HasWaitedTooLong, "the viewer still waits");
		PlaybackSession.AssertTrue(clock.Elapsed > TimeSpan.FromSeconds(50), $"it was given up after {clock.Elapsed.TotalSeconds:F0} s");
	}

	static AxinomKeyPerPeriodTestVector CreateHardwareDrmVideo(bool has288pVideo) =>
		new(hardwareLicense, has288pVideo, hardwareLicense, licenseConfigurationOfAudio: null, needsHardwareDrm: true);

	static MultiPeriodTestVector CreateClearVideo() => new(new PeriodCut(PeriodSource.Clear, 0, 60));

	static async Task ProtectedMedia_GetsALicenseAndPlays(PlaybackSession session)
	{
		// Act
		await session.PlayFromStartAsync();

		// Assert
		await session.PlaySmoothlyToAsync(8_000, TimeSpan.FromSeconds(48), "playback never reached 8 s");
	}

	static PlaybackScenario CreateSimultaneousScenario(string name, string description, TestVector vector, params IReadOnlyList<TestVector> otherVectors) =>
		new(name, description, session => OtherVideos_PlayAtTheSameTime(session, otherVectors)) { Vector = vector, OtherVectors = otherVectors };

	static async Task OtherVideos_PlayAtTheSameTime(PlaybackSession session, params IReadOnlyList<TestVector> otherVectors)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(1_000, "the first video never reached 1 s");
		using var checkCancellation = new CancellationTokenSource();
		var firstVideoTask = PlaySmoothlyUntilCanceledAsync();
		try
		{
			// Act
			await Task.WhenAll(otherVectors.Select(PlayAndPauseAndCloseAsync));

			// Assert: the first video plays on without the others
			await session.WaitForPositionAsync((long)session.Position.TotalMilliseconds + 5_000, "the first video did not play on after the others closed");
		}
		finally
		{
			await checkCancellation.CancelAsync();
			await firstVideoTask;
		}

		// Act: segments from far ahead need the license after the others gave theirs back
		var target = TimeSpan.FromSeconds(session.Duration > TimeSpan.FromMinutes(5) ? 300 : 45);
		await session.SeekAndWaitAsync(target);

		// Assert
		await session.WaitForPositionAsync((long)target.TotalMilliseconds + 3_000, "the first video did not play on after a seek");

		async Task PlaySmoothlyUntilCanceledAsync()
		{
			var smoothPlayback = new SmoothPlaybackCheck();
			while (!checkCancellation.IsCancellationRequested)
			{
				PlaybackSession.AssertTrue(session.Player.TryGetQualitySnapshot(out var snapshot), "the session of the first video ended");
				PlaybackSession.AssertTrue(snapshot.Snapshot.State is (int)PlayReadyNativeState.Playing, $"the first video is {(PlayReadyNativeState)snapshot.Snapshot.State}, error 0x{snapshot.Snapshot.ErrorHr:X8}, while the others play");
				smoothPlayback.Update(snapshot);
				await Task.Delay(20);
			}
		}

		async Task PlayAndPauseAndCloseAsync(TestVector vector)
		{
			await using var proxy = new SegmentProxy(vector);
			using var other = await PlaybackSession.OpenAsync(proxy, segmentLimit: null, opensBestQuality: false, isLicenseServerBehindProxy: false);
			await other.PlayFromStartAsync();
			await other.PlaySmoothlyToAsync(8_000, TimeSpan.FromSeconds(48), $"the {vector.Name} video never reached 8 s");
			other.Player.Pause();
			await other.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Paused, TimeSpan.FromSeconds(10), $"the {vector.Name} video was never paused");
			Console.WriteLine($"  the {vector.Name} video played 8 s, while the first one is at {session.Position.TotalSeconds:F1} s");
		}
	}

	static async Task SeveralProcesses_AllPlay(PlaybackSession session)
	{
		// Arrange
		var testPath = Environment.ProcessPath ?? throw new InvalidOperationException("The test process has no path.");

		// Act
		var processes = Enumerable.Range(0, 5).Select(_ => Process.Start(testPath, "shortreplay")).ToList();
		await session.PlayFromStartAsync();
		await Task.WhenAll(processes.Select(p => p.WaitForExitAsync()));

		// Assert
		var failedCount = processes.Count(p => p.ExitCode is not (int)ScenarioExitCode.Passed);
		PlaybackSession.AssertTrue(failedCount is 0, $"{failedCount} of the other {processes.Count} processes failed");
	}

	// Services often encrypt the same media with both schemes and one key, and a persistent license for one scheme cannot play the other
	static async Task MediaEncryptedWithCencAndThenWithCbcs_BothPlay(PlaybackSession session)
	{
		// Arrange
		await ProtectedMedia_GetsALicenseAndPlays(session);
		var testPath = Environment.ProcessPath ?? throw new InvalidOperationException("The test process has no path.");

		// Act
		using var cbcsProcess = Process.Start(testPath, cbcsScenarioName);
		await cbcsProcess.WaitForExitAsync();

		// Assert
		PlaybackSession.AssertTrue(cbcsProcess.ExitCode is (int)ScenarioExitCode.Passed, "the same media encrypted with cbcs did not play");
	}

	static async Task ExpiredLicense_FailsWithAMessageThatSaysSo(PlaybackSession session)
	{
		// Act
		var errorCode = await session.WaitForErrorAsync();

		// Assert
		AssertMessageContains(errorCode, "expired");
	}

	// The PlayReady CDM of Windows plays on after the expiration with software DRM and does not report it, also for a license with a
	// real-time expiration. Another version of Windows may stop it: that is right too, as long as the app is told why
	static async Task LicenseThatExpiresDuringPlayback_PlaysOnOrFailsWithAMessageThatSaysSo(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();

		// Act
		var (errorCode, _) = await session.PlayUntilErrorOrPositionAsync((long)timeUntilExpiration.TotalMilliseconds + 8_000);

		// Assert
		if (errorCode is not 0)
		{
			AssertMessageContains(errorCode, "expired");
		}
	}

	static async Task RefusedLicense_FailsWithTheReasonOfTheServer(PlaybackSession session, string reason)
	{
		// Act
		await session.WaitForErrorAsync();

		// Assert
		var licenseServerUrl = session.Proxy.Vector.LicenseServerUrl;
		PlaybackSession.AssertTrue(session.Player.LastLicenseError == $"The license request to {licenseServerUrl.Host} failed: {reason}", $"the message is: {session.Player.LastLicenseError}");
	}

	// Whether Windows can switch HDCP on depends on the display, and a CI runner has none
	static async Task LicenseThatRequiresHdcp_PlaysOrFailsWithAMessageThatNamesTheDisplay(PlaybackSession session)
	{
		// Act
		session.Player.Play();
		var (errorCode, positionMs) = await session.PlayUntilErrorOrPositionAsync(5_000);

		// Assert
		Console.WriteLine(errorCode is 0 ? $"  it played to {positionMs} ms: the display supports HDCP" : $"  it failed with 0x{errorCode:X8}: Windows could not switch HDCP on");
		if (errorCode is not 0)
		{
			AssertMessageContains(errorCode, "HDCP");
		}
	}

	// On the PC where this was written, Windows never starts cenc audio with hardware DRM, also in Edge
	static async Task HardwareDrmWithAudio_PlaysOrFailsWithAMessageThatSaysSo(PlaybackSession session)
	{
		// Act
		session.Player.Play();
		var (errorCode, positionMs) = await session.PlayUntilErrorOrPositionAsync(5_000);

		// Assert
		var message = PlayReadyError.GetMessage(errorCode, session.Player.LastLicenseError);
		Console.WriteLine(errorCode is 0 ? $"  it played to {positionMs} ms" : $"  {message}");
		PlaybackSession.AssertTrue(errorCode is 0 || message.Contains("SL3000", StringComparison.Ordinal), $"the message is '{message}'");
	}

	static async Task LicenseForHardwareDrmOnly_FailsWithAMessageThatNamesTheSecurityLevel(PlaybackSession session)
	{
		// Act
		var message = PlayReadyError.GetMessage(await session.WaitForErrorAsync(), session.Player.LastLicenseError);

		// Assert
		Console.WriteLine($"  {message}");
		PlaybackSession.AssertTrue(message.Contains("SL3000", StringComparison.Ordinal), $"the message is '{message}'");
	}

	static async Task LicenseWithARestriction_FailsWithAMessageThatNamesIt(PlaybackSession session, string expected)
	{
		// Act
		var errorCode = await session.WaitForErrorAsync();

		// Assert
		Console.WriteLine($"  {PlayReadyError.GetMessage(errorCode)}");
		AssertMessageContains(errorCode, expected);
	}

	static void AssertMessageContains(int errorCode, string expected)
	{
		var message = PlayReadyError.GetMessage(errorCode);
		PlaybackSession.AssertTrue(message.Contains(expected, StringComparison.Ordinal), $"it failed with 0x{errorCode:X8}, whose message is: {message}");
	}

	static async Task FastConnection_PlaysTheBestQuality(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();

		// Act & Assert
		await session.PlayUntilDecodedHeightAsync(height => height is 1080, TimeSpan.FromSeconds(40), "the video never became 1080p");
	}

	static async Task SeekAfterTheQualityChanged_PlaysOnFromThere(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.PlayUntilDecodedHeightAsync(height => height is 1080, TimeSpan.FromSeconds(40), "the video never became 1080p");
		var target = TimeSpan.FromMinutes(10);

		// Act
		await session.SeekAndWaitAsync(target);
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs > target.TotalMilliseconds, TimeSpan.FromSeconds(30), "it did not play on after the seek");

		// Assert
		await session.PlaySmoothlyToAsync((long)target.TotalMilliseconds + 8_000, TimeSpan.FromSeconds(30), "playback never reached 8 s after the seek");
	}

	static async Task FastConnection_PlaysABetterQuality(PlaybackSession session)
	{
		// Arrange
		var firstHeight = session.Video.Height;
		await session.PlayFromStartAsync();

		// Act & Assert
		await session.PlayUntilDecodedHeightAsync(height => height > firstHeight, TimeSpan.FromSeconds(40), "the video never became sharper");
	}

	static async Task SeekFarAhead_FetchesTheSegmentsOfBothTracksThatContainIt(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(2_000, "playback never reached 2 s");
		var target = TimeSpan.FromMinutes(10) + TimeSpan.FromMilliseconds(500);

		// Act
		await session.SeekAndWaitAsync(target);

		// Assert
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs > target.TotalMilliseconds + 5_000, TimeSpan.FromSeconds(30), "it did not play on after the seek");
		var requests = session.Proxy.GetSegmentEvents().Where(e => e.Kind is SegmentEventKind.Started).ToList();
		AssertFirstRequestContains("video", session.Video);
		AssertFirstRequestContains("audio", session.Audio);

		void AssertFirstRequestContains(string trackName, DashTrack track)
		{
			var expectedNumber = session.FirstNumber + track.GetSegmentIndex(target);
			// The player still fetches one segment after the other until the seek reaches it
			var numbers = requests.Where(e => e.Track == trackName).Select(e => e.Number).ToList();
			var firstNumber = numbers.Zip(numbers.Skip(1)).First(pair => pair.Second > pair.First + 1).Second;
			PlaybackSession.AssertTrue(firstNumber == expectedNumber, $"the first {trackName} segment after the seek is {firstNumber}, but {expectedNumber} contains the target");
		}
	}

	static async Task SeveralPeriods_PlayOneAfterTheOther(PlaybackSession session)
	{
		// Arrange
		var periods = session.Video.Periods;
		await session.PlayFromStartAsync();

		foreach (var period in periods)
		{
			// Act
			var checkedPosition = (long)period.Start.TotalMilliseconds + 4_000;
			var remainingMs = checkedPosition - session.Position.TotalMilliseconds;
			await session.PlaySmoothlyToAsync(checkedPosition, TimeSpan.FromMilliseconds(remainingMs + 1_500), $"the Period at {period.Start.TotalSeconds} s did not play in time");

			// Assert
			var decodedHeight = session.Player.TryGetQualitySnapshot(out var snapshot) ? snapshot.DecodedHeight : 0;
			Console.WriteLine($"  at {session.Position.TotalSeconds:F1} s the video is {decodedHeight} pixels high");
			PlaybackSession.AssertTrue(decodedHeight == period.Height, $"the video at {session.Position.TotalSeconds:F1} s is {decodedHeight} pixels high instead of {period.Height}");
		}

		// Act
		await session.PlaySmoothlyToAsync(long.MaxValue, session.Duration - session.Position + TimeSpan.FromSeconds(4), "the media never ended");

		// Assert
		session.AssertLastSegmentsWereFetched();
		var repeatedCount = session.Proxy.GetSegmentEvents().Where(e => e.Kind is SegmentEventKind.Started).GroupBy(e => (e.Track, e.Number)).Count(g => g.Count() > 1);
		PlaybackSession.AssertTrue(repeatedCount is 0, $"{repeatedCount} segments were fetched more than once");
	}

	static async Task BetterQualityWithoutALicense_IsNotPlayed(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();

		// Act
		var sequence = session.Player.SelectVideoTrack(1, session.VideoTracks[1], keepsBuffer: false);
		await session.PlaySmoothlyToAsync(24_000, TimeSpan.FromSeconds(28), "playback never reached 24 s");

		// Assert
		PlaybackSession.AssertTrue(session.Player.TryGetQualitySnapshot(out var snapshot) && snapshot.VideoTrackAppliedSeq >= sequence, "the switch was neither made nor refused");
		PlaybackSession.AssertTrue(snapshot.VideoTrackIndex is 0 && snapshot.DecodedHeight == session.Video.Height, $"the video is {snapshot.DecodedHeight} pixels high");
	}

	static async Task KeyRotation_PlaysToTheEnd(PlaybackSession session)
	{
		// Act
		await session.PlayFromStartAsync();
		await session.PlaySmoothlyToAsync(long.MaxValue, session.Duration + TimeSpan.FromSeconds(4), "the media never ended");

		// Assert
		session.AssertLastSegmentsWereFetched();
	}

	static async Task LaterKeyWithoutALicense_FailsWithAMessageThatSaysSo(PlaybackSession session)
	{
		// Act
		var message = PlayReadyError.GetMessage(await session.WaitForErrorAsync());

		// Assert
		Console.WriteLine($"  {message}");
		PlaybackSession.AssertTrue(message.Contains("no PlayReady license for one of the keys", StringComparison.Ordinal), $"the message is '{message}'");
	}

	static async Task NetworkThatIsDownWhileTheBufferLasts_IsNotNoticed(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitUntilBufferedAsync(TimeSpan.FromSeconds(25));

		// Act
		session.Proxy.Fault = NetworkFault.ConnectionLost;
		await session.PlaySmoothlyToAsync((long)session.Position.TotalMilliseconds + 15_000, TimeSpan.FromSeconds(18), "it did not play on without the network");
		session.Proxy.Fault = null;

		// Assert
		await session.PlaySmoothlyToAsync((long)session.Position.TotalMilliseconds + 25_000, TimeSpan.FromSeconds(28), "it did not play on after the network was back");
		session.AssertNoSegmentIsMissing();
	}

	static async Task NetworkThatIsDownLongerThanTheBufferLasts_StopsTheMediaUntilItIsBack(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(2_000, "playback never reached 2 s");

		// Act
		session.Proxy.Fault = NetworkFault.NeverAnswered;
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Buffering, TimeSpan.FromSeconds(50), "it never waited for the network");

		// Assert
		var position = session.Position;
		await Task.Delay(TimeSpan.FromSeconds(8));
		session.PrintState();
		PlaybackSession.AssertTrue(session.Position - position < TimeSpan.FromMilliseconds(500), $"the position went on from {position.TotalSeconds:F1} s to {session.Position.TotalSeconds:F1} s without a picture");

		// Act
		session.Proxy.Fault = null;

		// Assert
		await session.WaitUntilAsync(s => s.PositionMs > position.TotalMilliseconds + 1_000, TimeSpan.FromSeconds(20), "it did not play on after the network was back");
		PlaybackSession.AssertTrue(session.Position < position + TimeSpan.FromSeconds(3), $"it played on at {session.Position.TotalSeconds:F1} s instead of {position.TotalSeconds:F1} s");
		await session.PlaySmoothlyToAsync((long)position.TotalMilliseconds + 9_000, TimeSpan.FromSeconds(12), "it did not play on smoothly after the network was back");
		session.AssertNoSegmentIsMissing();
	}

	static async Task NetworkThatStaysDown_FailsTheMediaAfterWhatIsBufferedHasPlayed(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(2_000, "playback never reached 2 s");

		// Act
		session.Proxy.Fault = NetworkFault.ConnectionLost;
		var bufferedMs = session.Player.TryGetQualitySnapshot(out var snapshot) ? snapshot.BufferedMs : 0;
		var expectedMs = snapshot.Snapshot.PositionMs + bufferedMs - 1_000;
		var (errorCode, positionMs) = await session.PlayUntilErrorOrPositionAsync((long)session.Duration.TotalMilliseconds);

		// Assert
		Console.WriteLine($"  it failed at {positionMs} ms: {PlayReadyError.GetMessage(errorCode)}");
		AssertMessageContains(errorCode, "could not be downloaded");
		PlaybackSession.AssertTrue(positionMs >= expectedMs, $"it failed at {positionMs} ms, although it was buffered to {expectedMs} ms");
	}

	static async Task SeekWhileTheNetworkIsDown_IsAppliedOnceItIsBack(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(2_000, "playback never reached 2 s");
		var target = TimeSpan.FromMinutes(5);

		// Act
		session.Proxy.Fault = NetworkFault.ConnectionLost;
		var sequence = session.Player.Seek(target);
		await Task.Delay(TimeSpan.FromSeconds(12));
		session.Proxy.Fault = null;

		// Assert
		await session.WaitUntilAsync(s => s.SeekAppliedSeq >= sequence && s.PositionMs > target.TotalMilliseconds + 5_000, TimeSpan.FromSeconds(20), "the seek was not applied after the network was back");
	}

	static async Task FirstRequestThatIsNeverAnswered_IsMadeAgain(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();

		// Act
		session.Proxy.Fault = NetworkFault.NeverAnswered;
		session.ReopenWithAudioTrack(0);
		await Task.Delay(TimeSpan.FromSeconds(4));
		session.Proxy.Fault = null;

		// Assert
		await session.WaitUntilAsync(s => s.PositionMs > 4_000, TimeSpan.FromSeconds(40), "the media never opened");
	}

	static async Task LicenseServerThatIsDownForALaterKey_IsAskedAgain(PlaybackSession session)
	{
		// Arrange: the media opens with three keys, and how many more it gets before it plays depends on the connection
		session.Proxy.LicenseCountUntilTheServerIsDown = 4;
		await session.PlayFromStartAsync();

		// Act
		await session.WaitUntilOrTimeoutAsync(() => session.Proxy.LostLicenseRequestCount > 0, TimeSpan.FromSeconds(20));
		PlaybackSession.AssertTrue(session.Proxy.LostLicenseRequestCount > 0, "no license was requested while the server was down");
		await Task.Delay(TimeSpan.FromSeconds(12));
		session.Proxy.LicenseCountUntilTheServerIsDown = null;

		// Assert
		await session.PlaySmoothlyToAsync(long.MaxValue, session.Duration + TimeSpan.FromSeconds(4), "the media never ended");
	}

	// Refusing the better quality once fetched the old one in a request that a seek cancelled, which counted as a network failure
	static async Task SeekRightAfterABetterQualityWasRefused_PlaysOnFromThere(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		var target = session.Duration - TimeSpan.FromSeconds(8);

		// Act
		var eventCount = session.Proxy.GetSegmentEvents().Count;
		session.Player.SelectVideoTrack(1, session.VideoTracks[1], keepsBuffer: false);
		await session.WaitUntilOrTimeoutAsync(() => session.Proxy.GetSegmentEvents().Skip(eventCount).Any(e => e.Track is "video" && e.Kind is SegmentEventKind.Done), TimeSpan.FromSeconds(10));
		session.Proxy.VideoDelayMs = 3_000;
		await session.WaitUntilOrTimeoutAsync(() => session.Proxy.GetSegmentEvents() is [.., { Track: "video", Kind: SegmentEventKind.Started }], TimeSpan.FromSeconds(10));
		var sequence = session.Player.Seek(target);

		// Assert
		await session.WaitUntilAsync(s => s.SeekAppliedSeq >= sequence && s.PositionMs > target.TotalMilliseconds + 2_000, TimeSpan.FromSeconds(30), "it did not play on after the seek");
	}

	static async Task SeekIntoTheLastFragmentOfASegment_PlaysOnFromThere(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(2_000, "playback never reached 2 s");

		// Act
		var target = TimeSpan.FromSeconds(SeveralFragmentsTestVector.SegmentSeconds * 4 + SeveralFragmentsTestVector.FragmentSeconds + 1);
		await session.SeekAndWaitAsync(target);

		// Assert
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs > target.TotalMilliseconds + 2_000, TimeSpan.FromSeconds(10), "it did not play on after the seek");
		PlaybackSession.AssertTrue(session.Position < target + TimeSpan.FromSeconds(4), $"it plays at {session.Position.TotalSeconds:F1} s after the seek to {target.TotalSeconds} s");
		await session.WaitForEndAsync(session.Duration - session.Position + TimeSpan.FromSeconds(4));
		session.AssertLastSegmentsWereFetched();
	}

	static async Task PeriodsWithoutTheirLastSegment_PlayAndEnd(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();

		// Act & Assert
		await session.WaitForPositionAsync((long)(MissingLastSegmentTestVector.PeriodSeconds * 1000) + 3_000, "it did not play on in the second Period");
		await session.WaitForEndAsync(TimeSpan.FromSeconds(30));

		// Act
		await session.SeekAndWaitAsync(TimeSpan.FromSeconds(10));
		session.Player.Play();
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs > 12_000, TimeSpan.FromSeconds(20), "it did not play on after the seek back");
		await session.SeekAndWaitAsync(session.Duration - TimeSpan.FromMilliseconds(50));

		// Assert
		await session.WaitForEndAsync(TimeSpan.FromSeconds(30));
	}

	static async Task SeekIntoAnotherPeriodAndBack_PlaysOnFromThere(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(2_000, "playback never reached 2 s");

		foreach (var target in new[] { 45, 12, 5, 24 }.Select(seconds => TimeSpan.FromSeconds(seconds)))
		{
			// Act
			await session.SeekAndWaitAsync(target);

			// Assert
			await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs > target.TotalMilliseconds + 3_000, TimeSpan.FromSeconds(12), $"it did not play on after the seek to {target.TotalSeconds} s");
			PlaybackSession.AssertTrue(session.Position < target + TimeSpan.FromSeconds(5), $"it plays at {session.Position.TotalSeconds:F1} s after the seek to {target.TotalSeconds} s");
		}

		// Assert
		await session.WaitForEndAsync(session.Duration - session.Position + TimeSpan.FromSeconds(10));
		session.AssertLastSegmentsWereFetched();
	}

	static async Task ConnectionThatBecomesSlow_PlaysALowerQuality(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitUntilAsync(s => s.PositionMs > 1_000, TimeSpan.FromSeconds(20), "the 1080p video never played");

		// Act
		session.Proxy.BitsPerSecond = 1_500_000;

		// Assert
		await session.PlayUntilDecodedHeightAsync(height => height is > 0 and <= 480, TimeSpan.FromSeconds(60), "the video never became smaller");
	}

	static async Task ConnectionThatBecomesSlowDuringASwitch_PlaysOn(PlaybackSession session)
	{
		// Arrange: fast enough for the lowest quality, but a segment of the best one arrives after playback has reached it
		session.Proxy.BitsPerSecondFromAnotherVideo = 1_000_000;
		await session.PlayFromStartAsync();

		// Act
		await session.PlayUntilDecodedHeightAsync(_ => session.Proxy.BitsPerSecond is not null && session.Position > TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(70), "no better video was requested, or it never played to 40 s");

		// Assert: a late better segment would replace what has already played, and everything after it would download again
		var repeatedNumbers = session.Proxy.GetSegmentEvents()
			.Where(e => e.Track is "video" && e.Kind is SegmentEventKind.Done)
			.GroupBy(e => e.Number)
			.Where(e => e.Count() > 1)
			.Select(e => e.Key);
		PlaybackSession.AssertTrue(!repeatedNumbers.Any(), $"these video segments were downloaded again: {string.Join(", ", repeatedNumbers)}");
	}

	static async Task AnotherAudioTrack_KeepsTheQuality(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.PlayUntilDecodedHeightAsync(height => height is 1080, TimeSpan.FromSeconds(40), "the video never became 1080p");

		// Act
		session.ReopenWithAudioTrack(1);
		await session.PlayFromStartAsync();

		// Assert
		await session.PlayUntilDecodedHeightAsync(height => height is 1080, TimeSpan.FromSeconds(5), "the video is not 1080p with the other audio track");
	}

	static async Task AnotherAudioTrack_PlaysOnFromTheSamePosition(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(6_000, "playback never reached 6 s");
		var firstAudioTrack = session.Proxy.LastRequestedAudioTrack;
		var position = session.Position;

		// Act
		session.ReopenWithAudioTrack(1);
		await session.WaitUntilAsync(s => s.Handle is not 0, TimeSpan.FromSeconds(60), "the media never opened with the other audio track");
		await session.SeekAndWaitAsync(position);

		// Assert
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs > position.TotalMilliseconds + 3_000, TimeSpan.FromSeconds(20), "it did not play on with the other audio track");
		PlaybackSession.AssertTrue(session.Position < position + TimeSpan.FromSeconds(6), $"it did not play on from {position.TotalSeconds:F1} s, but is at {session.Position.TotalSeconds:F1} s");
		PlaybackSession.AssertTrue(session.Proxy.LastRequestedAudioTrack != firstAudioTrack, $"the audio is still {firstAudioTrack}");
	}

	static async Task Speed_IsTheSpeedOfTheMediaAlsoAfterASeekAndAPause(PlaybackSession session)
	{
		// Arrange: a speed that is set before Play counts as well
		const double fast = 2;
		const double slow = 0.5;
		session.Player.SetRate(fast);

		// Act
		await session.PlayFromStartAsync();

		// Assert
		await AssertSpeedAsync(fast, "after Play");

		// Act
		session.Player.Seek(TimeSpan.FromMinutes(5));
		await session.WaitForPositionAsync(5 * 60_000, "the seek to 5 min was not applied");

		// Assert
		await AssertSpeedAsync(fast, "after a seek");

		// Act
		session.Player.Pause();
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Paused, TimeSpan.FromSeconds(10), "Pause never reached Paused");
		session.Player.Play();
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing, TimeSpan.FromSeconds(10), "Play never reached Playing");

		// Assert
		await AssertSpeedAsync(fast, "after a pause");

		// Act
		session.Player.SetRate(slow);

		// Assert
		await AssertSpeedAsync(slow, "after it was changed");

		async Task AssertSpeedAsync(double expectedSpeed, string moment)
		{
			// The sound that Windows holds already still plays at the old speed
			await Task.Delay(1500);
			var start = session.Position;
			var clock = Stopwatch.StartNew();
			await Task.Delay(4000);
			var speed = (session.Position - start) / clock.Elapsed;
			Console.WriteLine($"  {moment} the media plays at {speed:F2}x");
			PlaybackSession.AssertTrue(Math.Abs(speed - expectedSpeed) < expectedSpeed * 0.15, $"{moment} the media plays at {speed:F2}x instead of {expectedSpeed}x");
		}
	}

	static async Task MediaOpenedAgain_KeepsItsSpeedAndStaysPaused(PlaybackSession session)
	{
		// Arrange
		const double speed = 2;
		await session.PlayFromStartAsync();
		session.Player.SetRate(speed);

		// Act
		session.Reopen();

		// Assert: it plays without a call of Play
		await session.WaitForPositionAsync(2_000, "the media that was opened again never played 2 s");
		var start = session.Position;
		var clock = Stopwatch.StartNew();
		await Task.Delay(4000);
		var speedAfterwards = (session.Position - start) / clock.Elapsed;
		PlaybackSession.AssertTrue(Math.Abs(speedAfterwards - speed) < speed * 0.15, $"the media that was opened again plays at {speedAfterwards:F2}x instead of {speed}x");

		// Act
		session.Player.Pause();
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Paused, TimeSpan.FromSeconds(10), "Pause never reached Paused");
		session.Reopen();
		await session.WaitUntilAsync(s => s.Handle is not 0 && s.State is (int)PlayReadyNativeState.Paused, TimeSpan.FromSeconds(60), "the media that was opened again never became paused");
		var pausedPosition = session.Position;
		await Task.Delay(2000);

		// Assert
		PlaybackSession.AssertTrue(session.Position - pausedPosition < TimeSpan.FromMilliseconds(200), $"the paused media played on from {pausedPosition.TotalSeconds:F1} s to {session.Position.TotalSeconds:F1} s");
	}

	static async Task MediaOpenedAgainAndAgain_LeavesAlmostNoHandlesBehind(PlaybackSession session)
	{
		// Arrange: the first openings also load what Windows keeps for all later ones
		const int warmUpCount = 3;
		const int count = 7;

		// Windows itself keeps about 1, and more than 20 when the protected process of the media stays
		const int allowedHandlesPerOpening = 12;
		await session.PlayFromStartAsync();
		await OpenAgainAsync(warmUpCount);
		var handleCountBefore = CountHandles();

		// Act
		await OpenAgainAsync(count);

		// Assert
		var handlesPerOpening = (CountHandles() - handleCountBefore) / (double)count;
		Console.WriteLine($"  each opening left {handlesPerOpening:F1} handles behind");
		PlaybackSession.AssertTrue(handlesPerOpening <= allowedHandlesPerOpening, $"each opening left {handlesPerOpening:F1} handles behind");

		async Task OpenAgainAsync(int times)
		{
			for (var i = 0; i < times; i++)
			{
				session.Reopen();
				await session.PlayFromStartAsync();
				await session.WaitForPositionAsync(500, "playback never reached 0.5 s");
			}
		}

		static int CountHandles()
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
			using var process = Process.GetCurrentProcess();
			return process.HandleCount;
		}
	}

	static async Task MediaWithAStoredLicense_LeavesNoLicenseBehindWhenItCloses(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		var countOfOneOpening = LicenseStore.CountLicenses(PlaybackSession.DataFolder);
		PlaybackSession.AssertTrue(countOfOneOpening > 0, "the license was not stored");

		// Act
		for (var i = 0; i < 4; i++)
		{
			session.Reopen();
			await session.PlayFromStartAsync();
		}

		// Assert
		var count = LicenseStore.CountLicenses(PlaybackSession.DataFolder);
		Console.WriteLine($"  licenses stored by one opening: {countOfOneOpening}, after 5 openings: {count}");
		PlaybackSession.AssertTrue(count <= countOfOneOpening, $"5 openings left {count} licenses in the store, and one stores {countOfOneOpening}");
	}

	static async Task LicensesLeftByAnotherProcess_AreDeletedByTheNextOne(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		var folder = LicenseStore.CreateFolderPath();
		var countOfOneProcess = await PlayInAnotherProcessAsync();
		if (countOfOneProcess is 0)
		{
			throw new InconclusiveException("the other process left no license behind");
		}

		// Act
		var count = await PlayInAnotherProcessAsync();

		// Assert
		Console.WriteLine($"  licenses left by one process: {countOfOneProcess}, by two after each other: {count}");
		LicenseStore.TryDeleteFolder(folder);
		PlaybackSession.AssertTrue(count <= countOfOneProcess, $"two processes left {count} licenses in the store, and one leaves {countOfOneProcess}");

		async Task<int> PlayInAnotherProcessAsync()
		{
			var startInfo = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("The test process has no path."), storedLicenseScenarioName);
			startInfo.Environment[LicenseStore.FolderVariable] = folder;
			using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("The other process did not start.");
			await process.WaitForExitAsync();
			PlaybackSession.AssertTrue(process.ExitCode is (int)ScenarioExitCode.Passed, "the other process failed");
			await LicenseStore.WaitUntilClosedAsync(folder);
			return LicenseStore.CountLicenses(folder);
		}
	}

	static async Task StopThenPlay_PlaysFromTheStart(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(6_000, "playback never reached 6 s");

		// Act
		session.Player.Pause();
		await session.SeekAndWaitAsync(TimeSpan.Zero);

		// Assert
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Paused && s.PositionMs < 1_000, TimeSpan.FromSeconds(10), "Stop did not leave it paused at 0");

		// Act
		session.Player.Play();

		// Assert
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs is >= 2_000 and < 8_000, TimeSpan.FromSeconds(15), "Play after Stop did not play from the start");
	}

	static async Task PauseThenStopThenPlay_PlaysFromTheStart(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(6_000, "playback never reached 6 s");

		// Act
		session.Player.Pause();

		// Assert
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Paused, TimeSpan.FromSeconds(10), "Pause did not pause");

		// Act
		await Task.Delay(1_000);
		session.Player.Pause();
		await session.SeekAndWaitAsync(TimeSpan.Zero);
		session.Player.Play();

		// Assert
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs is >= 2_000 and < 8_000, TimeSpan.FromSeconds(15), "Play after Pause and Stop did not play from the start");
	}

	static async Task SeekBackIntoTheBuffer_PlaysOnWithoutFetchingEarlierSegmentsAgain(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(20_000, "playback never reached 20 s");
		var eventCountBeforeSeek = session.Proxy.GetSegmentEvents().Count;
		var highestVideoNumberBeforeSeek = session.GetHighestFetchedNumber("video");

		// 5 s, not more: the buffer keeps 300 samples behind the playhead per track, about 12 s of this video but only about 7 s of its audio
		var target = TimeSpan.FromMilliseconds(session.Position.TotalMilliseconds - 5_000);

		// Act
		await session.SeekAndWaitAsync(target);

		// Assert
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs > target.TotalMilliseconds + 3_000, TimeSpan.FromSeconds(15), "it did not play on after the seek back");
		var refetched = session.Proxy.GetSegmentEvents().Skip(eventCountBeforeSeek).Where(e => e.Kind is SegmentEventKind.Started && e.Number < highestVideoNumberBeforeSeek).ToList();
		PlaybackSession.AssertTrue(refetched.Count is 0, $"the buffered seek fetched earlier segments again: {FormatSegments(refetched)}");
	}

	static async Task BufferedSeekThatCancelsAnAudioRequest_FetchesThatAudioAgainBeforeMoreVideo(PlaybackSession session)
	{
		// Arrange
		session.Proxy.AudioDelayMs = 1_500;
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(10_000, "playback never reached 10 s");

		// Act & Assert
		await SeekWhileAnAudioRequestIsInFlightAndAssertTheAudioCatchesUpAsync(session);
	}

	static async Task PlayToTheEndThenPlay_FetchesBothLastSegmentsAndRestartsFromTheStart(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(2_000, "playback never reached 2 s");

		// Act
		await session.SeekAndWaitAsync(session.Duration - TimeSpan.FromSeconds(14));

		// Assert
		await session.WaitForEndAsync(TimeSpan.FromSeconds(45));
		session.AssertLastSegmentsWereFetched();

		// Act: what PlayReadyMediaPlayer.Play does at the end
		await session.SeekAndWaitAsync(TimeSpan.Zero);
		session.Player.Play();

		// Assert
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs is >= 2_000 and < 10_000, TimeSpan.FromSeconds(20), "Play at the end did not play from the start");
	}

	static async Task SeekBackIntoTheBufferAtTheEnd_FetchesNoSegmentAgainAndEndsAgain(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(2_000, "playback never reached 2 s");
		await session.SeekAndWaitAsync(session.Duration - TimeSpan.FromSeconds(14));
		await session.WaitForEndAsync(TimeSpan.FromSeconds(45));
		var eventCountBeforeSeek = session.Proxy.GetSegmentEvents().Count;

		// Act
		await session.SeekAndWaitAsync(session.Duration - TimeSpan.FromSeconds(4));
		session.Player.Play();

		// Assert
		await session.WaitForEndAsync(TimeSpan.FromSeconds(20));
		var fetched = session.Proxy.GetSegmentEvents().Skip(eventCountBeforeSeek).Where(e => e.Kind is SegmentEventKind.Started).ToList();
		PlaybackSession.AssertTrue(fetched.Count is 0, $"the seek back into the buffer at the end fetched segments again: {FormatSegments(fetched)}");
	}

	static async Task BufferedSeekThatCancelsAnAudioRequestNearTheEnd_StillFetchesTheLastAudioSegmentAndEnds(PlaybackSession session)
	{
		// Arrange
		session.Proxy.AudioDelayMs = 1_500;
		session.Proxy.AudioDelayFromNumber = session.GetLastNumber(session.Audio) - 12;
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(2_000, "playback never reached 2 s");
		await session.SeekAndWaitAsync(session.Duration - TimeSpan.FromSeconds(44));
		await session.WaitForPositionAsync((long)(session.Duration.TotalMilliseconds - 40_000), "playback never resumed after the seek near the end");

		// Act & Assert
		await SeekWhileAnAudioRequestIsInFlightAndAssertTheAudioCatchesUpAsync(session);

		// Assert
		await session.WaitForEndAsync(TimeSpan.FromSeconds(70));
		session.AssertLastSegmentsWereFetched();
	}

	static async Task StopEarly_IsServedFromTheBufferWithoutFetchingAgain(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(4_000, "playback never reached 4 s");
		var eventCountBeforeStop = session.Proxy.GetSegmentEvents().Count;

		// Act
		session.Player.Pause();
		await session.SeekAndWaitAsync(TimeSpan.Zero);
		session.Player.Play();

		// Assert
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs is >= 1_000 and < 4_000, TimeSpan.FromSeconds(15), "Play after Stop did not play from the start");
		var refetched = session.Proxy.GetSegmentEvents().Skip(eventCountBeforeStop).Where(e => e.Kind is SegmentEventKind.Started && e.Number == session.FirstNumber).ToList();
		PlaybackSession.AssertTrue(refetched.Count is 0, $"Stop fetched the first segments again: {FormatSegments(refetched)}");
	}

	static async Task SeekAndPlayOn_IsAppliedAndTheMediaEnds(PlaybackSession session, TimeSpan target)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForPositionAsync(4_000, "playback never reached 4 s");
		Console.WriteLine($"  seek to {target.TotalSeconds:F2} s (duration {session.Duration.TotalSeconds:F2} s)");

		// Act
		await session.SeekAndWaitAsync(target);

		// Assert
		session.PrintState();
		await session.WaitForEndAsync(TimeSpan.FromSeconds(30));
	}

	static async Task PlayAtTheEnd_PlaysFromTheStartAgain(PlaybackSession session)
	{
		// Arrange
		await session.PlayFromStartAsync();
		await session.WaitForEndAsync(TimeSpan.FromSeconds(40));

		// Act: what PlayReadyMediaPlayer.Play does at the end
		await session.SeekAndWaitAsync(TimeSpan.Zero);
		session.Player.Play();

		// Assert
		await session.WaitUntilAsync(s => s.State is (int)PlayReadyNativeState.Playing && s.PositionMs is >= 2_000 and < 10_000, TimeSpan.FromSeconds(20), "Play at the end did not play from the start");
	}

	// Waits until audio segment k is in flight after video segment k was appended, then seeks into the buffer, which cancels that
	// audio request. The feeder once fetched video k + 1 before audio k, and stayed out of step for the rest of the media.
	static async Task SeekWhileAnAudioRequestIsInFlightAndAssertTheAudioCatchesUpAsync(PlaybackSession session)
	{
		const int attemptCount = 6;
		var unbufferedSeekCount = 0;
		for (var attempt = 1; attempt <= attemptCount; attempt++)
		{
			var audioNumber = -1;
			await session.WaitUntilOrTimeoutAsync(() => (audioNumber = session.Proxy.FindAudioInFlightAfterItsVideo()) >= 0, TimeSpan.FromSeconds(20));
			PlaybackSession.AssertTrue(audioNumber >= 0, "no audio segment request was ever in flight after its video segment");

			var eventCountBeforeSeek = session.Proxy.GetSegmentEvents().Count;

			// Into segment k - 1, the last one both tracks have whole, and not behind the playhead, as the buffer behind it is trimmed
			var target = TimeSpan.FromMilliseconds(Math.Max(session.Position.TotalMilliseconds, ((audioNumber - session.FirstNumber - 1) * session.SegmentDurationMs) + 500));
			await session.SeekAndWaitAsync(target);

			await session.WaitUntilOrTimeoutAsync(() => session.Proxy.GetSegmentEvents().Skip(eventCountBeforeSeek).Any(e => e.Track is "audio" && e.Number == audioNumber && e.Kind is not SegmentEventKind.Started), TimeSpan.FromSeconds(10));
			var wasAudioRequestCancelled = session.Proxy.GetSegmentEvents().Skip(eventCountBeforeSeek).Any(e => e.Track is "audio" && e.Number == audioNumber && e.Kind is SegmentEventKind.Aborted);
			var requestsAfterSeek = await session.WaitForRequestsAsync(eventCountBeforeSeek, 3, TimeSpan.FromSeconds(60));
			var videoNumbers = requestsAfterSeek.Where(e => e.Track is "video").Select(e => e.Number).Take(3).ToList();
			var audioNumbers = requestsAfterSeek.Where(e => e.Track is "audio").Select(e => e.Number).Take(3).ToList();
			Console.WriteLine($"  attempt {attempt}: audio {audioNumber} in flight; seek to {target.TotalSeconds:F1} s; then video {string.Join(",", videoNumbers)} audio {string.Join(",", audioNumbers)}{(wasAudioRequestCancelled ? string.Empty : " (audio request finished, not cancelled)")}");

			// A seek the buffer cannot serve restarts both tracks at the target's segment, so there is no race to check
			var targetNumber = session.FirstNumber + (int)(target.TotalMilliseconds / session.SegmentDurationMs);
			var wasSeekBuffered = videoNumbers.Count > 0 && videoNumbers[0] > targetNumber;
			if (!wasSeekBuffered)
			{
				unbufferedSeekCount++;
			}

			if (!wasAudioRequestCancelled || !wasSeekBuffered || audioNumbers.Count is 0)
			{
				continue;
			}

			var hasAudioCaughtUp = requestsAfterSeek[0].Track is "audio" && audioNumbers.SequenceEqual(Enumerable.Range(audioNumber, 3)) && videoNumbers.SequenceEqual(Enumerable.Range(audioNumber + 1, 3));
			PlaybackSession.AssertTrue(hasAudioCaughtUp, $"audio {audioNumber} was not fetched first and followed by the next segments: video {string.Join(",", videoNumbers)}, audio {string.Join(",", audioNumbers)}");
			return;
		}

		throw new InconclusiveException(unbufferedSeekCount is attemptCount
			? $"none of the {attemptCount} seeks into the buffer was served from it, so the buffered-seek path never ran"
			: $"no seek cancelled an audio request in {attemptCount} attempts");
	}

	static string FormatSegments(IEnumerable<SegmentEvent> events) => string.Join(", ", events.Select(e => $"{e.Track} {e.Number}"));
}