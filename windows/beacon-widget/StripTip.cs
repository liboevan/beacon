using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Beacon;

// The strip's hover tip: the session behind the lit lamp, what it wants, and
// how many sessions the queue holds.
public sealed class StripTip
{
    private readonly TextBlock _title = new() { FontSize = 13, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _detail = new() { TextWrapping = TextWrapping.Wrap, MaxHeight = 50, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 0) };
    private readonly TextBlock _hint = new() { FontSize = 11, Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xA8)), Margin = new Thickness(0, 5, 0, 0) };
    public ToolTip Tip { get; }

    public StripTip()
    {
        var body = new StackPanel();
        body.Children.Add(_title);
        body.Children.Add(_detail);
        body.Children.Add(_hint);
        Tip = MenuTheme.Tip(body);
    }

    public void Update(SessionRecord? pick, int sessions)
    {
        var row = pick is null ? null : AttentionQueue.Build(new[] { pick }, DateTimeOffset.UtcNow, Environment.MachineName)[0];
        var remote = pick is not null && !string.IsNullOrEmpty(pick.Host) && !string.Equals(pick.Host, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
        _title.Text = row is null ? Loc.T("Nothing needs attention") : remote ? $"{row.Title}  ·  {pick!.Host}" : row.Title;
        _detail.Text = row?.Detail ?? "";
        _detail.Visibility = _detail.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _hint.Text = string.Format(Loc.T("{0} open · click for the list"), sessions);
    }
}
