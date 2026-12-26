using System.Windows;
using System.Windows.Threading;
using FluxBrake.Services;

namespace FluxBrake;

public partial class PostQueueActionDialog : Window
{
    private readonly string _summary;
    private readonly string _actionName;
    private readonly DispatcherTimer _timer;
    private int _secondsLeft;

    public bool Confirmed { get; private set; }

    public PostQueueActionDialog(bool isDark, string summary, string actionName, int countdownSeconds = 30)
    {
        InitializeComponent();
        _summary = summary;
        _actionName = actionName;
        _secondsLeft = Math.Max(1, countdownSeconds);
        PbCountdown.Maximum = _secondsLeft;

        SourceInitialized += (_, _) => ThemeManager.ApplyTitleBarMode(this, isDark);
        Closed += (_, _) => _timer?.Stop();

        UpdateCountdownUi();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += Timer_Tick;
        Loaded += (_, _) => _timer.Start();
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        _secondsLeft--;
        if (_secondsLeft <= 0)
        {
            _timer.Stop();
            Confirmed = true;
            DialogResult = true;
            Close();
            return;
        }
        UpdateCountdownUi();
    }

    private void UpdateCountdownUi()
    {
        PbCountdown.Value = _secondsLeft;
        TxtCountdownBody.Text = LocalizationManager.T("LocDlgWhenDoneBody", _summary, _secondsLeft, _actionName);
    }

    private void BtnRunNow_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        Confirmed = true;
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        _timer.Stop();
        Confirmed = false;
        DialogResult = false;
        Close();
    }
}
