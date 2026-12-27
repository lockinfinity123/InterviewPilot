using System.Security;
using InterviewPilot.Models;
using Microsoft.CognitiveServices.Speech;

namespace InterviewPilot.Services;

/// <summary>
/// Azure neural text-to-speech. Synthesizes each sentence to an in-memory WAV so the
/// assistant can start speaking as soon as the first sentence is ready and can be
/// interrupted immediately.
/// </summary>
public sealed class TextToSpeechService
{
    private static readonly IReadOnlyList<VoiceOption> FallbackVoices = new[]
    {
        new VoiceOption("en-IN-NeerjaNeural", "Neerja", "Female", "en-IN"),
        new VoiceOption("en-IN-PrabhatNeural", "Prabhat", "Male", "en-IN"),
        new VoiceOption("en-IN-AaravNeural", "Aarav", "Male", "en-IN"),
        new VoiceOption("en-IN-AnanyaNeural", "Ananya", "Female", "en-IN"),
        new VoiceOption("en-IN-AartiNeural", "Aarti", "Female", "en-IN"),
        new VoiceOption("en-IN-KavyaNeural", "Kavya", "Female", "en-IN"),
        new VoiceOption("en-IN-KunalNeural", "Kunal", "Male", "en-IN"),
        new VoiceOption("en-IN-RehaanNeural", "Rehaan", "Male", "en-IN")
    };

    public static IReadOnlyList<VoiceOption> GetFallbackVoices() => FallbackVoices;

    public bool IsConfigured => SpeechCredentials.IsConfigured;

    public async Task<IReadOnlyList<VoiceOption>> GetIndianEnglishVoicesAsync()
    {
        if (!SpeechCredentials.IsConfigured) return FallbackVoices;

        try
        {
            var config = SpeechConfig.FromSubscription(SpeechCredentials.Key, SpeechCredentials.Region);
            using var synthesizer = new SpeechSynthesizer(config);
            var result = await synthesizer.GetVoicesAsync("en-IN").WaitAsync(TimeSpan.FromSeconds(20));

            if (result.Reason != ResultReason.VoicesListRetrieved || result.Voices.Count == 0)
            {
                return FallbackVoices;
            }

            return result.Voices
                .Select(v => new VoiceOption(v.ShortName, v.LocalName, v.Gender.ToString(), v.Locale))
                .OrderBy(v => v.ShortName == "en-IN-NeerjaNeural" ? 0 : 1)
                .ThenBy(v => v.LocalName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch
        {
            return FallbackVoices;
        }
    }

    public async Task<byte[]> SynthesizeAsync(
        string text,
        string voiceName,
        double speakingRate,
        CancellationToken cancellationToken)
    {
        if (!SpeechCredentials.IsConfigured)
        {
            throw new InvalidOperationException(
                "Azure Speech is not configured. Enter the speech key and region in AI Settings, then save.");
        }

        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<byte>();

        var rate = Math.Clamp(speakingRate, 0.5, 1.6);
        var ratePercent = (int)Math.Round((rate - 1.0) * 100);
        var rateText = ratePercent == 0
            ? "0%"
            : ratePercent > 0 ? $"+{ratePercent}%" : $"{ratePercent}%";

        var safeText = SecurityElement.Escape(text) ?? string.Empty;
        var safeVoice = SecurityElement.Escape(voiceName) ?? "en-IN-NeerjaNeural";

        var ssml =
            $"""
            <speak version="1.0" xmlns="http://www.w3.org/2001/10/synthesis" xml:lang="en-IN">
              <voice name="{safeVoice}">
                <prosody rate="{rateText}">{safeText}</prosody>
              </voice>
            </speak>
            """;

        var config = SpeechConfig.FromSubscription(SpeechCredentials.Key, SpeechCredentials.Region);
        config.SetSpeechSynthesisOutputFormat(SpeechSynthesisOutputFormat.Riff24Khz16BitMonoPcm);
        config.SpeechSynthesisLanguage = "en-IN";

        using var synthesizer = new SpeechSynthesizer(config, null);
        var result = await synthesizer.SpeakSsmlAsync(ssml).WaitAsync(cancellationToken);

        if (result.Reason != ResultReason.SynthesizingAudioCompleted)
        {
            var details = result.Properties.GetProperty(PropertyId.SpeechServiceResponse_JsonErrorDetails);
            throw new InvalidOperationException(
                $"Speech synthesis failed ({result.Reason}). {details}".Trim());
        }

        if (result.AudioData.Length == 0)
        {
            throw new InvalidOperationException("Speech synthesis returned no audio data.");
        }

        return result.AudioData;
    }
}
