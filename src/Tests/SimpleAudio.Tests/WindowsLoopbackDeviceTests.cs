using ManagedBass;
using SimpleAudio.Capture;
using Xunit;
using Xunit.Abstractions;

namespace SimpleAudio.Tests;

[Collection("BASS")]
public sealed class WindowsLoopbackDeviceTests(ITestOutputHelper output)
{
    [Fact]
    public void DefaultOutputDriver_SkipsVirtualDefault_AndMatchesPhysicalDefault()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var defaultDrivers = new List<string>();
        for (var deviceId = 1; Bass.GetDeviceInfo(deviceId, out var info); deviceId++)
        {
            output.WriteLine($"Output [{deviceId}] {info.Name}: default={info.IsDefault}, driver={info.Driver}");
            if (info.IsEnabled && info.IsDefault && !info.IsLoopback &&
                !string.IsNullOrWhiteSpace(info.Driver))
            {
                defaultDrivers.Add(info.Driver);
            }
        }

        var driver = BassAudioCaptureBackend.TryGetDefaultOutputDriver();
        if (defaultDrivers.Count == 0)
        {
            Assert.Null(driver);
            return;
        }

        Assert.Contains(driver, defaultDrivers);
        var loopbacks = new BassAudioCaptureBackend().GetDevices();
        Assert.Contains(loopbacks, device => device.IsEnabled && device.IsLoopback &&
            string.Equals(device.Driver, driver, StringComparison.OrdinalIgnoreCase));
        output.WriteLine($"Selected default output driver: {driver}");
    }
}
