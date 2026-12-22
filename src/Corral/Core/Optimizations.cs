using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace Corral.Core;

/// <summary>Inactivité de l'utilisateur et demandes d'affichage en cours (vidéo, présentation…).</summary>
public static class Idle
{
    [StructLayout(LayoutKind.Sequential)]
    struct LASTINPUTINFO
    {
        public uint Size;
        public uint Time;
    }

    /// <summary>Temps écoulé depuis la dernière action clavier ou souris.</summary>
    public static TimeSpan UserIdleTime()
    {
        var info = new LASTINPUTINFO { Size = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info))
            return TimeSpan.Zero;
        return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time));
    }

    const int SystemExecutionState = 16;
    const uint ES_DISPLAY_REQUIRED = 0x2;

    /// <summary>Un programme demande que l'écran reste allumé (lecture vidéo, présentation…).</summary>
    public static bool DisplayRequired()
    {
        return CallNtPowerInformation(SystemExecutionState, IntPtr.Zero, 0, out uint state, sizeof(uint)) == 0
               && (state & ES_DISPLAY_REQUIRED) != 0;
    }

    [DllImport("user32.dll")]
    static extern bool GetLastInputInfo(ref LASTINPUTINFO info);

    [DllImport("powrprof.dll")]
    static extern int CallNtPowerInformation(int level, IntPtr input, int inputSize, out uint output, int outputSize);
}

/// <summary>
/// Nettoyage mémoire : vider la liste de veille (cache de fichiers non utilisé, droits administrateur requis)
/// et alléger l'espace de travail des programmes inactifs (leurs pages repartent sur disque si besoin).
/// </summary>
public static class MemoryCleaner
{
    const int SystemMemoryListInformation = 80;
    const int MemoryPurgeStandbyList = 4;

    /// <summary>Vide la liste de veille. Lève <see cref="Win32Exception"/> sans droits suffisants.</summary>
    public static void PurgeStandbyList()
    {
        EnablePrivilege("SeProfileSingleProcessPrivilege");
        int command = MemoryPurgeStandbyList;
        int status = NtSetSystemInformation(SystemMemoryListInformation, ref command, sizeof(int));
        if (status != 0)
            throw new Win32Exception(RtlNtStatusToDosError(status));
    }

    /// <summary>Retire de la RAM les pages non utilisées d'un processus (elles reviennent à la demande).</summary>
    public static void TrimWorkingSet(Process process)
    {
        if (!EmptyWorkingSet(process.Handle))
            throw new Win32Exception();
    }

    static void EnablePrivilege(string name)
    {
        if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token))
            throw new Win32Exception();
        try
        {
            if (!LookupPrivilegeValue(null, name, out long luid))
                throw new Win32Exception();
            var tp = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) || Marshal.GetLastWin32Error() != 0)
                throw new Win32Exception(Marshal.GetLastWin32Error(), Tr("Privilège indisponible (Corral doit tourner en administrateur)", "Privilege unavailable (Corral must run as administrator)"));
        }
        finally
        {
            CloseHandle(token);
        }
    }

    const uint TOKEN_ADJUST_PRIVILEGES = 0x20, TOKEN_QUERY = 0x8, SE_PRIVILEGE_ENABLED = 0x2;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct TOKEN_PRIVILEGES
    {
        public uint Count;
        public long Luid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool LookupPrivilegeValue(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state, int length, IntPtr previous, IntPtr returned);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("ntdll.dll")]
    static extern int NtSetSystemInformation(int infoClass, ref int info, int length);

    [DllImport("ntdll.dll")]
    static extern int RtlNtStatusToDosError(int status);

    [DllImport("psapi.dll", SetLastError = true)]
    static extern bool EmptyWorkingSet(IntPtr process);
}

public enum GpuPreference { Default = 0, PowerSaving = 1, HighPerformance = 2 }

/// <summary>
/// Carte graphique préférée par programme, comme dans Paramètres > Affichage > Graphiques
/// (HKCU\Software\Microsoft\DirectX\UserGpuPreferences, une valeur par chemin d'exe).
/// Corral note les chemins qu'il a réglés et la valeur d'avant, pour la remettre si la règle disparaît.
/// Prend effet au prochain lancement du programme.
/// </summary>
public sealed class GpuPreferences
{
    const string KeyPath = @"Software\Microsoft\DirectX\UserGpuPreferences";
    readonly string? managedFile;
    readonly string keyPath;
    /// <summary>
    /// Chemin réglé par Corral et valeur de registre d'avant (null : aucune).
    /// shortcut: une seule valeur d'avant par programme, celle du premier compte ; à noter par compte si deux comptes règlent le même programme.
    /// </summary>
    readonly Dictionary<string, string?> managed;

    /// <param name="keyPath">Clé de registre (les tests utilisent une clé à part).</param>
    public GpuPreferences(string? managedFile, string keyPath = KeyPath)
    {
        this.managedFile = managedFile;
        this.keyPath = keyPath;
        managed = LoadManaged();
    }

    public IReadOnlyCollection<string> Managed => managed.Keys;

    /// <summary>
    /// Ruche de l'utilisateur visé. Par défaut HKCU ; le service (compte SYSTEM) vise celle de l'utilisateur connecté,
    /// ou null s'il n'y en a pas (rien n'est alors modifié).
    /// </summary>
    public Func<RegistryKey?> Hive { get; set; } = () => Registry.CurrentUser;

    public static string Label(GpuPreference p) => p switch
    {
        GpuPreference.HighPerformance => Tr("Haute performance", "High performance"),
        GpuPreference.PowerSaving => Tr("Économie d'énergie", "Power saving"),
        _ => Tr("Laisser Windows décider", "Let Windows decide"),
    };

    public GpuPreference? Get(string exePath)
    {
        using var hive = Hive();
        using var key = hive?.OpenSubKey(keyPath);
        if (key?.GetValue(exePath) is not string value)
            return null;
        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=');
            if (kv.Length == 2 && kv[0] == "GpuPreference" && int.TryParse(kv[1], out int n) && n is >= 0 and <= 2)
                return (GpuPreference)n;
        }
        return null;
    }

    /// <summary>Règle la préférence (si elle diffère) et note le chemin comme géré par Corral.</summary>
    public bool Set(string exePath, GpuPreference preference)
    {
        if (Get(exePath) == preference && managed.ContainsKey(exePath))
            return false;
        using var hive = Hive();
        if (hive == null)
            return false;
        using var key = hive.CreateSubKey(keyPath);
        var previous = key.GetValue(exePath) as string;
        if (managed.TryAdd(exePath, previous))
            SaveManaged(); // avant l'écriture : après un plantage, la valeur d'avant est connue
        // Windows range d'autres options dans la même valeur (SwapEffectUpgradeEnable…) : on les garde
        var others = (previous ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Where(p => !p.StartsWith("GpuPreference="));
        key.SetValue(exePath, string.Concat(others.Select(p => p + ";")) + $"GpuPreference={(int)preference};");
        return true;
    }

    /// <summary>Remet la valeur d'avant pour les chemins qui ne sont plus visés.</summary>
    public List<string> RemoveExcept(IEnumerable<string> stillWanted)
    {
        var keep = new HashSet<string>(stillWanted, StringComparer.OrdinalIgnoreCase);
        var removed = managed.Keys.Where(p => !keep.Contains(p)).ToList();
        if (removed.Count == 0)
            return removed;
        using var hive = Hive();
        if (hive == null)
            return new(); // personne n'est connecté : rien n'est oublié, ce sera fait plus tard
        using var key = hive.OpenSubKey(keyPath, writable: true);
        foreach (var path in removed)
        {
            if (managed[path] is { } previous)
                key?.SetValue(path, previous);
            else
                key?.DeleteValue(path, throwOnMissingValue: false);
            managed.Remove(path);
        }
        SaveManaged();
        return removed;
    }

    Dictionary<string, string?> LoadManaged()
    {
        try
        {
            if (managedFile != null && File.Exists(managedFile))
            {
                var json = File.ReadAllText(managedFile);
                return json.TrimStart().StartsWith('[') // jusqu'à la 3.9.0 : liste de chemins, sans la valeur d'avant
                    ? JsonSerializer.Deserialize<List<string>>(json)!.ToDictionary(p => p, _ => (string?)null, StringComparer.OrdinalIgnoreCase)
                    : new(JsonSerializer.Deserialize<Dictionary<string, string?>>(json) ?? new(), StringComparer.OrdinalIgnoreCase);
            }
        }
        catch (Exception ex)
        {
            Log.Error("Lecture des préférences GPU gérées", ex);
        }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    void SaveManaged()
    {
        if (managedFile == null)
            return;
        // Fichier temporaire puis remplacement : un fichier abîmé ferait oublier les préférences à retirer
        try
        {
            File.WriteAllText(managedFile + ".tmp", JsonSerializer.Serialize(managed));
            File.Move(managedFile + ".tmp", managedFile, overwrite: true);
        }
        catch (Exception ex) { Log.Error("Enregistrement des préférences GPU gérées", ex); }
    }
}
