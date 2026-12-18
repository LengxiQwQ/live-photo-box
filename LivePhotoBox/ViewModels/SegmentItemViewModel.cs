using System;
using CommunityToolkit.Mvvm.ComponentModel;
using LivePhotoBox.Media.Models;
using LivePhotoBox.Services;

namespace LivePhotoBox.ViewModels;

public enum SegmentItemState
{
    Pending,
    Processing,
    Completed,
    Failed
}

public sealed partial class SegmentItemViewModel : ObservableObject
{
    private string _startText = string.Empty;
    private string _endText = string.Empty;
    private string _coverText = string.Empty;
    private string _errorMessage = string.Empty;
    private SegmentItemState _state = SegmentItemState.Pending;
    private string _statusText = string.Empty;
    private string? _outputDirectory;
    private int _displayIndex;

    public SegmentItemViewModel(VideoSegmentSpec? initial = null)
    {
        if (initial is not null)
        {
            _startText = VideoSegmentTimecode.Format(initial.StartUs);
            _endText = VideoSegmentTimecode.Format(initial.EndUs);
            _coverText = VideoSegmentTimecode.Format(initial.CoverUs);
        }

        RefreshLocalizedState();
    }

    public event Action<SegmentItemViewModel>? Changed;

    public int DisplayIndex
    {
        get => _displayIndex;
        set
        {
            if (_displayIndex == value) return;
            _displayIndex = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IndexText));
        }
    }

    public string IndexText => DisplayIndex.ToString();

    public string StartText
    {
        get => _startText;
        set
        {
            if (string.Equals(_startText, value, StringComparison.Ordinal)) return;
            _startText = value;
            OnPropertyChanged();
            Changed?.Invoke(this);
        }
    }

    public string EndText
    {
        get => _endText;
        set
        {
            if (string.Equals(_endText, value, StringComparison.Ordinal)) return;
            _endText = value;
            OnPropertyChanged();
            Changed?.Invoke(this);
        }
    }

    public string CoverText
    {
        get => _coverText;
        set
        {
            if (string.Equals(_coverText, value, StringComparison.Ordinal)) return;
            _coverText = value;
            OnPropertyChanged();
            Changed?.Invoke(this);
        }
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (string.Equals(_errorMessage, value, StringComparison.Ordinal)) return;
            _errorMessage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    public SegmentItemState State
    {
        get => _state;
        private set
        {
            if (_state == value) return;
            _state = value;
            OnPropertyChanged();
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (string.Equals(_statusText, value, StringComparison.Ordinal)) return;
            _statusText = value;
            OnPropertyChanged();
        }
    }

    public string? OutputDirectory
    {
        get => _outputDirectory;
        private set
        {
            if (string.Equals(_outputDirectory, value, StringComparison.Ordinal)) return;
            _outputDirectory = value;
            OnPropertyChanged();
        }
    }

    public void RefreshLocalizedState()
    {
        StatusText = ResourceService.GetString($"SegmentPage_ItemState_{State}.Text");
    }

    public void SetState(SegmentItemState state, string? outputDirectory = null)
    {
        State = state;
        OutputDirectory = outputDirectory;
        RefreshLocalizedState();
    }

    public void SetError(string? message)
    {
        ErrorMessage = message ?? string.Empty;
    }
}
