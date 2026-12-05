using System.Collections.Concurrent;
using Corral.Core;

namespace Corral.Tests;

/// <summary>
/// Faux appareil de ventilation : journal d'appels ordonné, réponses programmables, panne, blocage sur un événement.
/// Aucun test ne parle au matériel : tout passe par ici.
/// </summary>
internal sealed class FakeFanDevice : IFanDevice
{
    /// <summary>Appels reçus, dans l'ordre. Un appel est journalisé avant d'être bloqué ou en panne. Sûr entre fils.</summary>
    public ConcurrentQueue<string> Journal { get; } = new();

    /// <summary>Levé dès qu'un appel entre dans le faux : les tests attendent cet événement au lieu d'un délai.</summary>
    public ManualResetEventSlim AppelDemarre { get; } = new(false);

    /// <summary>Levé quand un appel sort de sa barrière (blocage ou panne compris).</summary>
    public ManualResetEventSlim AppelTermine { get; } = new(false);

    public string? OpenResult { get; set; }
    public int Floor { get; set; } = FanCurves.FloorPercent;
    public IReadOnlyList<FanOrigin>? Origins { get; set; } = new[] { new FanOrigin(FanDeviceKind.Gpu, 0, FanOriginMode.Automatic, 0) };
    public FanSample? Reading { get; set; }
    public bool SetPercentResult { get; set; } = true;
    public bool RestoreResult { get; set; } = true;

    /// <summary>Si renseignée, chaque appel la lève (pilote en panne).</summary>
    public Exception? Fault { get; set; }

    /// <summary>Si renseigné, chaque appel attend cet événement avant de répondre (pilote bloqué).</summary>
    public ManualResetEventSlim? Gate { get; set; }

    /// <summary>Si renseigné, seuls les appels dont le nom commence par ce texte attendent Gate (ex. « SetPercent »).</summary>
    public string? GateCall { get; set; }

    /// <summary>Appelé au début de chaque SetPercent, avant tout blocage : un test y vérifie l'état du monde au moment d'écrire.</summary>
    public Action<int>? OnSetPercent { get; set; }

    /// <summary>Origines reçues par le dernier Restore (null = « état le plus sûr »).</summary>
    public IReadOnlyList<FanOrigin>? LastRestoreOrigins { get; private set; }

    /// <summary>Nombre de restaurations demandées.</summary>
    public int RestoreCount { get; private set; }

    public bool Disposed { get; private set; }

    void Enter(string appel)
    {
        Journal.Enqueue(appel);
        AppelDemarre.Set();
        try
        {
            if (GateCall is null || appel.StartsWith(GateCall, StringComparison.Ordinal))
                Gate?.Wait();
            if (Fault is not null)
                throw Fault;
        }
        finally
        {
            AppelTermine.Set();
        }
    }

    public string? Open()
    {
        Enter("Open");
        return OpenResult;
    }

    public IReadOnlyList<FanOrigin>? ReadOrigins()
    {
        Enter("ReadOrigins");
        return Origins;
    }

    public FanSample? Sample()
    {
        Enter("Sample");
        return Reading;
    }

    public bool SetPercent(int percent)
    {
        // Journalisé même hors bornes : le test voit la demande refusée, pas seulement l'absence d'écriture.
        OnSetPercent?.Invoke(percent);
        Enter($"SetPercent:{percent}");
        return percent is >= 0 and <= 100 && SetPercentResult;
    }

    public bool Restore(IReadOnlyList<FanOrigin>? origins)
    {
        Enter("Restore");
        LastRestoreOrigins = origins;
        RestoreCount++;
        return RestoreResult;
    }

    public void Dispose()
    {
        Journal.Enqueue("Dispose");
        Disposed = true;
    }
}
