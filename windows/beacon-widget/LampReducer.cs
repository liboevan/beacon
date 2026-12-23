namespace Beacon;

public enum LampEffect
{
    Off,
    Solid,
    Blink,
}

public sealed class LampResult
{
    public LampEffect Red = LampEffect.Off;
    public LampEffect Amber = LampEffect.Off;
    public LampEffect Green = LampEffect.Off;

    // Highest-priority triggering session's "who — task", priority
    // waiting(red) > bg_done(amber) > working(green) -- state-priority, not
    // lamp-position order (see LampReducer.Reduce's label section).
    // Empty when nothing is active.
    public string ContextLabel = "";
    public SessionRecord? Pick { get; init; } // the session the label describes
}

// Pure, stateless reduction: given the current set of session files and
// "now", compute the 3 lamp states + context label from scratch. No
// per-session list is ever rendered -- each lamp only answers "is there
// >=1 session currently in this state", per the 3-lamp model (see
// docs/lamp-semantics.md "The 3 lamps" / "Effects (the widget's side)").
public static class LampReducer
{
    private const int LabelMaxLen = 60;

    // tagHostSource: when true, ContextLabel is prefixed with "[host/source]"
    // (e.g. "[NUC/claude] nikita — traffic-light widget") -- used by the
    // multi-source HTTP consumer (MainWindow.PollAsync, when `sources` is
    // configured) so a label makes sense once sessions can come from more
    // than one machine/tool, per docs/architecture-v2.md "单行上下文标签按
    // host/source 打标签". False (the default, and always the case for the
    // single-host local-dir mode) preserves the exact v1 "who — task" label
    // shape.
    public static LampResult Reduce(IReadOnlyList<SessionRecord> sessions, DateTimeOffset now, BeaconConfig cfg, bool tagHostSource = false)
    {
        var nowSec = now.ToUnixTimeSeconds();

        // Sessions that haven't updated in stale_minutes are treated as
        // abandoned and don't count toward any lamp. State-aware (see
        // Staleness.cs): a "working" session ignores stale_minutes entirely
        // and instead uses cfg.WorkingMaxMinutes -- its natural terminator is
        // the hook's Stop event, not a timeout, so a long real task must not
        // silently stop lighting green just because no sub-event landed
        // within stale_minutes. An alive session waiting for a specific answer
        // never goes stale either.
        var active = new List<(SessionRecord Rec, long AgeSec)>();
        foreach (var s in sessions)
        {
            var ageSec = Math.Max(0, nowSec - s.Ts);
            if (Staleness.IsLampStale(s, ageSec / 60.0, cfg)) continue;
            active.Add((s, ageSec));
        }

        // RED lamp -- blink when >=1 session waits for a specific answer
        // (permission, question, decision), solid when a turn merely ended
        // (reason "phase_done"). An urgent session wins the label. Physical
        // position and triggering state are both unchanged by the
        // color-semantics swap below.
        SessionRecord? waitingPick = null;
        foreach (var (rec, _) in active)
        {
            if (!IsState(rec, "waiting")) continue;
            if (waitingPick is null
                || (rec.IsUrgent && !waitingPick.IsUrgent)
                || (rec.IsUrgent == waitingPick.IsUrgent && rec.Ts > waitingPick.Ts)) waitingPick = rec;
        }
        var red = waitingPick is null ? LampEffect.Off : waitingPick.IsUrgent ? LampEffect.Blink : LampEffect.Solid;

        // AMBER lamp -- fed by "bg_done" (background completion): brief
        // blink right as a session enters "bg_done" (within
        // done_blink_seconds of its ts), then solid for as long as that
        // session stays "bg_done" and not stale. No wall-clock decay: with 3
        // coexisting lamps there's no masking risk, so a completion you were
        // away for must not silently vanish. Amber only clears when the
        // session leaves "bg_done" (a new UserPromptSubmit flips it back to
        // "working", which now lights green instead) or goes stale/dropped
        // (handled by the `active` filter above and by SessionStore's
        // drop_minutes cleanup).
        SessionRecord? bgDoneBlinkPick = null;
        SessionRecord? bgDoneSolidPick = null;
        foreach (var (rec, ageSec) in active)
        {
            if (!IsState(rec, "bg_done")) continue;
            if (ageSec <= cfg.DoneBlinkSeconds)
            {
                if (bgDoneBlinkPick is null || rec.Ts > bgDoneBlinkPick.Ts) bgDoneBlinkPick = rec;
            }
            else
            {
                if (bgDoneSolidPick is null || rec.Ts > bgDoneSolidPick.Ts) bgDoneSolidPick = rec;
            }
        }
        LampEffect amber;
        SessionRecord? bgDonePick;
        if (bgDoneBlinkPick is not null) { amber = LampEffect.Blink; bgDonePick = bgDoneBlinkPick; }
        else if (bgDoneSolidPick is not null) { amber = LampEffect.Solid; bgDonePick = bgDoneSolidPick; }
        else { amber = LampEffect.Off; bgDonePick = null; }

        // GREEN lamp -- fed by "working": solid (not blinking) while >=1
        // session is "working". Solid, not blinking, is a deliberate call:
        // green is now the common/default "lit" lamp (running is the
        // everyday state), and reserving blink for red (summon) and amber's
        // brief heads-up flash keeps the widget calm when several sessions
        // are simply running in the background.
        SessionRecord? workingPick = null;
        foreach (var (rec, _) in active)
        {
            if (!IsState(rec, "working")) continue;
            if (workingPick is null || rec.Ts > workingPick.Ts) workingPick = rec;
        }
        var green = workingPick is not null ? LampEffect.Solid : LampEffect.Off;

        // Label priority is state-priority (waiting > bg_done > working),
        // not lamp-position order -- deliberately independent of which
        // physical lamp each state now lights.
        var pick = red != LampEffect.Off ? waitingPick : amber != LampEffect.Off ? bgDonePick : workingPick;
        var label = pick is null ? "" : FormatLabel(pick, tagHostSource);

        return new LampResult { Red = red, Amber = amber, Green = green, ContextLabel = label, Pick = pick };
    }

    private static bool IsState(SessionRecord rec, string state) =>
        string.Equals(rec.State, state, StringComparison.OrdinalIgnoreCase);

    private static string FormatLabel(SessionRecord s, bool tagHostSource)
    {
        var who = !string.IsNullOrWhiteSpace(s.Name) ? s.Name : string.IsNullOrWhiteSpace(s.Who) ? "session" : s.Who;
        var task = string.IsNullOrWhiteSpace(s.Task) ? "" : s.Task;
        var label = task.Length > 0 ? $"{who} — {task}" : who;
        if (tagHostSource)
        {
            var host = string.IsNullOrWhiteSpace(s.Host) ? "?" : s.Host;
            var source = string.IsNullOrWhiteSpace(s.Source) ? "?" : s.Source;
            label = $"[{host}/{source}] {label}";
        }
        if (label.Length > LabelMaxLen) label = label[..(LabelMaxLen - 1)] + "…";
        return label;
    }
}
