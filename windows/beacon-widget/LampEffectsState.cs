using System.Linq;

namespace Beacon;

// Snapshot of the 3 lamps' COMMITTED (i.e. actually-rendered, post-debounce)
// effects at one point in time. Used as both the "before this poll" and
// "after this poll" input to LampEffectsState.Update -- see MainWindow.PollAsync.
public readonly record struct LampsSnapshot(LampEffect Red, LampEffect Amber, LampEffect Green)
{
    public static readonly LampsSnapshot AllOff = new(LampEffect.Off, LampEffect.Off, LampEffect.Off);
}

// Output of one LampEffectsState.Update() call: which of the v2-polish lamp
// effects (see docs/lamp-semantics.md "Green-pulse" / "Entry-pulse" /
// "Red-escalation" / "Idle heartbeat") should fire THIS tick. This class only
// decides WHEN -- MainWindow is responsible for actually playing the
// pulse/escalation animation.
public sealed class LampEffectsResult
{
    public bool GreenPulse;
    public bool EntryPulseRed;
    public bool EntryPulseAmber;
    public bool EntryPulseGreen;
    public bool RedEscalated;
}

// Tracks per-(host,sid) session history across polls, to drive lamp effects
// that need more than "current snapshot" -- LampReducer is a deliberately
// pure, stateless, no-memory reducer (see its own class comment), so any
// effect that needs to compare "this poll" against "a previous poll" lives
// here instead. Purely widget-side (no hook change) -- this class only
// reads what the hook already writes (state/ts), it never writes anything
// back, and every method is best-effort/never-throws, same contract as the
// rest of this codebase.
//
// One instance lives for the whole life of MainWindow (not per-poll), so its
// two dictionaries accumulate history across ticks -- see PruneMissing for
// how a session that's no longer present gets its history dropped rather
// than growing unbounded.
public sealed class LampEffectsState
{
    // (host, sid) -> last-seen "ts" from that session's record. A key not
    // yet present means "no baseline yet" -- see green-pulse's own
    // "must not fire on first sight" contract.
    private readonly Dictionary<(string Host, string Sid), long> _lastTs = new();

    // (host, sid) -> the DateTimeOffset this session was FIRST observed in
    // "waiting" (red) state, per the widget's own clock. Deliberately NOT
    // derived from the record's "ts": adapters/claude/hook.sh's write_sid()
    // unconditionally stamps ts = now on every write, including a
    // subsequent idle Notification that re-affirms "waiting" without
    // actually changing state -- so ts does not reliably mark
    // entry-to-waiting (it would keep resetting the clock on every idle
    // nudge and the session might never escalate). Cleared for any session
    // that stops being "waiting" -- see PruneMissing below -- so a session
    // that resolves and later waits again starts a fresh clock, not a
    // resumed one.
    private readonly Dictionary<(string Host, string Sid), DateTimeOffset> _firstSeenRed = new();

    public LampEffectsResult Update(IReadOnlyList<SessionRecord> sessions, LampsSnapshot previous, LampsSnapshot current, DateTimeOffset now, BeaconConfig cfg)
    {
        var result = new LampEffectsResult();

        // ---- Green-pulse (docs/lamp-semantics.md "Green-pulse") ----
        // A session that stayed "working" nonetheless advanced its "ts"
        // between polls -- pulse, but only if green was ALREADY solid both
        // before and after this poll (a fresh green entry is
        // EntryPulseGreen's job instead, and this guard is what keeps the
        // two mutually exclusive rather than double-firing on the same
        // transition).
        if (cfg.GreenPulseOnUpdate)
        {
            var anyDelta = false;
            var seenTsKeys = new HashSet<(string, string)>();
            foreach (var rec in sessions)
            {
                var key = (rec.Host, rec.Sid);
                seenTsKeys.Add(key);
                var isWorking = string.Equals(rec.State, "working", StringComparison.OrdinalIgnoreCase);
                if (_lastTs.TryGetValue(key, out var priorTs))
                {
                    if (isWorking && rec.Ts > priorTs) anyDelta = true;
                }
                // else: first sight of this (host,sid) at all -- establish
                // the baseline only, never trigger on it (see the "must not
                // fire on first-sight of a session" contract).
                _lastTs[key] = rec.Ts;
            }
            PruneMissing(_lastTs, seenTsKeys);

            result.GreenPulse = anyDelta && previous.Green == LampEffect.Solid && current.Green == LampEffect.Solid;
        }
        else
        {
            _lastTs.Clear(); // disabled -- don't keep growing memory for a feature that's off
        }

        // ---- Entry-pulse (docs/lamp-semantics.md "Entry-pulse") ----
        // Committed effect transitioning Off -> anything-lit this poll.
        // Computed for all 3 lamps (cheap, and keeps the mapping obvious),
        // even though MainWindow only plays a distinct animation for green
        // in practice -- see BeaconConfig.EntryPulse's own comment.
        if (cfg.EntryPulse)
        {
            result.EntryPulseRed = previous.Red == LampEffect.Off && current.Red != LampEffect.Off;
            result.EntryPulseAmber = previous.Amber == LampEffect.Off && current.Amber != LampEffect.Off;
            result.EntryPulseGreen = previous.Green == LampEffect.Off && current.Green != LampEffect.Off;
        }

        // ---- Red-escalation (docs/lamp-semantics.md "Red-escalation") ----
        if (cfg.RedEscalateMinutes > 0)
        {
            var waitingKeys = new HashSet<(string, string)>();
            DateTimeOffset? earliestWaiting = null;
            foreach (var rec in sessions)
            {
                if (!string.Equals(rec.State, "waiting", StringComparison.OrdinalIgnoreCase)) continue;
                var key = (rec.Host, rec.Sid);
                waitingKeys.Add(key);
                if (!_firstSeenRed.TryGetValue(key, out var firstSeen))
                {
                    firstSeen = now;
                    _firstSeenRed[key] = firstSeen;
                }
                if (earliestWaiting is null || firstSeen < earliestWaiting) earliestWaiting = firstSeen;
            }
            PruneMissing(_firstSeenRed, waitingKeys);

            if (current.Red != LampEffect.Off && earliestWaiting.HasValue)
            {
                var elapsedMin = (now - earliestWaiting.Value).TotalMinutes;
                result.RedEscalated = elapsedMin >= cfg.RedEscalateMinutes;
            }
        }
        else
        {
            _firstSeenRed.Clear(); // disabled -- same rationale as _lastTs above
        }

        return result;
    }

    // Idle-heartbeat (docs/lamp-semantics.md "Idle heartbeat") needs no
    // per-poll history -- it's a pure function of "are all 3 lamps off
    // right now", the config toggle, and (v2 wrap-up Pass C) whether the
    // widget can currently trust that "off" reading -- so it's a stateless
    // static helper rather than an Update() concern, shared by
    // MainWindow.ApplyIdleHeartbeat and Program.cs's --selftest-effects so
    // the decision logic has exactly one home.
    //
    // anyHealthySource (see BorderHealthState/BorderHealthResult.
    // AnyHealthySource): the idle-heartbeat coupling fix -- the heartbeat
    // used to play whenever all 3 lamps were off, which wrongly included
    // the all-enabled-sources-down case (no data at all, not genuine calm
    // idle). Now it plays ONLY when >=1 enabled source is confirmed
    // healthy AND there are no active sessions -- an all-sources-down
    // widget gets the blackout border instead (see MainWindow.
    // ApplyBorderHealth), never this reassuring "all calm" pulse.
    public static bool ShouldShowIdleHeartbeat(LampsSnapshot current, BeaconConfig cfg, bool anyHealthySource) =>
        cfg.IdleHeartbeat && current == LampsSnapshot.AllOff && anyHealthySource;

    private static void PruneMissing<TKey, TValue>(Dictionary<TKey, TValue> dict, HashSet<TKey> keep) where TKey : notnull
    {
        if (dict.Count == 0) return;
        var stale = dict.Keys.Where(k => !keep.Contains(k)).ToList();
        foreach (var k in stale) dict.Remove(k);
    }
}
