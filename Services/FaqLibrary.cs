using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace InterviewPilot.Services;

public sealed record FaqItem(string Question, string Answer, string Keywords, string SourceFile);

public sealed record FaqMatch(FaqItem Item, int Score, double Coverage);

public sealed class FaqSearchResult
{
    public IReadOnlyList<FaqMatch> Matches { get; init; } = Array.Empty<FaqMatch>();
    public FaqMatch? Best { get; init; }
    public FaqMatch? RunnerUp { get; init; }
    public bool IsAmbiguous { get; init; }
    public bool HasUsableAnswer => Best is not null;
}

/// <summary>
/// Loads and searches local Markdown support FAQs. No network and no persistence of queries.
/// </summary>
public sealed class FaqLibrary
{
    private static readonly Regex TokenRegex = new("[a-z0-9]+", RegexOptions.Compiled);
    private static readonly Regex MarkdownLink = new(@"\[([^\]]+)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex HtmlTag = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex CodeFence = new("```.*?```", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex InlineCode = new("`([^`]*)`", RegexOptions.Compiled);

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "about", "all", "am", "an", "and", "any", "are", "as", "at", "be", "been", "being",
        "but", "by", "can", "could", "did", "do", "does", "doing", "done", "for", "from", "get",
        "got", "had", "has", "have", "having", "he", "her", "here", "him", "his", "how", "i",
        "if", "in", "into", "is", "it", "its", "just", "know", "like", "me", "more", "most",
        "my", "need", "now", "of", "on", "or", "our", "out", "please", "should", "so", "some",
        "something", "tell", "than", "that", "the", "their", "them", "then", "there", "these",
        "they", "this", "those", "to", "too", "up", "us", "very", "want", "was", "we", "were",
        "what", "when", "where", "which", "who", "why", "will", "with", "would", "you", "your",
        "help", "hello", "hi", "hey", "thanks", "thank", "okay", "ok", "yes", "yeah"
    };

    public IReadOnlyList<FaqItem> Items { get; }

    public string Folder { get; }

    public string? LoadError { get; }

    private FaqLibrary(IReadOnlyList<FaqItem> items, string folder, string? error)
    {
        Items = items;
        Folder = folder;
        LoadError = error;
    }

    public static FaqLibrary Load(string folder)
    {
        var items = new List<FaqItem>();

        if (string.IsNullOrWhiteSpace(folder))
        {
            return new FaqLibrary(items, folder, "No FAQ folder is configured for this profile.");
        }

        if (!Directory.Exists(folder))
        {
            return new FaqLibrary(items, folder, $"FAQ folder not found: {folder}");
        }

        try
        {
            var files = Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories)
                .Where(f => f.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                            || f.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

            foreach (var file in files)
            {
                try
                {
                    items.AddRange(ParseFile(file));
                }
                catch
                {
                    // Skip unreadable files rather than preventing the session from starting.
                }
            }

            return new FaqLibrary(items, folder, items.Count == 0 ? "The FAQ folder contains no readable Markdown FAQs." : null);
        }
        catch (Exception ex)
        {
            return new FaqLibrary(items, folder, $"Could not read FAQ folder: {ex.Message}");
        }
    }

    public FaqSearchResult Search(string query, int top = 4)
    {
        var queryTokens = Tokenize(query);
        if (queryTokens.Count == 0 || Items.Count == 0)
        {
            return new FaqSearchResult();
        }

        var normalizedQuery = query.ToLowerInvariant();
        var matches = new List<FaqMatch>();

        foreach (var item in Items)
        {
            var questionTokens = TokenizeSet(item.Question);
            var keywordTokens = TokenizeSet(item.Keywords);
            var answerTokens = TokenizeSet(item.Answer);
            if (questionTokens.Count == 0) continue;

            var score = 0;
            var matched = 0;

            foreach (var token in queryTokens)
            {
                var weight = 0;
                if (TokenMatches(questionTokens, token)) weight = 4;
                else if (TokenMatches(keywordTokens, token)) weight = 5;
                else if (TokenMatches(answerTokens, token)) weight = 1;

                if (weight > 0)
                {
                    matched++;
                    score += weight;
                }
            }

            if (matched == 0) continue;

            var coverage = (double)matched / queryTokens.Count;
            if (coverage < 0.40) continue;

            // Reward adjacent query words that appear together in the FAQ title/keywords.
            var questionPhrase = " " + string.Join(' ', Tokenize(item.Question + " " + item.Keywords)) + " ";
            for (var i = 0; i < queryTokens.Count - 1; i++)
            {
                var bigram = $" {queryTokens[i]} {queryTokens[i + 1]} ";
                if (questionPhrase.Contains(bigram, StringComparison.Ordinal)) score += 3;
            }

            score += (int)Math.Round(coverage * 5);

            if (score < 5) continue;
            matches.Add(new FaqMatch(item, score, coverage));
        }

        matches.Sort((a, b) => b.Score.CompareTo(a.Score));
        var topMatches = matches.Take(top).ToList();
        var best = topMatches.FirstOrDefault();
        var runnerUp = topMatches.Skip(1).FirstOrDefault();

        var ambiguous = best is not null
                        && runnerUp is not null
                        && !string.Equals(best.Item.Question, runnerUp.Item.Question, StringComparison.OrdinalIgnoreCase)
                        && runnerUp.Score >= best.Score * 0.90
                        && best.Coverage >= 0.50;

        return new FaqSearchResult
        {
            Matches = topMatches,
            Best = best,
            RunnerUp = runnerUp,
            IsAmbiguous = ambiguous
        };
    }

    public static IReadOnlyList<string> Tokenize(string text)
    {
        return TokenRegex.Matches(text.ToLowerInvariant())
            .Select(m => m.Value)
            .Where(t => t.Length > 1 && !StopWords.Contains(t))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    public static IReadOnlyList<string> SplitSentences(string text)
    {
        var cleaned = CleanMarkdown(text);
        if (string.IsNullOrWhiteSpace(cleaned)) return Array.Empty<string>();

        var sentences = new List<string>();
        var buffer = new StringBuilder();

        for (var i = 0; i < cleaned.Length; i++)
        {
            var c = cleaned[i];
            buffer.Append(c);

            var isTerminator = c is '.' or '!' or '?';
            var nextIsSpaceOrEnd = i == cleaned.Length - 1 || char.IsWhiteSpace(cleaned[i + 1]);
            if (!isTerminator || !nextIsSpaceOrEnd) continue;

            var sentence = buffer.ToString().Trim();
            if (sentence.Length >= 2) sentences.Add(sentence);
            buffer.Clear();

            while (i + 1 < cleaned.Length && char.IsWhiteSpace(cleaned[i + 1])) i++;
        }

        var remainder = buffer.ToString().Trim();
        if (remainder.Length > 0) sentences.Add(remainder);

        return sentences;
    }

    public static string CleanMarkdown(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var result = text.Replace("\r\n", "\n").Replace('\r', '\n');
        result = CodeFence.Replace(result, " ");
        result = InlineCode.Replace(result, "$1");
        result = MarkdownLink.Replace(result, "$1");
        result = HtmlTag.Replace(result, " ");
        result = Regex.Replace(result, @"^\s{0,3}#{1,6}\s*", "", RegexOptions.Multiline);
        result = Regex.Replace(result, @"^\s*[-*+]\s+", "", RegexOptions.Multiline);
        result = Regex.Replace(result, @"^\s*\d+\.\s+", "", RegexOptions.Multiline);
        result = result.Replace("**", string.Empty)
            .Replace("__", string.Empty)
            .Replace("*", string.Empty)
            .Replace("_", " ")
            .Replace(">", " ");
        result = Regex.Replace(result, @"[ \t]+", " ");
        result = Regex.Replace(result, @"\s*\n\s*", " ");
        return result.Trim();
    }

    private static IEnumerable<FaqItem> ParseFile(string path)
    {
        var lines = File.ReadAllLines(path);
        string? question = null;
        var answer = new StringBuilder();
        var keywords = string.Empty;

        void Flush(List<FaqItem> output)
        {
            if (question is null) return;
            var answerText = CleanMarkdown(answer.ToString());
            if (string.IsNullOrWhiteSpace(answerText)) return;
            output.Add(new FaqItem(question.Trim(), answerText, keywords.Trim(), Path.GetFileName(path)));
        }

        var items = new List<FaqItem>();
        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimStart('\uFEFF');
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                Flush(items);
                question = line[2..].Trim();
                answer.Clear();
                keywords = string.Empty;
                continue;
            }

            if (question is null) continue;

            if (line.StartsWith("Keywords:", StringComparison.OrdinalIgnoreCase)
                || line.StartsWith("Tags:", StringComparison.OrdinalIgnoreCase))
            {
                keywords = line[(line.IndexOf(':') + 1)..].Trim();
                continue;
            }

            answer.AppendLine(line);
        }

        Flush(items);

        if (items.Count == 0)
        {
            var fallback = CleanMarkdown(string.Join(' ', lines));
            if (!string.IsNullOrWhiteSpace(fallback))
            {
                items.Add(new FaqItem(Path.GetFileNameWithoutExtension(path).Replace('-', ' '), fallback, string.Empty, Path.GetFileName(path)));
            }
        }

        return items;
    }

    private static HashSet<string> TokenizeSet(string text)
        => Tokenize(text).ToHashSet(StringComparer.Ordinal);

    private static bool TokenMatches(HashSet<string> tokens, string queryToken)
    {
        if (tokens.Contains(queryToken)) return true;

        foreach (var token in tokens)
        {
            if (token.Length >= 4 && queryToken.Length >= 4
                && (token.StartsWith(queryToken, StringComparison.Ordinal)
                    || queryToken.StartsWith(token, StringComparison.Ordinal)))
            {
                return true;
            }
        }

        return false;
    }
}
