namespace Corral.Core;

/// <summary>
/// Surveillant de la boucle de régulation des ventilateurs (C12). Un fil distinct regarde l'heure du dernier
/// tick terminé ; au-delà de la limite sans battement, il appelle <c>onStall</c> (rendre la main), une seule fois
/// par blocage, puis se réarme quand le battement revient.
/// Il lit le battement par un délégué fourni à la construction : aucune méthode ne reçoit un battement de
/// l'extérieur (jamais l'interface). Il couvre une boucle bloquée, pas un arrêt brutal du processus.
/// </summary>
internal sealed class FanWatchdog : IDisposable
{
    readonly Func<DateTime> _lastBeat;
    readonly Func<DateTime> _now;
    readonly Action _onStall;
    readonly TimeSpan _limit;
    readonly TimeSpan _period;
    readonly ManualResetEventSlim _stop = new(false);
    readonly Thread _thread;
    readonly object _gate = new();
    bool _stalled;

    /// <param name="period">Période du fil de fond (1 s par défaut ; réduite seulement par les tests).</param>
    public FanWatchdog(Func<DateTime> lastBeat, Func<DateTime> now, Action onStall, TimeSpan limit, TimeSpan? period = null)
    {
        _lastBeat = lastBeat;
        _now = now;
        _onStall = onStall;
        _limit = limit;
        _period = period ?? TimeSpan.FromSeconds(1);
        _thread = new Thread(Run) { IsBackground = true, Name = "Corral.FanWatchdog" };
        _thread.Start();
    }

    /// <summary>Vrai si le fil de fond tourne encore.</summary>
    internal bool IsRunning => _thread.IsAlive;

    /// <summary>Un contrôle : appelle <c>onStall</c> si le dernier battement a plus de <c>limit</c> et que ce blocage n'a pas encore été signalé.</summary>
    public void Check()
    {
        lock (_gate)
        {
            bool late;
            try { late = _now() - _lastBeat() > _limit; }
            catch (Exception ex) { Log.Error("Surveillant des ventilateurs : battement illisible", ex); late = true; } // on ne peut plus garantir la boucle : rendre la main
            if (!late)
            {
                _stalled = false; // le battement est revenu : prêt pour un nouveau blocage
                return;
            }
            if (_stalled) return;
            _stalled = true; // marqué avant l'appel : un onStall qui échoue ne sera pas rejoué en boucle
            _onStall();
        }
    }

    void Run()
    {
        while (!_stop.Wait(_period))
        {
            try { Check(); }
            catch { /* un délégué en échec ne doit pas tuer le surveillant */ }
        }
    }

    public void Dispose()
    {
        _stop.Set();
        // Pas de Join depuis le fil lui-même (Dispose appelé dans onStall) : on attendrait sa propre fin.
        if (Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(2));
    }
}
