using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>Native backend playback/error state, mirroring the native <c>CtmPlayReadySnapshot.state</c> values.</summary>
enum PlayReadyNativeState
{
	Idle = 0,
	Loading = 1,
	Playing = 2,
	Paused = 3,
	Stopped = 4,
	Error = 5,
	Ended = 6,

	/// <summary>It should play, but the media that comes next has not arrived.</summary>
	Buffering = 7,
}

/// <summary>Everything <see cref="PlayReadyNativePlayer"/> needs to open a DASH/CENC source: the manifest's resolved
/// segment addressing (see <see cref="DashManifest"/>) plus the license server the license challenge is POSTed to.</summary>
sealed record PlayReadyOpenRequest
{
	/// <summary>The qualities of the video, in ascending order, whose segments start at the same times.</summary>
	public required IReadOnlyList<DashTrack> VideoTracks { get; init; }

	/// <summary>Which of <see cref="VideoTracks"/> opens.</summary>
	public int VideoTrackIndex { get; init; }

	/// <summary>The presentation duration from the manifest, <see cref="TimeSpan.Zero"/> when it has none.</summary>
	public TimeSpan Duration { get; init; }

	/// <summary>Whether it is a broadcast, whose segments change with <see cref="PlayReadyNativePlayer.UpdateSegments"/>.</summary>
	public bool IsLive { get; init; }

	/// <summary>Where the media starts to play.</summary>
	public TimeSpan StartPosition { get; init; }

	/// <summary>The sound, or <see langword="null"/> for video without sound.</summary>
	public DashTrack? AudioTrack { get; init; }

	public required Uri LicenseServerUrl { get; init; }
	public IDictionary<string, string> LicenseRequestHeaders { get; init; } = new Dictionary<string, string>();
	public IDictionary<string, string> SegmentRequestHeaders { get; init; } = new Dictionary<string, string>();
}

/// <summary>Blittable mirror of the native <c>CtmPlayReadySnapshot</c>. Field order and types must match exactly —
/// this is read straight out of the atomics of the native session on every poll.</summary>
[StructLayout(LayoutKind.Sequential)]
struct PlayReadyNativeSnapshot
{
	public int State;
	public int ErrorHr;
	public ulong Handle;
	public int Width;
	public int Height;
	public long PositionMs;
	public long DurationMs;
	public ulong PlayAppliedSeq;
	public ulong SeekAppliedSeq;
	public ulong VolumeAppliedSeq;
	public ulong RateAppliedSeq;
}

/// <summary>Blittable mirror of the native <c>CtmPlayReadySnapshotV2</c>: the snapshot, and what <see cref="VideoQualitySelector"/> needs.</summary>
[StructLayout(LayoutKind.Sequential)]
struct PlayReadyNativeQualitySnapshot
{
	public uint StructSize;
	public PlayReadyNativeSnapshot Snapshot;
	public ulong DownloadedBytes;
	public long BufferedMs;
	public int VideoTrackIndex;
	public ulong VideoTrackAppliedSeq;
	public ulong DownloadMs;
	public int DecodedWidth;
	public int DecodedHeight;
	public uint RenderedFrameCount;

	/// <summary>1 when the last switch to another video track was not made because the connection failed.</summary>
	public int WasSwitchLost;

	/// <summary>1 when a broadcast has deleted what comes next: only a seek brings more media.</summary>
	public int IsBehindWindow;
}

/// <summary>
/// Drives the vendored native PlayReady backend (<c>Native/PlayReadyNative</c>, built as
/// <c>CommunityToolkit.Maui.MediaElement.PlayReady.Native.dll</c>): an in-process Media Foundation CDM + custom CENC <c>IMFMediaSource</c>
/// that decodes protected DASH/CENC content and publishes a same-process, shareable DirectComposition surface
/// handle (MauiMediaElement shows it in a SwapChainPanel).
/// <para>License acquisition is bridged back to managed code: the native CDM raises a challenge on an MF thread via
/// <see cref="LicenseThunk"/>, which POSTs it to <see cref="PlayReadyOpenRequest.LicenseServerUrl"/> with
/// <see cref="PlayReadyOpenRequest.LicenseRequestHeaders"/> and hands the response back to the CDM. The engine never
/// sees a key or a decrypted pixel outside the native module.</para>
/// </summary>
sealed unsafe partial class PlayReadyNativePlayer : IDisposable
{
	const string nativeLibraryName = "CommunityToolkit.Maui.MediaElement.PlayReady.Native.dll";

	// kLicenseRefusedByServer in the native component, which then tries hardware DRM
	const int licenseRefusedByServer = 1;

	// kLicenseServerNotReached in the native component, which then asks again
	const int licenseServerNotReached = 2;

	// What a PlayReady license server expects with a challenge (the KeyMessage of the CDM carries the same headers)
	const string challengeContentType = "text/xml";
	const string soapActionHeader = "SOAPAction";
	const string acquireLicenseSoapAction = "\"http://schemas.microsoft.com/DRM/2007/03/protocols/AcquireLicense\"";

	// Less than the 30 s that the native component waits for a license, so that it asks a server that does not answer again
	static readonly HttpClient licenseHttpClient = DownloadClient.Create(TimeSpan.FromSeconds(15));

	readonly string dataRoot;

	// Invalid when the native module is unavailable: the native calls then do nothing
	readonly PlayReadyNativeSessionHandle session = CreateSession();

	// Cancels the license request when the player is disposed: the native session waits for a request in flight before it
	// ends, and the player that replaces this one waits for that
	readonly CancellationTokenSource licenseRequestCancellation = new();

	Thread? thread;
	PlayReadyOpenRequest? request;
	volatile bool isDisposed;
	volatile string? startupError;
	volatile string? licenseError;

	// What CreateReplacement passes on
	bool shouldPlay = true;
	double? volume;
	double? rate;
	nint videoWindowHandle;

	public PlayReadyNativePlayer()
		: this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CommunityToolkit.Maui", "PlayReady"))
	{
	}

	/// <param name="dataRoot">The folder that keeps the PlayReady data, such as the persistent licenses.</param>
	public PlayReadyNativePlayer(string dataRoot) => this.dataRoot = dataRoot;

	/// <summary>Whether the native DLL can be loaded on this machine/architecture.</summary>
	public static bool IsAvailable
	{
		get
		{
			try
			{
				if (!NativeLibrary.TryLoad(nativeLibraryName, typeof(PlayReadyNativePlayer).Assembly,
						DllImportSearchPath.ApplicationDirectory | DllImportSearchPath.AssemblyDirectory, out var handle))
				{
					return false;
				}

				NativeLibrary.Free(handle);
				return true;
			}
			catch
			{
				return false;
			}
		}
	}

	bool HasSession => !session.IsClosed && !session.IsInvalid;

	/// <summary>Creates a player that opens media in place of this one, which can be disposed already. It has the data folder, volume, speed
	/// and window of this player, and plays or pauses as this player was asked to.</summary>
	public PlayReadyNativePlayer CreateReplacement()
	{
		var player = new PlayReadyNativePlayer(dataRoot);
		player.SetVideoWindow(videoWindowHandle);
		if (volume is double currentVolume)
		{
			player.SetVolume(currentVolume);
		}

		if (rate is double currentRate)
		{
			player.SetRate(currentRate);
		}

		if (!shouldPlay)
		{
			player.Pause();
		}

		return player;
	}

	/// <summary>The most recent license-acquisition failure, if any (surfaced separately from the native snapshot's
	/// <see cref="PlayReadyNativeSnapshot.ErrorHr"/> because a relay failure never reaches the native error state on
	/// an old/permissive native build — it just leaves the key unusable).</summary>
	public string? LastLicenseError => licenseError;

	/// <summary>Starts the native backend on a dedicated MTA background thread (the native session is MTA-affine and
	/// blocks for the lifetime of playback). A player starts once: later calls do nothing.</summary>
	public void Start(PlayReadyOpenRequest openRequest)
	{
		ObjectDisposedException.ThrowIf(isDisposed, this);
		if (thread is not null)
		{
			return;
		}

		Directory.CreateDirectory(dataRoot);
		request = openRequest;
		startupError = null;
		licenseError = null;

		thread = new Thread(RunNative) { IsBackground = true, Name = "maui-playready-native" };
		thread.SetApartmentState(ApartmentState.MTA);
		thread.Start();
	}

	void RunNative()
	{
		var openRequest = request ?? throw new InvalidOperationException($"{nameof(RunNative)} started without a request.");

		var videoTrack = default(NativeTrack);
		var audioTrack = default(NativeTrack);
		nint licUrl = 0;
		nint headers = 0;

		var self = GCHandle.Alloc(this);
		try
		{
			var bestVideo = openRequest.VideoTracks[^1];
			videoTrack = AllocateNativeTrack(openRequest.VideoTracks[openRequest.VideoTrackIndex]);
			audioTrack = AllocateNativeTrack(openRequest.AudioTrack);
			licUrl = Marshal.StringToHGlobalUni(openRequest.LicenseServerUrl.AbsoluteUri);
			headers = Marshal.StringToHGlobalUni(FormatHeaderLines(openRequest.SegmentRequestHeaders));

			var desc = new NativeOpenDesc
			{
				StructSize = (uint)sizeof(NativeOpenDesc),
				Mode = 0,
				VideoTrack = videoTrack,
				AudioTrack = audioTrack,
				HttpHeaders = headers,
				LicenseServerUrl = licUrl,
				DurationMs = (long)openRequest.Duration.TotalMilliseconds,
				VideoTrackIndex = openRequest.VideoTrackIndex,
				SurfaceWidth = bestVideo.Width,
				SurfaceHeight = bestVideo.Height,
				IsLive = openRequest.IsLive ? 1 : 0,
				StartMs = (long)openRequest.StartPosition.TotalMilliseconds,
			};

			var callback = (nint)(delegate* unmanaged[Stdcall]<nint, byte*, int, char*, delegate* unmanaged[Stdcall]<nint, byte*, int, void>, nint, int>)&LicenseThunk;
			var ctx = GCHandle.ToIntPtr(self);

			Native.CtmPlayReadyRunEx(session, dataRoot, ref desc, callback, ctx);
			if (session.IsInvalid)
			{
				startupError = "PlayReady could not open the media: there is not enough memory.";
			}
		}
		catch (ObjectDisposedException) when (isDisposed)
		{
			// The player was disposed before its session ran
		}
		catch (Exception ex)
		{
			// Nothing else catches an exception on this thread: it would end the app
			startupError = ex.Message;
		}
		finally
		{
			if (self.IsAllocated)
			{
				self.Free();
			}

			FreeNativeTrack(videoTrack);
			FreeNativeTrack(audioTrack);
			Marshal.FreeHGlobal(licUrl);
			Marshal.FreeHGlobal(headers);
		}
	}

	static NativeTrack AllocateNativeTrack(DashTrack? track)
	{
		if (track is null)
		{
			return default;
		}

		// First, because a URL that is not valid throws, and nothing would free the memory allocated before it
		var segmentUrls = string.Join('\n', track.Periods.SelectMany(p => Enumerable.Range(0, p.SegmentStarts.Count).Select(index => p.GetSegmentUrl(index).AbsoluteUri)));

		var periods = new NativePeriod[track.Periods.Count];
		var firstSegment = 0;
		for (var i = 0; i < periods.Length; i++)
		{
			var period = track.Periods[i];
			periods[i] = new()
			{
				InitUrl = Marshal.StringToHGlobalUni(period.InitUrl.AbsoluteUri),
				Start = period.Start.Ticks,
				TimeOffset = period.TimeOffset.Ticks,
				FirstSegment = firstSegment,
				PsshLength = period.PlayReadyPssh.Length,
				Pssh = CopyToNativeMemory<byte>(period.PlayReadyPssh),
				IsLastSegmentEstimated = period.IsLastSegmentEstimated ? 1 : 0,
			};
			firstSegment += period.SegmentStarts.Count;
		}

		return new NativeTrack
		{
			Periods = CopyToNativeMemory<NativePeriod>(periods),
			SegmentUrls = Marshal.StringToHGlobalUni(segmentUrls),
			SegmentBoundaries = CopyToNativeMemory<long>([.. track.SegmentStarts.Select(start => start.Ticks), track.SegmentsEnd.Ticks]),
			PeriodCount = periods.Length,
			SegmentCount = track.SegmentCount,
		};
	}

	static nint CopyToNativeMemory<T>(ReadOnlySpan<T> values) where T : unmanaged
	{
		var memory = Marshal.AllocHGlobal(values.Length * sizeof(T));
		values.CopyTo(new Span<T>((void*)memory, values.Length));
		return memory;
	}

	static void FreeNativeTrack(NativeTrack track)
	{
		foreach (var period in new ReadOnlySpan<NativePeriod>((void*)track.Periods, track.PeriodCount))
		{
			Marshal.FreeHGlobal(period.InitUrl);
			Marshal.FreeHGlobal(period.Pssh);
		}

		Marshal.FreeHGlobal(track.Periods);
		Marshal.FreeHGlobal(track.SegmentUrls);
		Marshal.FreeHGlobal(track.SegmentBoundaries);
	}

	/// <summary>Native→managed license bridge. Invoked by the CDM on an MF worker thread with the challenge; POSTs it
	/// to the license server and hands the response back through <paramref name="deliver"/>. Returns 0 on success,
	/// <see cref="licenseRefusedByServer"/> when the server answered with a refusal, <see cref="licenseServerNotReached"/> when it gave no
	/// answer or was too busy, and a negative HRESULT-shaped code on another failure
	/// (the native side then leaves the key unusable, surfaced as a DRM error by the caller's snapshot poll).</summary>
	[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
	static int LicenseThunk(nint ctx, byte* challenge, int challengeLen, char* keyIdHex,
		delegate* unmanaged[Stdcall]<nint, byte*, int, void> deliver, nint deliverCtx)
	{
		try
		{
			if (GCHandle.FromIntPtr(ctx).Target is not PlayReadyNativePlayer self || self.request is not PlayReadyOpenRequest openRequest)
			{
				return unchecked((int)0x80004005);
			}

			var challengeBytes = new byte[challengeLen < 0 ? 0 : challengeLen];
			if (challengeBytes.Length > 0)
			{
				new ReadOnlySpan<byte>(challenge, challengeBytes.Length).CopyTo(challengeBytes);
			}

			if (!self.TryAcquireLicense(openRequest, challengeBytes, out var license, out var errorCode))
			{
				return errorCode;
			}

			fixed (byte* licensePtr = license)
			{
				deliver(deliverCtx, licensePtr, license.Length);
			}

			return 0;
		}
		catch
		{
			return unchecked((int)0x80004005);
		}
	}

	bool TryAcquireLicense(PlayReadyOpenRequest openRequest, byte[] challenge, [NotNullWhen(true)] out byte[]? license, out int errorCode)
	{
		license = null;
		errorCode = licenseServerNotReached;
		try
		{
			var content = new ByteArrayContent(challenge);
			content.Headers.ContentType = new MediaTypeHeaderValue(challengeContentType) { CharSet = "utf-8" };
			using var httpRequest = new HttpRequestMessage(HttpMethod.Post, openRequest.LicenseServerUrl)
			{
				Content = content,
			};
			httpRequest.Headers.TryAddWithoutValidation(soapActionHeader, acquireLicenseSoapAction);

			// The app's headers replace these defaults. Remove and Contains throw for the name of a content header on the request (and
			// the other way round) and for a name that is not valid: only the collection that holds the header removes it, and a header
			// that neither collection takes is left out
			foreach (var header in openRequest.LicenseRequestHeaders)
			{
				if (httpRequest.Headers.NonValidated.Contains(header.Key))
				{
					httpRequest.Headers.Remove(header.Key);
				}

				if (!httpRequest.Headers.TryAddWithoutValidation(header.Key, header.Value))
				{
					if (content.Headers.NonValidated.Contains(header.Key))
					{
						content.Headers.Remove(header.Key);
					}

					content.Headers.TryAddWithoutValidation(header.Key, header.Value);
				}
			}

			using var response = licenseHttpClient.Send(httpRequest, licenseRequestCancellation.Token);
			using var responseStream = response.Content.ReadAsStream();
			if (!response.IsSuccessStatusCode && LicenseServerFaultReader.TryReadReason(responseStream, out var reason))
			{
				errorCode = licenseRefusedByServer;
				throw new HttpRequestException(reason, null, response.StatusCode);
			}

			if (!response.IsSuccessStatusCode && !IsServerBusy(response.StatusCode))
			{
				errorCode = licenseRefusedByServer;
			}

			response.EnsureSuccessStatusCode();

			using var buffer = new MemoryStream();
			responseStream.CopyTo(buffer);
			if (buffer.Length is 0)
			{
				errorCode = unchecked((int)0x8004110E); // DRM_E_CH_BAD_KEY-shaped: "no usable license"
				return false;
			}

			license = buffer.ToArray();
			// A request that failed before no longer says why the media fails later
			licenseError = null;
			return true;
		}
		catch (Exception ex)
		{
			// The host only: the path and the query of a license URL can carry the app's tokens
			licenseError = $"The license request to {openRequest.LicenseServerUrl.Host} failed: {ex.Message}";
			if (ex is not (HttpRequestException or OperationCanceledException or IOException))
			{
				errorCode = unchecked((int)0x80004005);
			}

			return false;
		}
	}

	// PlayReady license servers refuse a license with status 500, so that one is not a server that is out of order for a moment
	internal static bool IsServerBusy(HttpStatusCode statusCode) => statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
		or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;

	static string? FormatHeaderLines(IDictionary<string, string> headers) =>
		headers.Count is 0 ? null : string.Join('\n', headers.Select(h => $"{h.Key}: {h.Value}"));

	public void Play()
	{
		shouldPlay = true;
		if (HasSession)
		{
			Native.CtmPlayReadyPlay(session);
		}
	}

	public void Pause()
	{
		shouldPlay = false;
		if (HasSession)
		{
			Native.CtmPlayReadyPause(session);
		}
	}

	/// <summary>Asks the native session to seek. Returns the sequence number of the request, which the snapshot's
	/// <see cref="PlayReadyNativeSnapshot.SeekAppliedSeq"/> reaches once the seek is applied; 0 when the player is disposed or the native module is unavailable.</summary>
	public ulong Seek(TimeSpan position, bool exact = true) =>
		HasSession ? Native.CtmPlayReadySeekEx(session, (long)position.TotalMilliseconds, exact ? 0 : 1) : 0;

	public void SetVolume(double volume)
	{
		var allowedVolume = Math.Clamp(volume, 0, 1);
		this.volume = allowedVolume;
		if (HasSession)
		{
			Native.CtmPlayReadySetVolume(session, allowedVolume);
		}
	}

	public void SetRate(double rate)
	{
		var allowedRate = rate <= 0 ? 1 : rate;
		this.rate = allowedRate;
		if (HasSession)
		{
			Native.CtmPlayReadySetRate(session, allowedRate);
		}
	}

	/// <summary>Tells Windows which window shows the video, so that it can protect the display that the window is on when a license
	/// asks for HDCP. The session reads it when it creates its media engine, after the license arrived.</summary>
	public void SetVideoWindow(nint windowHandle)
	{
		videoWindowHandle = windowHandle;
		if (HasSession)
		{
			Native.CtmPlayReadySetVideoWindow(session, windowHandle);
		}
	}

	/// <summary>Reads the current native state/position/duration/surface-handle snapshot of this player's session. Returns
	/// <see langword="false"/> while the session does not run yet, once the player is disposed, and when the native module is unavailable
	/// (never thrown as <see cref="DllNotFoundException"/> — callers poll this every tick and must not crash a missing-DLL install).</summary>
	public bool TryGetSnapshot(out PlayReadyNativeSnapshot snapshot)
	{
		if (startupError is string error && error.Length > 0)
		{
			snapshot = new PlayReadyNativeSnapshot { State = (int)PlayReadyNativeState.Error, ErrorHr = unchecked((int)0x80004005) };
			licenseError ??= error;
			return true;
		}

		if (HasSession && Native.CtmPlayReadyGetSnapshot(session, out snapshot) >= 0 && snapshot.State is not (int)PlayReadyNativeState.Idle)
		{
			return true;
		}

		snapshot = default;
		return false;
	}

	/// <summary>
	/// Asks the native session to play <paramref name="videoTrack"/>, which is at <paramref name="index"/> of the
	/// <see cref="PlayReadyOpenRequest.VideoTracks"/>. It plays what is buffered first when
	/// <paramref name="keepsBuffer"/> is set, and otherwise replaces most of that. Returns the sequence number of the request, which
	/// <see cref="PlayReadyNativeQualitySnapshot.VideoTrackAppliedSeq"/> reaches once the switch is made or refused.
	/// </summary>
	public ulong SelectVideoTrack(int index, DashTrack videoTrack, bool keepsBuffer)
	{
		if (!HasSession)
		{
			return 0;
		}

		var track = AllocateNativeTrack(videoTrack);
		try
		{
			return Native.CtmPlayReadySelectVideoRepresentation(session, index, in track, keepsBuffer ? 1 : 0);
		}
		finally
		{
			FreeNativeTrack(track);
		}
	}

	/// <summary>
	/// Gives the native session of a broadcast the segments that the server offers now. It ignores them when it plays another quality than the
	/// one at <paramref name="videoTrackIndex"/>.
	/// </summary>
	/// <param name="videoTrackIndex">The quality that plays, as an index of the <see cref="PlayReadyOpenRequest.VideoTracks"/>.</param>
	/// <param name="videoTrack">The segments of that quality.</param>
	/// <param name="audioTrack">The segments of the sound that plays, or <see langword="null"/> for video without sound.</param>
	/// <param name="isEnded">Whether the broadcast is over: no more segments follow.</param>
	public void UpdateSegments(int videoTrackIndex, DashTrack videoTrack, DashTrack? audioTrack, bool isEnded)
	{
		if (!HasSession)
		{
			return;
		}

		var video = AllocateNativeTrack(videoTrack);
		var audio = AllocateNativeTrack(audioTrack);
		try
		{
			if (Native.CtmPlayReadyUpdateSegments(session, videoTrackIndex, in video, in audio, isEnded ? 1 : 0) is 0)
			{
				Trace.WriteLine("[playready] the native player cannot use the new segments of the broadcast");
			}
		}
		finally
		{
			FreeNativeTrack(video);
			FreeNativeTrack(audio);
		}
	}

	/// <summary>Reads what <see cref="VideoQualitySelector"/> needs, under the same conditions as <see cref="TryGetSnapshot"/>.</summary>
	public bool TryGetQualitySnapshot(out PlayReadyNativeQualitySnapshot snapshot)
	{
		if (startupError is null
			&& HasSession
			&& Native.CtmPlayReadyGetSnapshotV2(session, out snapshot, (uint)sizeof(PlayReadyNativeQualitySnapshot)) >= 0
			&& snapshot.Snapshot.State is not (int)PlayReadyNativeState.Idle)
		{
			return true;
		}

		snapshot = default;
		return false;
	}

	static PlayReadyNativeSessionHandle CreateSession()
	{
		try
		{
			return Native.CtmPlayReadyCreateSession();
		}
		catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
		{
			return new PlayReadyNativeSessionHandle();
		}
	}

	/// <summary>Signals the native session to stop and returns immediately — it does not block waiting for the
	/// background thread to exit. Callers (MediaManager's cleanup, invoked from the UI thread on every source
	/// change and on element teardown) must never be blocked for the native session's bounded-but-real teardown
	/// time; the background thread is joined off-thread instead, purely so its resources are eventually reclaimed
	/// deterministically rather than left to finalization.</summary>
	public void Dispose()
	{
		if (isDisposed)
		{
			return;
		}

		isDisposed = true;
		if (HasSession)
		{
			// Also when it does not run yet
			Native.CtmPlayReadyStopSession(session);
		}

		// The native session lives until the thread that runs it has left it
		session.Dispose();

		licenseRequestCancellation.Cancel();
		licenseRequestCancellation.Dispose();

		var threadToJoin = thread;
		thread = null;
		if (threadToJoin?.IsAlive is true)
		{
			ThreadPool.UnsafeQueueUserWorkItem(static state => state.Join(3_000), threadToJoin, preferLocal: false);
		}
	}

	/// <summary>Blittable mirror of the native <c>CtmPlayReadyPeriod</c>, with times in units of 100 ns.</summary>
	[StructLayout(LayoutKind.Sequential)]
	struct NativePeriod
	{
		public nint InitUrl;
		public long Start;
		public long TimeOffset;
		public int FirstSegment;
		public int PsshLength;
		public nint Pssh;
		public int IsLastSegmentEstimated;
	}

	/// <summary>Blittable mirror of the native <c>CtmPlayReadyTrack</c>: the URLs in one string, one on each line, and the start of each segment
	/// followed by the end of the last one, in units of 100 ns.</summary>
	[StructLayout(LayoutKind.Sequential)]
	struct NativeTrack
	{
		public nint Periods;
		public nint SegmentUrls;
		public nint SegmentBoundaries;
		public int PeriodCount;
		public int SegmentCount;
	}

	/// <summary>Blittable mirror of the native <c>CtmPlayReadyOpenDesc</c> (pointer fields are hand-marshaled to
	/// HGlobal so the whole struct stays blittable for <c>LibraryImport</c>). Layout must match the native struct in
	/// <c>Native/PlayReadyNative/PlayReadyNative.cpp</c> field-for-field. <see cref="PersistentLicense"/> is left at 0: the native side then
	/// requests a temporary license first, and a persistent one when the server issues that.</summary>
	[StructLayout(LayoutKind.Sequential)]
	struct NativeOpenDesc
	{
		public uint StructSize;
		public int Mode;
		public NativeTrack VideoTrack;
		public NativeTrack AudioTrack;
		public nint HttpHeaders;
		public nint LicenseServerUrl;
		public int PersistentLicense;
		public long DurationMs;
		public int VideoTrackIndex;
		public int SurfaceWidth;
		public int SurfaceHeight;
		public int IsLive;
		public long StartMs;
	}

	static partial class Native
	{
		[LibraryImport(nativeLibraryName)]
		internal static partial PlayReadyNativeSessionHandle CtmPlayReadyCreateSession();

		[LibraryImport(nativeLibraryName)]
		internal static partial void CtmPlayReadyCloseSession(nint session);

		[LibraryImport(nativeLibraryName, StringMarshalling = StringMarshalling.Utf16)]
		internal static partial int CtmPlayReadyRunEx(PlayReadyNativeSessionHandle session, string baseDir, ref NativeOpenDesc desc, nint licenseCallback, nint licenseCtx);

		[LibraryImport(nativeLibraryName)]
		internal static partial int CtmPlayReadyGetSnapshot(PlayReadyNativeSessionHandle session, out PlayReadyNativeSnapshot value);

		[LibraryImport(nativeLibraryName)]
		internal static partial int CtmPlayReadyGetSnapshotV2(PlayReadyNativeSessionHandle session, out PlayReadyNativeQualitySnapshot value, uint size);

		[LibraryImport(nativeLibraryName)]
		internal static partial ulong CtmPlayReadySelectVideoRepresentation(PlayReadyNativeSessionHandle session, int index, in NativeTrack track, int keepsBuffer);

		[LibraryImport(nativeLibraryName)]
		internal static partial int CtmPlayReadyUpdateSegments(PlayReadyNativeSessionHandle session, int videoTrackIndex, in NativeTrack videoTrack, in NativeTrack audioTrack, int isEnded);

		[LibraryImport(nativeLibraryName)]
		internal static partial ulong CtmPlayReadyPlay(PlayReadyNativeSessionHandle session);

		[LibraryImport(nativeLibraryName)]
		internal static partial ulong CtmPlayReadyPause(PlayReadyNativeSessionHandle session);

		[LibraryImport(nativeLibraryName)]
		internal static partial void CtmPlayReadyStopSession(PlayReadyNativeSessionHandle session);

		[LibraryImport(nativeLibraryName)]
		internal static partial ulong CtmPlayReadySeekEx(PlayReadyNativeSessionHandle session, long positionMs, int mode);

		[LibraryImport(nativeLibraryName)]
		internal static partial ulong CtmPlayReadySetVolume(PlayReadyNativeSessionHandle session, double volume);

		[LibraryImport(nativeLibraryName)]
		internal static partial ulong CtmPlayReadySetRate(PlayReadyNativeSessionHandle session, double rate);

		[LibraryImport(nativeLibraryName)]
		internal static partial void CtmPlayReadySetVideoWindow(PlayReadyNativeSessionHandle session, nint window);
	}

	/// <summary>Owns a native playback session. A call that uses the handle keeps the session until it returns.</summary>
	sealed partial class PlayReadyNativeSessionHandle() : SafeHandle(0, ownsHandle: true)
	{
		public override bool IsInvalid => handle is 0;

		protected override bool ReleaseHandle()
		{
			Native.CtmPlayReadyCloseSession(handle);
			return true;
		}
	}
}
