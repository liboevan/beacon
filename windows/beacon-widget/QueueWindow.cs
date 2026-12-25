using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Beacon;

// The attention queue: one row per session, opened by a click on the strip or
// the tray icon. Clicking a row jumps to its pane; losing focus or Esc closes.
public sealed class QueueWindow : Window
{
    private static readonly Brush TextBrush = Frozen(0xE8, 0xEA, 0xED);
    private static readonly Brush DimBrush = Frozen(0x9A, 0xA0, 0xA8);
    private static readonly Brush HoverBrush = Frozen(0x2B, 0x2E, 0x35);
    private readonly StackPanel _rows = new();
    private readonly ScrollViewer _scroll = new()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        MaxHeight = SystemParameters.WorkArea.Height * 0.75,
        Focusable = false,
        Template = (ControlTemplate)XamlReader.Parse(ScrollTemplate),
    };

    // A thin dark thumb floating over the right edge: no track, no arrows, and
    // no width taken from the rows. It widens and brightens under the pointer.
    private const string ScrollTemplate = """
        <ControlTemplate TargetType="ScrollViewer"
                         xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Grid Background="Transparent">
            <ScrollContentPresenter x:Name="PART_ScrollContentPresenter" />
            <ScrollBar x:Name="PART_VerticalScrollBar" HorizontalAlignment="Right" Width="8" MinWidth="0" Margin="0,2,-4,2"
                       Maximum="{TemplateBinding ScrollableHeight}" ViewportSize="{TemplateBinding ViewportHeight}"
                       Value="{Binding VerticalOffset, Mode=OneWay, RelativeSource={RelativeSource TemplatedParent}}"
                       Visibility="{TemplateBinding ComputedVerticalScrollBarVisibility}">
              <ScrollBar.Template>
                <ControlTemplate TargetType="ScrollBar">
                  <Grid Background="Transparent">
                    <Track x:Name="PART_Track" IsDirectionReversed="True">
                      <Track.Thumb>
                        <Thumb MinHeight="28">
                          <Thumb.Template>
                            <ControlTemplate TargetType="Thumb">
                              <Grid Background="Transparent">
                                <Border x:Name="Bar" Width="4" CornerRadius="3" Background="#4A4F59" HorizontalAlignment="Center" />
                              </Grid>
                              <ControlTemplate.Triggers>
                                <Trigger Property="IsMouseOver" Value="True">
                                  <Setter TargetName="Bar" Property="Width" Value="6" />
                                  <Setter TargetName="Bar" Property="Background" Value="#7A808C" />
                                </Trigger>
                                <Trigger Property="IsDragging" Value="True">
                                  <Setter TargetName="Bar" Property="Width" Value="6" />
                                  <Setter TargetName="Bar" Property="Background" Value="#9AA0A8" />
                                </Trigger>
                              </ControlTemplate.Triggers>
                            </ControlTemplate>
                          </Thumb.Template>
                        </Thumb>
                      </Track.Thumb>
                    </Track>
                  </Grid>
                </ControlTemplate>
              </ScrollBar.Template>
            </ScrollBar>
          </Grid>
        </ControlTemplate>
        """;
    private readonly Action<SessionRecord> _onPick;
    private readonly StackPanel _guide = new();
    private readonly TextBlock _guideToggle;
    private string _signature = "";

    // Opened above its anchor: a height change then moves the top edge.
    public bool OpensUpward { get; set; }

    // When focus loss last hid the window: the click that closed it by landing
    // on the strip must not reopen it.
    public DateTime HiddenAt { get; private set; } = DateTime.MinValue;

    public QueueWindow(Action<SessionRecord> onPick)
    {
        _onPick = onPick;
        Title = "Beacon queue";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        Width = BeaconConfig.DefaultQueueWidth; // the owner sets the configured width on open
        _guideToggle = Text("", DimBrush, 12, new Thickness(10, 7, 10, 5));
        var toggle = new Border { CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, Cursor = Cursors.Hand, Child = _guideToggle };
        toggle.MouseEnter += (_, _) => toggle.Background = HoverBrush;
        toggle.MouseLeave += (_, _) => toggle.Background = Brushes.Transparent;
        toggle.MouseLeftButtonUp += (_, _) => SetGuide(_guide.Children.Count == 0, _cfg);
        var body = new StackPanel();
        body.Children.Add(_scroll);
        body.Children.Add(new Border { Height = 1, Background = Frozen(0x33, 0x38, 0x3F), Margin = new Thickness(10, 5, 10, 4) });
        body.Children.Add(toggle);
        body.Children.Add(_guide);
        Content = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = Frozen(0x18, 0x19, 0x1D),
            BorderBrush = Frozen(0x33, 0x38, 0x3F),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6),
            Child = body,
        };
        _scroll.Content = _rows;
        Deactivated += (_, _) => Dismiss();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Dismiss(); };
        Closing += (_, e) => { e.Cancel = true; Dismiss(); }; // Alt+F4 hides; the owner reuses the window
    }

    public void Dismiss()
    {
        if (!IsVisible) return;
        HiddenAt = DateTime.UtcNow;
        Hide();
        SetGuide(false, _cfg); // also stops its blink animation
    }

    private BeaconConfig _cfg = new();

    public void SetGuide(bool open, BeaconConfig cfg)
    {
        _cfg = cfg;
        _guide.Children.Clear();
        _guideToggle.Text = (open ? "\u25BE  " : "\u25B8  ") + Loc.T("Lamp guide");
        if (open) _guide.Children.Add(LampGuide.Build(cfg, (s, strong) => Text(s, strong ? TextBrush : DimBrush, 12, new Thickness(0))));
        FitHeight();
    }

    // Rebuilds only when something visible changed, so a poll never resets the
    // hover or the scroll position.
    public void SetRows(IReadOnlyList<QueueRow> rows, BeaconConfig cfg)
    {
        var sig = Loc.Chinese + string.Join("\n", rows.Select(r => $"{r.Rec.Host}|{r.Rec.Sid}|{r.Group}|{r.Title}|{r.Detail}|{r.Age}|{r.CanJump}"));
        if (sig == _signature && _rows.Children.Count > 0) return;
        _signature = sig;
        _rows.Children.Clear();
        if (rows.Count == 0) _rows.Children.Add(Text(Loc.T("No open sessions"), DimBrush, 13, new Thickness(10, 8, 10, 8)));
        QueueGroup? group = null;
        foreach (var row in rows)
        {
            if (row.Group != group)
            {
                group = row.Group;
                _rows.Children.Add(Text($"{Header(row.Group)}  {rows.Count(r => r.Group == row.Group)}", DimBrush, 11, new Thickness(10, 8, 10, 3)));
            }
            _rows.Children.Add(BuildRow(row, cfg));
        }
        FitHeight();
    }

    // Measured by hand: SizeToContent is unreliable on this kind of window --
    // see MainWindow.SizeWindowToHousing.
    private void FitHeight()
    {
        var wa = SystemParameters.WorkArea;
        Remeasure(_guide);
        _guide.Measure(new Size(Width, double.PositiveInfinity));
        _scroll.MaxHeight = Math.Max(120, wa.Height * 0.75 - _guide.DesiredSize.Height);
        var root = (FrameworkElement)Content;
        Remeasure(root);
        root.Measure(new Size(Width, double.PositiveInfinity));
        var before = Height;
        Height = Math.Max(40, root.DesiredSize.Height);
        if (!IsVisible) return;
        var top = OpensUpward ? Top + before - Height : Top;
        Top = Math.Max(wa.Top, Math.Min(top, wa.Bottom - Height));
    }

    // A changed child does not mark its ancestors until the next layout pass, so
    // a Measure made before that pass would return the old size.
    private static void Remeasure(DependencyObject? o)
    {
        if (o is null) return;
        (o as UIElement)?.InvalidateMeasure();
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(o); i++) Remeasure(VisualTreeHelper.GetChild(o, i));
    }

    private static string Header(QueueGroup g) => g switch
    {
        QueueGroup.NeedsYou => Loc.T("NEEDS YOU"),
        QueueGroup.Finished => Loc.T("FINISHED"),
        QueueGroup.Running => Loc.T("RUNNING"),
        _ => Loc.T("SAFE TO CLOSE"),
    };

    private FrameworkElement BuildRow(QueueRow row, BeaconConfig cfg)
    {
        var hex = row.Group switch
        {
            QueueGroup.NeedsYou => cfg.Colors.Red,
            QueueGroup.Finished => string.Equals(row.Rec.State, "bg_done", StringComparison.OrdinalIgnoreCase) ? cfg.Colors.Amber : cfg.Colors.Red,
            QueueGroup.Running => cfg.Colors.Green,
            _ => cfg.Colors.Off,
        };
        Brush fill;
        try { fill = (Brush)new BrushConverter().ConvertFromString(hex)!; } catch { fill = DimBrush; }

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // Hollow = finished, filled = active: readable without telling red from amber.
        var hollow = row.Group == QueueGroup.Finished;
        grid.Children.Add(new Ellipse
        {
            Width = 9, Height = 9, Fill = hollow ? Brushes.Transparent : fill, Stroke = fill, StrokeThickness = 2,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 5, 0, 0),
        });
        var body = new StackPanel();
        body.Children.Add(Text(row.Title, TextBrush, 13, new Thickness(0), FontWeights.SemiBold));
        if (row.Detail.Length > 0)
        {
            var detail = Text(row.Detail, row.Group == QueueGroup.NeedsYou ? TextBrush : DimBrush, 12, new Thickness(0, 1, 0, 0));
            if (row.Group == QueueGroup.NeedsYou) { detail.TextWrapping = TextWrapping.Wrap; detail.MaxHeight = 48; }
            body.Children.Add(detail);
        }
        Grid.SetColumn(body, 1);
        grid.Children.Add(body);
        var age = Text(row.CanJump ? row.Age + "  \u203A" : row.Age, DimBrush, 12, new Thickness(10, 0, 0, 0));
        Grid.SetColumn(age, 2);
        grid.Children.Add(age);

        var border = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6, 10, 6), Background = Brushes.Transparent, Child = grid };
        if (row.CanJump)
        {
            border.Cursor = Cursors.Hand;
            border.MouseEnter += (_, _) => border.Background = HoverBrush;
            border.MouseLeave += (_, _) => border.Background = Brushes.Transparent;
            border.MouseLeftButtonUp += (_, _) => _onPick(row.Rec);
        }
        else border.ToolTip = MenuTheme.Tip(Loc.T("No jump: this session is not in a zellij pane on this machine"));
        return border;
    }

    private static TextBlock Text(string s, Brush b, double size, Thickness margin, FontWeight? weight = null) => new()
    {
        Text = s, Foreground = b, FontSize = size, Margin = margin, FontWeight = weight ?? FontWeights.Normal,
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"), TextTrimming = TextTrimming.CharacterEllipsis,
    };

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var x = new SolidColorBrush(Color.FromRgb(r, g, b));
        x.Freeze();
        return x;
    }
}
