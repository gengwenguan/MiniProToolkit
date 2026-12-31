using MiniProToolkit.Core;
using Xunit;

namespace MiniProToolkit.Core.Tests;

public sealed class AppPreferencesStoreTests
{
    [Fact]
    public void MissingFileReturnsSafeDefaultsWithoutCreatingFile()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "app-preferences.json");
            var store = new AppPreferencesStore(path);
            var prefs = store.Load(out var warning);
            Assert.Null(warning);
            Assert.True(prefs.CloseToTray);
            Assert.False(prefs.AutoApplyModeStepsOnStartup);
            Assert.Equal(2, prefs.TrendWindowMinutes);
            Assert.False(File.Exists(path));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void SaveAndLoadRoundTripAndNormalizeTrendWindow()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "app-preferences.json");
            var store = new AppPreferencesStore(path);
            store.Save(new AppPreferences(CloseToTray: false, AutoApplyModeStepsOnStartup: true, TrendWindowMinutes: 10));
            var loaded = store.Load(out var warning);
            Assert.Null(warning);
            Assert.False(loaded.CloseToTray);
            Assert.True(loaded.AutoApplyModeStepsOnStartup);
            Assert.Equal(10, loaded.TrendWindowMinutes);
            Assert.Empty(dir.GetFiles("*.tmp"));

            store.Save(new AppPreferences(CloseToTray: true, AutoApplyModeStepsOnStartup: false, TrendWindowMinutes: 99));
            var normalized = store.Load(out warning);
            Assert.Null(warning);
            Assert.Equal(2, normalized.TrendWindowMinutes);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void CorruptFileFallsBackToDefaultsWithWarning()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "app-preferences.json");
            File.WriteAllText(path, "{broken-json");
            var store = new AppPreferencesStore(path);
            var loaded = store.Load(out var warning);
            Assert.NotNull(warning);
            Assert.True(loaded.CloseToTray);
            Assert.False(loaded.AutoApplyModeStepsOnStartup);
            Assert.Equal(2, loaded.TrendWindowMinutes);
        }
        finally { dir.Delete(true); }
    }
}
