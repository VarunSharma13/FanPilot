using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FanPilot.UI;

/// <summary>One reading in the top row: label, a side note, a big number with its unit, and a history line.</summary>
internal sealed class StatCard : Border
{
    public TextBlock Value { get; }
    public TextBlock Note { get; }
    public Sparkline Spark { get; }

    public StatCard(string label, string unit, double min, double max)
    {
        var res = Application.Current.Resources;
        Style = (Style)res["Card"];
        Padding = new Thickness(18, 16, 18, 12);

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(38) });

        var head = new DockPanel();
        Note = new TextBlock { Style = (Style)res["StatLabel"] };
        DockPanel.SetDock(Note, Dock.Right);
        head.Children.Add(Note);
        head.Children.Add(new TextBlock { Text = label, Style = (Style)res["StatLabel"] });
        grid.Children.Add(head);

        var number = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 6) };
        Value = new TextBlock { Text = "…", Style = (Style)res["BigNumber"] };
        number.Children.Add(Value);
        number.Children.Add(new TextBlock
        {
            Text = unit,
            FontSize = 15,
            Foreground = (Brush)res["Muted"],
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(unit == "°C" ? 3 : 5, 0, 0, 8),
        });
        Grid.SetRow(number, 1);
        grid.Children.Add(number);

        Spark = new Sparkline { Min = min, Max = max };
        Grid.SetRow(Spark, 2);
        grid.Children.Add(Spark);

        Child = grid;
    }

    public void Clear()
    {
        Value.Text = "…";
        Note.Text = "";
    }
}
