using System.IO;
using System.Linq;
using System.Text.Json;

namespace Beacon;

// Reads every *.json in the sessions dir into SessionRecords. Best-effort:
// a partial write mid-poll or a corrupt file is skipped for this tick (try
// again next tick), never a crash -- same contract the hook's atomic
// temp-file-then-rename write is designed around.
public static class SessionStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static List<SessionRecord> Load(string dir, DateTimeOffset now, BeaconConfig cfg, bool deleteExpired) =>
        Load(dir, now, cfg, deleteExpired, out _);

    // Same as above, plus an `ok` out-signal for the widget border-health
    // channel (see docs/lamp-semantics.md "Widget border health"): in
    // local-dir mode there is no `sources` list, so this directory read IS
    // the single implicit local source -- `ok` is false only when the
    // directory itself could not be enumerated (permission error, I/O
    // error, etc.), never merely because it doesn't exist yet (a brand-new
    // install with no session ever written is not a "down" source) or
    // because it's empty (no active sessions is not a health problem).
    public static List<SessionRecord> Load(string dir, DateTimeOffset now, BeaconConfig cfg, bool deleteExpired, out bool ok)
    {
        var result = new List<SessionRecord>();
        List<string> files;
        try
        {
            if (!Directory.Exists(dir))
            {
                ok = true; // no dir yet -- nothing written, not a failure
                return result;
            }
            // .ToList() forces eager enumeration inside this try -- some
            // Directory.EnumerateFiles failures (e.g. a permission error
            // partway through) only surface during enumeration (MoveNext),
            // not at the initial call, so a lazy IEnumerable here could let
            // an exception escape this catch.
            files = Directory.EnumerateFiles(dir, "*.json").ToList();
        }
        catch
        {
            ok = false; // read failure -- this IS "source down" for local-dir mode
            return result;
        }
        ok = true;

        foreach (var f in files)
        {
            SessionRecord? rec;
            try
            {
                var raw = File.ReadAllText(f);
                if (string.IsNullOrWhiteSpace(raw)) continue;
                rec = JsonSerializer.Deserialize<SessionRecord>(raw, JsonOpts);
            }
            catch
            {
                continue; // partial write or corrupt file -- skip this tick
            }
            if (rec is null) continue;

            // Local-dir mode: a record missing "host" IS this machine, by
            // construction (it was read from THIS machine's own local
            // sessions dir) -- so the fallback is this machine's real name,
            // not a generic placeholder (contrast with HttpSourcePoller's
            // remote-fetch case, which falls back to "localhost" instead).
            rec.ApplyDefaults(Environment.MachineName);

            var ageSec = Math.Max(0, now.ToUnixTimeSeconds() - rec.Ts);
            var ageMin = ageSec / 60.0;

            // Drop: no update in drop_minutes -> delete the file, exclude
            // from the list. State-aware (see Staleness.cs): a "working"
            // record uses cfg.WorkingMaxMinutes instead of drop_minutes, so
            // a long real task's file is never prematurely deleted out from
            // under it.
            if (Staleness.IsPastCutoff(rec, ageMin, cfg.DropMinutes, cfg))
            {
                if (deleteExpired)
                {
                    try { File.Delete(f); } catch { /* best-effort */ }
                }
                continue;
            }

            result.Add(rec);
        }
        return result;
    }

    // Age-based "still fresh" filter, WITHOUT any file deletion -- shared by
    // the local-dir path above (which also deletes) and the HTTP `sources`
    // path (MainWindow.PollAsync), which never deletes anything: cleanup of
    // an HTTP source's underlying files is that source's producer's job,
    // never this (consuming) widget's (see docs/architecture-v2.md
    // "beacon-serve" -- read-only, "beacon-serve 自己不做任何写入/删除").
    public static List<SessionRecord> FilterFresh(IEnumerable<SessionRecord> recs, DateTimeOffset now, BeaconConfig cfg)
    {
        var result = new List<SessionRecord>();
        var nowSec = now.ToUnixTimeSeconds();
        foreach (var rec in recs)
        {
            if (rec is null) continue;
            var ageMin = Math.Max(0, nowSec - rec.Ts) / 60.0;
            // State-aware (see Staleness.cs): "working" uses
            // cfg.WorkingMaxMinutes instead of drop_minutes.
            if (Staleness.IsPastCutoff(rec, ageMin, cfg.DropMinutes, cfg)) continue;
            result.Add(rec);
        }
        return result;
    }
}
