using Corral.Core;

namespace Corral.Tests;

/// <summary>
/// Faux appareil de ventilation : journal d'appels ordonné, réponses programmables, panne, blocage sur un événement.
/// Aucun test ne parle au matériel : tout passe par ici.
/// </summary>
internal sealed class FakeFanDevice : IFanDevice
{
    /// <summary>Appels reçus, dans l'ordre. Un appel est journalisé avant d'être bloqué ou en panne.</summary>
    public List<string> Journal { get; } = new();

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
        Journal.Add(appel);
        Gate?.Wait();
        if (Fault is not null)
            throw Fault;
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
        Enter($"SetPercent:{percent}");
        return SetPercentResult;
    }

    public bool Restore(IReadOnlyList<FanOrigin>? origins)
    {
        Enter("Restore");
        RestoreCount++;
        return RestoreResult;
    }

    public void Dispose()
    {
        Journal.Add("Dispose");
        Disposed = true;
    }
}
