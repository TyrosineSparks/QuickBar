using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using QuickBar.Models;

namespace QuickBar.Services;

public sealed class SettingsService
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "QuickBar";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _settingsPath;

    public AppSettings Current { get; private set; }

    public event Action<AppSettings>? SettingsChanged;

    public SettingsService(string? customSettingsPath = null)
    {
        _settingsPath = customSettingsPath ?? GetDefaultSettingsPath();
        Current = Load();
    }

    public static string GetDefaultSettingsPath()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "QuickBar", "settings.json");
    }

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                string json = File.ReadAllText(_settingsPath);
                AppSettings? loaded = Deserialize(json);
                if (loaded is not null)
                {
                    loaded.Normalize();
                    Current = loaded;
                    return Current;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupted config or I/O errors.
        }

        var defaults = new AppSettings();
        defaults.Normalize();
        Current = defaults;
        return Current;
    }

    public void Save(AppSettings settings, bool syncStartupRegistry = true)
    {
        AppSettings normalized = settings.Clone();
        normalized.Normalize();

        string? directory = Path.GetDirectoryName(_settingsPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(_settingsPath, Serialize(normalized));
        Current = normalized;

        if (syncStartupRegistry)
        {
            ApplyStartWithWindows(normalized.StartWithWindows);
        }

        SettingsChanged?.Invoke(Current);
    }

    public void Update(Action<AppSettings> mutate, bool syncStartupRegistry = true)
    {
        AppSettings copy = Current.Clone();
        mutate(copy);
        Save(copy, syncStartupRegistry);
    }

    public static string Serialize(AppSettings settings)
        => JsonSerializer.Serialize(settings, JsonOptions);

    public static AppSettings? Deserialize(string json)
        => JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);

    public static void ApplyStartWithWindows(bool enabled)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true);
            if (key is null)
            {
                return;
            }

            if (enabled)
            {
                string? exePath = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(exePath))
                {
                    key.SetValue(RunValueName, $"\"{exePath}\"");
                }
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Ignore registry permission errors gracefully.
        }
    }
}
