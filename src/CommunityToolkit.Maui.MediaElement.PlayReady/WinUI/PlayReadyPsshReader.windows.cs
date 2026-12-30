using System.Buffers.Binary;
using System.Xml.Linq;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// Reads the PlayReady header that a DASH manifest has for its media. A license service can put its own address and ID in it, and choose the
/// license by them.
/// </summary>
static class PlayReadyPsshReader
{
	const string playReadySchemeUri = "urn:uuid:9a04f079-9840-4286-ab92-e65be0885f95";
	const int boxTypeOffset = 4;
	const int systemIdOffset = 12;
	const int dataLengthOffset = 28;
	const int dataOffset = 32;

	static readonly XNamespace cenc = "urn:mpeg:cenc:2013";
	static readonly XNamespace mspr = "urn:microsoft:playready";

	static ReadOnlySpan<byte> PlayReadySystemId => [0x9A, 0x04, 0xF0, 0x79, 0x98, 0x40, 0x42, 0x86, 0xAB, 0x92, 0xE6, 0x5B, 0xE0, 0x88, 0x5F, 0x95];

	/// <summary>The header in a <c>pssh</c> box, or empty when the manifest has none that can be read: the player then makes one itself.</summary>
	public static byte[] Read(XElement adaptationSet, XElement representation, XNamespace ns) =>
		representation.Elements(ns + "ContentProtection").Concat(adaptationSet.Elements(ns + "ContentProtection"))
			.Where(p => string.Equals((string?)p.Attribute("schemeIdUri"), playReadySchemeUri, StringComparison.OrdinalIgnoreCase))
			.SelectMany(p => p.Elements(cenc + "pssh").Select(DecodeBase64).Where(IsPlayReadyPssh)
				.Concat(p.Elements(mspr + "pro").Select(DecodeBase64).Where(header => header.Length > 0).Select(WrapInPssh)))
			.FirstOrDefault([]);

	static byte[] DecodeBase64(XElement element)
	{
		var bytes = new byte[element.Value.Length];
		return Convert.TryFromBase64String(element.Value, bytes, out var length) ? bytes[..length] : [];
	}

	static bool IsPlayReadyPssh(byte[] box) =>
		box.Length > dataOffset
		&& box.AsSpan(boxTypeOffset).StartsWith("pssh"u8)
		&& box.AsSpan(systemIdOffset).StartsWith(PlayReadySystemId);

	static byte[] WrapInPssh(byte[] header)
	{
		var box = new byte[dataOffset + header.Length];
		BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
		"pssh"u8.CopyTo(box.AsSpan(boxTypeOffset));
		PlayReadySystemId.CopyTo(box.AsSpan(systemIdOffset));
		BinaryPrimitives.WriteInt32BigEndian(box.AsSpan(dataLengthOffset), header.Length);
		header.CopyTo(box, dataOffset);
		return box;
	}
}
