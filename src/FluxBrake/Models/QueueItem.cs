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

    public bool IsSelected
    {
        get => _isSelected;
        set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
    }

    public required string SourcePath { get; init; }
    public string FileName => Path.GetFileName(SourcePath);
    public string SourceDirectory => Path.GetDirectoryName(SourcePath) ?? string.Empty;
    public string ParentFolderName { get; init; } = string.Empty;
    public string DroppedRoot { get; init; } = string.Empty;
    public string RelativeDir { get; init; } = string.Empty;
    public long InputBytes { get; set; }
    public long OutputBytes { get; set; }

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
        set { if (_speedInfo != value) { _speedInfo = value; OnPropertyChanged(); } }
    }

    public string SizeSummary
    {
        get => _sizeSummary;
        set { if (_sizeSummary != value) { _sizeSummary = value; OnPropertyChanged(); } }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        set { if (_errorMessage != value) { _errorMessage = value; OnPropertyChanged(); } }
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
