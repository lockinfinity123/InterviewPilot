using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InterviewPilot.Models;

namespace InterviewPilot.Services;

/// <summary>
/// Saves and loads <see cref="AppSettings"/>. API keys are encrypted with Windows DPAPI
/// (current-user scope) before they are written to settings.json. A key stored in an older
/// plain-text settings file is still read and is encrypted the next time settings are saved.
/// </summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private const string ProtectedPrefix = "dpapi:";

    // Extra entropy mixed into the DPAPI key so a copied settings file is not enough to decrypt.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("InterviewPilot.Settings.v1");

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(AppPaths.SettingsFile)) return new AppSettings();
            var json = File.ReadAllText(AppPaths.SettingsFile);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
            settings.GeminiApiKey = Unprotect(settings.GeminiApiKey);
            settings.OpenAiApiKey = Unprotect(settings.OpenAiApiKey);
            settings.ClaudeApiKey = Unprotect(settings.ClaudeApiKey);
            settings.AzureSpeechKey = Unprotect(settings.AzureSpeechKey);
            return settings;
        }
        catch
        {
            // A corrupt preferences file must never stop the app from starting.
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        AppPaths.EnsureCreated();

        // Work on a copy so the in-memory keys stay plain text for the running session.
        var copy = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings, JsonOptions), JsonOptions)
                   ?? new AppSettings();
        copy.GeminiApiKey = Protect(copy.GeminiApiKey);
        copy.OpenAiApiKey = Protect(copy.OpenAiApiKey);
        copy.ClaudeApiKey = Protect(copy.ClaudeApiKey);
        copy.AzureSpeechKey = Protect(copy.AzureSpeechKey);

        var json = JsonSerializer.Serialize(copy, JsonOptions);
        var temp = AppPaths.SettingsFile + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, AppPaths.SettingsFile, overwrite: true);
    }

    private static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return string.Empty;
        if (plain.StartsWith(ProtectedPrefix, StringComparison.Ordinal)) return plain;

        try
        {
            var bytes = Encoding.UTF8.GetBytes(plain);
            var encrypted = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
            return ProtectedPrefix + Convert.ToBase64String(encrypted);
        }
        catch
        {
            // If DPAPI is not available, do not write the key as plain text.
            return string.Empty;
        }
    }

    private static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return string.Empty;
        if (!stored.StartsWith(ProtectedPrefix, StringComparison.Ordinal)) return stored;

        try
        {
            var encrypted = Convert.FromBase64String(stored[ProtectedPrefix.Length..]);
            var bytes = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            // The file was copied from another user or PC. The key cannot be decrypted; ask again.
            return string.Empty;
        }
    }
}
