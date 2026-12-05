namespace Corral.Core;

/// <summary>Pourquoi le garde-fou a rendu cette décision.</summary>
internal enum FanReason
{
    /// <summary>Plein régime demandé : 100 % quelle que soit la lecture.</summary>
    FullSpeed,
    /// <summary>La courbe du préréglage, sur la plus haute lecture plausible.</summary>
    Curve,
    /// <summary>Une lecture a atteint son seuil de surchauffe : 100 %, verrouillé.</summary>
    Overheat,
    /// <summary>Un tick sans lecture plausible : on garde la décision précédente.</summary>
    SensorHeld,
    /// <summary>Capteur perdu : on rend la main.</summary>
    SensorLost,
    /// <summary>Capteur revenu, mais pas encore 3 bons ticks de suite : on garde la main rendue.</summary>
    Recovering,
}

/// <summary>Une lecture de température et le seuil de surchauffe qui lui est propre (null = absente ou illisible).</summary>
internal sealed record TempReading(double? TempC, double OverheatC);

/// <summary>Décision d'un tick : un pourcentage à écrire, ou null = rendre la main au mode automatique.</summary>
internal sealed record FanDecision(int? Percent, FanReason Reason);

/// <summary>
/// Cerveau pur du pilotage des ventilateurs : plancher, seuils de surchauffe sur la température brute et
/// tolérance aux capteurs aberrants. Ni matériel, ni fichier, ni horloge ; un appel de <see cref="Decide"/> par tick.
/// Pas thread-safe : un seul appelant (la boucle de régulation).
/// Changer de préréglage impose un nouveau <see cref="FanGuard"/> (le verrou de surchauffe est alors effacé).
/// </summary>
internal sealed class FanGuard
{
    /// <summary>Ticks perdus de suite avant de rendre la main.</summary>
    public const int LostTicksBeforeRelease = 2;
    /// <summary>Bons ticks de suite avant de reprendre la main après une perte.</summary>
    public const int GoodTicksToResume = 3;

    readonly FanPreset _preset;
    FanCurveFollower _follower;
    readonly HashSet<int> _locked = new();   // positions des lectures qui ont déclenché la surchauffe
    int? _last;                              // dernière décision chiffrée, gardée au 1er tick perdu
    int _lost, _good;
    bool _released;                          // vrai après 2 ticks perdus, jusqu'à 3 bons ticks de suite

    public FanGuard(FanPreset preset)
    {
        if (!Enum.IsDefined(preset))
            throw new ArgumentOutOfRangeException(nameof(preset));
        _preset = preset;
        _follower = new FanCurveFollower(preset);
    }

    /// <summary>
    /// Décision pour ce tick. Les positions de la liste <paramref name="temps"/> doivent être stables d'un tick à
    /// l'autre (même longueur, même ordre : une lecture absente s'écrit <c>TempC = null</c>, jamais en retirant
    /// l'élément), car le verrou de surchauffe est suivi par position.
    /// </summary>
    public FanDecision Decide(IReadOnlyList<TempReading> temps)
    {
        if (_preset == FanPreset.FullSpeed)
            return new FanDecision(100, FanReason.FullSpeed);

        double? hottest = null;
        for (int i = 0; i < temps.Count; i++)
            if (temps[i].TempC is double t && FanCurves.IsPlausible(t) && (hottest is null || t > hottest))
                hottest = t;

        if (hottest is null)
            return OnLost();

        _lost = 0;
        if (_released)
        {
            if (++_good < GoodTicksToResume)
                return new FanDecision(null, FanReason.Recovering);
            _released = false;   // reprise : page blanche, la lecture de ce tick décide seule
        }

        // Le suiveur reste alimenté pendant le verrou : après la levée, la sortie reste >= la courbe réelle.
        int curve = _follower.Update(hottest.Value) ?? FanCurves.FloorPercent;
        UpdateLock(temps);

        bool hot = _locked.Count > 0;
        _last = Math.Clamp(hot ? 100 : curve, FanCurves.FloorPercent, 100);
        return new FanDecision(_last, hot ? FanReason.Overheat : FanReason.Curve);
    }

    FanDecision OnLost()
    {
        _good = 0;
        if (++_lost < LostTicksBeforeRelease && _last is int keep)
            return new FanDecision(keep, FanReason.SensorHeld);

        // Rien à garder, ou 2e tick perdu : on rend la main et on repart d'une page blanche (verrou effacé).
        _released |= _lost >= LostTicksBeforeRelease;   // un tick perdu pendant la reprise ne l'annule pas
        _last = null;
        _locked.Clear();
        _follower = new FanCurveFollower(_preset);
        return new FanDecision(null, FanReason.SensorLost);
    }

    // Pose le verrou sur toute lecture plausible >= son seuil ; le lève, lecture par lecture, sous seuil - marge.
    // Un seuil non fini (NaN, ±∞) échoue vers le haut : verrou posé, jamais levé.
    // Une lecture devenue illisible garde son verrou (le cas se rouvre avec la carte mère).
    void UpdateLock(IReadOnlyList<TempReading> temps)
    {
        for (int i = 0; i < temps.Count; i++)
        {
            if (temps[i].TempC is not double t || !FanCurves.IsPlausible(t))
                continue;
            double seuil = temps[i].OverheatC;
            if (!double.IsFinite(seuil) || t >= seuil)
                _locked.Add(i);
            else if (t < seuil - FanCurves.OverheatReleaseMarginC)
                _locked.Remove(i);
        }
    }
}
