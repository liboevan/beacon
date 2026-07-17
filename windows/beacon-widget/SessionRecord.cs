using System.Text.Json.Serialization;

namespace Beacon;

// One per-session status file written by hook/beacon-hook.sh (or the
// native-Windows hook/beacon-hook.ps1). Field names/shape are the contract
// documented in docs/event-schema.md "The per-session sid file (the
// contract)" -- this widget never
// writes these files, only reads them.
public sealed class SessionRecord
{
    [JsonPropertyName("sid")] public string Sid { get; set; } = "";
    [JsonPropertyName("who")] public string Who { get; set; } = "";
    [JsonPropertyName("task")] public string Task { get; set; } = "";
    [JsonPropertyName("msg")] public string Msg { get; set; } = "";
    [JsonPropertyName("cwd")] public string Cwd { get; set; } = "";
    [JsonPropertyName("state")] public string State { get; set; } = "";
    [JsonPropertyName("ts")] public long Ts { get; set; }
}
