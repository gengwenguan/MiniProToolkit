using System.Text.Json;

namespace MiniProToolkit.Core;

public sealed record FanModeSteps(FanCurveSettings Settings, bool ApplyOnSelection, string? Warning = null);

/// <summary>One atomic settings file per firmware mode. Only explicit user actions write a file.</summary>
public sealed class FanModeStepStore
{
    private readonly string _directory;
    private readonly FanCalibration _calibration;
    private readonly Dictionary<PowerMode, FanModeSteps> _profiles = [];
    private readonly object _sync = new();

    public FanModeStepStore(FanCalibration calibration, string? directory = null)
    {
        _calibration = calibration;
        _directory = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiniProToolkit");
        // 0.2.1 saved no mode identity. Offer those numbers in every new editor without
        // treating them as permission to start a fan session for any particular mode.
        var defaults = new FanModeSteps(FanSpeedSteps.Default(calibration), false);
        var legacyPath = Path.Combine(_directory, "fan-steps.json");
        bool hasLegacy = File.Exists(legacyPath);
        FanModeSteps? legacyTemplate = hasLegacy
            ? ReadFile(new(legacyPath), defaults, "上一版的档位无法读取，已显示默认值。", () => FanSpeedSteps.Default(_calibration)) with
            {
                ApplyOnSelection = false
            }
            : null;
        foreach (var mode in new[] { PowerMode.Silence, PowerMode.Balance, PowerMode.Performance })
        {
            var fallback = legacyTemplate ?? new FanModeSteps(FanSpeedSteps.DefaultForMode(_calibration, mode), false);
            _profiles.Add(mode, ReadFile(FileFor(mode), fallback,
                "此模式的档位无效或与当前标定不兼容，请重新设置。",
                () => FanSpeedSteps.DefaultForMode(_calibration, mode)));
        }
    }

    public FanModeSteps? For(PowerMode mode)
    {
        lock (_sync) return _profiles.GetValueOrDefault(mode);
    }

    internal FanCurveSettings ValidateSteps(FanCurveSettings settings) => FanSpeedSteps.FromSaved(settings, _calibration);

    // Editing a stored profile requires no hardware, Guardian or active session.
    public void SaveOnly(PowerMode mode, FanCurveSettings settings, bool applyOnSelection) =>
        Save(mode, ValidateSteps(settings), applyOnSelection);

    internal void Save(PowerMode mode, FanCurveSettings validated, bool applyOnSelection)
    {
        var file = FileFor(mode);
        lock (_sync)
        {
            file.Save(validated, applyOnSelection);
            _profiles[mode] = new(validated, applyOnSelection);
        }
    }

    private FanModeSteps ReadFile(FanCurveConfigurationStore file, FanModeSteps missing, string warning,
        Func<FanCurveSettings> corruptFallback)
    {
        try
        {
            var settings = file.Load(out bool apply);
            return new(FanSpeedSteps.FromSaved(settings, _calibration), apply);
        }
        catch (FileNotFoundException) { return missing; }
        catch (DirectoryNotFoundException) { return missing; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                   or InvalidDataException or ArgumentException)
        {
            return new(corruptFallback(), false, warning);
        }
    }

    private FanCurveConfigurationStore FileFor(PowerMode mode) => new(Path.Combine(_directory, mode switch
    {
        PowerMode.Silence => "fan-steps-silence.json",
        PowerMode.Balance => "fan-steps-balance.json",
        PowerMode.Performance => "fan-steps-performance.json",
        _ => throw new ArgumentOutOfRangeException(nameof(mode), "未知整机模式。")
    }));
}
