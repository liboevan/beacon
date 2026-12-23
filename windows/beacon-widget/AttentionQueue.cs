namespace Beacon;

public enum QueueGroup { NeedsYou, Finished, Running, Closed }

public sealed record QueueRow(SessionRecord Rec, QueueGroup Group, string Title, string Detail, string Age, bool CanJump);

// Pure session list -> ordered rows, no UI, so --selftest-queue can check it.
// Order: what needs an answer (longest wait first), then what finished (most
// recent first), what is running, and sessions that closed with nothing open.
public static class AttentionQueue
{
    public static List<QueueRow> Build(IEnumerable<SessionRecord> sessions, DateTimeOffset now, string machineName)
    {
        var rows = new List<(QueueRow Row, long Since)>();
        foreach (var s in sessions)
        {
            var since = s.Since > 0 ? s.Since : s.Ts;
            rows.Add((new QueueRow(s, GroupOf(s), TitleOf(s), DetailOf(s),
                FormatAge(now.ToUnixTimeSeconds() - since), PaneJumper.CanJump(s, machineName)), since));
        }
        return rows
            .OrderBy(r => r.Row.Group)
            .ThenBy(r => r.Row.Group == QueueGroup.NeedsYou ? r.Since : -r.Since)
            .Select(r => r.Row)
            .ToList();
    }

    public static QueueGroup GroupOf(SessionRecord s) => (s.State ?? "").ToLowerInvariant() switch
    {
        "waiting" => s.IsUrgent ? QueueGroup.NeedsYou : QueueGroup.Finished,
        "bg_done" => QueueGroup.Finished,
        "idle" => QueueGroup.Closed,
        _ => QueueGroup.Running,
    };

    private static string TitleOf(SessionRecord s) =>
        !string.IsNullOrWhiteSpace(s.Name) ? s.Name : !string.IsNullOrWhiteSpace(s.Who) ? s.Who : Loc.T("session");

    // Messages are raw Markdown; the row shows plain text.
    private static string DetailOf(SessionRecord s) => RawDetailOf(s).Replace("**", "").Replace("`", "").Trim();

    private static string RawDetailOf(SessionRecord s)
    {
        var ask = Loc.T((s.Ask ?? "").Trim());
        // "Permission: Bash" says it all.
        const string boilerplate = "Claude needs your permission to use ";
        if (ask.StartsWith(boilerplate, StringComparison.Ordinal)) ask = ask[boilerplate.Length..];
        return (s.Reason ?? "").ToLowerInvariant() switch
        {
            "permission" => Loc.T("Permission: ") + (ask.Length > 0 ? ask : Loc.T("waiting for approval")),
            "question" or "decision" when ask.Length > 0 => ask,
            "decision" => Loc.T("Needs your decision"),
            "pending" => ask.Length > 0 ? Loc.T("Waiting on: ") + ask : Loc.T("Waiting on something"),
            "background" => Loc.T("Background task running"),
            _ => !string.IsNullOrWhiteSpace(s.Msg) && GroupOf(s) != QueueGroup.Running ? s.Msg : s.Task ?? "",
        };
    }

    public static string FormatAge(long seconds) => Math.Max(0, seconds) switch
    {
        < 60 => Loc.T("now"),
        < 3600 and var s => s / 60 + Loc.T("m"),
        < 86400 and var s => s / 3600 + Loc.T("h"),
        var s => s / 86400 + Loc.T("d"),
    };
}
