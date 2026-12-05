using System.Diagnostics;

namespace Corral.Core;

/// <summary>
/// Surveillant de la boucle de régulation des ventilateurs (C12). Un fil distinct regarde l'heure du dernier
/// tick terminé ; au-delà de la limite sans battement, il appelle <c>onStall</c> (rendre la main), une seule fois
/// par blocage, puis se réarme quand le battement revient.
/// Il lit le battement par un délégué fourni à la construction : aucune méthode ne reçoit un battement de
/// l'extérieur (jamais l'interface). Il couvre une boucle bloquée, pas un arrêt brutal du processus.
/// Horloge monotone : <c>lastBeat</c> et <c>now</c> sont des ticks de <c>Stopwatch.GetTimestamp()</c> (voir <see cref="Timestamp"/>).
/// Un réglage de l'heure système ne peut ni masquer un blocage ni en inventer un. L'appelant (M4b, la boucle) doit
/// fournir un <c>lastBeat</c> pris sur cette même source : un battement daté avec <c>DateTime</c> n'aurait aucun sens ici.
/// </summary>
internal sealed class FanWatchdog : IDisposable
{
    readonly Func<long> _lastBeat;
    readonly Func<long> _now;
    readonly Action _onStall;
    readonly long _limitTicks;
    readonly TimeSpan _period;
    readonly ManualResetEventSlim _stop = new(false);
    readonly Thread _thread;
    readonly object _gate = new();
    bool _stalled;

    /// <param name="period">Période du fil de fond (1 s par défaut ; réduite seulement par les tests).</param>
    public FanWatchdog(Func<long> lastBeat, Func<long> now, Action onStall, TimeSpan limit, TimeSpan? period = null)
    {
        // Refus avant de démarrer le fil : un surveillant mal réglé (limite nulle, période infinie) ne doit pas exister.
        ArgumentNullException.ThrowIfNull(lastBeat);
        ArgumentNullException.ThrowIfNull(now);
        ArgumentNullException.ThrowIfNull(onStall);
        var p = period ?? TimeSpan.FromSeconds(1);
        if (limit <= TimeSpan.Zero || limit > TimeSpan.FromDays(1)) throw new ArgumentOutOfRangeException(nameof(limit), limit, "Limite strictement positive (un jour au plus) requise.");
        // Moins d'1 ms : Wait rend la main tout de suite (millisecondes entières) et le fil tournerait à vide.
        if (p < TimeSpan.FromMilliseconds(1) || p.TotalMilliseconds > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(period), p, "Période d'au moins 1 ms et finie requise.");

        _lastBeat = lastBeat;
        _now = now;
        _onStall = onStall;
        _limitTicks = (long)(limit.TotalSeconds * Stopwatch.Frequency);
        _period = p;
        _thread = new Thread(Run) { IsBackground = true, Name = "Corral.FanWatchdog" };
        _thread.Start();
    }

    /// <summary>Horloge monotone à utiliser pour <c>now</c> et pour dater chaque battement.</summary>
    public static long Timestamp() => Stopwatch.GetTimestamp();

    /// <summary>Vrai si le fil de fond tourne encore.</summary>
    internal bool IsRunning => _thread.IsAlive;

    /// <summary>Un contrôle : appelle <c>onStall</c> si le dernier battement a plus de <c>limit</c> et que ce blocage n'a pas encore été signalé.</summary>
    public void Check()
    {
        lock (_gate)
        {
            bool late;
            try { late = _now() - _lastBeat() > _limitTicks; }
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
        // Aucune exception ne doit sortir du fil (elle arrêterait le processus) : ni de l'attente, ni d'un contrôle.
        try
        {
            while (!_stop.Wait(_period))
            {
                try { Check(); }
                catch { /* un délégué en échec ne doit pas tuer le surveillant */ }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Surveillant des ventilateurs : le fil s'arrête", ex);
        }
    }

    public void Dispose()
    {
        _stop.Set();
        // Pas de Join depuis le fil lui-même (Dispose appelé dans onStall) : on attendrait sa propre fin.
        if (Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(2));
    }
}
