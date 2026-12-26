using System.IO;
using G6ControlCenter.Models;
using G6ControlCenter.Services;

namespace G6ControlCenter.Tests;

public sealed class FanPresetServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _presetsPath;

    public FanPresetServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "G6ControlCenter.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _presetsPath = Path.Combine(_tempDir, "presets.json");
    }

    [Fact]
    public async Task LoadAsync_SeedsBuiltInsClampedToFactoryAnchorsWhenFileMissing()
    {
        var factoryCurve = new FanCurveProfile(45, 28, 60, 50, 80, 66);
        var factoryTable = new Clv0001FactoryFanTable(2, factoryCurve, factoryCurve);
        var service = new JsonFanPresetService(_presetsPath);

        var presets = await service.LoadAsync(factoryTable);

        Assert.True(File.Exists(_presetsPath));
        Assert.False(service.LastLoadRecoveredFromCorruption);
        Assert.Equal(3, presets.Count);
        Assert.Contains(presets, p => p.Name == "Silent Study" && p.IsBuiltIn && p.Mode == "Automatic" && p.IncrementPercent == 0);
        Assert.Contains(presets, p => p.Name == "Balanced" && p.IsBuiltIn && p.Mode == "Automatic" && p.IncrementPercent == 10);
        Assert.Contains(presets, p => p.Name == "Gaming" && p.IsBuiltIn && p.Mode == "Custom");
        Assert.All(presets, p =>
        {
            Assert.True(Clv0001FanControlPacketBuilder.ValidateCurve(p.CpuCurve, out _));
            Assert.True(Clv0001FanControlPacketBuilder.ValidateCurve(p.GpuCurve, out _));
            Assert.Equal(factoryCurve.T0, p.CpuCurve.T0);
            Assert.Equal(factoryCurve.D0, p.CpuCurve.D0);
        });
    }

    [Fact]
    public async Task SaveAndReload_RoundTripsCustomPresetInJson()
    {
        var factoryCurve = FanCurveProfile.Default;
        var factoryTable = new Clv0001FactoryFanTable(2, factoryCurve, factoryCurve);
        var service = new JsonFanPresetService(_presetsPath);
        await service.LoadAsync(factoryTable);

        var customCurve = new FanCurveProfile(45, 28, 62, 52, 78, 76);
        var saved = await service.SaveCurrentAsPresetAsync(
            "Quiet Render",
            Clv0001FanMode.Custom,
            15,
            customCurve,
            customCurve,
            factoryTable);

        var reloadedService = new JsonFanPresetService(_presetsPath);
        var reloaded = await reloadedService.LoadAsync(factoryTable);
        var loadedPreset = Assert.Single(reloaded, p => p.Id == saved.Id);

        Assert.Equal("Quiet Render", loadedPreset.Name);
        Assert.False(loadedPreset.IsBuiltIn);
        Assert.Equal("Custom", loadedPreset.Mode);
        Assert.Equal(15, loadedPreset.IncrementPercent);
        Assert.Equal(customCurve, loadedPreset.CpuCurve);
        Assert.Equal(customCurve, loadedPreset.GpuCurve);
    }

    [Fact]
    public async Task LoadAsync_RecoversFromCorruptJsonFileWithBuiltIns()
    {
        await File.WriteAllTextAsync(_presetsPath, "{ not valid json [!!!");
        var service = new JsonFanPresetService(_presetsPath);

        var presets = await service.LoadAsync();

        Assert.True(service.LastLoadRecoveredFromCorruption);
        Assert.Equal(3, presets.Count);
        Assert.Contains(presets, p => p.Name == "Silent Study");
        Assert.Contains(presets, p => p.Name == "Balanced");
        Assert.Contains(presets, p => p.Name == "Gaming");
    }

    [Fact]
    public async Task SaveAsync_RejectsNonMonotonicAndOutOfRangeCurves()
    {
        var service = new JsonFanPresetService(_presetsPath);
        await service.LoadAsync();

        var nonMonotonicDuty = new FanCurveProfile(45, 28, 60, 70, 80, 50);
        var badPreset1 = new FanPreset
        {
            Name = "Bad Duty",
            Mode = "Custom",
            CpuCurve = nonMonotonicDuty,
            GpuCurve = FanCurveProfile.Default
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(badPreset1));

        var outOfRangeTemp = new FanCurveProfile(45, 28, 60, 45, 95, 80);
        var badPreset2 = new FanPreset
        {
            Name = "Bad Temp",
            Mode = "Custom",
            CpuCurve = FanCurveProfile.Default,
            GpuCurve = outOfRangeTemp
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(badPreset2));
    }

    [Fact]
    public async Task SaveAsync_RejectsAnchorMismatchAgainstFactoryTable()
    {
        var factoryCurve = new FanCurveProfile(45, 28, 60, 50, 80, 66);
        var factoryTable = new Clv0001FactoryFanTable(2, factoryCurve, factoryCurve);
        var service = new JsonFanPresetService(_presetsPath);
        await service.LoadAsync(factoryTable);

        var mismatchedAnchor = new FanCurveProfile(40, 25, 60, 50, 80, 70);
        var preset = new FanPreset
        {
            Name = "Wrong Anchor",
            Mode = "Custom",
            CpuCurve = mismatchedAnchor,
            GpuCurve = factoryCurve
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveAsync(preset, factoryTable));
    }

    [Fact]
    public async Task DeleteAsync_ProtectsBuiltInsAndDeletesCustomPresets()
    {
        var service = new JsonFanPresetService(_presetsPath);
        var seeded = await service.LoadAsync();
        var builtIn = seeded.First(p => p.IsBuiltIn);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteAsync(builtIn.Id));

        var custom = await service.SaveCurrentAsPresetAsync(
            "Temp Custom",
            Clv0001FanMode.Automatic,
            5,
            FanCurveProfile.Default,
            FanCurveProfile.Default);

        await service.DeleteAsync(custom.Id);
        Assert.DoesNotContain(service.Presets, p => p.Id == custom.Id);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
