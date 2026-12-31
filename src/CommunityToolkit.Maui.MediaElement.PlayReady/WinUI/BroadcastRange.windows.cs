namespace CommunityToolkit.Maui.PlayReady;

/// <summary>The part of a broadcast that a viewer can watch at this moment, which the transport controls show.</summary>
/// <param name="Start">The oldest point that the server still offers.</param>
/// <param name="End">Where the broadcast is live, or where it ended.</param>
/// <param name="IsOnAir">Whether the broadcast goes on.</param>
readonly record struct BroadcastRange(TimeSpan Start, TimeSpan End, bool IsOnAir);
