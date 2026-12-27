namespace InterviewPilot.Models;

public sealed record AudioDeviceOption(string Id, string Name, bool IsDefault)
{
    public string DisplayName => IsDefault ? $"{Name}  (default)" : Name;

    public override string ToString() => DisplayName;
}

public sealed record VoiceOption(string ShortName, string LocalName, string Gender, string Locale)
{
    public string DisplayName
    {
        get
        {
            var gender = string.IsNullOrWhiteSpace(Gender) ? string.Empty : $" — {Gender}";
            return $"{LocalName}{gender}  ({ShortName})";
        }
    }

    public override string ToString() => DisplayName;
}

public enum AssistantStatus
{
    Idle,
    Starting,
    Listening,
    Hearing,
    Thinking,
    Speaking,
    Muted,
    Error
}
