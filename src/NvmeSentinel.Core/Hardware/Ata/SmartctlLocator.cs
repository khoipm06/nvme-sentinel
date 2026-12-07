using System.Runtime.InteropServices;

namespace NvmeSentinel.Core.Hardware.Ata;

public static class SmartctlLocator
{
    private const string OverrideVariable = "NVME_SENTINEL_SMARTCTL";
    private const string WindowsDefault = @"C:\Program Files\smartmontools\bin\smartctl.exe";

    /// <summary>Explicit override, then the default smartmontools install path on Windows, then PATH lookup.</summary>
    public static string Executable
    {
        get
        {
            var overridePath = Environment.GetEnvironmentVariable(OverrideVariable);
            if (!string.IsNullOrWhiteSpace(overridePath))
            {
                return overridePath;
            }

            return RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && File.Exists(WindowsDefault) ? WindowsDefault : "smartctl";
        }
    }
}
