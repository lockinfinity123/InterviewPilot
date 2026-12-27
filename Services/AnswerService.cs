using System.Runtime.CompilerServices;
using InterviewPilot.Models;

namespace InterviewPilot.Services;

/// <summary>Generates spoken answers using the configured AI model and profile.</summary>
public sealed class AnswerService
{
    private readonly LlmService _llm;
    public AnswerService(LlmService llm) => _llm = llm;

    public async IAsyncEnumerable<string> GenerateSentencesAsync(
        string question, SupportProfile profile,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Action<string>? onTextDelta = null,
        Action? onTruncated = null)
    {
        if (!_llm.IsConfigured)
            throw new InvalidOperationException("No AI provider is configured. Add a Gemini, OpenAI, or Claude API key in AI Settings.");

        // Older saved profiles can still contain FAQ-only instructions. Keep the user's
        // other instructions and facts, but ignore those obsolete restrictions.
        var instructions = string.Join("\n", (profile.Instructions ?? string.Empty)
            .Split('\n').Where(line => !line.Contains("faq", StringComparison.OrdinalIgnoreCase)));
        var systemPrompt = $"""
            You are the {profile.Name} voice assistant. Answer the user's question using your own knowledge.
            Follow the profile instructions below for your role and speaking style. No FAQ files are available.
            Be honest about uncertainty and do not invent personal or account-specific facts.
            Give a clear, concise spoken answer in plain text.

            Profile instructions:
            {instructions}
            """;
        var accumulator = new SentenceAccumulator();
        var received = false;
        await foreach (var delta in _llm.StreamCompletionAsync(systemPrompt, question, cancellationToken, onTruncated))
        {
            onTextDelta?.Invoke(delta);
            foreach (var sentence in accumulator.Append(delta))
            {
                received = true;
                yield return sentence;
            }
        }
        var final = accumulator.Flush();
        if (!string.IsNullOrWhiteSpace(final)) yield return final;
        else if (!received) throw new InvalidOperationException("The AI provider returned an empty answer. Please try again.");
    }
}
