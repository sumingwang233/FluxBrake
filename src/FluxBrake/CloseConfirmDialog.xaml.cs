using System.Windows;
using FluxBrake.Services;

namespace FluxBrake;

public enum CloseDialogChoice
{
    Cancel,
    MinimizeToTray,
    Exit
}

public partial class CloseConfirmDialog : Window
{
    public CloseDialogChoice Choice { get; private set; } = CloseDialogChoice.Cancel;
    public bool RememberChoice => ChkRememberChoice.IsChecked == true;

    public CloseConfirmDialog(bool isDark)
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ThemeManager.ApplyTitleBarMode(this, isDark);
    }

    private void BtnTray_Click(object sender, RoutedEventArgs e)
    {
        Choice = CloseDialogChoice.MinimizeToTray;
        DialogResult = true;
    }

    private void BtnExit_Click(object sender, RoutedEventArgs e)
    {
        Choice = CloseDialogChoice.Exit;
        DialogResult = true;
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        Choice = CloseDialogChoice.Cancel;
        DialogResult = false;
    }
}
