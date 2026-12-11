namespace CampusLink.Core;

/// <summary>One settled workspace payload attempt, excluding protocol overhead. A resume reports only newly moved bytes.</summary>
internal readonly record struct TransferUsage(bool Sending, string Kind, long PayloadBytes, long? CompletedBytes);
