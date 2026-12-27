using System.IO;
namespace InterviewPilot.Services;

/// <summary>
/// Writable, non-secret application data. Audio and transcripts are never written here.
/// </summary>
public static class AppPaths
{
    /// <summary>
    /// Portable builds carry a "portable.flag" file next to the executable. In that mode
    /// profiles, settings, and FAQs live in a Data folder inside the application folder,
    /// so copying the folder to another PC carries the whole setup.
    /// </summary>
    public static string PortableFlagFile { get; } = Path.Combine(AppContext.BaseDirectory, "portable.flag");

    public static bool IsPortable { get; } = File.Exists(PortableFlagFile);

    public static string Root { get; } = IsPortable
        ? Path.Combine(AppContext.BaseDirectory, "Data")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "InterviewPilot");

    public static string FaqRoot { get; } = Path.Combine(Root, "Faqs");

    public static string ProfilesFile { get; } = Path.Combine(Root, "profiles.json");

    public static string SettingsFile { get; } = Path.Combine(Root, "settings.json");

    public static string SampleFaqRoot { get; } = Path.Combine(AppContext.BaseDirectory, "SampleFaqs");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(FaqRoot);
    }
}
