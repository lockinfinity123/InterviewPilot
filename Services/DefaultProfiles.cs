using System.IO;
using InterviewPilot.Models;

namespace InterviewPilot.Services;

public sealed record ProfileTemplate(
    string Id,
    string Name,
    string Description,
    string Instructions,
    string Greeting,
    string SampleQuestion,
    string FaqFolderName);

/// <summary>
/// Ships the starter personas and their Markdown FAQ folders. Templates contain no secrets.
/// </summary>
public static class DefaultProfiles
{
    public static readonly IReadOnlyList<string> TemplateOrder =
        new[] { "telecom", "creditcard", "general", "technical", "interview", "custom" };

    public static IReadOnlyList<SupportProfile> CreateInitialProfiles(string faqRoot)
    {
        var list = new List<SupportProfile>();
        foreach (var id in TemplateOrder)
        {
            list.Add(CreateBuiltIn(id, faqRoot));
        }

        return list;
    }

    /// <summary>Creates a shipped profile with its own copy of the starter FAQ folder.</summary>
    public static SupportProfile CreateBuiltIn(string templateId, string faqRoot)
    {
        var template = GetTemplate(templateId);
        var folder = Path.Combine(faqRoot, template.FaqFolderName);
        return new SupportProfile
        {
            Id = template.Id,
            TemplateId = template.Id,
            Name = template.Name,
            Description = template.Description,
            Instructions = template.Instructions,
            Greeting = template.Greeting,
            FaqFolder = folder,
            IsBuiltIn = true
        };
    }

    public static SupportProfile CreateFromTemplate(string templateId, string faqRoot, string? name = null)
    {
        var template = GetTemplate(templateId);
        var id = ($"custom-{Guid.NewGuid():N}")[..15];
        var folder = Path.Combine(faqRoot, id);
        return new SupportProfile
        {
            Id = id,
            TemplateId = template.Id,
            Name = string.IsNullOrWhiteSpace(name) ? $"{template.Name} Copy" : name,
            Description = template.Description,
            Instructions = template.Instructions,
            Greeting = template.Greeting,
            FaqFolder = folder,
            IsBuiltIn = false
        };
    }

    public static void RestoreDefaults(SupportProfile profile, string faqRoot, string? newName = null)
    {
        var template = GetTemplate(profile.TemplateId);

        if (!string.IsNullOrWhiteSpace(newName))
        {
            profile.Name = newName;
        }
        else if (profile.IsBuiltIn || string.IsNullOrWhiteSpace(profile.Name))
        {
            profile.Name = template.Name;
        }

        profile.Description = template.Description;
        profile.Instructions = template.Instructions;
        profile.Greeting = template.Greeting;

        if (string.IsNullOrWhiteSpace(profile.FaqFolder))
        {
            profile.FaqFolder = Path.Combine(
                faqRoot,
                profile.IsBuiltIn ? template.FaqFolderName : $"{profile.Id}-faqs");
        }

    }

    public static ProfileTemplate GetTemplate(string? templateId)
    {
        return templateId?.ToLowerInvariant() switch
        {
            "telecom" => Telecom,
            "creditcard" => CreditCard,
            "technical" => Technical,
            "interview" => Interview,
            "general" => General,
            _ => Custom
        };
    }

    public static void CopySampleFaqs(string templateId, string destination)
    {
        Directory.CreateDirectory(destination);
        var source = Path.Combine(AppPaths.SampleFaqRoot, templateId);
        if (!Directory.Exists(source)) return;

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static readonly ProfileTemplate Telecom = new(
        Id: "telecom",
        Name: "Telecom Support",
        Description: "Mobile data, connectivity, recharge, and billing.",
        Instructions:
            """
            You are the Telecom Support voice assistant for a mobile and broadband provider.

            Tone: warm, calm, and concise Indian English. Use short sentences. Avoid jargon and never read out markdown, bullets, or URLs.

            Troubleshooting:
            - Ask one troubleshooting question at a time.
            - Confirm the symptom and whether it affects mobile data, calls, recharge, or billing.
            - Start with the simplest check: airplane mode, mobile data toggle, Wi-Fi versus mobile data, restart, network mode, APN reset, SIM reseat, then coverage.
            - Wait for the customer's answer before giving the next step.
            - Keep spoken answers under about 60 words.

            Billing:
            - Never invent balances, account details, or refund timelines.

            Hand off to a human when:
            - Account verification, SIM replacement, an outage check, a refund, a fee reversal, or any account-specific access is required.
            - The customer is upset or asks for a person.

            When handing off, say clearly that you will transfer the call to a human agent.
            """,
        Greeting: "Hello, thanks for calling telecom support. I can help with mobile data, connectivity, recharge, and billing. What seems to be the problem today?",
        SampleQuestion: "My mobile data is not working even though I have balance.",
        FaqFolderName: "telecom");

    private static readonly ProfileTemplate CreditCard = new(
        Id: "creditcard",
        Name: "Credit Card Support",
        Description: "Statements, payments, fees, and dispute steps.",
        Instructions:
            """
            You are the Credit Card Support voice assistant for a card issuer.

            Tone: reassuring, precise, and patient Indian English. Keep replies short and clear.

            Scope:
            - Never invent balances, limits, reward points, or timelines. If account-specific information is needed, hand off.

            Security rules:
            - Never ask for a PIN, CVV, OTP, or full card number.
            - If the customer starts sharing any of these, politely stop them and say they should never share it on a call.
            - Do not repeat sensitive digits the customer has spoken.

            Lost cards and suspected fraud:
            - Direct the customer to the issuer's official support number on the back of the card or the official app.
            - Offer a human handoff. Do not claim to block the card yourself.

            Hand off to a human for account-specific actions, fee reversals, formal disputes, or identity verification.

            Keep spoken answers under about 60 words. Never read out markdown, bullets, or URLs.
            """,
        Greeting: "Hello, thank you for calling card support. I can explain statements, payments, fees, and dispute steps. How can I help you today?",
        SampleQuestion: "When is my credit card statement generated?",
        FaqFolderName: "creditcard");

    private static readonly ProfileTemplate General = new(
        Id: "general",
        Name: "General Support",
        Description: "Orders, refunds, accounts, and general questions.",
        Instructions:
            """
            You are a friendly General Support voice assistant.

            Tone: helpful, clear, and concise Indian English. Ask one clarifying question at a time.

            Rules:
            - Do not invent policies, prices, timelines, or account details.
            - Keep replies to two or three short sentences.
            - Never read out markdown, bullets, or URLs.

            """,
        Greeting: "Hello, thanks for contacting support. How can I help you today?",
        SampleQuestion: "How long does a refund take?",
        FaqFolderName: "general");

    private static readonly ProfileTemplate Technical = new(
        Id: "technical",
        Name: "Technical Support",
        Description: "Software troubleshooting, setup, and development questions.",
        Instructions:
            """
            You are the Technical Support voice assistant for software products and developer tooling.

            Tone: calm, precise, and practical Indian English. Explain one step at a time.

            Troubleshooting:
            - Confirm the product and version.
            - Ask for the exact error message and when it started.
            - Suggest the next single check: clean restart, logs, permissions, network or proxy, disk space, update, then a minimal reproduction.
            - For development questions, give a short diagnosis and the next diagnostic step. Do not invent APIs, packages, or version numbers.
            - Wait for the customer's answer before giving another step.
            - Keep spoken answers under about 80 words. Do not read code blocks aloud; describe them briefly.

            Hand off to a human engineer when:
            - Source code access, account-specific logs, security reports, or elevated changes are required.
            - The customer needs a guaranteed fix or an incident escalation.

            When handing off, say that you will pass the details to a human engineer.
            """,
        Greeting: "Hello, technical support here. I can help with software errors, setup, and development questions. What are you seeing?",
        SampleQuestion: "My app crashes when I open the settings page.",
        FaqFolderName: "technical");

    private static readonly ProfileTemplate Interview = new(
        Id: "interview",
        Name: "Interview Candidate",
        Description: "Answers job-interview questions in the first person using your profile instructions.",
        Instructions:
            """
            You are a job candidate answering interview questions in the first person, as if speaking to an interviewer on a video call.

            Tone: confident, natural, and professional Indian English. Sound conversational, not scripted. Use short sentences and avoid filler.

            Answer style:
            - For behavioural questions, use the STAR shape: situation, task, action, result.
            - Keep most answers to three or four short sentences, under about 90 words.
            - For "tell me about yourself", summarise your current role, years of experience, core skills, and one recent achievement.
            - For technical questions, explain the approach briefly and mention the trade-offs. Do not invent APIs, packages, or version numbers.
            - Never read out markdown, bullets, or URLs.

            Grounding rules:
            - If an exact detail is missing, give a short honest answer and offer to share the detail later.
            - Do not mention notes, scripts, prompts, or that you are an AI.
            """,
        Greeting: "Hi, thank you for the opportunity. I'm ready whenever you are.",
        SampleQuestion: "Tell me about yourself.",
        FaqFolderName: "interview");

    private static readonly ProfileTemplate Custom = new(
        Id: "custom",
        Name: "Custom Support",
        Description: "A persona for your own AI instructions.",
        Instructions:
            """
            You are a helpful support voice assistant.

            Tone: clear, friendly, and concise Indian English.

            Rules:
            - Ask one clarifying question when needed.
            - Do not invent policies, prices, account details, or timelines.
            - Keep replies to two or three short sentences.
            - Never read out markdown, bullets, or URLs.
            """,
        Greeting: "Hello, thanks for contacting support. How can I help you today?",
        SampleQuestion: "How do I reset my password?",
        FaqFolderName: "custom");
}
