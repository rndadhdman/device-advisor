using System.IO;

namespace DeviceAdvisor.Services.Installer;

/// <summary>
/// The Installer's test mode, for the self-test and --screenshots only: WinGet may only read, Task Scheduler is never
/// touched, and auto-update lives under <see cref="Folder"/> instead of Program Files and LocalAppData. It is an
/// in-process switch that only those two modes turn on. It is deliberately not taken from environment variables: an
/// elevated Device Advisor (or SYSTEM's task) inherits HKCU\Environment, which the signed-in account can write, so an
/// environment switch would let that account move the "machine" folder somewhere it controls or make Turn off report
/// success while the real tasks stay.
/// </summary>
internal static class InstallerTestMode
{
    public static string? Folder { get; private set; }

    public static bool Active => Folder is not null;

    public static void Enter(string folder) => Folder = Path.GetFullPath(folder);

    public static void Leave() => Folder = null;
}
