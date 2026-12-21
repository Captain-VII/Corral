namespace Corral.Core;

/// <summary>Profil de refroidissement choisi dans le menu. « Aucun » rend le plan d'origine de l'utilisateur.</summary>
public enum CoolingProfile { None, Quiet, Balanced, Performance }

/// <summary>
/// Trois plans d'alimentation dédiés (un par profil), aux GUID fixes. Le plan de l'utilisateur n'est jamais modifié :
/// on crée nos propres plans, puis on pose nos réglages. La table est fermée : aucune valeur libre ne va à powercfg.
/// </summary>
public static class CoolingPlans
{
    static readonly Guid Processor = Guid.Parse("54533251-82be-4824-96c1-47b60b740d00");
    /// <summary>Réglages posés, dans l'ordre des valeurs de chaque profil.</summary>
    static readonly Guid[] Settings =
    {
        Guid.Parse("94d3a615-a899-4ac5-ae2b-e4d8f634367f"), // SYSCOOLPOL : refroidissement passif ou actif
        Guid.Parse("bc5038f7-23e0-4960-96da-33abaf5935ec"), // PROCTHROTTLEMAX : fréquence maximale, en %
        Guid.Parse("893dee8e-2bef-41e0-89c6-b55d0929964c"), // PROCTHROTTLEMIN : fréquence minimale, en %
        Guid.Parse("be337238-0d82-4146-a960-4f3749d470c7"), // PERFBOOSTMODE : boost du processeur
    };

    /// <summary>Plan « Utilisation normale » de Windows : source quand l'utilisateur n'en a pas mémorisé.</summary>
    public static readonly Guid WindowsBalanced = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");

    sealed record Profile(Guid Plan, string Name, int[] Values);

    static readonly Dictionary<CoolingProfile, Profile> Profiles = new()
    {
        [CoolingProfile.Quiet] = new(Guid.Parse("e330d5b3-34ef-4d64-b712-685d1754ded0"), "Corral Silencieux", new[] { 0, 80, 5, 0 }),
        [CoolingProfile.Balanced] = new(Guid.Parse("d09d2aa0-187a-4824-8744-915c033b4a67"), "Corral Équilibré", new[] { 1, 100, 5, 3 }),
        [CoolingProfile.Performance] = new(Guid.Parse("7a95fca1-6a6a-43d8-a602-2ec83f4dfa29"), "Corral Performance", new[] { 1, 100, 50, 2 }),
    };

    /// <summary>Plan Corral du profil, ou null pour « Aucun ».</summary>
    public static Guid? PlanOf(CoolingProfile profile) => profile == CoolingProfile.None ? null : Profiles[profile].Plan;

    /// <summary>Profil dont le plan est le plan actif ; « Aucun » si ce n'est pas un plan Corral.</summary>
    public static CoolingProfile ProfileOf(Guid? active) =>
        Profiles.FirstOrDefault(kv => kv.Value.Plan == active).Key;

    public static bool IsCorralPlan(Guid plan) => Profiles.Values.Any(p => p.Plan == plan);

    /// <summary>
    /// Désinstallation : si un plan Corral est actif, rend celui de l'utilisateur (à défaut, « Utilisation normale »),
    /// puis supprime les plans Corral.
    /// </summary>
    public static void Remove(IPowerPlanApi api, Guid? original)
    {
        var plans = api.Plans().Select(p => p.Id).ToHashSet();
        if (api.GetActive() is { } active && IsCorralPlan(active))
            api.SetActive(original is { } o && plans.Contains(o) ? o : WindowsBalanced);
        foreach (var p in Profiles.Values.Where(p => plans.Contains(p.Plan)))
            api.Delete(p.Plan); // Windows refuse de supprimer un plan resté actif
    }

    /// <summary>
    /// Crée le plan du profil s'il manque (copie de <paramref name="source"/>), puis pose ses valeurs : un plan modifié
    /// à la main est ainsi réparé à chaque application. Renvoie le plan à activer, ou null si powercfg échoue.
    /// </summary>
    public static Guid? Prepare(IPowerPlanApi api, CoolingProfile profile, Guid source)
    {
        if (!Profiles.TryGetValue(profile, out var p))
            return null;
        if (!api.Plans().Any(x => x.Id == p.Plan) && !api.Duplicate(source, p.Plan, p.Name))
            return null;
        for (int i = 0; i < Settings.Length; i++)
            if (!api.SetValue(p.Plan, Processor, Settings[i], p.Values[i]))
                return null;
        return p.Plan;
    }
}
