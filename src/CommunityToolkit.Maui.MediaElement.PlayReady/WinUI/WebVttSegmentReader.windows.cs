using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>A caption's text and the time it is shown, on the media's timeline.</summary>
sealed record CaptionCue(TimeSpan Start, TimeSpan End, string Text);

/// <summary>The values of a caption track's initialization segment that its media segments need.</summary>
readonly record struct CaptionTrackTiming(uint Timescale, uint DefaultSampleDuration);

/// <summary>
/// Reads WebVTT captions from fragmented MP4 segments (ISO/IEC 14496-30, codec <c>wvtt</c>): each sample is one time span, with a
/// <c>vttc</c> box for every caption shown in it, or a <c>vtte</c> box when there is none.
/// </summary>
static partial class WebVttSegmentReader
{
	const int boxHeaderLength = 8;

	public static CaptionTrackTiming ReadTiming(ReadOnlySpan<byte> initializationSegment)
	{
		if (!TryFindBox(initializationSegment, "moov"u8, out var movie)
			|| !TryFindBox(movie, "trak"u8, out var track)
			|| !TryFindBox(track, "mdia"u8, out var media)
			|| !TryFindBox(media, "mdhd"u8, out var mediaHeader))
		{
			throw new InvalidDataException("The initialization segment of the captions has no media header.");
		}

		// Version 1 has 64-bit creation and modification times before the timescale
		var timescale = BinaryPrimitives.ReadUInt32BigEndian(mediaHeader[(mediaHeader[0] is 1 ? 20 : 12)..]);
		if (timescale is 0)
		{
			throw new InvalidDataException("The timescale of the captions is 0.");
		}

		var defaultSampleDuration = TryFindBox(movie, "mvex"u8, out var movieExtends) && TryFindBox(movieExtends, "trex"u8, out var trackExtends)
			? BinaryPrimitives.ReadUInt32BigEndian(trackExtends[12..])
			: 0;

		return new(timescale, defaultSampleDuration);
	}

	public static List<CaptionCue> ReadCues(ReadOnlySpan<byte> mediaSegment, CaptionTrackTiming timing)
	{
		var cues = new List<CaptionCue>();
		var fragmentStart = 0;
		var remaining = mediaSegment;
		while (TryReadBox(ref remaining, out var type, out var payload))
		{
			if (type.SequenceEqual("moof"u8) && TryFindBox(payload, "traf"u8, out var trackFragment))
			{
				ReadTrackFragment(trackFragment, mediaSegment[fragmentStart..], mediaSegment.Length - fragmentStart - remaining.Length, timing, cues);
			}

			fragmentStart = mediaSegment.Length - remaining.Length;
		}

		return cues;
	}

	static void ReadTrackFragment(ReadOnlySpan<byte> trackFragment, ReadOnlySpan<byte> fromMovieFragment, int movieFragmentLength, CaptionTrackTiming timing, List<CaptionCue> cues)
	{
		var defaultDuration = timing.DefaultSampleDuration;
		var defaultSize = 0u;
		if (TryFindBox(trackFragment, "tfhd"u8, out var header))
		{
			var flags = ReadFlags(header);
			var fields = header[8..];
			fields = fields[(((flags & 0x1) is 0 ? 0 : 8) + ((flags & 0x2) is 0 ? 0 : 4))..];
			defaultDuration = (flags & 0x8) is 0 ? defaultDuration : ReadUInt32(ref fields);
			defaultSize = (flags & 0x10) is 0 ? defaultSize : ReadUInt32(ref fields);
		}

		var time = 0UL;
		if (TryFindBox(trackFragment, "tfdt"u8, out var decodeTime))
		{
			time = decodeTime[0] is 1 ? BinaryPrimitives.ReadUInt64BigEndian(decodeTime[4..]) : BinaryPrimitives.ReadUInt32BigEndian(decodeTime[4..]);
		}

		// Without an offset, the samples start in the mdat box that follows the moof box
		var sampleOffset = movieFragmentLength + boxHeaderLength;
		var remaining = trackFragment;
		while (TryReadBox(ref remaining, out var type, out var run))
		{
			if (!type.SequenceEqual("trun"u8))
			{
				continue;
			}

			var flags = ReadFlags(run);
			var fields = run[4..];
			var sampleCount = ReadUInt32(ref fields);
			if (sampleCount > fromMovieFragment.Length)
			{
				// Without a size for each sample, nothing else would end the loop below
				throw new InvalidDataException("A segment of the captions has more samples than bytes.");
			}

			sampleOffset = (flags & 0x1) is 0 ? sampleOffset : (int)ReadUInt32(ref fields);
			fields = (flags & 0x4) is 0 ? fields : fields[4..];

			for (var i = 0u; i < sampleCount; i++)
			{
				var duration = (flags & 0x100) is 0 ? defaultDuration : ReadUInt32(ref fields);
				var size = (int)((flags & 0x200) is 0 ? defaultSize : ReadUInt32(ref fields));
				fields = fields[(((flags & 0x400) is 0 ? 0 : 4) + ((flags & 0x800) is 0 ? 0 : 4))..];

				var text = ReadSampleText(fromMovieFragment.Slice(sampleOffset, size));
				if (text.Length > 0)
				{
					cues.Add(new(ToTimeSpan(time, timing), ToTimeSpan(time + duration, timing), text));
				}

				time += duration;
				sampleOffset += size;
			}
		}
	}

	static string ReadSampleText(ReadOnlySpan<byte> sample)
	{
		var texts = new List<string>();
		while (TryReadBox(ref sample, out var type, out var cue))
		{
			if (type.SequenceEqual("vttc"u8) && TryFindBox(cue, "payl"u8, out var payload))
			{
				texts.Add(ToPlainText(Encoding.UTF8.GetString(payload)));
			}
		}

		return string.Join('\n', texts.Where(t => t.Length > 0));
	}

	/// <summary>Leaves out the markup of a cue (<c>&lt;i&gt;</c>, <c>&lt;v Speaker&gt;</c>, <c>&lt;c.color&gt;</c>, timestamps) and decodes its character references.</summary>
	internal static string ToPlainText(string cueText) =>
		WebUtility.HtmlDecode(CueTagRegex().Replace(cueText, string.Empty)).ReplaceLineEndings("\n").Trim();

	// A cue text escapes a literal '<' as &lt;, so every '<' starts a tag
	[GeneratedRegex("<[^>]*>")]
	private static partial Regex CueTagRegex();

	static TimeSpan ToTimeSpan(ulong time, CaptionTrackTiming timing) => TimeSpan.FromSeconds(time / (double)timing.Timescale);

	static uint ReadFlags(ReadOnlySpan<byte> fullBox) => BinaryPrimitives.ReadUInt32BigEndian(fullBox) & 0xFFFFFF;

	static uint ReadUInt32(ref ReadOnlySpan<byte> fields)
	{
		var value = BinaryPrimitives.ReadUInt32BigEndian(fields);
		fields = fields[4..];
		return value;
	}

	static bool TryFindBox(ReadOnlySpan<byte> boxes, scoped ReadOnlySpan<byte> wantedType, out ReadOnlySpan<byte> payload)
	{
		while (TryReadBox(ref boxes, out var type, out payload))
		{
			if (type.SequenceEqual(wantedType))
			{
				return true;
			}
		}

		return false;
	}

	static bool TryReadBox(scoped ref ReadOnlySpan<byte> boxes, out ReadOnlySpan<byte> type, out ReadOnlySpan<byte> payload)
	{
		type = payload = default;
		if (boxes.Length < boxHeaderLength)
		{
			return false;
		}

		// A size of 0 means up to the end. A size of 1, a 64-bit size, is only for boxes of 4 GB and more.
		var size = BinaryPrimitives.ReadUInt32BigEndian(boxes);
		var length = size is 0 ? (uint)boxes.Length : size;
		if (length < boxHeaderLength || length > boxes.Length)
		{
			throw new InvalidDataException("A segment of the captions is not a valid MP4 file.");
		}

		type = boxes.Slice(4, 4);
		payload = boxes[boxHeaderLength..(int)length];
		boxes = boxes[(int)length..];
		return true;
	}
}
