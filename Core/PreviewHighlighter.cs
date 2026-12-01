using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace VpkToConfigs;

internal readonly record struct PreviewLineRange(int StartLine, int EndLine);

internal static class PreviewSpanLocator
{
    private enum JsonTokenKind
    {
        LBrace,
        RBrace,
        LBracket,
        RBracket,
        Colon,
        Comma,
        String,
        Other,
    }

    private readonly record struct JsonToken(JsonTokenKind Kind, string Text, int Line);

    public static PreviewLineRange? FindMapCfgBlock(string? text, string? conVarName)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(conVarName))
        {
            return null;
        }

        var lines = text.Replace("\r\n", "\n").Split('\n');
        var pattern = new Regex(@"^\s*" + Regex.Escape(conVarName.Trim()) + @"\s+""", RegexOptions.IgnoreCase);

        for (var i = 0; i < lines.Length; i++)
        {
            if (!pattern.IsMatch(lines[i]))
            {
                continue;
            }

            var start = i;
            while (start > 0)
            {
                var prev = lines[start - 1].Trim();
                if (prev.Length == 0
                    || !prev.StartsWith("//", StringComparison.Ordinal)
                    || prev.StartsWith("///", StringComparison.Ordinal))
                {
                    break;
                }

                start--;
            }

            return new PreviewLineRange(start, i);
        }

        return null;
    }

    public static PreviewLineRange? FindJsonPropertyBlock(string? text, string? propertyName, bool rootObjectOnly = false, bool ignoreCase = false)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(propertyName))
        {
            return null;
        }

        var tokens = TokenizeJsonc(text);
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var depth = 0;

        for (var i = 0; i < tokens.Count; i++)
        {
            var tk = tokens[i];
            if (tk.Kind is JsonTokenKind.LBrace or JsonTokenKind.LBracket)
            {
                depth++;
                continue;
            }

            if (tk.Kind is JsonTokenKind.RBrace or JsonTokenKind.RBracket)
            {
                depth = Math.Max(0, depth - 1);
                continue;
            }

            if (tk.Kind == JsonTokenKind.String
                && i + 2 < tokens.Count
                && tokens[i + 1].Kind == JsonTokenKind.Colon
                && (!rootObjectOnly || depth == 1)
                && string.Equals(tk.Text, propertyName, comparison))
            {
                var endIdx = FindValueEndTokenIndex(tokens, i + 2);
                if (endIdx >= i + 2)
                {
                    return new PreviewLineRange(tk.Line, tokens[endIdx].Line);
                }
            }
        }

        return null;
    }

    public static PreviewLineRange? FindJsonArrayElementBlock(string? text, string? arrayPropertyName, int elementIndex)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(arrayPropertyName) || elementIndex < 0)
        {
            return null;
        }

        var tokens = TokenizeJsonc(text);
        var depth = 0;

        for (var i = 0; i < tokens.Count; i++)
        {
            var tk = tokens[i];
            if (tk.Kind is JsonTokenKind.LBrace or JsonTokenKind.LBracket)
            {
                depth++;
                continue;
            }

            if (tk.Kind is JsonTokenKind.RBrace or JsonTokenKind.RBracket)
            {
                depth = Math.Max(0, depth - 1);
                continue;
            }

            if (depth == 1
                && tk.Kind == JsonTokenKind.String
                && string.Equals(tk.Text, arrayPropertyName, StringComparison.Ordinal)
                && i + 2 < tokens.Count
                && tokens[i + 1].Kind == JsonTokenKind.Colon
                && tokens[i + 2].Kind == JsonTokenKind.LBracket)
            {
                var span = FindArrayElementTokenSpan(tokens, i + 2, elementIndex);
                if (span is { } s)
                {
                    return new PreviewLineRange(tokens[s.StartIdx].Line, tokens[s.EndIdx].Line);
                }

                return null;
            }
        }

        return null;
    }

    public static PreviewLineRange? FindTopLevelArrayElementBlock(string? text, int elementIndex)
    {
        if (string.IsNullOrEmpty(text) || elementIndex < 0)
        {
            return null;
        }

        var tokens = TokenizeJsonc(text);
        if (tokens.Count == 0 || tokens[0].Kind != JsonTokenKind.LBracket)
        {
            return null;
        }

        var span = FindArrayElementTokenSpan(tokens, 0, elementIndex);
        return span is { } s
            ? new PreviewLineRange(tokens[s.StartIdx].Line, tokens[s.EndIdx].Line)
            : null;
    }

    public static PreviewLineRange? FindNestedArrayElementBlock(string? text, int itemIndex, string nestedPropertyName, int childIndex)
    {
        if (string.IsNullOrEmpty(text) || itemIndex < 0 || childIndex < 0 || string.IsNullOrWhiteSpace(nestedPropertyName))
        {
            return null;
        }

        var tokens = TokenizeJsonc(text);
        if (tokens.Count == 0 || tokens[0].Kind != JsonTokenKind.LBracket)
        {
            return null;
        }

        var itemSpan = FindArrayElementTokenSpan(tokens, 0, itemIndex);
        if (itemSpan is not { } parent || tokens[parent.StartIdx].Kind != JsonTokenKind.LBrace)
        {
            return null;
        }

        var relDepth = 0;
        for (var i = parent.StartIdx + 1; i < parent.EndIdx; i++)
        {
            var tk = tokens[i];
            if (tk.Kind is JsonTokenKind.LBrace or JsonTokenKind.LBracket)
            {
                relDepth++;
                continue;
            }

            if (tk.Kind is JsonTokenKind.RBrace or JsonTokenKind.RBracket)
            {
                relDepth = Math.Max(0, relDepth - 1);
                continue;
            }

            if (relDepth == 0
                && tk.Kind == JsonTokenKind.String
                && string.Equals(tk.Text, nestedPropertyName, StringComparison.Ordinal)
                && i + 2 < parent.EndIdx
                && tokens[i + 1].Kind == JsonTokenKind.Colon
                && tokens[i + 2].Kind == JsonTokenKind.LBracket)
            {
                var childSpan = FindArrayElementTokenSpan(tokens, i + 2, childIndex);
                return childSpan is { } c
                    ? new PreviewLineRange(tokens[c.StartIdx].Line, tokens[c.EndIdx].Line)
                    : null;
            }
        }

        return null;
    }

    private static (int StartIdx, int EndIdx)? FindArrayElementTokenSpan(List<JsonToken> tokens, int lBracketIdx, int targetIndex)
    {
        var endBracketIdx = FindValueEndTokenIndex(tokens, lBracketIdx);
        if (endBracketIdx <= lBracketIdx)
        {
            return null;
        }

        var cur = lBracketIdx + 1;
        var count = 0;

        while (cur < endBracketIdx)
        {
            if (tokens[cur].Kind == JsonTokenKind.Comma)
            {
                cur++;
                continue;
            }

            var elemEnd = FindValueEndTokenIndex(tokens, cur);
            if (elemEnd < cur)
            {
                break;
            }

            if (count == targetIndex)
            {
                return (cur, elemEnd);
            }

            count++;
            cur = elemEnd + 1;
        }

        return null;
    }

    private static int FindValueEndTokenIndex(List<JsonToken> tokens, int startIdx)
    {
        if (startIdx < 0 || startIdx >= tokens.Count)
        {
            return -1;
        }

        var first = tokens[startIdx].Kind;
        if (first is not (JsonTokenKind.LBrace or JsonTokenKind.LBracket))
        {
            return startIdx;
        }

        var depth = 0;
        for (var i = startIdx; i < tokens.Count; i++)
        {
            var k = tokens[i].Kind;
            if (k is JsonTokenKind.LBrace or JsonTokenKind.LBracket)
            {
                depth++;
            }
            else if (k is JsonTokenKind.RBrace or JsonTokenKind.RBracket)
            {
                depth--;
                if (depth == 0)
                {
                    return i;
                }
            }
        }

        return tokens.Count - 1;
    }

    private static List<JsonToken> TokenizeJsonc(string text)
    {
        var tokens = new List<JsonToken>();
        var len = text.Length;
        var i = 0;
        var line = 0;

        while (i < len)
        {
            var c = text[i];

            if (c == '\n')
            {
                line++;
                i++;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            // Single-line comment //
            if (c == '/' && i + 1 < len && text[i + 1] == '/')
            {
                i += 2;
                while (i < len && text[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            // Block comment /* ... */
            if (c == '/' && i + 1 < len && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < len && !(text[i] == '*' && text[i + 1] == '/'))
                {
                    if (text[i] == '\n')
                    {
                        line++;
                    }

                    i++;
                }

                if (i + 1 < len)
                {
                    i += 2;
                }
                else
                {
                    break;
                }

                continue;
            }

            switch (c)
            {
                case '{':
                    tokens.Add(new JsonToken(JsonTokenKind.LBrace, "{", line));
                    i++;
                    continue;
                case '}':
                    tokens.Add(new JsonToken(JsonTokenKind.RBrace, "}", line));
                    i++;
                    continue;
                case '[':
                    tokens.Add(new JsonToken(JsonTokenKind.LBracket, "[", line));
                    i++;
                    continue;
                case ']':
                    tokens.Add(new JsonToken(JsonTokenKind.RBracket, "]", line));
                    i++;
                    continue;
                case ':':
                    tokens.Add(new JsonToken(JsonTokenKind.Colon, ":", line));
                    i++;
                    continue;
                case ',':
                    tokens.Add(new JsonToken(JsonTokenKind.Comma, ",", line));
                    i++;
                    continue;
                case '"':
                {
                    var startLine = line;
                    i++;
                    var sb = new StringBuilder();
                    while (i < len)
                    {
                        var sc = text[i];
                        if (sc == '\\' && i + 1 < len)
                        {
                            var next = text[i + 1];
                            sb.Append(next switch
                            {
                                '"' => '"',
                                '\\' => '\\',
                                '/' => '/',
                                'n' => '\n',
                                'r' => '\r',
                                't' => '\t',
                                _ => next,
                            });
                            i += 2;
                            continue;
                        }

                        if (sc == '"')
                        {
                            i++;
                            break;
                        }

                        if (sc == '\n')
                        {
                            line++;
                        }

                        sb.Append(sc);
                        i++;
                    }

                    tokens.Add(new JsonToken(JsonTokenKind.String, sb.ToString(), startLine));
                    continue;
                }
                default:
                {
                    var start = i;
                    var startLine = line;
                    while (i < len && !char.IsWhiteSpace(text[i]) && text[i] is not ('{' or '}' or '[' or ']' or ':' or ',' or '"'))
                    {
                        i++;
                    }

                    tokens.Add(new JsonToken(JsonTokenKind.Other, text[start..i], startLine));
                    continue;
                }
            }
        }

        return tokens;
    }
}

public sealed class PreviewHighlightOverlay : FrameworkElement
{
    public static readonly DependencyProperty TargetProperty = DependencyProperty.Register(
        nameof(Target),
        typeof(TextBox),
        typeof(PreviewHighlightOverlay),
        new PropertyMetadata(null, OnTargetChanged));

    private ScrollViewer? attachedScrollViewer;
    private PreviewLineRange? highlightedRange;
    private bool pendingScroll;
    private bool pendingEnsureVisible;
    private double? pendingRestoreOffset;
    private bool syncScheduled;

    public PreviewHighlightOverlay()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                EnsureScrollViewerAttached();
                ScheduleSync();
            }
        };
    }

    public TextBox? Target
    {
        get => (TextBox?)GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    internal PreviewLineRange? CurrentRange => highlightedRange;

    public double GetVerticalOffset()
    {
        EnsureScrollViewerAttached();
        return attachedScrollViewer?.VerticalOffset ?? 0;
    }

    internal void SetHighlight(
        PreviewLineRange? range,
        bool scrollIntoView = true,
        double? restoreOffset = null,
        bool ensureVisible = false)
    {
        highlightedRange = range is { StartLine: >= 0 } r && r.EndLine >= r.StartLine ? r : null;

        if (restoreOffset.HasValue)
        {
            pendingRestoreOffset = restoreOffset;
        }

        if (scrollIntoView)
        {
            pendingScroll = true;
            pendingRestoreOffset = null;
        }
        else if (ensureVisible)
        {
            pendingEnsureVisible = true;
        }

        ApplyScrollAndPaintImmediate();
        ScheduleSync();
    }

    public void RefreshVisual()
    {
        EnsureScrollViewerAttached();
        InvalidateVisual();
    }

    private static void OnTargetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var overlay = (PreviewHighlightOverlay)d;
        if (e.OldValue is TextBox oldTb)
        {
            overlay.DetachTarget(oldTb);
        }

        if (e.NewValue is TextBox newTb)
        {
            overlay.AttachTarget(newTb);
        }
    }

    private void AttachTarget(TextBox tb)
    {
        tb.Loaded += Target_Loaded;
        tb.SizeChanged += Target_SizeOrTextChanged;
        tb.TextChanged += Target_SizeOrTextChanged;
        EnsureScrollViewerAttached();
    }

    private void DetachTarget(TextBox tb)
    {
        tb.Loaded -= Target_Loaded;
        tb.SizeChanged -= Target_SizeOrTextChanged;
        tb.TextChanged -= Target_SizeOrTextChanged;

        if (attachedScrollViewer is not null)
        {
            attachedScrollViewer.ScrollChanged -= ScrollViewer_ScrollChanged;
            attachedScrollViewer = null;
        }
    }

    private void Target_Loaded(object sender, RoutedEventArgs e)
    {
        EnsureScrollViewerAttached();
        ScheduleSync();
    }

    private void Target_SizeOrTextChanged(object sender, EventArgs e)
    {
        EnsureScrollViewerAttached();
        if (pendingScroll || pendingEnsureVisible || pendingRestoreOffset.HasValue)
        {
            ScheduleSync();
        }
        else
        {
            InvalidateVisual();
        }
    }

    private void ScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        InvalidateVisual();
    }

    private void EnsureScrollViewerAttached()
    {
        var tb = Target;
        if (tb is null)
        {
            return;
        }

        if (attachedScrollViewer is not null)
        {
            return;
        }

        tb.ApplyTemplate();
        var sv = tb.Template?.FindName("PART_ContentHost", tb) as ScrollViewer ?? FindDescendant<ScrollViewer>(tb);
        if (sv is not null)
        {
            attachedScrollViewer = sv;
            attachedScrollViewer.ScrollChanged += ScrollViewer_ScrollChanged;
        }
    }

    private void ScheduleSync()
    {
        if (syncScheduled || Target is null)
        {
            return;
        }

        syncScheduled = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            syncScheduled = false;
            ApplyScrollAndPaintImmediate();
        });
    }

    private void ApplyScrollAndPaintImmediate()
    {
        var tb = Target;
        if (tb is null || !IsVisible)
        {
            InvalidateVisual();
            return;
        }

        EnsureScrollViewerAttached();
        var sv = attachedScrollViewer;
        if (sv is null)
        {
            InvalidateVisual();
            return;
        }

        tb.UpdateLayout();

        if (pendingRestoreOffset.HasValue)
        {
            var restore = Math.Clamp(pendingRestoreOffset.Value, 0, Math.Max(0, sv.ScrollableHeight));
            pendingRestoreOffset = null;
            sv.ScrollToVerticalOffset(restore);
            tb.UpdateLayout();
        }

        if (highlightedRange is { } range && (pendingScroll || pendingEnsureVisible))
        {
            var viewportH = sv.ViewportHeight > 0 ? sv.ViewportHeight : sv.ActualHeight;
            if (viewportH > 0 && TryGetLineSpanDocBounds(tb, sv, range, out var docTop, out var docBottom))
            {
                var wantCenter = pendingScroll;
                pendingScroll = false;
                pendingEnsureVisible = false;

                var maxScroll = Math.Max(0, sv.ScrollableHeight);
                if (maxScroll > 0)
                {
                    var blockH = Math.Max(0, docBottom - docTop);
                    var currentTop = sv.VerticalOffset;
                    var currentBottom = currentTop + viewportH;

                    var isOutOfView = docTop < currentTop + 8 || docBottom > currentBottom - 8;
                    if (wantCenter || isOutOfView)
                    {
                        var topMargin = blockH < viewportH * 0.65
                            ? Math.Max(18, (viewportH - blockH) * 0.28)
                            : 16;

                        var targetOffset = Math.Clamp(docTop - topMargin, 0, maxScroll);
                        if (Math.Abs(targetOffset - currentTop) > 0.5)
                        {
                            sv.ScrollToVerticalOffset(targetOffset);
                            tb.UpdateLayout();
                        }
                    }
                }
            }
        }

        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);

        var tb = Target;
        if (tb is null || highlightedRange is not { } range || string.IsNullOrEmpty(tb.Text))
        {
            return;
        }

        EnsureScrollViewerAttached();
        var sv = attachedScrollViewer;
        if (sv is null || !tb.IsVisible)
        {
            return;
        }

        var text = tb.Text;
        var startChar = GetLineStartCharIndex(text, range.StartLine);
        var endChar = GetLineStartCharIndex(text, range.EndLine);
        if (startChar < 0 || endChar < 0)
        {
            return;
        }

        Rect rStart;
        Rect rEnd;
        try
        {
            rStart = tb.GetRectFromCharacterIndex(startChar);
            rEnd = tb.GetRectFromCharacterIndex(endChar);
        }
        catch
        {
            return;
        }

        if (rStart.IsEmpty || rEnd.IsEmpty)
        {
            return;
        }

        Point hostOrigin;
        Point topInOverlay;
        Point bottomInOverlay;
        try
        {
            hostOrigin = sv.TransformToVisual(this).Transform(new Point(0, 0));
            var tbToOverlay = tb.TransformToVisual(this);
            topInOverlay = tbToOverlay.Transform(new Point(0, rStart.Top));
            bottomInOverlay = tbToOverlay.Transform(new Point(0, rEnd.Bottom));
        }
        catch
        {
            return;
        }

        var vpW = sv.ViewportWidth > 0 ? sv.ViewportWidth : sv.ActualWidth;
        var vpH = sv.ViewportHeight > 0 ? sv.ViewportHeight : sv.ActualHeight;
        if (vpW <= 4 || vpH <= 4)
        {
            return;
        }

        var viewportRect = new Rect(hostOrigin.X, hostOrigin.Y, vpW, vpH);
        var topY = Math.Min(topInOverlay.Y, bottomInOverlay.Y) - 1;
        var bottomY = Math.Max(topInOverlay.Y, bottomInOverlay.Y) + 1;
        var height = Math.Max(6, bottomY - topY);

        var highlightRect = new Rect(viewportRect.Left + 2, topY, Math.Max(0, viewportRect.Width - 4), height);
        if (!highlightRect.IntersectsWith(viewportRect))
        {
            return;
        }

        var accent = ResolveAccentColor();
        var fillBrush = new SolidColorBrush(Color.FromArgb(44, accent.R, accent.G, accent.B));
        fillBrush.Freeze();

        var borderBrush = new SolidColorBrush(Color.FromArgb(115, accent.R, accent.G, accent.B));
        borderBrush.Freeze();
        var borderPen = new Pen(borderBrush, 1.0);
        borderPen.Freeze();

        var stripeBrush = new SolidColorBrush(Color.FromArgb(235, accent.R, accent.G, accent.B));
        stripeBrush.Freeze();

        dc.PushClip(new RectangleGeometry(viewportRect));
        dc.DrawRoundedRectangle(fillBrush, borderPen, highlightRect, 4, 4);
        dc.DrawRoundedRectangle(stripeBrush, null, new Rect(highlightRect.Left, highlightRect.Top, 3.5, highlightRect.Height), 1.5, 1.5);
        dc.Pop();
    }

    private static bool TryGetLineSpanDocBounds(TextBox tb, ScrollViewer sv, PreviewLineRange range, out double docTop, out double docBottom)
    {
        docTop = 0;
        docBottom = 0;

        var text = tb.Text;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var startChar = GetLineStartCharIndex(text, range.StartLine);
        var endChar = GetLineStartCharIndex(text, range.EndLine);
        if (startChar < 0 || endChar < 0)
        {
            return false;
        }

        try
        {
            var rStart = tb.GetRectFromCharacterIndex(startChar);
            var rEnd = tb.GetRectFromCharacterIndex(endChar);
            if (rStart.IsEmpty || rEnd.IsEmpty)
            {
                return false;
            }

            var hostTop = sv.TransformToVisual(tb).Transform(new Point(0, 0)).Y;
            docTop = rStart.Top - hostTop + sv.VerticalOffset;
            docBottom = rEnd.Bottom - hostTop + sv.VerticalOffset;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static int GetLineStartCharIndex(string text, int lineIndex)
    {
        if (lineIndex < 0)
        {
            return -1;
        }

        if (lineIndex == 0)
        {
            return 0;
        }

        var currentLine = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                currentLine++;
                if (currentLine == lineIndex)
                {
                    return Math.Min(i + 1, text.Length);
                }
            }
        }

        return -1;
    }

    private static Color ResolveAccentColor()
    {
        if (Application.Current?.TryFindResource("AccentPrimary") is SolidColorBrush brush)
        {
            return brush.Color;
        }

        return Color.FromRgb(0x3B, 0x82, 0xF6);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                return match;
            }

            var nested = FindDescendant<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }
}
