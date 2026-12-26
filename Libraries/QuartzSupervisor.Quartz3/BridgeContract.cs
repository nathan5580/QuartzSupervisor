// Source-shared between two assemblies. The protocol contains no Quartz types, arbitrary maps or exception text.
namespace QuartzSupervisor.Bridge;

internal sealed record BridgeJob(string Group, string Name, string? Description, string Type, bool Durable, bool Recovery, bool Exclusive, bool Persist);
internal sealed record BridgeTrigger(string Group, string Name, string JobGroup, string JobName, string State,
    DateTimeOffset? Next, DateTimeOffset? Previous, string Kind, string? Description, DateTimeOffset Start, DateTimeOffset? End,
    string? Calendar, string? Cron, string? Zone, double? Seconds, int? RepeatCount, int Priority, int Misfire);
internal sealed record BridgeRun(string Node, string FireId, int Attempt, string JobGroup, string JobName, string TriggerGroup, string TriggerName,
    DateTimeOffset Start, DateTimeOffset? Scheduled, DateTimeOffset? End, bool Failed, bool Cancelled = false);
internal sealed record BridgeSnapshot(string Name, string Status, string Node, string Version, string Store, bool Persistent, bool Clustered,
    int Concurrency, DateTimeOffset Captured, DateTimeOffset ObservedSince, BridgeJob[] Jobs, BridgeTrigger[] Triggers, BridgeRun[] Runs, string[] Calendars);
internal sealed record BridgeFire(string Group, string Name, DateTimeOffset Time);
internal sealed record BridgeForecast(BridgeFire[] Items, bool Truncated);
internal sealed record BridgeCommand(string Action, string? Group = null, string? Name = null);
