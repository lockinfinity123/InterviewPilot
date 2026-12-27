using System.ComponentModel;

namespace InterviewPilot.Models;

/// <summary>One line shown in the live transcript conversation view.</summary>
public sealed class TranscriptEntry : INotifyPropertyChanged
{
    private string _text = string.Empty;

    public string Speaker { get; init; } = string.Empty;
    public DateTime Time { get; init; } = DateTime.Now;
    public bool IsUser { get; init; }
    public bool IsAssistant { get; init; }
    public bool IsSystem { get; init; }

    public string TimeText => Time.ToString("HH:mm");

    public string Text
    {
        get => _text;
        set
        {
            if (_text == value) return;
            _text = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Text)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
