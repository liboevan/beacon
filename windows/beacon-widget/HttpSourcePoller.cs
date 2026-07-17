using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Beacon;

// Result of polling one configured `sources` entry this tick.
public sealed class SourceFetchResult
{
    public string Url = "";
    public string Name = "";
    public bool Enabled = true;
    // True when this source was disabled (config "enabled": false) and was
    // therefore never polled this tick -- zero HTTP requests, as distinct
    // from Ok=false (which means a request WAS attempted and failed/timed
    // out/degraded). See BeaconConfig.SourceConfig.Enabled.
    public bool Skipped;
    public bool Ok;
    public int Count;
    public List<SessionRecord> Sessions = new();
}

// Polls a list of Beacon `sources` (each { name, url, token, enabled })
// over HTTP -- GET {url}/sessions with "Authorization: Bearer <token>" --
// and merges the results. This is the widget's multi-source consumer (see
// docs/architecture-v2.md "挂件:多源消费者").
//
// Concurrency (v2 Phase 2): every enabled source is fetched
// CONCURRENTLY (Task.WhenAll), each against its own short per-request
// HttpClient.Timeout (default 2.5s, mid-range of the "2-3s" target -- see
// docs/architecture-v2.md), so one slow/unreachable source can never delay
// any other source's result, or hold up the poll tick for longer than that
// one source's own timeout.
//
// Per-source degrade: every source is fetched independently and wrapped in
// its own try/catch. A source that's unreachable, times out, or returns a
// non-200/malformed body simply contributes ZERO sessions for this tick
// (Ok=false, Sessions empty) -- it never throws, and it never affects any
// OTHER source's result. There is no cross-tick caching anywhere in this
// class: a failed fetch is "absent this tick", never "last known good", so
// a dead source can never be displayed as falsely still-live (see the
// "read-only, never mutates" contract this shares with SessionStore).
//
// Per-source enable/disable (v2 Phase 2): a source with Enabled=false is
// filtered out BEFORE any network call is made -- Skipped=true, zero HTTP
// requests -- rather than polled and then ignored. See
// BeaconConfig.SourceConfig.Enabled and MainWindow's Sources submenu.
public static class HttpSourcePoller
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly TimeSpan DefaultPerRequestTimeout = TimeSpan.FromSeconds(2.5);

    public static async Task<List<SourceFetchResult>> FetchAllAsync(
        IReadOnlyList<SourceConfig> sources,
        HttpClient? client = null,
        TimeSpan? timeout = null)
    {
        var results = new List<SourceFetchResult>();
        if (sources is null || sources.Count == 0) return results;

        var ownClient = client is null;
        // HttpClient.Timeout applies independently to each request made
        // through this client instance (it's not a shared budget across
        // concurrent calls), so one shared client is safe to fire every
        // source's request through at once below.
        client ??= new HttpClient { Timeout = timeout ?? DefaultPerRequestTimeout };
        try
        {
            // Concurrent: fire every source's fetch at once instead of
            // sequentially awaiting one after another -- see class comment.
            var tasks = new List<Task<SourceFetchResult>>(sources.Count);
            foreach (var src in sources) tasks.Add(FetchOneAsync(client, src));
            results.AddRange(await Task.WhenAll(tasks).ConfigureAwait(false));
        }
        finally
        {
            if (ownClient) client.Dispose();
        }
        return results;
    }

    private static async Task<SourceFetchResult> FetchOneAsync(HttpClient client, SourceConfig src)
    {
        var result = new SourceFetchResult
        {
            Url = src?.Url ?? "",
            Name = src?.Name ?? "",
            Enabled = src?.Enabled ?? true,
        };
        if (src is null || string.IsNullOrWhiteSpace(src.Url)) return result;

        if (!src.Enabled)
        {
            // Zero requests for a disabled source -- see class comment.
            result.Skipped = true;
            return result;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, CombineUrl(src.Url, "/sessions"));
            if (!string.IsNullOrEmpty(src.Token))
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", src.Token);

            using var resp = await client.SendAsync(req).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return result; // per-source degrade: leave Ok=false, no throw

            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            var recs = JsonSerializer.Deserialize<List<SessionRecord>>(body, JsonOpts);
            if (recs is null) return result;

            // Remote-fetch case: a record missing "host" did NOT come from
            // this widget's own machine, so the fallback is a generic
            // placeholder rather than Environment.MachineName (contrast with
            // SessionStore.Load's local-dir case, where the fallback IS this
            // machine's real name).
            foreach (var rec in recs) rec?.ApplyDefaults("localhost");

            result.Sessions = recs;
            result.Ok = true;
            result.Count = recs.Count;
        }
        catch
        {
            // Network error, timeout, bad JSON, etc. -- per-source degrade:
            // swallow, leave result as not-ok/empty. Never throws past here.
        }
        return result;
    }

    // Merge every reachable source's sessions by (host, sid) -- the unique
    // identity of a session across the whole multi-host/multi-tool world
    // (see docs/architecture-v2.md). A later source's record wins on an
    // exact (host, sid) collision; this is a safety-net case (two sources
    // legitimately reporting the identical host+sid pair shouldn't normally
    // happen), not the expected path. Unreachable sources simply contribute
    // nothing here (see FetchAllAsync/FetchOneAsync above).
    public static List<SessionRecord> Merge(IReadOnlyList<SourceFetchResult> results)
    {
        var byKey = new Dictionary<(string Host, string Sid), SessionRecord>();
        foreach (var r in results)
        {
            foreach (var rec in r.Sessions)
            {
                if (rec is null) continue;
                var host = string.IsNullOrWhiteSpace(rec.Host) ? "localhost" : rec.Host;
                var sid = rec.Sid ?? "";
                byKey[(host, sid)] = rec;
            }
        }
        return new List<SessionRecord>(byKey.Values);
    }

    private static string CombineUrl(string baseUrl, string path)
    {
        var b = (baseUrl ?? "").TrimEnd('/');
        return b + path;
    }
}
