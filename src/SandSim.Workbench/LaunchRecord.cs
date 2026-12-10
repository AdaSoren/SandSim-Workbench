namespace SandSim.Workbench;

/// <summary>One launch made in a session: the event id, the sim time it was launched at, and the spec exactly as launched (SpecJson).</summary>
public sealed record LaunchRecord(int EventId, double SimTimeS, string Kind, string Name, string SpecJson);
