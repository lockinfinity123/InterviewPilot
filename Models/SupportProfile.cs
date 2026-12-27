using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace InterviewPilot.Models;

/// <summary>
/// A support persona. Profiles are persisted as JSON without any secrets.
/// </summary>
public sealed class SupportProfile : INotifyPropertyChanged
{
    private string _name = string.Empty;

    public string Id { get; set; } = string.Empty;

    /// <summary>Id of the shipped template this profile was created from (telecom, creditcard, ...).</summary>
    public string TemplateId { get; set; } = "custom";

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value) return;
            _name = value;
            OnPropertyChanged();
        }
    }

    public string Description { get; set; } = string.Empty;

    /// <summary>Role, tone, troubleshooting guidance, and human handoff rules.</summary>
    public string Instructions { get; set; } = string.Empty;

    public string Greeting { get; set; } = string.Empty;

    /// <summary>Absolute path to the Markdown FAQ folder used by this profile.</summary>
    public string FaqFolder { get; set; } = string.Empty;

    public bool IsBuiltIn { get; set; }

    [JsonIgnore]
    public string DisplayLabel => IsBuiltIn ? Name : $"{Name}  (custom)";

    public SupportProfile Clone() => new()
    {
        Id = Id,
        TemplateId = TemplateId,
        Name = Name,
        Description = Description,
        Instructions = Instructions,
        Greeting = Greeting,
        FaqFolder = FaqFolder,
        IsBuiltIn = IsBuiltIn
    };

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
