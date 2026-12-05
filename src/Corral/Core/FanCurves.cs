namespace Corral.Core;

/// <summary>Préréglages de ventilation (étude, section 5). La table est fermée : rien de libre n'en sort.</summary>
public enum FanPreset { Quiet, Balanced, Performance, FullSpeed }

/// <summary>
/// Courbe température (°C) → vitesse (%), interpolée linéairement. Sous le premier point, la vitesse reste à ce point
/// (c'est le plancher) ; au-dessus du dernier, 100 %. Calcul pur, sans matériel.
/// </summary>
public static class FanCurves
{
    /// <summary>Baisse de température sous laquelle la vitesse ne change pas (une hausse, elle, est suivie tout de suite).</summary>
    public const double HysteresisC = 3;

    /// <summary>Plancher d'une consigne écrite (%). « Rendre la main » n'est pas une consigne.</summary>
    public const int FloorPercent = 20;

    /// <summary>Seuils de surchauffe sur la température brute (GPU, CPU) : 100 % au-delà, quelle que soit la courbe.</summary>
    public const double GpuOverheatC = 83, CpuOverheatC = 85;

    /// <summary>Le 100 % de surchauffe ne se relâche que sous le seuil moins cette marge.</summary>
    public const double OverheatReleaseMarginC = 3;

    // Bornes d'une température plausible : hors de là, le capteur est absent ou faux (étude, section 4).
    // shortcut: bornes à valider sur la machine du PDG, à resserrer si les capteurs le permettent
    public const double MinValidC = 1, MaxValidC = 120;

    static readonly Dictionary<FanPreset, (double Temp, int Percent)[]> Points = new()
    {
        [FanPreset.Quiet] = new[] { (40.0, 20), (55.0, 30), (65.0, 45), (75.0, 70), (85.0, 100) },
        [FanPreset.Balanced] = new[] { (40.0, 30), (55.0, 40), (65.0, 60), (75.0, 85), (85.0, 100) },
        [FanPreset.Performance] = new[] { (35.0, 50), (50.0, 70), (60.0, 90), (70.0, 100) },
    };

    /// <summary>Vrai si la température peut venir d'un vrai capteur.</summary>
    public static bool IsPlausible(double tempC) => tempC >= MinValidC && tempC <= MaxValidC;

    /// <summary>
    /// Vitesse visée (%) pour une température. Null si la température n'est pas plausible : l'appelant rend alors
    /// la main au mode automatique, jamais une valeur figée. Plein régime vaut 100 % quelle que soit la température.
    /// </summary>
    public static int? PercentAt(FanPreset preset, double tempC)
    {
        if (preset == FanPreset.FullSpeed)
            return 100;
        if (!IsPlausible(tempC))
            return null;

        var pts = Points[preset];
        if (tempC <= pts[0].Temp)
            return pts[0].Percent;
        for (int i = 1; i < pts.Length; i++)
        {
            if (tempC <= pts[i].Temp)
            {
                var (t0, p0) = pts[i - 1];
                var (t1, p1) = pts[i];
                return (int)Math.Round(p0 + (p1 - p0) * (tempC - t0) / (t1 - t0), MidpointRounding.AwayFromZero);
            }
        }
        return pts[^1].Percent;
    }
}

/// <summary>
/// Suit une courbe avec hystérésis : une hausse de température recalcule tout de suite ; une baisse n'est suivie
/// que si elle atteint <see cref="FanCurves.HysteresisC"/> depuis la dernière température calculée. Une température
/// non plausible remet l'état à zéro.
/// </summary>
public sealed class FanCurveFollower
{
    readonly FanPreset _preset;
    double? _lastTemp;
    int? _percent;

    public FanCurveFollower(FanPreset preset) => _preset = preset;

    /// <summary>Vitesse à appliquer (%), ou null si la température n'est pas plausible (retour au mode automatique).</summary>
    public int? Update(double tempC)
    {
        if (_preset == FanPreset.FullSpeed)
            return 100;
        if (!FanCurves.IsPlausible(tempC))
        {
            _lastTemp = null;
            _percent = null;
            return null;
        }
        // Tolérance de 1e-9 : une soustraction flottante peut rendre 2,99999… pour une baisse de 3 °C.
        if (_lastTemp is null || tempC > _lastTemp.Value || _lastTemp.Value - tempC >= FanCurves.HysteresisC - 1e-9)
        {
            _lastTemp = tempC;
            _percent = FanCurves.PercentAt(_preset, tempC);
        }
        return _percent;
    }
}
