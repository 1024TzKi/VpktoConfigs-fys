using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using VpkToConfigs.Core;

namespace VpkToConfigs;

public partial class ColorPickerDialog : Window
{
    private static readonly string[] SwatchHexes =
    [
        "#0F172A", "#1E293B", "#0B1220", "#18181B", "#27272A", "#2E3440", "#3B4252", "#1C1917",
        "#F8FAFC", "#F1F5F9", "#FFFFFF", "#F5F1E8", "#FDF2F8", "#EFF6FF", "#ECFDF5", "#FEFCE8",
        "#3B82F6", "#2563EB", "#0EA5E9", "#10B981", "#8B5CF6", "#EC4899", "#F59E0B", "#EF4444",
    ];

    private bool updating;

    public Color SelectedColor { get; private set; }
    public string SelectedHex => ThemeManager.ToHex(SelectedColor);

    public ColorPickerDialog(string title, string initialHex)
    {
        InitializeComponent();
        Title = $"选择颜色 - {title}";

        SelectedColor = ThemeManager.ParseHex(initialHex, Color.FromRgb(0x3B, 0x82, 0xF6));
        BuildSwatches();
        SyncFromColor(SelectedColor);

        Loaded += (_, _) =>
        {
            if (Application.Current?.Resources["BgWindow"] is SolidColorBrush bg)
            {
                ThemeManager.ApplyTitleBarTheme(this, ThemeManager.RelativeLuminance(bg.Color) < 0.42);
            }
        };
    }

    private void BuildSwatches()
    {
        foreach (var hex in SwatchHexes)
        {
            var color = ThemeManager.ParseHex(hex, Colors.Gray);
            var btn = new Button
            {
                Width = 34,
                Height = 24,
                Margin = new Thickness(0, 0, 6, 6),
                Padding = new Thickness(0),
                Background = new SolidColorBrush(color),
                ToolTip = hex,
                Tag = color,
            };
            btn.Click += (_, _) =>
            {
                SelectedColor = (Color)btn.Tag;
                SyncFromColor(SelectedColor);
            };
            SwatchesPanel.Children.Add(btn);
        }
    }

    private void SyncFromColor(Color color)
    {
        updating = true;
        try
        {
            SliderR.Value = color.R;
            SliderG.Value = color.G;
            SliderB.Value = color.B;
            ValR.Text = color.R.ToString();
            ValG.Text = color.G.ToString();
            ValB.Text = color.B.ToString();
            HexBox.Text = ThemeManager.ToHex(color);
            PreviewSwatch.Background = new SolidColorBrush(color);
        }
        finally
        {
            updating = false;
        }
    }

    private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (updating)
        {
            return;
        }

        SelectedColor = Color.FromRgb((byte)SliderR.Value, (byte)SliderG.Value, (byte)SliderB.Value);
        SyncFromColor(SelectedColor);
    }

    private void HexBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (updating)
        {
            return;
        }

        if (ThemeManager.TryParseHex(HexBox.Text, out var parsed))
        {
            SelectedColor = parsed;
            updating = true;
            try
            {
                SliderR.Value = parsed.R;
                SliderG.Value = parsed.G;
                SliderB.Value = parsed.B;
                ValR.Text = parsed.R.ToString();
                ValG.Text = parsed.G.ToString();
                ValB.Text = parsed.B.ToString();
                PreviewSwatch.Background = new SolidColorBrush(parsed);
            }
            finally
            {
                updating = false;
            }
        }
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
