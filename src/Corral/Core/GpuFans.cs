using System.Runtime.InteropServices;
using System.Text;

namespace Corral.Core;

/// <summary>Carte NVIDIA lue par NVML : nom, température du GPU (°C) et vitesse de chaque ventilateur (%).</summary>
public sealed record GpuReading(string Name, int TempC, IReadOnlyList<int> FanPercents);

/// <summary>Accès à NVML. Une implémentation lève DllNotFoundException ou EntryPointNotFoundException si la bibliothèque manque.</summary>
internal interface INvml
{
    /// <summary>Lecture de la première carte, ou null si NVML ne répond pas ou si la carte n'a pas de valeur plausible.</summary>
    GpuReading? ReadFirst();
}

/// <summary>
/// Lecture seule des ventilateurs et de la température de la carte NVIDIA, via nvml.dll livré avec le pilote.
/// Aucune fonction d'écriture n'est déclarée ici : on ne touche jamais au matériel depuis ce fichier.
/// </summary>
public static class GpuFans
{
    /// <summary>Bornes d'une température plausible (°C) : hors de là, le capteur est absent ou faux.</summary>
    public const double MinValidC = 1, MaxValidC = 120;

    public static bool IsPlausible(double tempC) => tempC >= MinValidC && tempC <= MaxValidC;

    /// <summary>Lit la carte. Renvoie null (« indisponible ») sans lever d'exception si NVML manque ou ne répond pas.</summary>
    public static GpuReading? Read() => Read(new NvmlNative());

    internal static GpuReading? Read(INvml nvml)
    {
        try
        {
            return nvml.ReadFirst();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }
}

internal sealed class NvmlNative : INvml
{
    const uint Success = 0;
    const uint TemperatureGpu = 0; // NVML_TEMPERATURE_GPU
    const int NameLength = 96;

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)] // nvml.dll seulement depuis System32, jamais depuis le dossier de l'exécutable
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
    [DllImport("nvml.dll", CharSet = CharSet.Ansi)]
    static extern uint nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")]
    static extern uint nvmlDeviceGetTemperature(IntPtr device, uint sensor, out uint temp);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")]
    static extern uint nvmlDeviceGetNumFans(IntPtr device, out uint fans);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll")]
    static extern uint nvmlDeviceGetFanSpeed_v2(IntPtr device, uint fan, out uint speed);

    public GpuReading? ReadFirst()
    {
        if (nvmlInit() != Success)
            return null;
        try
        {
            // shortcut: seule la première carte est lue, à élargir si le PC en a plusieurs
            if (nvmlDeviceGetCount(out var count) != Success || count == 0)
                return null;
            if (nvmlDeviceGetHandleByIndex(0, out var device) != Success)
                return null;

            var name = new StringBuilder(NameLength);
            if (nvmlDeviceGetName(device, name, NameLength) != Success)
                return null;
            if (nvmlDeviceGetTemperature(device, TemperatureGpu, out var temp) != Success || !GpuFans.IsPlausible(temp))
                return null;

            if (nvmlDeviceGetNumFans(device, out var fanCount) != Success)
                return null;
            var fans = new List<int>();
            for (uint i = 0; i < fanCount; i++)
            {
                if (nvmlDeviceGetFanSpeed_v2(device, i, out var speed) != Success || speed > 100)
                    return null;
                fans.Add((int)speed);
            }
            return new GpuReading(name.ToString(), (int)temp, fans);
        }
        finally
        {
            nvmlShutdown();
        }
    }
}
