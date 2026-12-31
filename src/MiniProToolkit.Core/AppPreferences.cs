using System.Text;
using System.Text.Json;

namespace MiniProToolkit.Core;

public sealed record AppPreferences(
    bool CloseToTray = true,
    bool AutoApplyModeStepsOnStartup = false,
    int TrendWindowMinutes = 2)
{
    public static int NormalizeTrendWindowMinutes(int minutes) => minutes == 10 ? 10 : 2;

    public AppPreferences Normalize() => this with
    {
        TrendWindowMinutes = NormalizeTrendWindowMinutes(TrendWindowMinutes)
    };
}

/// <summary>Lightweight atomic JSON store for UI behavior preferences.</summary>
public sealed class AppPreferencesStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly object _sync = new();

    public AppPreferencesStore(string? path = null)
    {
        Path = path ?? System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "MiniProToolkit",
            "app-preferences.json");
    }

    public string Path { get; }

    public AppPreferences Load(out string? warning)
    {
        lock (_sync)
        {
            try
            {
                if (!File.Exists(Path))
                {
                    warning = null;
                    return new AppPreferences();
                }
                var json = File.ReadAllText(Path, Utf8NoBom);
                var parsed = JsonSerializer.Deserialize<AppPreferences>(json, JsonOptions);
                if (parsed is null)
                {
                    warning = "偏好设置文件为空或无效，已使用默认设置。";
                    return new AppPreferences();
                }
                warning = null;
                return parsed.Normalize();
            }
            catch (FileNotFoundException)
            {
                warning = null;
                return new AppPreferences();
            }
            catch (DirectoryNotFoundException)
            {
                warning = null;
                return new AppPreferences();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                warning = "偏好设置无法读取，已使用默认设置。";
                return new AppPreferences();
            }
        }
    }

    public void Save(AppPreferences preferences)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var normalized = preferences.Normalize();
        var directory = System.IO.Path.GetDirectoryName(Path)
            ?? throw new InvalidOperationException("偏好设置路径无效。");
        var tempPath = $"{Path}.{Guid.NewGuid():N}.tmp";
        lock (_sync)
        {
            Directory.CreateDirectory(directory);
            try
            {
                var json = JsonSerializer.Serialize(normalized, JsonOptions) + Environment.NewLine;
                File.WriteAllText(tempPath, json, Utf8NoBom);
                File.Move(tempPath, Path, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                throw;
            }
        }
    }
}
