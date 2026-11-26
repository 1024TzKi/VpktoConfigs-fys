using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace VpkToConfigs.Core;

internal sealed record ThemePreset(
    string Name,
    string Mode,
    string WindowBg,
    string CardBg,
    string InputBg,
    string Accent,
    string Text);

internal static class ThemeManager
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static readonly IReadOnlyList<ThemePreset> Presets =
    [
        new("极夜深蓝", "Dark",   "#0F172A", "#1E293B", "#0B1220", "#3B82F6", "#F8FAFC"),
        new("清新浅白", "Light",  "#F1F5F9", "#FFFFFF", "#F8FAFC", "#2563EB", "#0F172A"),
        new("赛博暗紫", "Custom", "#13111C", "#1E1B2E", "#0D0B14", "#8B5CF6", "#F5F3FF"),
        new("森林翡翠", "Custom", "#0B1915", "#132A23", "#07120F", "#10B981", "#ECFDF5"),
        new("暖灰琥珀", "Custom", "#1C1917", "#292524", "#141210", "#F59E0B", "#FAFAF9"),
        new("樱花浅粉", "Custom", "#FDF2F8", "#FFFFFF", "#FCE7F3", "#DB2777", "#500724"),
        new("北欧灰蓝", "Custom", "#2E3440", "#3B4252", "#242933", "#88C0D0", "#ECEFF4"),
        new("纸墨护眼", "Custom", "#F5F1E8", "#FCFBF7", "#EFE9DC", "#B45309", "#292524"),
    ];

    public static void Apply(ThemeSettings theme, Window? window = null)
    {
        var resources = Application.Current?.Resources;
        if (resources is null)
        {
            return;
        }

        Color bgWindow, bgCard, bgInput, accent, textPrimary;

        if (string.Equals(theme.Mode, "Light", StringComparison.OrdinalIgnoreCase))
        {
            bgWindow = ParseHex("#F1F5F9", Colors.WhiteSmoke);
            bgCard = ParseHex("#FFFFFF", Colors.White);
            bgInput = ParseHex("#F8FAFC", Colors.White);
            accent = ParseHex("#2563EB", Colors.RoyalBlue);
            textPrimary = ParseHex("#0F172A", Colors.Black);
        }
        else if (string.Equals(theme.Mode, "Custom", StringComparison.OrdinalIgnoreCase))
        {
            bgWindow = ParseHex(theme.CustomWindowBg, Color.FromRgb(0x0F, 0x17, 0x2A));
            bgCard = ParseHex(theme.CustomCardBg, Color.FromRgb(0x1E, 0x29, 0x3B));
            bgInput = ParseHex(theme.CustomInputBg, Color.FromRgb(0x0B, 0x12, 0x20));
            accent = ParseHex(theme.CustomAccent, Color.FromRgb(0x3B, 0x82, 0xF6));
            textPrimary = ParseHex(theme.CustomText, Color.FromRgb(0xF8, 0xFA, 0xFC));
        }
        else
        {
            bgWindow = ParseHex("#0F172A", Colors.Black);
            bgCard = ParseHex("#1E293B", Colors.DarkSlateGray);
            bgInput = ParseHex("#0B1220", Colors.Black);
            accent = ParseHex("#3B82F6", Colors.DodgerBlue);
            textPrimary = ParseHex("#F8FAFC", Colors.White);
        }

        var isDark = RelativeLuminance(bgWindow) < 0.42;

        var bgCardAlt = Blend(bgCard, accent, isDark ? 0.10 : 0.06);
        var bgButton = isDark ? Lighten(bgCard, 0.08) : Darken(bgWindow, 0.06);
        var bgHover = isDark ? Lighten(bgCard, 0.16) : Darken(bgWindow, 0.13);
        var bgRow = bgWindow;
        var bgRowAlt = Blend(bgWindow, bgCard, 0.45);
        var bgHeader = bgCard;
        var borderSubtle = isDark ? Lighten(bgCard, 0.15) : Darken(bgWindow, 0.16);
        var borderFocus = isDark ? Lighten(accent, 0.18) : accent;
        var accentHover = isDark ? Darken(accent, 0.14) : Darken(accent, 0.12);
        var textSecondary = Blend(textPrimary, bgCard, 0.34);
        var textMuted = Blend(textPrimary, bgCard, 0.52);
        var textKey = Blend(textPrimary, bgWindow, 0.18);
        var textOnAccent = RelativeLuminance(accent) > 0.52 ? Color.FromRgb(0x0F, 0x17, 0x2A) : Colors.White;
        var textPreviewAction = isDark ? Lighten(accent, 0.25) : Darken(accent, 0.05);
        var pillNeutralBg = isDark ? Lighten(bgCard, 0.14) : Darken(bgWindow, 0.12);

        SetBrush(resources, "BgWindow", bgWindow);
        SetBrush(resources, "BgCard", bgCard);
        SetBrush(resources, "BgCardAlt", bgCardAlt);
        SetBrush(resources, "BgInput", bgInput);
        SetBrush(resources, "BgButton", bgButton);
        SetBrush(resources, "BgHover", bgHover);
        SetBrush(resources, "BgRow", bgRow);
        SetBrush(resources, "BgRowAlt", bgRowAlt);
        SetBrush(resources, "BgHeader", bgHeader);
        SetBrush(resources, "BorderSubtle", borderSubtle);
        SetBrush(resources, "BorderFocus", borderFocus);
        SetBrush(resources, "AccentPrimary", accent);
        SetBrush(resources, "AccentPrimaryHover", accentHover);
        SetBrush(resources, "AccentSuccess", isDark ? Color.FromRgb(0x10, 0xB9, 0x81) : Color.FromRgb(0x05, 0x96, 0x69));
        SetBrush(resources, "AccentSuccessHover", isDark ? Color.FromRgb(0x05, 0x96, 0x69) : Color.FromRgb(0x04, 0x78, 0x57));
        SetBrush(resources, "AccentWarning", isDark ? Color.FromRgb(0xF5, 0x9E, 0x0B) : Color.FromRgb(0xD9, 0x77, 0x06));
        SetBrush(resources, "AccentDanger", isDark ? Color.FromRgb(0xEF, 0x44, 0x44) : Color.FromRgb(0xDC, 0x26, 0x26));
        SetBrush(resources, "AccentDangerHover", isDark ? Color.FromRgb(0xDC, 0x26, 0x26) : Color.FromRgb(0xB9, 0x1C, 0x1C));
        SetBrush(resources, "TextPrimary", textPrimary);
        SetBrush(resources, "TextSecondary", textSecondary);
        SetBrush(resources, "TextMuted", textMuted);
        SetBrush(resources, "TextKey", textKey);
        SetBrush(resources, "TextOnAccent", textOnAccent);
        SetBrush(resources, "TextPreviewAction", textPreviewAction);
        SetBrush(resources, "PillNeutralBg", pillNeutralBg);

        if (window is not null)
        {
            ApplyTitleBarTheme(window, isDark);
        }
        else if (Application.Current?.MainWindow is { } main)
        {
            ApplyTitleBarTheme(main, isDark);
        }
    }

    public static void ApplyTitleBarTheme(Window window, bool isDark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var value = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref value, sizeof(int));
        }
        catch
        {
            // best effort on older Windows builds
        }
    }

    public static bool TryParseHex(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        var s = hex.Trim();
        if (s.StartsWith('#'))
        {
            s = s[1..];
        }

        if (s.Length == 6
            && byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r)
            && byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g)
            && byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            color = Color.FromRgb(r, g, b);
            return true;
        }

        return false;
    }

    public static Color ParseHex(string? hex, Color fallback)
        => TryParseHex(hex, out var c) ? c : fallback;

    public static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    public static double RelativeLuminance(Color c)
        => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    private static void SetBrush(ResourceDictionary resources, string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }

    private static Color Blend(Color a, Color b, double ratio)
    {
        ratio = Math.Clamp(ratio, 0, 1);
        return Color.FromRgb(
            (byte)Math.Round(a.R * (1 - ratio) + b.R * ratio),
            (byte)Math.Round(a.G * (1 - ratio) + b.G * ratio),
            (byte)Math.Round(a.B * (1 - ratio) + b.B * ratio));
    }

    private static Color Lighten(Color c, double amount) => Blend(c, Colors.White, amount);

    private static Color Darken(Color c, double amount) => Blend(c, Colors.Black, amount);
}
