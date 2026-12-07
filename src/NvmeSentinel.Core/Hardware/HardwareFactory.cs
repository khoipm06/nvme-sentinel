using System.Runtime.InteropServices;
using NvmeSentinel.Core.Hardware.Linux;
using NvmeSentinel.Core.Hardware.MacOs;
using NvmeSentinel.Core.Hardware.Windows;

namespace NvmeSentinel.Core.Hardware;

public static class HardwareFactory
{
    public static INvmeProvider CreateNvmeProvider()
    {
        INvmeProvider platform =
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? new WindowsNvmeProvider() :
            RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? new MacOsNvmeProvider() :
            new LinuxNvmeProvider();

        return new MultiProtocolProvider(platform);
    }

    public static IProcessIoTracker CreateProcessTracker()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return new WindowsProcessIoTracker();
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return new MacOsProcessIoTracker();
        }

        return new LinuxProcessIoTracker();
    }
}
