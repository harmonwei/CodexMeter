using System;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using CodexMeter.Core;

namespace CodexMeter;

internal sealed class Preferences
{
    internal static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexMeter");
    private static readonly string SettingsPath = Path.Combine(Folder, "settings.json");
    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public bool Topmost { get; set; } = true;
    public bool IncludeReviews { get; set; }
    public UsagePeriod Period { get; set; } = UsagePeriod.Last24Hours;
    public string? Display { get; set; }
    public int OffsetX { get; set; }
    public int OffsetY { get; set; }

    internal static Preferences Load()
    {
        if (!File.Exists(SettingsPath)) return new();
        return JsonSerializer.Deserialize<Preferences>(File.ReadAllText(SettingsPath)) ?? new();
    }

    internal void Save()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(SettingsPath + ".tmp", JsonSerializer.Serialize(this));
        File.Move(SettingsPath + ".tmp", SettingsPath, true);
    }

    internal static bool StartOnLogin
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupKey);
            return key?.GetValue("CodexMeter") is string path &&
                string.Equals(path, $"\"{Environment.ProcessPath}\"", StringComparison.OrdinalIgnoreCase);
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(StartupKey);
            if (value) key.SetValue("CodexMeter", $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue("CodexMeter", false);
        }
    }
}
