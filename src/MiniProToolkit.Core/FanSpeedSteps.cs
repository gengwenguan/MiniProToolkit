namespace MiniProToolkit.Core;

/// <summary>The compact editor's base speed and three user-defined rising thresholds.</summary>
public static class FanSpeedSteps
{
    public const int ThresholdCount = 3;
    private const int BaseTemperature = 3; // Always selected below the first user threshold.

    public static FanCurveSettings Default(FanCalibration calibration) => Create(calibration,
        calibration.RpmForDuty(40),
        [(55, calibration.RpmForDuty(55)), (70, calibration.RpmForDuty(80)), (82, calibration.RpmForDuty(100))]);

    public static FanCurveSettings DefaultForMode(FanCalibration calibration, PowerMode mode) => mode switch
    {
        PowerMode.Silence => Create(calibration,
            calibration.RpmForDuty(40),
            [(60, calibration.RpmForDuty(50)), (74, calibration.RpmForDuty(68)), (85, calibration.RpmForDuty(88))]),
        PowerMode.Performance => Create(calibration,
            calibration.RpmForDuty(48),
            [(50, calibration.RpmForDuty(65)), (65, calibration.RpmForDuty(85)), (78, calibration.RpmForDuty(100))]),
        _ => Default(calibration)
    };

    public static FanCurveSettings Create(FanCalibration calibration, int baseRpm,
        IReadOnlyList<(int Temperature, int Rpm)> thresholds)
    {
        ArgumentNullException.ThrowIfNull(calibration);
        calibration.ValidateForFixedRpm();
        if (thresholds.Count != ThresholdCount)
            throw new ArgumentException("请填写三个温度档位。");

        int min = calibration.RpmForDuty(40), max = calibration.RpmForDuty(100);
        FanCurvePoint Point(int temperature, int rpm)
        {
            if (rpm < min || rpm > max)
                throw new ArgumentException($"目标转速须在 {min}–{max} RPM 范围内。");
            return new(temperature, Math.Clamp(calibration.DutyForRpm(rpm), 40, 100), TargetRpm: rpm);
        }

        var points = new List<FanCurvePoint> { Point(BaseTemperature, baseRpm) };
        foreach (var (temperature, rpm) in thresholds)
        {
            if (temperature <= points[^1].TemperatureC || temperature >= 90)
                throw new ArgumentException("三个升温阈值须从低到高填写，范围为 4–89 °C。");
            if (rpm < points[^1].TargetRpm)
                throw new ArgumentException("高温档的目标转速须大于或等于前一档。");
            points.Add(Point(temperature, rpm));
        }
        var settings = new FanCurveSettings(points.AsReadOnly()) { UseTemperatureSteps = true };
        settings.ValidateCalibration(calibration);
        return settings;
    }

    // Reconstruct from the editable fields. Saved files may precede a calibration change.
    public static FanCurveSettings Read(FanCurveConfigurationStore store, FanCalibration calibration)
    {
        if (!File.Exists(store.Path))
            return Default(calibration);
        return FromSaved(store.Load(), calibration);
    }

    internal static FanCurveSettings FromSaved(FanCurveSettings saved, FanCalibration calibration)
    {
        saved.Validate();
        if (!saved.UseTemperatureSteps || !saved.HasExplicitRpmTargets ||
            saved.Points.Count != ThresholdCount + 1 || saved.Points[0].TemperatureC != BaseTemperature ||
            saved.Points.Any(point => point.TemperatureC != Math.Truncate(point.TemperatureC)))
            throw new InvalidDataException("温控档位文件格式无效。");
        return Create(calibration, saved.Points[0].TargetRpm!.Value,
            saved.Points.Skip(1).Select(p => ((int)p.TemperatureC, p.TargetRpm!.Value)).ToArray());
    }
}
