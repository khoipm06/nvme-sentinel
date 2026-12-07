using Xunit;
using System.Text.Json;
using NvmeSentinel.Core.Hardware;
using NvmeSentinel.Core.Hardware.Ata;
using NvmeSentinel.Core.Models;

namespace NvmeSentinel.Tests;

public sealed class AtaSmartTests
{
    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static string Synthetic(int rotationRate, bool passed, string attributes, int logicalBlock = 512) => $$"""
        {
          "logical_block_size": {{logicalBlock}},
          "rotation_rate": {{rotationRate}},
          "smart_status": { "passed": {{(passed ? "true" : "false")}} },
          "power_on_time": { "hours": 1200 },
          "power_cycle_count": 40,
          "temperature": { "current": 37 },
          "ata_smart_attributes": { "table": [ {{attributes}} ] }
        }
        """;

    private static string Attr(int id, string name, int value, long raw, int thresh = 0, string whenFailed = "") =>
        $$"""{ "id": {{id}}, "name": "{{name}}", "value": {{value}}, "worst": {{value}}, "thresh": {{thresh}}, "when_failed": "{{whenFailed}}", "raw": { "value": {{raw}}, "string": "{{raw}}" } }""";

    [Fact]
    public void Parse_RealUsbSatSsd_ExtractsHealthTotalsAndClassifiesAsSolidState()
    {
        var result = AtaSmartParser.Parse("dev", Fixture("sata-ssd-usb-sat.json"));

        Assert.NotNull(result);
        Assert.Equal(DriveMedia.SolidState, result.Media);
        var s = result.Snapshot;
        Assert.Equal(7991, s.PowerOnHours);
        Assert.Equal(6422, s.PowerCycles);
        Assert.Equal(34, s.CompositeTempCelsius);
        Assert.Equal(9, s.PercentUsed);            // attribute 231 normalized value 91 = 91% life left
        Assert.Equal(14892L * 512, s.TotalBytesWritten);
        Assert.Equal(21926L * 512, s.TotalBytesRead);
        Assert.Equal(3946, s.UnsafeShutdowns);     // attribute 192 when 174 is absent
        Assert.Equal(6, s.ErrorLogEntries);
        Assert.Equal(0, s.MediaErrors);
        Assert.Equal(0, s.CriticalWarningFlags);
        Assert.Equal("success", s.SelfTestStatus);
        Assert.Equal(-1, s.SelfTestPercentRemaining);
        Assert.Equal(23, s.AtaAttributes.Count);
    }

    [Theory]
    [InlineData("Total_LBAs_Written", 100L, 512, 51_200L)]
    [InlineData("Total_LBAs_Written", 100L, 4096, 409_600L)]
    [InlineData("Host_Writes_32MiB", 10L, 512, 335_544_320L)]
    [InlineData("Lifetime_Writes_GiB", 2L, 512, 2_147_483_648L)]
    [InlineData("Host_Writes_MiB", 3L, 512, 3_145_728L)]
    public void ToBytes_UsesUnitEncodedInAttributeName(string name, long raw, int block, long expected)
    {
        var attr = new AtaSmartAttribute { Id = 241, Name = name, Raw = raw };
        Assert.Equal(expected, AtaSmartParser.ToBytes(attr, block));
    }

    [Fact]
    public void Parse_SamsungStyleWearLevelingCount_MapsRemainingLifeToPercentUsed()
    {
        var json = Synthetic(1, true, string.Join(",",
            Attr(177, "Wear_Leveling_Count", 94, 112, 0),
            Attr(241, "Total_LBAs_Written", 99, 1_953_125_000L),
            Attr(174, "Unexpect_Power_Loss_Ct", 100, 7),
            Attr(192, "Power-Off_Retract_Count", 100, 99),
            Attr(232, "Available_Reservd_Space", 100, 0, 10)));

        var s = AtaSmartParser.Parse("dev", json)!.Snapshot;

        Assert.Equal(6, s.PercentUsed);
        Assert.Equal(1_953_125_000L * 512, s.TotalBytesWritten);
        Assert.Equal(7, s.UnsafeShutdowns);        // 174 preferred over 192
        Assert.Equal(100, s.AvailableSpare);
        Assert.Equal(10, s.SpareThreshold);
    }

    [Fact]
    public void Parse_RotationalDrive_IgnoresAttributesThatOnlyMeanWearOnSsds()
    {
        // Attribute 231 is a temperature on several HDD families; a rotation rate marks the drive rotational.
        var json = Synthetic(7200, true, string.Join(",",
            Attr(231, "Temperature_Celsius", 40, 40),
            Attr(5, "Reallocated_Sector_Ct", 100, 8, 36),
            Attr(197, "Current_Pending_Sector", 100, 2)));

        var result = AtaSmartParser.Parse("dev", json)!;

        Assert.Equal(DriveMedia.Rotational, result.Media);
        Assert.Equal(0, result.Snapshot.PercentUsed);
        Assert.Equal(10, result.Snapshot.MediaErrors);   // remapped + pending sectors
    }

    [Fact]
    public void Parse_FailingSmartStatus_RaisesReliabilityCriticalWarning()
    {
        var json = Synthetic(1, false, Attr(5, "Reallocated_Sector_Ct", 1, 3000, 36, "now"));
        Assert.Equal(0x04, AtaSmartParser.Parse("dev", json)!.Snapshot.CriticalWarningFlags);
    }

    [Fact]
    public void Parse_RunningSelfTest_ReportsProgress()
    {
        var json = Synthetic(1, true, Attr(9, "Power_On_Hours", 100, 1)).Replace(
            "\"power_cycle_count\"",
            "\"ata_smart_data\": { \"self_test\": { \"status\": { \"value\": 249 } } }, \"power_cycle_count\"");

        var s = AtaSmartParser.Parse("dev", json)!.Snapshot;

        Assert.Equal("inprogress", s.SelfTestStatus);
        Assert.Equal(90, s.SelfTestPercentRemaining);
    }

    [Fact]
    public void Parse_NvmeOrEmptyOutput_ReturnsNull()
    {
        Assert.Null(AtaSmartParser.Parse("dev", "{\"nvme_smart_health_information_log\": {}}"));
        Assert.Null(AtaSmartParser.Parse("dev", "not json"));
    }

    [Fact]
    public void FindAccessError_SurfacesPermissionFailure()
    {
        const string json = """{"smartctl":{"messages":[{"string":"Smartctl open device: /dev/sdb [SAT] failed: Permission denied","severity":"error"}]}}""";
        Assert.Contains("Permission denied", AtaSmartParser.FindAccessError(json));
        Assert.Null(AtaSmartParser.FindAccessError("""{"smartctl":{"messages":[{"string":"x","severity":"warning"}]}}"""));
    }

    [Fact]
    public void LinkSummary_DescribesTransportAndMedia()
    {
        Assert.Equal("USB SSD", new NvmeDeviceInfo { Protocol = DriveProtocol.Ata, Transport = "USB", Media = DriveMedia.SolidState }.LinkSummary);
        Assert.Equal("SATA HDD", new NvmeDeviceInfo { Protocol = DriveProtocol.Ata, Transport = "SATA", Media = DriveMedia.Rotational }.LinkSummary);
        Assert.Equal("SATA drive", new NvmeDeviceInfo { Protocol = DriveProtocol.Ata, Transport = "SATA", Media = DriveMedia.Unknown }.LinkSummary);
    }

    [Fact]
    public void RatedTbwEstimator_RotationalDriveHasNoEnduranceRatingUnlessOverridden()
    {
        var hdd = new NvmeDeviceInfo { DeviceId = "hdd", Protocol = DriveProtocol.Ata, Media = DriveMedia.Rotational, CapacityBytes = 4_000_000_000_000L };
        var settings = new DaemonSettings();
        Assert.Equal(0, RatedTbwEstimator.Estimate(hdd, null, settings).RatedTbwBytes);

        settings.CustomRatedTbwTb["hdd"] = 550;
        Assert.Equal(550_000_000_000_000L, RatedTbwEstimator.Estimate(hdd, null, settings).RatedTbwBytes);
    }

    [Fact]
    public void DiscoverLinux_ListsPhysicalAtaDisksAndSkipsVirtualRemovableAndNvme()
    {
        var root = Path.Combine(Path.GetTempPath(), $"sentinel-sysblock-{Guid.NewGuid():N}");
        var sys = Path.Combine(root, "block");
        var udev = Path.Combine(root, "udev");
        Directory.CreateDirectory(udev);
        try
        {
            void Disk(string name, string size, string removable, string rotational, bool hasDevice = true)
            {
                var d = Path.Combine(sys, name);
                Directory.CreateDirectory(Path.Combine(d, "queue"));
                if (hasDevice)
                {
                    Directory.CreateDirectory(Path.Combine(d, "device"));
                }

                File.WriteAllText(Path.Combine(d, "size"), size);
                File.WriteAllText(Path.Combine(d, "removable"), removable);
                File.WriteAllText(Path.Combine(d, "queue", "rotational"), rotational);
                File.WriteAllText(Path.Combine(d, "dev"), $"8:{name.Length}");
            }

            Disk("sda", "1953525168", "0", "0");
            Disk("sdb", "7814037168", "0", "1");
            Disk("sdc", "62500000", "1", "0");        // USB flash stick
            Disk("loop0", "2048", "0", "1", hasDevice: false);
            Disk("nvme0n1", "2000409264", "0", "0");
            File.WriteAllText(Path.Combine(udev, "b8:3"),
                "E:ID_MODEL=Samsung_SSD_860_EVO_1TB\nE:ID_SERIAL_SHORT=S3Z9NB0K123456\nE:ID_REVISION=RVT04B6Q\nE:ID_BUS=ata\n");

            var devices = AtaDeviceDiscovery.DiscoverLinux(sys, udev);

            Assert.Equal(["sda", "sdb"], devices.Select(d => d.BlockDeviceName));
            var sda = devices[0];
            Assert.Equal(DriveProtocol.Ata, sda.Protocol);
            Assert.Equal("Samsung SSD 860 EVO 1TB", sda.Model);
            Assert.Equal("S3Z9NB0K123456", sda.SerialNumber);
            Assert.Equal("SATA", sda.Transport);
            Assert.Equal(DriveMedia.SolidState, sda.Media);
            Assert.Equal(1953525168L * 512, sda.CapacityBytes);
            Assert.Equal(DriveMedia.Rotational, devices[1].Media);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
