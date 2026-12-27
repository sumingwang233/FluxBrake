using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using FluxBrake.Services;

namespace FluxBrake.Models;

public enum QueueItemState
{
    Waiting,
    Probing,
    EncodingHw,
    EncodingSw,
    EncodingMac,
    Paused,
    Completed,
    Skipped,
    Failed,
    Canceled
}

public sealed class QueueItem : INotifyPropertyChanged
{
    private bool _isSelected = true;
    private string _outputPath = string.Empty;
    private QueueItemState _state = QueueItemState.Waiting;
    private string _status = LocalizationManager.FormatState(QueueItemState.Waiting);
    private string _mediaInfoSummary = LocalizationManager.T("LocProbePending");
    private double _progressPercent;
    private string _speedInfo = string.Empty;
    private string _sizeSummary = string.Empty;
    private string _errorMessage = string.Empty;
    private bool _shouldSkip;
    private long _inputBytes;
    private long _outputBytes;
    private long _lastProgressTickMs;
    private string _lastSpeedBadgeKind = "idle";
    private bool _lastHasSpeedBadge;
    private bool _lastHasErrorBadge;
    private string _lastSpeedTooltip = string.Empty;

    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
    }

    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..10];
    public required string SourcePath { get; init; }
    public long QueueOrder { get; set; }
    public string AssignedNode { get; set; } = string.Empty;
    public event Action<QueueItem>? StateChanged;
    public string FileName => Path.GetFileName(SourcePath);
    public string SourceDirectory => Path.GetDirectoryName(SourcePath) ?? string.Empty;
    public string ParentFolderName { get; init; } = string.Empty;
    public string DroppedRoot { get; init; } = string.Empty;
    public string RelativeDir { get; init; } = string.Empty;
    public long InputBytes
    {
        get => _inputBytes;
        set
        {
            if (_inputBytes != value)
            {
                _inputBytes = value;
                OnPropertyChanged();
                NotifySizeVisuals();
            }
        }
    }

    public long OutputBytes
    {
        get => _outputBytes;
        set
        {
            if (_outputBytes != value)
            {
                _outputBytes = value;
                OnPropertyChanged();
                NotifySizeVisuals();
            }
        }
    }

    public bool HasSizeVisual => InputBytes > 0 && OutputBytes > 0;
    public bool SizeIsSmaller => !HasSizeVisual || OutputBytes <= InputBytes;
    public double SizeBarFraction => !HasSizeVisual
        ? 0
        : Math.Clamp((double)OutputBytes / InputBytes, 0.04, 1.0);
    public string SizeDeltaBadge
    {
        get
        {
            if (!HasSizeVisual) return string.Empty;
            var pct = (1.0 - (double)OutputBytes / InputBytes) * 100.0;
            return pct >= 0 ? $"-{pct:0}%" : $"+{Math.Abs(pct):0}%";
        }
    }
    public string SizeCompactRange => !HasSizeVisual
        ? SizeSummary
        : $"{PathNamingService.FormatBytes(InputBytes)} → {PathNamingService.FormatBytes(OutputBytes)}";

    private void NotifySizeVisuals()
    {
        OnPropertyChanged(nameof(HasSizeVisual));
        OnPropertyChanged(nameof(SizeIsSmaller));
        OnPropertyChanged(nameof(SizeBarFraction));
        OnPropertyChanged(nameof(SizeDeltaBadge));
        OnPropertyChanged(nameof(SizeCompactRange));
    }

    private void NotifySpeedVisuals()
    {
        var kind = SpeedBadgeKind;
        if (kind != _lastSpeedBadgeKind)
        {
            _lastSpeedBadgeKind = kind;
            OnPropertyChanged(nameof(SpeedBadgeKind));
        }
        var hasBadge = HasSpeedBadge;
        if (hasBadge != _lastHasSpeedBadge)
        {
            _lastHasSpeedBadge = hasBadge;
            OnPropertyChanged(nameof(HasSpeedBadge));
        }
        var hasErr = HasErrorBadge;
        if (hasErr != _lastHasErrorBadge)
        {
            _lastHasErrorBadge = hasErr;
            OnPropertyChanged(nameof(HasErrorBadge));
        }
        var tip = SpeedTooltip;
        if (!string.Equals(tip, _lastSpeedTooltip, StringComparison.Ordinal))
        {
            _lastSpeedTooltip = tip;
            OnPropertyChanged(nameof(SpeedTooltip));
        }
    }

    public void UpdateLiveProgress(double percent, string? speedInfo, bool force = false)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        if (!force)
        {
            var now = Environment.TickCount64;
            var prev = Volatile.Read(ref _lastProgressTickMs);
            if (now - prev < 200 && clamped < 99.9)
                return;
            Interlocked.Exchange(ref _lastProgressTickMs, now);
        }
        else
        {
            Interlocked.Exchange(ref _lastProgressTickMs, Environment.TickCount64);
        }

        if (Math.Abs(_progressPercent - clamped) >= 0.2 || force)
            ProgressPercent = clamped;
        if (speedInfo is not null && _speedInfo != speedInfo)
            SpeedInfo = speedInfo;
    }

    public string SpeedBadgeKind => State switch
    {
        QueueItemState.Paused => "paused",
        QueueItemState.Completed => "done",
        QueueItemState.Skipped => "skipped",
        QueueItemState.EncodingHw or QueueItemState.EncodingSw or QueueItemState.EncodingMac =>
            SpeedInfo.Contains("SSD", StringComparison.OrdinalIgnoreCase) ||
            SpeedInfo.Contains("SMB", StringComparison.OrdinalIgnoreCase) ||
            SpeedInfo.Contains("缓存", StringComparison.Ordinal) ||
            SpeedInfo.Contains("回传", StringComparison.Ordinal) ||
            SpeedInfo.Contains("Staging", StringComparison.OrdinalIgnoreCase) ||
            SpeedInfo.Contains("Uploading", StringComparison.OrdinalIgnoreCase)
                ? "stage"
                : "encoding",
        QueueItemState.Canceled => "canceled",
        _ => "idle"
    };

    public bool IsFailed => State == QueueItemState.Failed;
    public string? SourceNameTooltip => IsFailed && !string.IsNullOrWhiteSpace(ErrorMessage) ? ErrorMessage : null;
    public bool HasSpeedBadge => State != QueueItemState.Failed && !string.IsNullOrWhiteSpace(SpeedInfo);
    public bool HasErrorBadge => State == QueueItemState.Failed && (!string.IsNullOrWhiteSpace(ErrorMessage) || !string.IsNullOrWhiteSpace(SpeedInfo));
    public string SpeedTooltip => SpeedInfo;

    public string OutputPath
    {
        get => _outputPath;
        set { if (_outputPath != value) { _outputPath = value; OnPropertyChanged(); } }
    }

    public bool ShouldSkip
    {
        get => _shouldSkip;
        set { if (_shouldSkip != value) { _shouldSkip = value; OnPropertyChanged(); } }
    }

    public QueueItemState State
    {
        get => _state;
        set
        {
            if (_state != value)
            {
                _state = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsFailed));
                OnPropertyChanged(nameof(SourceNameTooltip));
                NotifySpeedVisuals();
                StateChanged?.Invoke(this);
            }
            Status = LocalizationManager.FormatState(value);
        }
    }

    public string Status
    {
        get => _status;
        set { if (_status != value) { _status = value; OnPropertyChanged(); } }
    }

    public string MediaInfoSummary
    {
        get => _mediaInfoSummary;
        set { if (_mediaInfoSummary != value) { _mediaInfoSummary = value; OnPropertyChanged(); } }
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        set { if (Math.Abs(_progressPercent - value) > 0.01) { _progressPercent = value; OnPropertyChanged(); } }
    }

    public string SpeedInfo
    {
        get => _speedInfo;
        set { if (_speedInfo != value) { _speedInfo = value; OnPropertyChanged(); NotifySpeedVisuals(); } }
    }

    public string SizeSummary
    {
        get => _sizeSummary;
        set { if (_sizeSummary != value) { _sizeSummary = value; OnPropertyChanged(); NotifySizeVisuals(); } }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        set
        {
            if (_errorMessage != value)
            {
                _errorMessage = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SourceNameTooltip));
                NotifySpeedVisuals();
            }
        }
    }

    public bool IsProbed { get; set; }
    public bool ProbeSucceeded { get; set; }
    public string VideoCodec { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public int Rotation { get; set; }
    public int AudioCount { get; set; }
    public bool AllAudioAac { get; set; }
    public double DurationSeconds { get; set; }

    public void RefreshLocalizedStatus()
    {
        Status = LocalizationManager.FormatState(_state);
        if (!IsProbed)
            MediaInfoSummary = LocalizationManager.T("LocProbePending");
        else if (!ProbeSucceeded && string.IsNullOrWhiteSpace(VideoCodec))
            MediaInfoSummary = LocalizationManager.T("LocProbeNoFfprobe");
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
