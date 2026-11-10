// Small helpers for building the screens in code.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace SpreadSentinel;

static class Ui
{
    public static TextBlock Text(string s, double size = 14, string brush = "Text", FontWeight? weight = null,
                                 Thickness? margin = null, TextAlignment align = TextAlignment.Left, bool wrap = false)
    {
        var t = new TextBlock
        {
            Text = s, FontSize = size, FontWeight = weight ?? FontWeights.Normal, Margin = margin ?? new Thickness(0),
            TextAlignment = align, VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
        };
        t.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return t;
    }

    public static Run Run(string s, string brush = null, FontWeight? weight = null)
    {
        var r = new Run(s);
        if (brush != null) r.SetResourceReference(TextElement.ForegroundProperty, brush);
        if (weight != null) r.FontWeight = weight.Value;
        return r;
    }

    public static TextBlock Rich(params Inline[] inlines)
    {
        var t = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        t.Inlines.AddRange(inlines);
        return t;
    }

    public static TextBlock Section(string s, UIElement right = null) =>
        new() { Text = s.ToUpperInvariant(), Style = (Style)Application.Current.Resources["Section"] };

    public static Grid SectionWith(string s, UIElement right)
    {
        var g = new Grid { Margin = new Thickness(0, 26, 0, 10) };
        var t = Section(s);
        t.Margin = new Thickness(0);
        g.Children.Add(t);
        if (right is FrameworkElement fe) { fe.HorizontalAlignment = HorizontalAlignment.Right; fe.VerticalAlignment = VerticalAlignment.Center; g.Children.Add(fe); }
        return g;
    }

    public static Border Square(string brushKey, double size = 8, double radius = 2)
    {
        var b = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(radius), VerticalAlignment = VerticalAlignment.Center };
        b.SetResourceReference(Border.BackgroundProperty, brushKey);
        return b;
    }

    public static Border Dot(string brushKey, double size = 7) => Square(brushKey, size, size / 2);

    public static string ImpBrush(int imp) => imp >= 3 ? "Bad" : imp == 2 ? "Warn" : "Faint";

    public static StackPanel Row(params UIElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var i in items) p.Children.Add(i);
        return p;
    }

    public static Button Icon(string glyph, string tip, RoutedEventHandler click, double size = 14)
    {
        var b = new Button
        {
            Style = (Style)Application.Current.Resources["Ghost"],
            Content = new TextBlock { Text = glyph, FontFamily = (FontFamily)Application.Current.Resources["IconFont"], FontSize = size },
            ToolTip = tip, Padding = new Thickness(8),
        };
        b.Click += click;
        return b;
    }

    /// <summary>A table: column widths in DIPs, 0 = take the remaining space.</summary>
    public sealed class Table
    {
        public readonly Grid Grid = new();
        readonly int cols;
        int rows;
        public double RowHeight = 40;

        public Table(params double[] widths)
        {
            cols = widths.Length;
            foreach (var w in widths)
                Grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(w) });
        }

        /// <summary>Adds a row; returns the row's background border (for hover / click).</summary>
        public Border Add(UIElement[] cells, bool header = false, double? height = null)
        {
            Grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(height ?? (header ? 34 : RowHeight)) });
            var bg = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Background = Brushes.Transparent };
            bg.SetResourceReference(Border.BorderBrushProperty, "Line");
            Grid.SetRow(bg, rows); Grid.SetColumnSpan(bg, cols);
            Grid.Children.Add(bg);
            for (int c = 0; c < cells.Length && c < cols; c++)
            {
                if (cells[c] == null) continue;
                if (cells[c] is FrameworkElement fe)
                {
                    fe.Margin = new Thickness(c == 0 ? 2 : 10, 0, c == cols - 1 ? 2 : 10, 0);
                    fe.VerticalAlignment = VerticalAlignment.Center;
                    fe.IsHitTestVisible = fe is System.Windows.Controls.Primitives.ButtonBase || fe is ComboBox;
                }
                Grid.SetRow(cells[c], rows); Grid.SetColumn(cells[c], c);
                Grid.Children.Add(cells[c]);
            }
            rows++;
            return bg;
        }

        /// <summary>A row spanning every column (day headings, expanded details).</summary>
        public void AddSpan(UIElement el, double? height = null)
        {
            Grid.RowDefinitions.Add(new RowDefinition { Height = height is double h ? new GridLength(h) : GridLength.Auto });
            Grid.SetRow(el, rows); Grid.SetColumnSpan(el, cols);
            Grid.Children.Add(el);
            rows++;
        }

        /// <summary>A small muted heading row with a divider under it.</summary>
        public void AddHeading(string text)
        {
            var b = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(2, 16, 0, 6), Child = Text(text, 12.5, "Muted", FontWeights.Medium) };
            b.SetResourceReference(Border.BorderBrushProperty, "Line");
            AddSpan(b);
        }
    }

    /// <summary>Right-aligned cell text.</summary>
    public static TextBlock Num(string s, string brush = "Text", FontWeight? w = null, double size = 14) =>
        Text(s, size, brush, w, align: TextAlignment.Right);

    public static TextBlock Head(string s, bool right = true) => Text(s, 12.5, "Muted", FontWeights.Medium, align: right ? TextAlignment.Right : TextAlignment.Left);

    /// <summary>Hover highlight for a clickable table row.</summary>
    public static void Hover(Border b)
    {
        b.Cursor = System.Windows.Input.Cursors.Hand;
        b.MouseEnter += (_, _) => b.SetResourceReference(Border.BackgroundProperty, "Soft");
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
    }
}

