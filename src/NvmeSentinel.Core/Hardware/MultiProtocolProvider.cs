using NvmeSentinel.Core.Hardware.Ata;
using NvmeSentinel.Core.Models;

namespace NvmeSentinel.Core.Hardware;

/// <summary>
/// Adds ATA/SATA/USB drives to a platform's native NVMe provider. NVMe devices keep their native
/// path; every other drive is read through ATA SMART attributes.
/// </summary>
public sealed class MultiProtocolProvider(INvmeProvider nvme) : INvmeProvider
{
    public string BackendName => $"{nvme.BackendName} + ATA SMART";

    public async Task<List<NvmeDeviceInfo>> DiscoverDevicesAsync(CancellationToken ct = default)
    {
        var devices = await nvme.DiscoverDevicesAsync(ct);
        var known = devices.Select(d => d.DeviceId).ToHashSet(StringComparer.Ordinal);
        foreach (var ata in await AtaDeviceDiscovery.DiscoverAsync(ct))
        {
            if (known.Add(ata.DeviceId))
            {
                devices.Add(ata);
            }
        }

        return devices;
    }

    public Task<SmartSnapshot?> ReadSmartAsync(NvmeDeviceInfo device, bool forceRefresh = false, CancellationToken ct = default) =>
        device.Protocol == DriveProtocol.Ata
            ? AtaSmartReader.ReadAsync(device, forceRefresh, ct)
            : nvme.ReadSmartAsync(device, forceRefresh, ct);

    public BlockIoCounters ReadLiveBlockCounters(NvmeDeviceInfo device) => nvme.ReadLiveBlockCounters(device);

    public Task<(bool Ok, string Message)> StartSelfTestAsync(NvmeDeviceInfo device, string testType, CancellationToken ct = default) =>
        device.Protocol == DriveProtocol.Ata
            ? AtaSmartReader.StartSelfTestAsync(device, testType, ct)
            : nvme.StartSelfTestAsync(device, testType, ct);
}
