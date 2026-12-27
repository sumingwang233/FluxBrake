using System.Windows;
using System.Windows.Threading;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace FluxBrake.Services;

public sealed class TrayIconService : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly Action _onShowWindow;
    private readonly Action _onTogglePause;
    private readonly Action _onExit;
    private readonly WinForms.NotifyIcon _notifyIcon;
    private readonly WinForms.ContextMenuStrip _menu;
    private readonly WinForms.ToolStripMenuItem _showItem;
    private readonly WinForms.ToolStripMenuItem _pauseItem;
    private readonly WinForms.ToolStripMenuItem _exitItem;
    private readonly Drawing.Icon? _ownedIcon;
    private bool _isEncoding;
    private bool _isPaused;
    private bool _disposed;

    public TrayIconService(
        Dispatcher dispatcher,
        Action onShowWindow,
        Action onTogglePause,
        Action onExit)
    {
        _dispatcher = dispatcher;
        _onShowWindow = onShowWindow;
        _onTogglePause = onTogglePause;
        _onExit = onExit;

        _ownedIcon = LoadTrayIcon();

        _menu = new WinForms.ContextMenuStrip();
        _showItem = new WinForms.ToolStripMenuItem();
        _showItem.Click += (_, _) => _dispatcher.BeginInvoke(_onShowWindow);

        _pauseItem = new WinForms.ToolStripMenuItem { Visible = false, Enabled = false };
        _pauseItem.Click += (_, _) => _dispatcher.BeginInvoke(_onTogglePause);

        _exitItem = new WinForms.ToolStripMenuItem();
        _exitItem.Click += (_, _) => _dispatcher.BeginInvoke(_onExit);

        _menu.Items.Add(_showItem);
        _menu.Items.Add(_pauseItem);
        _menu.Items.Add(new WinForms.ToolStripSeparator());
        _menu.Items.Add(_exitItem);

        _notifyIcon = new WinForms.NotifyIcon
        {
            Icon = _ownedIcon ?? Drawing.SystemIcons.Application,
            ContextMenuStrip = _menu,
            Text = TruncateTrayText(LocalizationManager.T("LocTrayTitle")),
            Visible = true
        };

        _notifyIcon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
                _dispatcher.BeginInvoke(_onShowWindow);
        };
        _notifyIcon.DoubleClick += (_, _) => _dispatcher.BeginInvoke(_onShowWindow);

        RefreshLocale();
    }

    public void RefreshLocale()
    {
        if (_disposed) return;
        _showItem.Text = LocalizationManager.T("LocTrayShow");
        _exitItem.Text = LocalizationManager.T("LocTrayExit");
        UpdatePauseMenuText();
    }

    public void UpdateState(bool isEncoding, bool isPaused, string? statusText)
    {
        if (_disposed) return;
        _isEncoding = isEncoding;
        _isPaused = isPaused;
        _pauseItem.Visible = isEncoding;
        _pauseItem.Enabled = isEncoding;
        UpdatePauseMenuText();

        var baseTitle = LocalizationManager.T("LocTrayTitle");
        var text = string.IsNullOrWhiteSpace(statusText) ? baseTitle : $"{baseTitle} - {statusText}";
        _notifyIcon.Text = TruncateTrayText(text);
    }

    public void ShowBackgroundHint(string title, string message)
    {
        if (_disposed) return;
        try
        {
            _notifyIcon.ShowBalloonTip(3000, title, message, WinForms.ToolTipIcon.Info);
        }
        catch { }
    }

    public void ShowCompletionNotification(string title, string message)
    {
        if (_disposed) return;
        try
        {
            _notifyIcon.ShowBalloonTip(5000, title, message, WinForms.ToolTipIcon.Info);
        }
        catch { }
    }

    public void ShowWarningNotification(string title, string message)
    {
        if (_disposed) return;
        try
        {
            _notifyIcon.ShowBalloonTip(6000, title, message, WinForms.ToolTipIcon.Warning);
        }
        catch { }
    }

    private void UpdatePauseMenuText()
    {
        _pauseItem.Text = LocalizationManager.T(_isPaused ? "LocBtnResumeNow" : "LocBtnPauseNow");
    }

    private static string TruncateTrayText(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "FluxBrake";
        return value.Length <= 60 ? value : value[..57] + "...";
    }

    private static Drawing.Icon? LoadTrayIcon()
    {
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/fluxbrake.ico", UriKind.Absolute);
            var streamInfo = Application.GetResourceStream(uri);
            if (streamInfo?.Stream is not null)
            {
                using var stream = streamInfo.Stream;
                return new Drawing.Icon(stream);
            }
        }
        catch { }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        catch { }
        try { _menu.Dispose(); } catch { }
        try { _ownedIcon?.Dispose(); } catch { }
    }
}
