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
    public IReadOnlyList<FanOrigin>? Origins { get; set; } = new[] { new FanOrigin(FanDeviceKind.Gpu, 0, FanOriginMode.Automatic, 0) };
    public FanSample? Reading { get; set; }
    public bool SetPercentResult { get; set; } = true;
    public bool RestoreResult { get; set; } = true;

    /// <summary>Si renseignée, chaque appel la lève (pilote en panne).</summary>
    public Exception? Fault { get; set; }

    /// <summary>Si renseigné, chaque appel attend cet événement avant de répondre (pilote bloqué).</summary>
    public ManualResetEventSlim? Gate { get; set; }

    /// <summary>Nombre de restaurations demandées.</summary>
    public int RestoreCount { get; private set; }

    public bool Disposed { get; private set; }

    void Enter(string appel)
    {
        Journal.Enqueue(appel);
        AppelDemarre.Set();
        try
        {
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
        Enter($"SetPercent:{percent}");
        return percent is >= 0 and <= 100 && SetPercentResult;
    }

    public bool Restore(IReadOnlyList<FanOrigin>? origins)
    {
        Enter("Restore");
        RestoreCount++;
        return RestoreResult;
    }

    public void Dispose()
    {
        Journal.Enqueue("Dispose");
        Disposed = true;
    }
}
