using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace Beacon;

// What each lamp means, drawn with the configured colors; the blinking row
// really blinks. Shown at the foot of the queue window.
public static class LampGuide
{
    public static FrameworkElement Build(BeaconConfig cfg, Func<string, bool, TextBlock> text)
    {
        var rows = new StackPanel { Margin = new Thickness(10, 4, 10, 6) };
        void Row(Shape mark, string title, string meaning)
        {
            var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            mark.HorizontalAlignment = HorizontalAlignment.Left;
            mark.VerticalAlignment = VerticalAlignment.Top;
            mark.Margin = new Thickness(0, 4, 0, 0);
            grid.Children.Add(mark);
            var name = text(Loc.T(title), true);
            Grid.SetColumn(name, 1);
            grid.Children.Add(name);
            var what = text(Loc.T(meaning), false);
            what.TextWrapping = TextWrapping.Wrap;
            Grid.SetColumn(what, 2);
            grid.Children.Add(what);
            rows.Children.Add(grid);
        }

        var blinking = Dot(cfg.Colors.Red);
        var blink = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(cfg.BlinkIntervalMs * 2), RepeatBehavior = RepeatBehavior.Forever };
        blink.KeyFrames.Add(new DiscreteDoubleKeyFrame(1, KeyTime.FromPercent(0)));
        blink.KeyFrames.Add(new DiscreteDoubleKeyFrame(0.15, KeyTime.FromPercent(0.5)));
        blinking.BeginAnimation(UIElement.OpacityProperty, blink);

        Row(blinking, "Red, blinking", "A session is waiting for your answer: permission, question or decision");
        Row(Dot(cfg.Colors.Red), "Red, steady", "A turn just ended, your move");
        Row(Dot(cfg.Colors.Amber), "Amber", "A background task finished while you were away");
        Row(Dot(cfg.Colors.Green), "Green", "Working, or a background task is still running");
        Row(Dot(cfg.Colors.Off), "All off", "Nothing needs attention");
        if (cfg.BorderHealthEnabled)
        {
            Row(new Rectangle { Width = 13, Height = 9, RadiusX = 3, RadiusY = 3, Stroke = Fill(cfg.BorderDegradedColor), StrokeThickness = 2 },
                "Border pulsing", "Blue-grey: some sources unreachable. Light grey: all of them");
        }
        return rows;
    }

    private static Ellipse Dot(string hex) => new() { Width = 9, Height = 9, Fill = Fill(hex) };

    private static Brush Fill(string hex)
    {
        try { return (Brush)new BrushConverter().ConvertFromString(hex)!; } catch { return Brushes.Gray; }
    }
}
