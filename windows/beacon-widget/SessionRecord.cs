using System.Text.Json.Serialization;

namespace Beacon;

// One per-session status file written by adapters/claude/hook.sh (or the
// native-Windows adapters/claude/hook.ps1). Field names/shape are the contract
// documented in docs/event-schema.md "The per-session sid file (the
// contract)" -- this widget never
// writes these files, only reads them.
//
// "Source"/"Host" are v2 additions (see docs/architecture-v2.md): which
// agent tool ("claude", ...) and which machine produced this record. Both
// default to "" when absent (an older v1-shaped record, or a field a
// producer didn't set) -- ApplyDefaults() below is where the back-compat
// defaulting/derivation actually happens, never here in the plain data
// shape.
public sealed class SessionRecord
{
    [JsonPropertyName("sid")] public string Sid { get; set; } = "";
    [JsonPropertyName("who")] public string Who { get; set; } = "";
    [JsonPropertyName("task")] public string Task { get; set; } = "";
    [JsonPropertyName("msg")] public string Msg { get; set; } = "";
    [JsonPropertyName("cwd")] public string Cwd { get; set; } = "";
    [JsonPropertyName("state")] public string State { get; set; } = "";
    [JsonPropertyName("ts")] public long Ts { get; set; }
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("host")] public string Host { get; set; } = "";
    // Attention-queue fields. All optional: a producer that omits them still
    // lights the lamps, its row just has less to show and cannot be jumped to.
    [JsonPropertyName("reason")] public string Reason { get; set; } = "";
    [JsonPropertyName("ask")] public string Ask { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("since")] public long Since { get; set; }
    [JsonPropertyName("zellij_session")] public string ZellijSession { get; set; } = "";
    [JsonPropertyName("zellij_pane")] public string ZellijPane { get; set; } = "";
    [JsonPropertyName("distro")] public string Distro { get; set; } = "";
    // Set by beacon-serve once it has verified the owning process is running.
    [JsonPropertyName("alive")] public bool Alive { get; set; }

    // Waiting for a specific answer, as opposed to a turn that merely ended.
    [JsonIgnore] public bool IsUrgent =>
        string.Equals(State, "waiting", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(Reason, "phase_done", StringComparison.OrdinalIgnoreCase);

    // v1 -> v2 back-compat defaulting (see docs/architecture-v2.md "v1 →
    // v2 的兼容性"): a record missing "state"/"source"/"host" (i.e. an
    // older-shaped record, or a producer that hasn't been upgraded yet)
    // gets sane defaults filled in here, once, right after load -- every
    // other reader (LampReducer, HttpSourcePoller.Merge) can then assume
    // these three fields are always populated. `fallbackHost` lets the
    // caller decide what "no host in the record" should mean: the local
    // widget machine's own name for records read from the local sessions
    // dir (they ARE this host), vs a generic "localhost" placeholder for
    // records fetched from a remote HTTP source (we don't actually know
    // its hostname if it didn't tell us).
    public void ApplyDefaults(string fallbackHost)
    {
        if (string.IsNullOrWhiteSpace(State)) State = "working";
        if (string.IsNullOrWhiteSpace(Source)) Source = "claude";
        if (string.IsNullOrWhiteSpace(Host)) Host = fallbackHost;
    }
}
