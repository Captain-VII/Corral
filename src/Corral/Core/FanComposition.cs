using System.Diagnostics;
using System.Security.Principal;

namespace Corral.Core;

/// <summary>
/// Assemble le vrai régulateur des ventilateurs du service : carte NVIDIA par NVML, fiche fan.json dans le dossier du
/// service, stratégie relue à chaque tick, logiciels concurrents. Seul le service installé l'appelle (StartService).
/// </summary>
internal static class FanComposition
{
    public static FanRegulator Build(string serviceDirectory, Action<string, string> notify) =>
        new(new GpuFanDevice(new NvmlControlNative()), new FanStateStore(Path.Combine(serviceDirectory, "fan.json")),
            hardwareAllowed: IsInstalledService, disabledByPolicy: Policies.FanControlDisabled, now: () => DateTime.UtcNow,
            notify, conflictProbe: () => FanConflicts.Detect(new RunningProcessNames()));

    /// <summary>Porte C1 : le matériel ne s'ouvre que depuis le service installé (compte SYSTEM, session 0).</summary>
    internal static bool IsInstalledService()
    {
        using var id = WindowsIdentity.GetCurrent();
        using var self = Process.GetCurrentProcess();
        return id.IsSystem && self.SessionId == 0;
    }
}
