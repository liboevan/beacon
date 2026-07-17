using System.Linq;

namespace Beacon;

// The 3 border treatments the housing frame can render -- see
// docs/lamp-semantics.md "Widget border health". Orthogonal to the 3 lamps:
// this is an AGGREGATE reachability signal across every ENABLED source, not
// a per-session state, and it never repurposes red/amber's own hues (see
// MainWindow.ApplyBorderHealth).
public enum BorderTreatment
{
    Healthy,  // every enabled source reachable -- normal/quiet border, unchanged from before this feature existed
    Degraded, // >=1 enabled source down, but >=1 still up
    Blackout, // every enabled source down -- an attention state
}

// One poll tick's raw reachability input for one source (or, in local-dir
// mode, the single implicit local source) -- see MainWindow.PollAsync,
// which builds this list from either HttpSourcePoller's SourceFetchResult
// (multi-source HTTP mode) or SessionStore.Load's new `out bool ok`
// (local-dir mode).
public sealed class SourceHealthInput
{
    // Stable identity across polls -- a source's Url for HTTP mode, or the
    // fixed constant BorderHealthState.LocalSourceKey for local-dir mode.
    public string Key = "";
    public string Name = "";
    public bool Enabled = true;
    // This poll's raw attempt result. Ignored when Enabled is false -- a
    // disabled source is never "down" (see BorderHealthState.Update).
    public bool Ok;
}

// Debounced, per-source health snapshot for display (the Sources submenu's
// health glyph -- see docs/lamp-semantics.md "Widget border health" and
// MainWindow.UpdateSourcesMenuHealth).
public sealed class SourceHealthSnapshot
{
    public string Key = "";
    public string Name = "";
    public bool Enabled;
    // Debounced/"committed" down -- true only after
    // cfg.BorderHealthDebounceFailures CONSECUTIVE failed polls. This is
    // what the aggregate Treatment below is computed from, never the raw,
    // single-poll Ok/not-Ok result -- see the class comment on
    // BorderHealthState for why (no flapping).
    public bool CommittedDown;
    // Currently failing (this poll's raw attempt did not succeed) but not
    // yet past the debounce threshold -- the glyph's "timing out" (⏱)
    // state, distinct from both a clean "reachable" (✓) and a
    // fully-committed "down" (✗).
    public bool TimingOut;
    public DateTimeOffset? LastSuccess;
}

public sealed class BorderHealthResult
{
    public BorderTreatment Treatment = BorderTreatment.Healthy;
    // True when >=1 ENABLED source is NOT committed-down -- feeds the
    // idle-heartbeat gate (docs/lamp-semantics.md "Idle heartbeat"): the
    // heartbeat must never play when every enabled source is down, even
    // though "no active sessions" would otherwise look identical (all 3
    // lamps off) to a genuinely healthy calm-idle moment. See
    // MainWindow.ApplyIdleHeartbeat.
    public bool AnyHealthySource = true;
    public List<SourceHealthSnapshot> Sources = new();
}

// Tracks per-source (or the single implicit local-dir source) reachability
// across polls, debounces failures before declaring a source "down", and
// reduces the whole set into one aggregate border treatment -- see
// docs/lamp-semantics.md "Widget border health". Purely widget-side, same
// "one instance lives for MainWindow's whole lifetime, mutates across
// polls" shape as LampEffectsState -- this class is deliberately the
// border's equivalent of that one.
//
// Debounce contract (see docs/lamp-semantics.md): a source is only declared
// "down" (CommittedDown) after `cfg.BorderHealthDebounceFailures`
// CONSECUTIVE failed polls -- a single blip never flips the border.
// Recovery is immediate: the very next successful poll clears
// CommittedDown right away, no debounce on the way back up. This
// asymmetry (slow-to-declare-down, instant-to-clear) is the whole
// "no flapping" contract.
//
// A DISABLED source is never "down": its failure history is reset on every
// poll it's seen disabled, so re-enabling it later starts with a clean
// slate rather than an instantly-already-failed one from stale bookkeeping.
public sealed class BorderHealthState
{
    // Stable key for local-dir mode's single implicit source (there is no
    // `sources` config entry to key off of in that mode) -- see
    // MainWindow.PollAsync.
    public const string LocalSourceKey = "local";

    private sealed class Tracker
    {
        public int ConsecutiveFailures;
        public bool CommittedDown;
        public DateTimeOffset? LastSuccess;
    }

    private readonly Dictionary<string, Tracker> _trackers = new();

    public BorderHealthResult Update(IReadOnlyList<SourceHealthInput> inputs, DateTimeOffset now, BeaconConfig cfg)
    {
        var result = new BorderHealthResult();
        var seenKeys = new HashSet<string>();
        var debounceFailures = Math.Max(1, cfg.BorderHealthDebounceFailures);

        foreach (var input in inputs)
        {
            seenKeys.Add(input.Key);
            if (!_trackers.TryGetValue(input.Key, out var t))
            {
                t = new Tracker();
                _trackers[input.Key] = t;
            }

            if (!input.Enabled)
            {
                // Disabled sources are never "down" -- reset any stale
                // failure history so re-enabling starts clean, and report a
                // fully-neutral snapshot (no glyph -- see MainWindow's
                // Sources submenu rendering).
                t.ConsecutiveFailures = 0;
                t.CommittedDown = false;
                result.Sources.Add(new SourceHealthSnapshot
                {
                    Key = input.Key,
                    Name = input.Name,
                    Enabled = false,
                    LastSuccess = t.LastSuccess,
                });
                continue;
            }

            if (input.Ok)
            {
                // Clear immediately on recovery -- no debounce on the way
                // back up, only on the way down (see class comment).
                t.ConsecutiveFailures = 0;
                t.CommittedDown = false;
                t.LastSuccess = now;
            }
            else
            {
                t.ConsecutiveFailures++;
                if (t.ConsecutiveFailures >= debounceFailures) t.CommittedDown = true;
            }

            result.Sources.Add(new SourceHealthSnapshot
            {
                Key = input.Key,
                Name = input.Name,
                Enabled = true,
                CommittedDown = t.CommittedDown,
                TimingOut = !t.CommittedDown && t.ConsecutiveFailures > 0,
                LastSuccess = t.LastSuccess,
            });
        }

        PruneMissing(seenKeys);

        var enabledSnapshots = result.Sources.Where(s => s.Enabled).ToList();
        result.AnyHealthySource = enabledSnapshots.Any(s => !s.CommittedDown);

        if (enabledSnapshots.Count == 0)
        {
            // Nothing enabled to check -- an intentional user choice (every
            // source paused, or a multi-source config with all entries
            // disabled), not a failure. No attention-state border, but also
            // no confirmed-healthy source to gate the heartbeat on (see
            // AnyHealthySource above) -- unless the whole feature is
            // disabled below, in which case the pre-existing behavior wins.
            result.Treatment = BorderTreatment.Healthy;
        }
        else if (enabledSnapshots.All(s => s.CommittedDown))
        {
            result.Treatment = BorderTreatment.Blackout;
        }
        else if (enabledSnapshots.Any(s => s.CommittedDown))
        {
            result.Treatment = BorderTreatment.Degraded;
        }
        else
        {
            result.Treatment = BorderTreatment.Healthy;
        }

        if (!cfg.BorderHealthEnabled)
        {
            // Master opt-out (config "border_health_enabled": false):
            // border always renders as Healthy (the plain, pre-existing
            // look), and the heartbeat gate falls back to its pre-existing
            // "all lamps off" trigger, ungated by source health -- a full
            // opt-out restores the exact behavior from before this feature
            // existed. Tracker bookkeeping above still runs (so re-enabling
            // mid-session has accurate history), only the OUTPUT is
            // overridden here.
            result.Treatment = BorderTreatment.Healthy;
            result.AnyHealthySource = true;
        }

        return result;
    }

    private void PruneMissing(HashSet<string> keep)
    {
        if (_trackers.Count == 0) return;
        var stale = _trackers.Keys.Where(k => !keep.Contains(k)).ToList();
        foreach (var k in stale) _trackers.Remove(k);
    }
}
