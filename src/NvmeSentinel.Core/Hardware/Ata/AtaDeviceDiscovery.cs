using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using NvmeSentinel.Core.Models;

namespace NvmeSentinel.Core.Hardware.Ata;

/// <summary>Finds block devices that speak ATA/SCSI SMART (SATA, SAS, USB-SAT) next to the native NVMe path.</summary>
public static class AtaDeviceDiscovery
{
    private static readonly string[] IgnoredBlockPrefixes =
        ["loop", "ram", "zram", "nbd", "dm-", "md", "sr", "fd", "nvme", "mmcblk", "rbd", "drbd", "zd", "vd", "xvd"];

    public static async Task<List<NvmeDeviceInfo>> DiscoverAsync(CancellationToken ct = default)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return await DiscoverWindowsAsync(ct);
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return await DiscoverViaSmartctlScanAsync(ct);
        }

        return DiscoverLinux();
    }

    public static List<NvmeDeviceInfo> DiscoverLinux(string sysBlockDir = "/sys/block", string udevDataDir = "/run/udev/data")
    {
        var devices = new List<NvmeDeviceInfo>();
        if (!Directory.Exists(sysBlockDir))
        {
            return devices;
        }

        foreach (var dir in Directory.GetDirectories(sysBlockDir).OrderBy(d => d, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(dir);
            if (IgnoredBlockPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
            {
                continue;
            }

            // Physical SCSI/ATA disks expose a "device" node; virtual devices do not.
            if (!Directory.Exists(Path.Combine(dir, "device")) || ReadTrimmed(Path.Combine(dir, "removable")) == "1")
            {
                continue;
            }

            long sectors = long.TryParse(ReadTrimmed(Path.Combine(dir, "size")), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0;
            if (sectors <= 0)
            {
                continue;
            }

            var udev = ReadUdevProperties(Path.Combine(udevDataDir, "b" + ReadTrimmed(Path.Combine(dir, "dev"))));
            var model = (udev.GetValueOrDefault("ID_MODEL") ?? ReadTrimmed(Path.Combine(dir, "device", "model")) ?? name).Replace('_', ' ').Trim();
            var serial = udev.GetValueOrDefault("ID_SERIAL_SHORT") ?? name;
            var firmware = udev.GetValueOrDefault("ID_REVISION") ?? ReadTrimmed(Path.Combine(dir, "device", "rev")) ?? string.Empty;

            var viaUsb = udev.Keys.Any(k => k.StartsWith("ID_USB_", StringComparison.Ordinal));
            var transport = viaUsb ? "USB" : (udev.GetValueOrDefault("ID_BUS") ?? "ata") switch
            {
                "ata" => "SATA",
                "scsi" => "SAS",
                var other => other.ToUpperInvariant()
            };

            var rotational = ReadTrimmed(Path.Combine(dir, "queue", "rotational"));
            var media = rotational switch
            {
                "0" => DriveMedia.SolidState,
                // USB bridges report rotational=1 for solid-state drives they cannot identify; defer to SMART.
                "1" when !viaUsb => DriveMedia.Rotational,
                _ => DriveMedia.Unknown
            };

            devices.Add(new NvmeDeviceInfo
            {
                DeviceId = SmartctlFallbackParser.SanitizeId($"{model}_{serial}"),
                Protocol = DriveProtocol.Ata,
                Media = media,
                Transport = transport,
                ControllerName = name,
                BlockDeviceName = name,
                DevicePath = $"/dev/{name}",
                Model = model,
                SerialNumber = serial,
                FirmwareRevision = firmware,
                CapacityBytes = sectors * 512L,
                PowerState = "Active",
                BackendSource = "Sysfs + smartctl"
            });
        }

        return devices;
    }

    private static async Task<List<NvmeDeviceInfo>> DiscoverWindowsAsync(CancellationToken ct)
    {
        var devices = new List<NvmeDeviceInfo>();
        const string script =
            "Get-PhysicalDisk | Where-Object { $_.BusType -ne 'NVMe' -and $_.BusType -ne 'Virtual' -and $_.BusType -ne 'File Backed Virtual' } " +
            "| Select-Object DeviceId,FriendlyName,SerialNumber,FirmwareVersion,Size,BusType,MediaType | ConvertTo-Json -Compress";
        var json = await RunPowerShellAsync(script, ct);
        if (string.IsNullOrWhiteSpace(json))
        {
            return devices;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : [doc.RootElement];
            foreach (var item in items)
            {
                var diskNum = item.TryGetProperty("DeviceId", out var did) ? did.ToString() : "0";
                var model = item.TryGetProperty("FriendlyName", out var fn) ? (fn.GetString() ?? "Drive").Trim() : "Drive";
                var serial = item.TryGetProperty("SerialNumber", out var sn) ? (sn.GetString() ?? diskNum).Trim() : diskNum;
                var firmware = item.TryGetProperty("FirmwareVersion", out var fv) ? (fv.GetString() ?? string.Empty).Trim() : string.Empty;
                long size = item.TryGetProperty("Size", out var sz) && sz.TryGetInt64(out var cap) ? cap : 0;
                var bus = item.TryGetProperty("BusType", out var bt) ? bt.ToString() : string.Empty;
                var mediaType = item.TryGetProperty("MediaType", out var mt) ? mt.ToString() : string.Empty;

                devices.Add(new NvmeDeviceInfo
                {
                    DeviceId = SmartctlFallbackParser.SanitizeId($"{model}_{serial}"),
                    Protocol = DriveProtocol.Ata,
                    Media = mediaType switch
                    {
                        "SSD" => DriveMedia.SolidState,
                        "HDD" => DriveMedia.Rotational,
                        _ => DriveMedia.Unknown
                    },
                    Transport = bus.Equals("ATA", StringComparison.OrdinalIgnoreCase) ? "SATA" : bus.ToUpperInvariant(),
                    ControllerName = $"PhysicalDrive{diskNum}",
                    BlockDeviceName = diskNum,
                    DevicePath = $@"\\.\PhysicalDrive{diskNum}",
                    Model = model,
                    SerialNumber = serial,
                    FirmwareRevision = firmware,
                    CapacityBytes = size,
                    PowerState = "Active",
                    BackendSource = "Windows Storage API + smartctl"
                });
            }
        }
        catch (JsonException)
        {
            // Unparseable inventory: report no ATA drives rather than guessing.
        }

        return devices;
    }

    private static async Task<List<NvmeDeviceInfo>> DiscoverViaSmartctlScanAsync(CancellationToken ct)
    {
        var devices = new List<NvmeDeviceInfo>();
        var json = await SmartctlFallbackParser.RunSmartctlAsync(["--scan-open", "-j"], ct);
        if (string.IsNullOrWhiteSpace(json))
        {
            return devices;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("devices", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return devices;
            }

            foreach (var dev in list.EnumerateArray())
            {
                var type = dev.TryGetProperty("type", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                var path = dev.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrEmpty(path) || type.Contains("nvme", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var infoJson = await SmartctlFallbackParser.RunSmartctlAsync(["-i", "-j", path], ct);
                if (string.IsNullOrWhiteSpace(infoJson))
                {
                    continue;
                }

                using var info = JsonDocument.Parse(infoJson);
                var root = info.RootElement;
                if (!root.TryGetProperty("model_name", out var mn) || mn.GetString() is not { Length: > 0 } model)
                {
                    continue;
                }

                var serial = root.TryGetProperty("serial_number", out var sn) ? sn.GetString()?.Trim() ?? string.Empty : string.Empty;
                var rpm = root.TryGetProperty("rotation_rate", out var rr) && rr.TryGetInt32(out var r) ? r : 0;
                devices.Add(new NvmeDeviceInfo
                {
                    DeviceId = SmartctlFallbackParser.SanitizeId($"{model}_{serial}"),
                    Protocol = DriveProtocol.Ata,
                    Media = rpm == 1 ? DriveMedia.SolidState : rpm > 1 ? DriveMedia.Rotational : DriveMedia.Unknown,
                    Transport = type.Equals("sat", StringComparison.OrdinalIgnoreCase) ? "USB" : "SATA",
                    ControllerName = Path.GetFileName(path),
                    BlockDeviceName = Path.GetFileName(path),
                    DevicePath = path,
                    Model = model.Trim(),
                    SerialNumber = serial,
                    FirmwareRevision = root.TryGetProperty("firmware_version", out var fw) ? fw.GetString()?.Trim() ?? string.Empty : string.Empty,
                    CapacityBytes = root.TryGetProperty("user_capacity", out var uc) && uc.TryGetProperty("bytes", out var b) && b.TryGetInt64(out var cap) ? cap : 0,
                    PowerState = "Active",
                    BackendSource = "smartctl"
                });
            }
        }
        catch (JsonException)
        {
            // Malformed smartctl output yields no devices.
        }

        return devices;
    }

    private static async Task<string?> RunPowerShellAsync(string script, CancellationToken ct)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-NonInteractive");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(script);
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc is null)
            {
                return null;
            }

            var output = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return output;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static Dictionary<string, string> ReadUdevProperties(string path)
    {
        var props = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var line in File.ReadLines(path))
            {
                if (!line.StartsWith("E:", StringComparison.Ordinal))
                {
                    continue;
                }

                var eq = line.IndexOf('=');
                if (eq > 2)
                {
                    props[line[2..eq]] = line[(eq + 1)..];
                }
            }
        }
        catch (IOException)
        {
            // udev database unavailable: fall back to sysfs attributes only.
        }
        catch (UnauthorizedAccessException)
        {
        }

        return props;
    }

    private static string? ReadTrimmed(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
