using System.Diagnostics.CodeAnalysis;
using System.Xml;
using System.Xml.Linq;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>Reads why a PlayReady license server refused a license request.</summary>
static class LicenseServerFaultReader
{
	const int maxFaultLength = 65_536;
	const int maxReasonLength = 300;

	/// <summary>
	/// Reads the reason from the SOAP fault that PlayReady license servers answer with. Returns <see langword="false"/> for any other answer,
	/// for example the web page of a proxy.
	/// </summary>
	public static bool TryReadReason(Stream response, [NotNullWhen(true)] out string? reason)
	{
		reason = null;
		try
		{
			using var reader = XmlReader.Create(response, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = maxFaultLength });
			var fault = XDocument.Load(reader).Descendants().FirstOrDefault(e => e.Name.LocalName is "Fault");
			var description = GetValue(fault, "faultstring");
			var statusCode = GetValue(fault, "StatusCode");
			if (description.Length > maxReasonLength)
			{
				description = description[..maxReasonLength];
			}

			// Not the faultactor: it is the URL of the license server, whose query can carry the app's tokens
			reason = (description.Length, statusCode.Length) switch
			{
				(0, 0) => null,
				(0, _) => statusCode,
				(_, 0) => description,
				_ => $"{description} ({statusCode})",
			};
			return reason is not null;
		}
		catch (Exception ex) when (ex is XmlException or IOException)
		{
			return false;
		}
	}

	static string GetValue(XElement? fault, string name) =>
		fault?.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim() ?? string.Empty;
}
