using System.IO;
using System.Text.Json;
using InterviewPilot.Models;

namespace InterviewPilot.Services;

public sealed class ProfileStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private sealed class ProfileFile
    {
        public int Version { get; set; } = 1;
        public List<SupportProfile> Profiles { get; set; } = new();
    }

    public List<SupportProfile> Profiles { get; private set; } = new();

    public void LoadOrSeed()
    {
        AppPaths.EnsureCreated();

        if (File.Exists(AppPaths.ProfilesFile))
        {
            try
            {
                var json = File.ReadAllText(AppPaths.ProfilesFile);
                var file = JsonSerializer.Deserialize<ProfileFile>(json, JsonOptions);
                if (file?.Profiles is { Count: > 0 })
                {
                    Profiles = file.Profiles;
                    var changed = false;
                    changed |= EnsureBuiltInProfiles();
                    if (changed) Save();
                    return;
                }
            }
            catch
            {
                TryBackupCorruptFile();
            }
        }

        Profiles = DefaultProfiles.CreateInitialProfiles(AppPaths.FaqRoot).ToList();
        Save();
    }

    public SupportProfile? GetById(string? id)
        => Profiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    public SupportProfile GetActive(string? id)
        => GetById(id) ?? Profiles.First();

    public void Save()
    {
        AppPaths.EnsureCreated();
        var json = JsonSerializer.Serialize(new ProfileFile { Profiles = Profiles }, JsonOptions);
        var temp = AppPaths.ProfilesFile + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, AppPaths.ProfilesFile, overwrite: true);
    }

    public SupportProfile Duplicate(SupportProfile source)
    {
        var id = ($"custom-{Guid.NewGuid():N}")[..15];
        var copy = source.Clone();
        copy.Id = id;
        copy.Name = MakeUniqueName($"{source.Name} Copy");
        copy.IsBuiltIn = false;
        Profiles.Add(copy);
        Save();
        return copy;
    }

    public SupportProfile CreateCustom()
    {
        var profile = DefaultProfiles.CreateFromTemplate("custom", AppPaths.FaqRoot);
        profile.Name = MakeUniqueName(profile.Name);
        Profiles.Add(profile);
        Save();
        return profile;
    }

    public void RestoreDefaults(SupportProfile profile)
    {
        DefaultProfiles.RestoreDefaults(profile, AppPaths.FaqRoot);
        Save();
    }

    public string MakeUniqueName(string desired)
    {
        var name = desired.Trim();
        if (string.IsNullOrWhiteSpace(name)) name = "Support Profile";

        var candidate = name;
        var index = 2;
        while (Profiles.Any(p => string.Equals(p.Name, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            candidate = $"{name} {index}";
            index++;
        }

        return candidate;
    }

    /// <summary>
    /// In portable mode every FAQ folder must live inside the application folder. Profiles
    /// copied from a normal install contain absolute paths under %APPDATA%, so remap them by
    /// folder name and copy the content when it is not already present.
    /// </summary>
    private bool EnsurePortableFaqFolders()
    {
        var changed = false;
        foreach (var profile in Profiles)
        {
            var current = (profile.FaqFolder ?? string.Empty).Trim();
            if (current.Length == 0) continue;

            var name = Path.GetFileName(current.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(name)) continue;

            var target = Path.Combine(AppPaths.FaqRoot, name);
            if (Path.IsPathRooted(current))
            {
                try
                {
                    if (string.Equals(Path.GetFullPath(current), Path.GetFullPath(target),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }
                catch
                {
                    // Fall through and use the portable path.
                }
            }

            if (!Directory.Exists(target) && Directory.Exists(current))
            {
                CopyDirectory(current, target);
            }

            profile.FaqFolder = target;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// Adds shipped profiles that are missing from an existing profiles.json, so an upgrade
    /// introduces new starter personas without touching the user's edited profiles.
    /// </summary>
    private bool EnsureBuiltInProfiles()
    {
        var changed = false;
        foreach (var builtInId in DefaultProfiles.TemplateOrder)
        {
            if (GetById(builtInId) is not null) continue;
            Profiles.Add(DefaultProfiles.CreateBuiltIn(builtInId, AppPaths.FaqRoot));
            changed = true;
        }

        // Keep shipped profiles in template order even when one was added by an upgrade.
        // User-created copies keep their existing position.
        var position = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < DefaultProfiles.TemplateOrder.Count; i++)
        {
            position[DefaultProfiles.TemplateOrder[i]] = i;
        }

        var sorted = Profiles
            .Where(p => p.IsBuiltIn)
            .OrderBy(p => position.TryGetValue(p.TemplateId ?? string.Empty, out var index) ? index : int.MaxValue)
            .ToList();

        var slot = 0;
        for (var i = 0; i < Profiles.Count; i++)
        {
            if (!Profiles[i].IsBuiltIn) continue;
            if (!ReferenceEquals(Profiles[i], sorted[slot]))
            {
                Profiles[i] = sorted[slot];
                changed = true;
            }

            slot++;
        }

        return changed;
    }

    private bool EnsureBuiltInFaqFolders()
    {
        var changed = false;
        foreach (var builtInId in DefaultProfiles.TemplateOrder)
        {
            var template = DefaultProfiles.GetTemplate(builtInId);
            var profile = GetById(builtInId);
            if (profile is null) continue;

            if (string.IsNullOrWhiteSpace(profile.FaqFolder))
            {
                profile.FaqFolder = Path.Combine(AppPaths.FaqRoot, template.FaqFolderName);
                changed = true;
            }

            if (!Directory.Exists(profile.FaqFolder))
            {
                DefaultProfiles.CopySampleFaqs(template.FaqFolderName, profile.FaqFolder);
            }
        }

        return changed;
    }

    private static void CopyDirectory(string source, string destination)
    {
        if (string.IsNullOrWhiteSpace(source) || !Directory.Exists(source)) return;
        Directory.CreateDirectory(destination);

        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static void TryBackupCorruptFile()
    {
        try
        {
            var backup = AppPaths.ProfilesFile + $".bad-{DateTime.Now:yyyyMMddHHmmss}";
            File.Copy(AppPaths.ProfilesFile, backup, overwrite: true);
        }
        catch
        {
            // Ignore backup failures; the user still gets fresh defaults.
        }
    }
}
