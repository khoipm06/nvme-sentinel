using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NvmeSentinel.Core.Models;

namespace NvmeSentinel.Core.Hardware.Ata;

/// <summary>Reads ATA SMART data and drives self-tests through smartctl.</summary>
public static class AtaSmartReader
{
    private static readonly TimeSpan MinPollInterval = TimeSpan.FromSeconds(60);
    private static readonly ConcurrentDictionary<string, (DateTimeOffset At, SmartSnapshot Snapshot)> Cache = new(StringComparer.Ordinal);

    public static string SmartctlTarget(NvmeDeviceInfo device) =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && int.TryParse(device.BlockDeviceName, out var disk)
            ? $"/dev/pd{disk}"
            : device.DevicePath;

    public static async Task<SmartSnapshot?> ReadAsync(NvmeDeviceInfo device, bool forceRefresh, CancellationToken ct)
    {
        if (!forceRefresh && Cache.TryGetValue(device.DeviceId, out var hit) && DateTimeOffset.UtcNow - hit.At < MinPollInterval)
        {
            return CloneForNow(hit.Snapshot);
        }

        // "-n standby" leaves sleeping disks asleep instead of spinning them up for a health poll.
        var json = await SmartctlFallbackParser.RunSmartctlAsync(["-a", "-j", "-n", "standby", SmartctlTarget(device)], ct);
        if (string.IsNullOrWhiteSpace(json))
        {
            device.SmartAccessNote = "smartctl (smartmontools) was not found. Install smartmontools to read SMART data from SATA and USB drives.";
            return null;
        }

        var parsed = AtaSmartParser.Parse(device.DeviceId, json);
        if (parsed is null)
        {
            var error = AtaSmartParser.FindAccessError(json);
            device.SmartAccessNote = error is null
                ? "The drive did not return SMART attributes (it may be in standby or not support SMART)."
                : $"SMART is unavailable for {device.DevicePath}: {error}.";
            return Cache.TryGetValue(device.DeviceId, out var stale) ? CloneForNow(stale.Snapshot) : null;
        }

        device.SmartAccessNote = string.Empty;
        if (parsed.Media != DriveMedia.Unknown)
        {
            device.Media = parsed.Media;
        }

        Cache[device.DeviceId] = (DateTimeOffset.UtcNow, parsed.Snapshot);
        return parsed.Snapshot;
    }

    public static async Task<(bool Ok, string Message)> StartSelfTestAsync(NvmeDeviceInfo device, string testType, CancellationToken ct)
    {
        var smartctlType = testType.Equals("extended", StringComparison.OrdinalIgnoreCase) ? "long" : "short";
        var target = SmartctlTarget(device);

        var (code, output) = await RunAsync(SmartctlLocator.Executable, ["-t", smartctlType, target], ct);
        if (code != 0 && RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            (code, output) = await RunAsync("pkexec", [SmartctlLocator.Executable, "-t", smartctlType, target], ct);
        }

        Cache.TryRemove(device.DeviceId, out _);
        return code == 0
            ? (true, $"Started {smartctlType} self-test on {device.Model}.")
            : (false, string.IsNullOrWhiteSpace(output) ? "Failed to start the self-test." : output.Trim());
    }

    private static SmartSnapshot CloneForNow(SmartSnapshot s)
    {
        var copy = System.Text.Json.JsonSerializer.Deserialize<SmartSnapshot>(System.Text.Json.JsonSerializer.Serialize(s))!;
        copy.TimestampUtc = DateTimeOffset.UtcNow;
        return copy;
    }

    private static async Task<(int Code, string Output)> RunAsync(string file, string[] args, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var a in args)
            {
                psi.ArgumentList.Add(a);
            }

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return (-1, string.Empty);
            }

            var stdout = proc.StandardOutput.ReadToEndAsync(ct);
            var stderr = proc.StandardError.ReadToEndAsync(ct);
            try
            {
                await proc.WaitForExitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw;
            }

            return (proc.ExitCode, await stdout + await stderr);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return (-1, string.Empty);
        }
    }
}
