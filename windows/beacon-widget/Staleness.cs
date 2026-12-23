namespace Beacon;

// State-aware staleness/drop cutoff -- the fix for the "long task -> all
// lamps went off" bug (see docs/lamp-semantics.md "State-aware staleness").
//
// Root cause of the bug this class fixes: the hook only re-stamps a
// session's `ts` on an EVENT (turn_start/notify/turn_end/subagent_*). A long
// "working" turn with no sub-events (no tool calls, no subagent activity)
// ages past stale_minutes (lamp stops counting) then drop_minutes (file
// deleted) even though the session is still genuinely, actively running --
// its real terminator is the hook's Stop event, never a timeout.
//
// "waiting" and "bg_done" are different: they're awaiting-Evan states, so if
// one sits abandoned it SHOULD still clear on the existing short
// stale_minutes/drop_minutes -- unless beacon-serve verified the process as
// alive, see IsDropped and IsLampStale below.
//
// Shared by SessionStore (the file-drop decision in Load(), and the
// non-deleting FilterFresh()) and LampReducer (the lamp-participation
// "active" decision in Reduce()), so all three call sites can never disagree
// about which cutoff applies to a given record -- a single non-state-aware
// cutoff used inconsistently is exactly the shape of bug this fixes.
public static class Staleness
{
    public static bool IsWorking(SessionRecord rec) =>
        string.Equals(rec.State, "working", StringComparison.OrdinalIgnoreCase);

    // Drops out of the widget altogether. A verified-alive session never does:
    // its row stays in the queue until the session closes.
    public static bool IsDropped(SessionRecord rec, double ageMinutes, BeaconConfig cfg) =>
        !rec.Alive && IsPastCutoff(rec, ageMinutes, cfg.DropMinutes, cfg);

    // Stops lighting a lamp. An alive session waiting for a specific answer
    // stays red until answered; one that merely finished goes quiet after
    // stale_minutes, or every open session would keep the strip lit.
    public static bool IsLampStale(SessionRecord rec, double ageMinutes, BeaconConfig cfg) =>
        !(rec.Alive && rec.IsUrgent) && IsPastCutoff(rec, ageMinutes, cfg.StaleMinutes, cfg);

    // True once `rec` (currently `ageMinutes` old) has aged past whichever
    // cutoff applies to its state:
    //   - "working": cfg.WorkingMaxMinutes (0 = never -- always returns
    //     false regardless of age), completely ignoring `normalCutoffMinutes`.
    //   - anything else ("waiting", "bg_done", or an older/unset record):
    //     `normalCutoffMinutes` unchanged -- the caller's existing
    //     stale_minutes (LampReducer's "active" filter) or drop_minutes
    //     (SessionStore's file-delete/FilterFresh decision), exactly as
    //     before this class existed.
    public static bool IsPastCutoff(SessionRecord rec, double ageMinutes, int normalCutoffMinutes, BeaconConfig cfg)
    {
        if (IsWorking(rec))
        {
            if (cfg.WorkingMaxMinutes <= 0) return false; // 0 = never
            return ageMinutes >= cfg.WorkingMaxMinutes;
        }
        return ageMinutes >= normalCutoffMinutes;
    }
}
