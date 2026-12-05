using System.Runtime.InteropServices;

namespace Corral.Core;

/// <summary>
/// Le seul fichier qui déclare les fonctions d'écriture des ventilateurs NVML (tests de sources : FanSourceRulesTests).
/// Liste fermée, vérifiée dans les exports de nvml.dll du pilote 621.40 (mesure 0, 2026-12-05).
/// Utilisé seulement par GpuFanDevice, lui-même ouvert seulement par le service installé (porte du régulateur).
/// </summary>
internal sealed class NvmlControlNative : INvmlControl
{
    const uint TemperatureGpu = 0; // NVML_TEMPERATURE_GPU

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] // nvml.dll seulement depuis System32
    [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")]
    static extern uint nvmlInit();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")]
    static extern uint nvmlShutdown();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetCount_v2")]
    static extern uint nvmlDeviceGetCount(out uint count);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    static extern uint nvmlDeviceGetHandleByIndex(uint index, out IntPtr device);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")]
    static extern uint nvmlDeviceGetTemperature(IntPtr device, uint sensor, out uint temp);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")]
    static extern uint nvmlDeviceGetNumFans(IntPtr device, out uint fans);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")]
    static extern uint nvmlDeviceGetFanSpeed_v2(IntPtr device, uint fan, out uint speed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")]
    static extern uint nvmlDeviceGetFanControlPolicy_v2(IntPtr device, uint fan, out uint policy);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")]
    static extern uint nvmlDeviceGetMinMaxFanSpeed(IntPtr device, out uint min, out uint max);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")]
    static extern uint nvmlDeviceSetFanSpeed_v2(IntPtr device, uint fan, uint speed);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")]
    static extern uint nvmlDeviceSetDefaultFanSpeed_v2(IntPtr device, uint fan);

    public uint Init() => nvmlInit();
    public uint Shutdown() => nvmlShutdown();
    public uint GetCount(out uint count) => nvmlDeviceGetCount(out count);
    public uint GetHandle(uint index, out IntPtr device) => nvmlDeviceGetHandleByIndex(index, out device);
    public uint GetTemperature(IntPtr device, out uint tempC) => nvmlDeviceGetTemperature(device, TemperatureGpu, out tempC);
    public uint GetNumFans(IntPtr device, out uint fans) => nvmlDeviceGetNumFans(device, out fans);
    public uint GetFanSpeed(IntPtr device, uint fan, out uint percent) => nvmlDeviceGetFanSpeed_v2(device, fan, out percent);
    public uint GetFanControlPolicy(IntPtr device, uint fan, out uint policy) => nvmlDeviceGetFanControlPolicy_v2(device, fan, out policy);
    public uint GetMinMaxFanSpeed(IntPtr device, out uint min, out uint max) => nvmlDeviceGetMinMaxFanSpeed(device, out min, out max);
    public uint SetFanSpeed(IntPtr device, uint fan, uint percent) => nvmlDeviceSetFanSpeed_v2(device, fan, percent);
    public uint SetDefaultFanSpeed(IntPtr device, uint fan) => nvmlDeviceSetDefaultFanSpeed_v2(device, fan);
}
