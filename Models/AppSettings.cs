namespace InterviewPilot.Models;

/// <summary>
/// User preferences. API keys entered in the AI Settings tab are saved in the local
/// settings file, encrypted with Windows DPAPI (current user). Environment variables
/// are still read as a fallback.
/// </summary>
public sealed class AppSettings
{
    public string CaptureDeviceId { get; set; } = string.Empty;

    public string ReplyDeviceId { get; set; } = string.Empty;

    public string TestOutputDeviceId { get; set; } = string.Empty;

    public string ActiveProfileId { get; set; } = "telecom";

    public string VoiceName { get; set; } = "en-IN-NeerjaNeural";

    /// <summary>Speaking rate multiplier, 0.6 to 1.5.</summary>
    public double SpeakingRate { get; set; } = 1.0;

    /// <summary>Wait after the speaker stops, in milliseconds, before answering. 200 to 5000.</summary>
    public int TurnDelayMs { get; set; } = 900;

    public bool MuteReply { get; set; }

    /// <summary>Selected AI provider: "gemini", "openai", or "claude". Empty means legacy auto-detect.</summary>
    public string AiProvider { get; set; } = string.Empty;

    public string GeminiApiKey { get; set; } = string.Empty;
    public string GeminiModel { get; set; } = string.Empty;
    public string GeminiBaseUrl { get; set; } = string.Empty;

    public string OpenAiApiKey { get; set; } = string.Empty;
    public string OpenAiModel { get; set; } = string.Empty;
    public string OpenAiBaseUrl { get; set; } = string.Empty;

    public string ClaudeApiKey { get; set; } = string.Empty;
    public string ClaudeModel { get; set; } = string.Empty;
    public string ClaudeBaseUrl { get; set; } = string.Empty;

    public string AzureSpeechKey { get; set; } = string.Empty;
    public string AzureSpeechRegion { get; set; } = string.Empty;
}
