using System.Diagnostics;

namespace Corral.Core;

/// <summary>Noms des processus en cours (sans extension), pour la détection des logiciels concurrents.</summary>
internal interface IProcessNames
{
    IReadOnlySet<string> Running();
}

/// <summary>Les vrais processus : seulement leurs noms, aucun processus n'est ouvert.</summary>
internal sealed class RunningProcessNames : IProcessNames
{
    public IReadOnlySet<string> Running()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
            using (p)
                try { names.Add(p.ProcessName); }
                catch (InvalidOperationException) { }   // sorti entre la liste et la lecture du nom
        return names;
    }
}

/// <summary>
/// Un autre logiciel pilote-t-il déjà les ventilateurs de la carte graphique (C13) ? Liste fermée : Corral ne fait que
/// constater et refuse alors de piloter ; il n'arrête, ne ferme ni ne désactive jamais un logiciel ou un service.
/// shortcut: MSI Afterburner seul, le seul relevé sur le PC du PDG ; les autres (Precision X1, GPU Tweak, FanControl)
/// attendent que leur nom de processus soit vérifié sur les sites des éditeurs. Services de carte mère : chantier carte mère.
/// </summary>
internal static class FanConflicts
{
    static readonly (string Process, string Name)[] Known =
    {
        ("MSIAfterburner", "MSI Afterburner"),
    };

    /// <summary>Motif lisible pour le premier logiciel concurrent ouvert, ou null.</summary>
    public static string? Detect(IProcessNames processes)
    {
        var running = processes.Running();
        foreach (var (process, name) in Known)
            if (running.Any(r => string.Equals(r, process, StringComparison.OrdinalIgnoreCase)))   // le faux peut être sensible à la casse
                return name + " est ouvert";
        return null;
    }
}
