using System.IO;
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

    public static List<SessionRecord> Load(string dir, DateTimeOffset now, int dropMinutes, bool deleteExpired)
    {
        var result = new List<SessionRecord>();
        IEnumerable<string> files;
        try
        {
            if (!Directory.Exists(dir)) return result;
            files = Directory.EnumerateFiles(dir, "*.json");
        }
        catch
        {
            return result;
        }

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

            if (string.IsNullOrWhiteSpace(rec.State)) rec.State = "working";

            var ageSec = Math.Max(0, now.ToUnixTimeSeconds() - rec.Ts);
            var ageMin = ageSec / 60.0;

            // Drop: no update in drop_minutes -> delete the file, exclude from the list.
            if (ageMin >= dropMinutes)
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
}
