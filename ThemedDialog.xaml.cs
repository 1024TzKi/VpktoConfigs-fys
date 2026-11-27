using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace VpkToConfigs;

public partial class ThemedDialog : Window
{
    private MessageBoxResult result = MessageBoxResult.None;
    private MessageBoxResult cancelResult = MessageBoxResult.Cancel;
    private Button? initialFocusButton;

    // Crisp 24x24 vector icon paths
    private const string IconInfoPath = "M 12,16 L 12,11 M 12,8 L 12,8.01 M 12,2 A 10,10 0 1 1 11.99,2 Z";
    private const string IconSuccessPath = "M 7,12.5 L 10.5,16 L 17,9 M 12,2 A 10,10 0 1 1 11.99,2 Z";
    private const string IconWarningPath = "M 12,9 L 12,13.5 M 12,17 L 12,17.01 M 10.3,3.8 L 2.2,18 A 2,2 0 0 0 3.9,21 L 20.1,21 A 2,2 0 0 0 21.8,18 L 13.7,3.8 A 2,2 0 0 0 10.3,3.8 Z";
    private const string IconErrorPath = "M 15,9 L 9,15 M 9,9 L 15,15 M 12,2 A 10,10 0 1 1 11.99,2 Z";
    private const string IconQuestionPath = "M 9.1,9 A 3,3 0 0 1 14.9,10 C 14.9,12 12,12.6 12,14.5 M 12,17.8 L 12,17.81 M 12,2 A 10,10 0 1 1 11.99,2 Z";

    private ThemedDialog(
        string message,
        string title,
        MessageBoxButton button,
        MessageBoxImage icon,
        MessageBoxResult defaultResult)
    {
        InitializeComponent();

        Title = string.IsNullOrWhiteSpace(title) ? "提示" : title;
        TitleText.Text = Title;
        MessageBoxText.Text = message ?? string.Empty;

        // Widen slightly for detailed multi-line content (file lists, stack traces, paths)
        if ((message?.Length ?? 0) > 220 || (message?.Split('\n').Length ?? 0) >= 7)
        {
            Width = 520;
        }

        var isDestructive = IsDestructiveDialog(title, message, button, icon, defaultResult);
        ApplyVisualStyle(title, icon, isDestructive);
        BuildButtons(button, defaultResult, isDestructive);

        Loaded += (_, _) => initialFocusButton?.Focus();
    }

    public static MessageBoxResult Show(
        Window? owner,
        string message,
        string title = "提示",
        MessageBoxButton button = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.Information,
        MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        if (Application.Current is null)
        {
            return MessageBox.Show(message, title, button, icon, defaultResult);
        }

        if (!Application.Current.Dispatcher.CheckAccess())
        {
            return Application.Current.Dispatcher.Invoke(() => Show(owner, message, title, button, icon, defaultResult));
        }

        var dlg = new ThemedDialog(message, title, button, icon, defaultResult);
        if (owner is not null && owner.IsLoaded && owner.IsVisible)
        {
            dlg.Owner = owner;
            dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        dlg.ShowDialog();
        return dlg.result;
    }

    private static bool IsDestructiveDialog(
        string? title,
        string? message,
        MessageBoxButton button,
        MessageBoxImage icon,
        MessageBoxResult defaultResult)
    {
        if (button is not (MessageBoxButton.YesNo or MessageBoxButton.OKCancel))
        {
            return false;
        }

        if (defaultResult == MessageBoxResult.No || icon == MessageBoxImage.Warning || icon == MessageBoxImage.Error)
        {
            return true;
        }

        var combined = $"{title} {message}";
        return combined.Contains("丢弃", StringComparison.Ordinal)
               || combined.Contains("删除", StringComparison.Ordinal)
               || combined.Contains("清空", StringComparison.Ordinal);
    }

    private void ApplyVisualStyle(string? title, MessageBoxImage icon, bool isDestructive)
    {
        string accentKey;
        string pathData;

        var isSuccess = icon == MessageBoxImage.Information
                        && title is not null
                        && (title.Contains("完成", StringComparison.Ordinal)
                            || title.Contains("成功", StringComparison.Ordinal)
                            || title.Contains("就绪", StringComparison.Ordinal));

        if (isSuccess)
        {
            accentKey = "AccentSuccess";
            pathData = IconSuccessPath;
        }
        else if (icon == MessageBoxImage.Error)
        {
            accentKey = "AccentDanger";
            pathData = IconErrorPath;
        }
        else if (icon == MessageBoxImage.Warning)
        {
            accentKey = isDestructive ? "AccentDanger" : "AccentWarning";
            pathData = IconWarningPath;
        }
        else if (icon == MessageBoxImage.Question)
        {
            accentKey = isDestructive ? "AccentWarning" : "AccentPrimary";
            pathData = IconQuestionPath;
        }
        else
        {
            accentKey = "AccentPrimary";
            pathData = IconInfoPath;
        }

        TopAccentStrip.SetResourceReference(Border.BackgroundProperty, accentKey);
        IconBadge.SetResourceReference(Border.BackgroundProperty, accentKey);
        if (accentKey == "AccentPrimary")
        {
            IconPath.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextOnAccent");
        }
        else
        {
            IconPath.Stroke = Brushes.White;
        }

        IconPath.Data = Geometry.Parse(pathData);
    }

    private void BuildButtons(MessageBoxButton button, MessageBoxResult defaultResult, bool isDestructive)
    {
        ButtonsPanel.Children.Clear();

        switch (button)
        {
            case MessageBoxButton.YesNo:
            {
                cancelResult = MessageBoxResult.No;
                var safeDefaultNo = defaultResult == MessageBoxResult.No || isDestructive;
                var noBtn = CreateButton("否", MessageBoxResult.No, styleKey: null, isDefault: safeDefaultNo, isCancel: true);
                var yesBtn = CreateButton(
                    isDestructive ? "确认执行" : "是",
                    MessageBoxResult.Yes,
                    styleKey: isDestructive ? "DangerButton" : "PrimaryButton",
                    isDefault: !safeDefaultNo,
                    isCancel: false);
                noBtn.Margin = new Thickness(0, 0, 8, 0);
                ButtonsPanel.Children.Add(noBtn);
                ButtonsPanel.Children.Add(yesBtn);
                initialFocusButton = safeDefaultNo ? noBtn : yesBtn;
                break;
            }
            case MessageBoxButton.OKCancel:
            {
                cancelResult = MessageBoxResult.Cancel;
                var safeDefaultCancel = defaultResult == MessageBoxResult.Cancel || isDestructive;
                var cancelBtn = CreateButton("取消", MessageBoxResult.Cancel, styleKey: null, isDefault: safeDefaultCancel, isCancel: true);
                var okBtn = CreateButton(
                    "确定",
                    MessageBoxResult.OK,
                    styleKey: isDestructive ? "DangerButton" : "PrimaryButton",
                    isDefault: !safeDefaultCancel,
                    isCancel: false);
                cancelBtn.Margin = new Thickness(0, 0, 8, 0);
                ButtonsPanel.Children.Add(cancelBtn);
                ButtonsPanel.Children.Add(okBtn);
                initialFocusButton = safeDefaultCancel ? cancelBtn : okBtn;
                break;
            }
            case MessageBoxButton.YesNoCancel:
            {
                cancelResult = MessageBoxResult.Cancel;
                var cancelBtn = CreateButton("取消", MessageBoxResult.Cancel, styleKey: null, isDefault: false, isCancel: true);
                var noBtn = CreateButton("否", MessageBoxResult.No, styleKey: null, isDefault: defaultResult == MessageBoxResult.No, isCancel: false);
                var yesBtn = CreateButton("是", MessageBoxResult.Yes, styleKey: "PrimaryButton", isDefault: defaultResult != MessageBoxResult.No, isCancel: false);
                cancelBtn.Margin = new Thickness(0, 0, 8, 0);
                noBtn.Margin = new Thickness(0, 0, 8, 0);
                ButtonsPanel.Children.Add(cancelBtn);
                ButtonsPanel.Children.Add(noBtn);
                ButtonsPanel.Children.Add(yesBtn);
                initialFocusButton = defaultResult == MessageBoxResult.No ? noBtn : yesBtn;
                break;
            }
            default:
            {
                cancelResult = MessageBoxResult.OK;
                var okBtn = CreateButton("确定", MessageBoxResult.OK, styleKey: "PrimaryButton", isDefault: true, isCancel: true);
                ButtonsPanel.Children.Add(okBtn);
                initialFocusButton = okBtn;
                break;
            }
        }
    }

    private Button CreateButton(string text, MessageBoxResult buttonResult, string? styleKey, bool isDefault, bool isCancel)
    {
        var btn = new Button
        {
            Content = text,
            MinWidth = 84,
            Padding = new Thickness(18, 7, 18, 7),
            IsDefault = isDefault,
            IsCancel = isCancel,
        };

        if (!string.IsNullOrWhiteSpace(styleKey))
        {
            btn.SetResourceReference(StyleProperty, styleKey);
        }

        btn.Click += (_, _) =>
        {
            result = buttonResult;
            DialogResult = buttonResult is MessageBoxResult.OK or MessageBoxResult.Yes;
            Close();
        };

        return btn;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        result = cancelResult;
        DialogResult = false;
        Close();
    }

    private void CopyMessage_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(MessageBoxText.Text);
            CopyMsgBtn.Content = "✓ 已复制";
        }
        catch
        {
            // ignore clipboard lock
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            result = cancelResult;
            DialogResult = false;
            Close();
            e.Handled = true;
        }
    }
}
