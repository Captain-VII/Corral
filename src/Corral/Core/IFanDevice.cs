namespace Corral.Core;

/// <summary>Famille d'appareil pilotable. Pour l'instant la seule carte graphique NVIDIA.</summary>
public enum FanDeviceKind { Gpu = 0 }

/// <summary>Choix de ventilation demandé par l'utilisateur. Off = fonction éteinte : un message mal formé ne pilote rien.</summary>
public enum FanChoice { Off = 0, Quiet, Balanced, Performance, FullSpeed }

/// <summary>Mode dans lequel un ventilateur se trouvait avant nous. Automatic = la carte gère seule.</summary>
public enum FanOriginMode { Automatic = 0, Manual }

/// <summary>Fiche d'origine d'un ventilateur, rangée avant la première écriture. Que des énumérations et des octets.</summary>
public sealed record FanOrigin(FanDeviceKind Device, byte Index, FanOriginMode Mode, byte Value);

/// <summary>Une lecture : températures brutes (°C, avant tout filtre ; NaN = capteur illisible) et vitesse de chaque ventilateur (%).</summary>
public sealed record FanSample(IReadOnlyList<double> TempsC, IReadOnlyList<int> FanPercents);

/// <summary>
/// Ce que le garde-fou attend d'un appareil de ventilation. Aucune implémentation n'est appelée directement :
/// tout passe par FanIo (délai limite). Les tests utilisent FakeFanDevice.
/// </summary>
/// <remarks>
/// SetPercent accepte 0 à 100. L'implémentation vérifie elle-même : hors de ces bornes elle ne règle rien, renvoie faux
/// et ne lève pas. Elle ne se fie pas à l'appelant.
/// Restore doit marcher sans Open() préalable (Recover() passe avant l'ouverture), être idempotent et ne jamais lever.
/// Le « plus sûr » dépend de la famille : politique par défaut pour la carte graphique, 100 % pour la future carte mère.
/// Renvoie faux = la fiche d'origine est à conserver, pour une nouvelle tentative.
/// Sample peut renvoyer n'importe quel nombre (NaN, infini, valeurs hors 0 à 100) : le consommateur filtre.
/// </remarks>
internal interface IFanDevice : IDisposable
{
    /// <summary>Ouvre l'appareil. Renvoie le motif de refus, ou null si tout est prêt.</summary>
    string? Open();

    /// <summary>Vitesse la plus basse que l'appareil accepte (%), connue après Open. SetPercent ramène dessus ce qui est plus bas.</summary>
    int Floor => FanCurves.FloorPercent;

    /// <summary>Origine de CHAQUE ventilateur, à enregistrer avant la première écriture ; null si elle est inconnue.</summary>
    IReadOnlyList<FanOrigin>? ReadOrigins();

    /// <summary>Lecture courante, ou null si elle n'est pas disponible. Valeurs brutes, à filtrer par le consommateur.</summary>
    FanSample? Sample();

    /// <summary>Règle la vitesse (0 à 100 %) de tous les ventilateurs. Faux hors bornes ou si l'écriture a échoué ; ne lève pas.</summary>
    bool SetPercent(int percent);

    /// <summary>Rend la main à l'origine de chaque ventilateur. Null = l'état le plus sûr pour l'appareil. Faux = fiche à conserver.</summary>
    bool Restore(IReadOnlyList<FanOrigin>? origins);
}
