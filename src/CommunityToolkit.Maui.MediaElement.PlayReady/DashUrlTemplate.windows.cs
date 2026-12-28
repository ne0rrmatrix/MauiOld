using System.Globalization;
using System.Text.RegularExpressions;

namespace CommunityToolkit.Maui.PlayReady;

/// <summary>
/// The <c>media</c> or <c>initialization</c> attribute of a <c>SegmentTemplate</c>, whose <c>$RepresentationID$</c>, <c>$Bandwidth$</c>,
/// <c>$Number$</c> and <c>$Time$</c> are replaced for each URL. A width, as in <c>$Number%05d$</c>, pads the number with zeros.
/// </summary>
sealed partial class DashUrlTemplate(Uri baseUrl, string template, string representationId, int bandwidth)
{
	/// <summary>Whether the template has <c>$Number$</c> or <c>$Time$</c>, without which every segment would have the same URL.</summary>
	public static bool CanAddressSegments(string template) =>
		IdentifierRegex().Matches(template).Any(m => m.Groups["identifier"].Value is "Number" or "Time");

	public Uri GetUrl(long number = 0, long time = 0) =>
		new(baseUrl, IdentifierRegex().Replace(template, match => match.Groups["identifier"].Value switch
		{
			"RepresentationID" => representationId,
			"Bandwidth" => FormatNumber(bandwidth, match),
			"Number" => FormatNumber(number, match),
			"Time" => FormatNumber(time, match),
			_ => "$",
		}));

	static string FormatNumber(long value, Match match) =>
		value.ToString("D" + match.Groups["width"].Value, CultureInfo.InvariantCulture);

	// $$ stands for a dollar sign
	[GeneratedRegex(@"\$(?:(?<identifier>RepresentationID)|(?<identifier>Bandwidth|Number|Time)(?:%0(?<width>[0-9]{1,2})d)?)?\$")]
	private static partial Regex IdentifierRegex();
}
