using System;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;
using PasswordBox = System.Windows.Controls.PasswordBox;
using RadioButton = System.Windows.Controls.RadioButton;

namespace OnlyDM;

internal sealed class AppPinWindow : Window
{
    internal AppPinWindow(Window owner, AppLock appLock, AppLanguage language, AppThemePalette palette)
    {
        var disabling = appLock.IsConfigured;
        string Text(string ko, string en) => AppLanguageChoice.Text(language, ko, en);
        var text = AppTheme.Brush(palette.Text);
        var muted = AppTheme.Brush(palette.MutedText);

        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 340;
        SizeToContent = SizeToContent.Height;
        Background = AppTheme.Brush(palette.Surface);
        Title = disabling ? Text("잠금 모드 끄기", "Turn off app lock") : Text("잠금 PIN 설정", "Set lock PIN");

        var fields = new StackPanel { Margin = new Thickness(20) };
        Content = fields;
        var pinLength = appLock.PinLength;
        var choices = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        if (!disabling)
        {
            fields.Children.Add(new TextBlock { Text = Text("PIN 자릿수", "PIN length"), Foreground = text, Margin = new Thickness(0, 0, 0, 6) });
            fields.Children.Add(choices);
        }

        var password = AddField(disabling ? Text("현재 PIN", "Current PIN") : Text("새 PIN", "New PIN"));
        var confirmation = disabling ? null : AddField(Text("새 PIN 확인", "Confirm new PIN"));
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = muted };
        if (!disabling)
        {
            foreach (var length in new[] { 4, 6 })
            {
                var choice = new RadioButton { Content = Text($"{length}자리", $"{length} digits"), GroupName = "AppPinLength",
                    IsChecked = pinLength == length, Foreground = text, Margin = new Thickness(0, 0, 16, 0) };
                choice.Checked += (_, _) =>
                {
                    pinLength = length;
                    password.MaxLength = confirmation!.MaxLength = length;
                    password.Clear();
                    confirmation.Clear();
                    status.Text = string.Empty;
                };
                choices.Children.Add(choice);
            }
        }
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        fields.Children.Add(status);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0) };
        var cancel = new Button { Content = Text("취소", "Cancel"), IsCancel = true,
            Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0),
            Foreground = text, Background = AppTheme.Brush(palette.SurfaceAlt), BorderBrush = AppTheme.Brush(palette.Border) };
        var accept = new Button { Content = disabling ? Text("끄기", "Turn off") : Text("설정", "Set PIN"),
            IsDefault = true, Padding = new Thickness(14, 5, 14, 5), BorderThickness = new Thickness(0),
            Foreground = AppTheme.Brush(palette.AccentText), Background = AppTheme.Brush(palette.Accent) };
        actions.Children.Add(cancel);
        actions.Children.Add(accept);
        fields.Children.Add(actions);

        Loaded += (_, _) => password.Focus();
        Closed += (_, _) => { password.Clear(); confirmation?.Clear(); };
        accept.Click += (_, _) =>
        {
            var pin = password.Password;
            if (!AppLock.IsValidPin(pin, pinLength))
            {
                ShowStatus(Text($"숫자 {pinLength}자리 PIN을 입력해 주세요.", $"Enter a {pinLength}-digit PIN."), password);
                return;
            }
            try
            {
                if (disabling)
                {
                    var result = appLock.Disable(pin);
                    if (result != AppPinCheck.Match)
                    {
                        password.Clear();
                        ShowStatus(StatusText(language, result), password);
                        return;
                    }
                }
                else
                {
                    if (pin != confirmation!.Password)
                    {
                        confirmation.Clear();
                        ShowStatus(Text("두 PIN이 일치하지 않습니다.", "The PINs don’t match."), confirmation);
                        return;
                    }
                    appLock.Configure(pin, pinLength);
                }
                DialogResult = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                ShowStatus(Text("잠금 설정을 저장하지 못했습니다.", "Could not save the lock setting."), password);
            }
        };

        PasswordBox AddField(string labelText)
        {
            var label = new TextBlock { Text = labelText, Foreground = text, Margin = new Thickness(0, 0, 0, 5) };
            fields.Children.Add(label);
            var input = new PasswordBox { MaxLength = pinLength, MinHeight = 34,
                Padding = new Thickness(8, 4, 8, 4), FontSize = 15, Foreground = text,
                Background = AppTheme.Brush(palette.SurfaceAlt), BorderBrush = AppTheme.Brush(palette.Border),
                Margin = new Thickness(0, 0, 0, 10) };
            InputMethod.SetIsInputMethodEnabled(input, false);
            AutomationProperties.SetLabeledBy(input, label);
            fields.Children.Add(input);
            return input;
        }

        void ShowStatus(string value, PasswordBox input)
        {
            status.Text = value;
            UIElementAutomationPeer.FromElement(status)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            input.Focus();
        }
    }

    internal static string StatusText(AppLanguage language, AppPinCheck check) => check switch
    {
        AppPinCheck.Wait => AppLanguageChoice.Text(language, "PIN 입력을 여러 번 실패했습니다. 30초 후 다시 시도해 주세요.",
            "Too many attempts. Try again in 30 seconds."),
        AppPinCheck.Unavailable => AppLanguageChoice.Text(language, "저장된 PIN을 읽을 수 없습니다.", "Could not read the saved PIN."),
        _ => AppLanguageChoice.Text(language, "PIN이 일치하지 않습니다.", "Incorrect PIN."),
    };
}
