using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Moltaro.Work.Measurements;

// The machine the program runs on, as the head of each block names it: the processor, the system and the .NET runtime,
// never the host's name.
internal static class MachineDescription
{
    public static string Processor => $"{ReadProcessorName()}, {Environment.ProcessorCount} logical processors";

    public static string System => $"{RuntimeInformation.OSDescription}, {RuntimeInformation.OSArchitecture}";

    public static string Runtime => RuntimeInformation.FrameworkDescription;

    // The processor's name as the system reports it: on Windows from the registry, on Linux from /proc/cpuinfo, and
    // elsewhere only its architecture.
    private static string ReadProcessorName()
    {
        if (OperatingSystem.IsWindows())
        {
            using RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");

            if (key?.GetValue("ProcessorNameString") is string name)
            {
                return name.Trim();
            }
        }

        if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
        {
            string? model = File.ReadLines("/proc/cpuinfo").FirstOrDefault(line => line.StartsWith("model name", StringComparison.Ordinal));

            if (model is not null)
            {
                return model[(model.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim();
            }
        }

        return RuntimeInformation.ProcessArchitecture.ToString();
    }
}
