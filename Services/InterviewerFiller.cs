namespace InterviewPilot.Services;

/// <summary>
/// Detects interviewer lines that are not real questions: greetings, instructions,
/// acknowledgements and similar filler speech. Such lines stay in the transcript
/// but the assistant must not answer them.
/// </summary>
public static class InterviewerFiller
{
    // Phrases are stored as normalized words (lowercase, no apostrophes or punctuation).
    private static readonly string[] Phrases =
    {
        "good to hear it",
        "im your interviewer for todays session and ill be asking a set of questions about your experience and technical background",
        "i am your interviewer for todays session and i will be asking a set of questions about your experience and technical background",
        "your interviewer for todays session and ill be asking a set of questions about your experience and technical background",
        "your interviewer for todays session",
        "ill be asking a set of questions about your experience and technical background",
        "i will be asking a set of questions about your experience and technical background",
        "answer in your own words and take as long as you need",
        "answer in your own words",
        "take as long as you need",
        "if youd like a question repeated just say repeat",
        "if youd rather move on say skip",
        "if you would like a question repeated just say repeat",
        "if you would rather move on say skip",
        "lets begin",
        "take your time",
        "no problem here it comes",
        "here it comes",
        "ive paused the interview",
        "i have paused the interview",
        "press resume whenever youre ready",
        "press resume whenever you are ready",
        "great lets carry on",
        "lets carry on",
        "sure heres the question",
        "heres the question",
        "here is the question",
        "thank you",
        "thanks",
        "thanks a lot",
        "of course",
        "got it",
        "alright",
        "all right",
        "okay",
        "ok",
        "hmm",
        "right",
        "great",
        "good",
        "sure",
        "yes",
        "yeah",
        "i understand",
        "understand",
        "lets move on to the next question",
        "lets move on",
        "next question",
        "just to follow up on that",
        "one more on that",
        "good luck",
        "no problem",
        "are you ready",
        "ready",
        "take your time",
        "sorry about that",
        "no worries",
        "perfect",
        "wonderful",
        "excellent",
        "nice",
        "cool",
        "correct",
        "that is correct",
        "thats correct",
        "thats right",
        "that is right",
        "sounds good",
        "go ahead",
        "please continue",
        "continue",
        "lets continue",
        "well done"
    };

    private static readonly string[][] PhraseWords = Phrases
        .Select(p => p.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        .OrderByDescending(w => w.Length)
        .ToArray();

    /// <summary>
    /// True when the whole text is made only of known filler phrases.
    /// If any real content remains after removing known phrases, it returns false.
    /// </summary>
    public static bool IsOnlyFiller(string text)
    {
        var words = ToWords(text);
        if (words.Length == 0) return false;

        var index = 0;
        while (index < words.Length)
        {
            var matched = 0;
            foreach (var phrase in PhraseWords)
            {
                if (MatchesAt(words, index, phrase))
                {
                    matched = phrase.Length;
                    break;
                }
            }

            if (matched == 0) return false;
            index += matched;
        }

        return true;
    }

    private static bool MatchesAt(string[] words, int start, string[] phrase)
    {
        if (start + phrase.Length > words.Length) return false;
        for (var i = 0; i < phrase.Length; i++)
        {
            if (!string.Equals(words[start + i], phrase[i], StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static string[] ToWords(string text)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();

        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                current.Append(char.ToLowerInvariant(ch));
            }
            else if (ch == '\'' || ch == '\u2019')
            {
                // Skip apostrophes so I'm -> im and Here's -> heres.
            }
            else
            {
                if (current.Length > 0)
                {
                    words.Add(current.ToString());
                    current.Clear();
                }
            }
        }

        if (current.Length > 0) words.Add(current.ToString());
        return words.ToArray();
    }
}
