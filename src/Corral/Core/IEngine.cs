using System.Diagnostics;
using Corral.Models;

namespace Corral.Core;

/// <summary>
/// Ce que l'interface attend du moteur : le moteur local (<see cref="Engine"/>, exe portable)
/// ou le service Windows joint par pipe (<see cref="Corral.Service.RemoteEngine"/>, installation MSI).
/// </summary>
public interface IEngine
{
    event Action<EngineSnapshot>? SnapshotReady;
    event Action<IReadOnlyList<string>, double>? ProBalanceActed;
    event Action<bool, string?>? GameModeChanged;
    event Action<string, string>? Notification;

    string? KeepAwakeReason { get; }
    bool GameModeManual { get; }

    void Start();
    void Stop();
    void UpdateSettings(Settings settings);
    void SetPaused(bool value);
    void SetGameMode(bool enabled);
    /// <summary>Applique un profil de refroidissement (« Aucun » rend le plan de l'utilisateur).</summary>
    void SetCooling(CoolingProfile profile);
    /// <summary>Change la priorité une fois ; renvoie un message d'erreur ou null.</summary>
    string? SetPriorityOnce(int pid, string name, ProcessPriorityClass priority);
    void CleanMemoryNow();

    /// <summary>Choix de ventilation : seul le service installé pilote les ventilateurs, le moteur local n'en fait rien.</summary>
    void SetFan(FanChoice choice) { }

    /// <summary>État du pilotage des ventilateurs vu par le service ; jamais levé par le moteur local.</summary>
    event Action<FanView>? FanStateChanged { add { } remove { } }
}

/// <summary>Pilotage des ventilateurs tel que l'interface l'affiche. Known = faux tant que le service n'a rien dit (ou après une coupure).</summary>
public sealed record FanView(bool Known, FanChoice Choice, bool Active, string Reason)
{
    public static readonly FanView Unknown = new(false, FanChoice.Off, false, "");
}

/// <summary>Où l'interface enregistre la configuration : fichier local, ou service.</summary>
public interface ISettingsStore
{
    /// <summary>Dossier des fichiers propres à l'utilisateur (statistiques, journal de l'interface).</summary>
    string ConfigDirectory { get; }
    void Save(Settings settings);
    /// <summary>Appelé quand l'utilisateur modifie ses réglages (lève la protection d'un fichier illisible).</summary>
    void ConfirmUserEdit() { }
}
