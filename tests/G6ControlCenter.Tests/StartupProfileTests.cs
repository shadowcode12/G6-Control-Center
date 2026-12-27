using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class StartupProfileTests
{
    [Fact]
    public void KeepsCpuPowerAcrossExitRevertAndClearsItOnUserReset()
    {
        var path = Path.Combine(Path.GetTempPath(), $"g6-{Guid.NewGuid():N}.json");
        try
        {
            var profile = new StartupProfileService(path);
            profile.TrackCpuPower(new CpuPowerLimitsState(35, 50, 70, IsEcDefault: false, HasSessionOverride: true));

            profile.Suspended = true;
            profile.TrackCpuPower(CpuPowerLimitsState.EcDefault);
            Assert.Equal(new SavedCpuPowerSettings(35, 50, 70), new StartupProfileService(path).Current.CpuPower);

            profile.Suspended = false;
            profile.TrackCpuPower(CpuPowerLimitsState.EcDefault);
            Assert.Null(new StartupProfileService(path).Current.CpuPower);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RestoringDoesNotOverwriteSavedValuesButStillAllowsClearing()
    {
        var path = Path.Combine(Path.GetTempPath(), $"g6-{Guid.NewGuid():N}.json");
        try
        {
            new StartupProfileService(path).TrackCpuPower(new CpuPowerLimitsState(35, 50, 70, false, true));
            var profile = new StartupProfileService(path) { Restoring = true };

            profile.TrackCpuPower(new CpuPowerLimitsState(20, 30, 40, false, true));
            Assert.Equal(new SavedCpuPowerSettings(35, 50, 70), profile.Current.CpuPower);

            profile.Restoring = false;
            profile.TrackCpuPower(CpuPowerLimitsState.EcDefault);
            Assert.Null(profile.Current.CpuPower);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void StartupTaskIsOnlyAllowedFromProgramFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "Program Files");

        Assert.True(WindowsStartupRegistration.IsInProtectedFolder(Path.Combine(root, "G6", "app.exe"), root));
        Assert.False(WindowsStartupRegistration.IsInProtectedFolder(Path.Combine(root + " Evil", "app.exe"), root));
        Assert.False(WindowsStartupRegistration.IsInProtectedFolder(Path.Combine(root, "..", "app.exe"), root));
    }

    [Fact]
    public void StartupTaskRunsElevatedOnBatteryInTheTray()
    {
        var xml = WindowsStartupRegistration.BuildTaskXml(@"C:\A & B\app.exe", @"PC\me");

        Assert.Contains("<RunLevel>HighestAvailable</RunLevel>", xml);
        Assert.Contains("<DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>", xml);
        Assert.Contains(@"C:\A &amp; B\app.exe", xml);
        Assert.Contains("--tray", xml);
    }
}
