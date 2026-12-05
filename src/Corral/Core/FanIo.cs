namespace Corral.Core;

/// <summary>Issue d'un appel matériel. Ok = Value renseignée ; les autres issues sont des échecs typés.</summary>
public enum FanCallStatus { Ok, TimedOut, Threw, Refused }

/// <summary>Résultat d'un appel borné dans le temps. Error = l'exception d'origine, renseignée pour Threw.</summary>
public readonly record struct FanCall<T>(FanCallStatus Status, T? Value, Exception? Error = null);

/// <summary>
/// Borne chaque appel à un appareil dans le temps : une fonction native qui ne revient pas ne doit pas figer la boucle.
/// Au premier dépassement l'appareil est marqué bloqué, et plus aucun appel ne part (jusqu'au redémarrage du service).
/// L'appel tourne sur un fil dédié (pas le pool) : un pool saturé ne doit pas produire un faux « bloqué ».
/// shortcut: le fil bloqué est abandonné, on ne peut pas le tuer ; il reste jusqu'à la fin du processus.
/// </summary>
internal sealed class FanIo
{
    /// <summary>Vrai après un dépassement : l'appareil est hors service.</summary>
    public bool Stuck => _stuck;
    volatile bool _stuck; // lu par d'autres fils (surveillant, état) : doit être visible tout de suite

    public FanCall<T> Call<T>(Func<T> function, TimeSpan limit)
    {
        // Refus avant tout lancement : un délai nul, négatif, infini ou trop grand ne doit rien démarrer.
        if (limit <= TimeSpan.Zero || limit == Timeout.InfiniteTimeSpan || limit.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "Délai strictement positif et fini requis.");

        if (Stuck)
            return new FanCall<T>(FanCallStatus.Refused, default);

        var task = Task.Factory.StartNew(function, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            if (!task.Wait(limit))
            {
                _stuck = true;
                return new FanCall<T>(FanCallStatus.TimedOut, default);
            }
            return new FanCall<T>(FanCallStatus.Ok, task.Result);
        }
        catch (AggregateException ae)
        {
            // Une exception levée par la fonction : échec typé, le service ne plante pas ; on garde l'exception d'origine.
            return new FanCall<T>(FanCallStatus.Threw, default, ae.InnerException ?? ae);
        }
    }
}
