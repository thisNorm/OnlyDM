using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Threading;

namespace OnlyDM;

public partial class MainWindow
{
    private readonly AppLock _appLock = new(Path.Combine(Path.GetDirectoryName(SettingsStore.SettingsPath)!, "app-lock.pin"));
    private bool _appLocked;

    private void LockOrUnlockFromTray()
    {
        if (_appLocked) OpenFromTray();
        else LockApp();
    }

    private void LockApp()
    {
        if (!_appLock.IsConfigured || _appLocked || _allowClose || _restarting || _installingUpdate) return;
        var showLockScreen = (IsVisible && WindowState != WindowState.Minimized)
            || _chatWindows.Values.Any(chat => chat.IsVisible && chat.WindowState != WindowState.Minimized);
        _appLocked = true;
        _pendingCallMode = null;
        ApplyAppLockState();

        foreach (var chat in _chatWindows.Values) chat.SetAppLocked(true);
        foreach (var dialog in OwnedWindows.OfType<Window>().ToArray()) dialog.Close();
        if (showLockScreen) OpenFromTray();
    }

    private void ApplyAppLockState()
    {
        LockPinInput.MaxLength = _appLock.PinLength;
        ApplyAppLockLanguage();
        ContentFrame.Visibility = _appLocked ? Visibility.Hidden : Visibility.Visible;
        LockPane.Visibility = _appLocked ? Visibility.Visible : Visibility.Collapsed;
        _trayIconService.SetAppLockState(_appLock.IsConfigured, _appLocked);
        UpdateWindowTitle();
    }

    private void UpdateWindowTitle() =>
        Title = !_appLocked && _unreadCount > 0 ? $"OnlyDM ({_unreadCount})" : "OnlyDM";

    private void ApplyAppLockLanguage()
    {
        LockHeading.Text = Text("OnlyDM이 잠겼어요", "OnlyDM is locked");
        var length = _appLock.PinLength;
        LockPinLabel.Text = Text($"OnlyDM PIN {length}자리를 입력해 주세요.", $"Enter your {length}-digit OnlyDM PIN.");
        UnlockButton.Content = Text("잠금 해제", "Unlock");
    }

    private bool HandleAppLockShortcut(System.Windows.Input.KeyEventArgs args)
    {
        if (!_appLock.IsConfigured || _appLocked || args.Key != Key.L || Keyboard.Modifiers != ModifierKeys.Control)
            return false;
        args.Handled = true;
        if (!args.IsRepeat) Dispatcher.BeginInvoke(new Action(LockApp));
        return true;
    }

    private void FocusLockPin()
    {
        if (!_appLocked) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (_appLocked && IsVisible && WindowState != WindowState.Minimized) LockPinInput.Focus();
        }));
    }

    private void LockPane_FocusChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is false) LockPinInput.Clear();
    }

    private void UnlockButton_Click(object sender, RoutedEventArgs args)
    {
        if (!_appLocked) return;
        var result = _appLock.Check(LockPinInput.Password);
        LockPinInput.Clear();

        if (result != AppPinCheck.Match)
        {
            LockStatus.Text = AppPinWindow.StatusText(_settings.Language, result);
            LockStatus.Visibility = Visibility.Visible;
            UIElementAutomationPeer.FromElement(LockStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            LockPinInput.Focus();
            return;
        }

        LockStatus.Visibility = Visibility.Collapsed;
        _appLocked = false;
        foreach (var chat in _chatWindows.Values) chat.SetAppLocked(false);
        ApplyAppLockState();
        Keyboard.Focus(SearchBox.IsEnabled ? SearchBox : ChatButton);
    }
}
