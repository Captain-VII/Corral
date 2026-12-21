using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Corral.Core;

public sealed record PowerPlanInfo(Guid Id, string Name, bool Active);

public interface IPowerPlanApi
{
    Guid? GetActive();
    bool SetActive(Guid plan);
    // Les méthodes suivantes ont une valeur par défaut : seuls les profils de refroidissement les utilisent.
    IReadOnlyList<PowerPlanInfo> Plans() => Array.Empty<PowerPlanInfo>();
    /// <summary>Copie le plan <paramref name="source"/> sous le GUID <paramref name="plan"/>, puis le renomme.</summary>
    bool Duplicate(Guid source, Guid plan, string name) => false;
    /// <summary>Pose une valeur de réglage, sur secteur et sur batterie.</summary>
    bool SetValue(Guid plan, Guid subgroup, Guid setting, int value) => false;
    bool Delete(Guid plan) => false;
}

/// <summary>Accès aux plans d'alimentation via powercfg.exe.</summary>
public sealed class PowerCfg : IPowerPlanApi
{
    static readonly Regex GuidRegex = new(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
    static readonly Regex ListLine = new(@"(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\s*\((?<name>.*)\)\s*(?<active>\*)?\s*$");

    static PowerCfg() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static IReadOnlyList<PowerPlanInfo> List() => ParseList(Run("/list") ?? "");

    /// <summary>Plans standard de Windows orientés performance, par ordre de préférence.</summary>
    public static readonly Guid[] PerformancePlans =
    {
        Guid.Parse("e9a42b02-d5df-448d-aa00-03f14749eb61"), // Performances optimales
        Guid.Parse("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"), // Performances élevées
    };

    public Guid? GetActive()
    {
        var output = Run("/getactivescheme");
        var m = output == null ? null : GuidRegex.Match(output);
        return m is { Success: true } ? Guid.Parse(m.Value) : null;
    }

    public bool SetActive(Guid plan) => Run($"/setactive {plan}") != null;

    // Arguments typés (Guid, int) : rien de libre ne sort de CoolingPlans
    public IReadOnlyList<PowerPlanInfo> Plans() => List();

    public bool Duplicate(Guid source, Guid plan, string name) =>
        Run($"/duplicatescheme {source} {plan}") != null && Run($"/changename {plan} \"{name}\"") != null;

    public bool SetValue(Guid plan, Guid subgroup, Guid setting, int value) =>
        Run($"/setacvalueindex {plan} {subgroup} {setting} {value}") != null
        && Run($"/setdcvalueindex {plan} {subgroup} {setting} {value}") != null;

    public bool Delete(Guid plan) => Run($"/delete {plan}") != null;

    public static IReadOnlyList<PowerPlanInfo> ParseList(string text)
    {
        var result = new List<PowerPlanInfo>();
        foreach (var line in text.Split('\n'))
        {
            var m = ListLine.Match(line.TrimEnd('\r'));
            if (!m.Success)
                continue;
            var id = Guid.Parse(m.Groups["id"].Value);
            if (result.Any(p => p.Id == id))
                continue; // powercfg liste parfois un plan en double
            result.Add(new PowerPlanInfo(id, m.Groups["name"].Value.Trim(), m.Groups["active"].Success));
        }
        return result;
    }

    static string? Run(string args)
    {
        try
        {
            var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "powercfg.exe"), args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = OemEncoding(),
            };
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(10_000))
            {
                try { p.Kill(); } catch { }
                Log.Warn($"powercfg {args} : délai dépassé");
                return null;
            }
            if (p.ExitCode != 0)
            {
                Log.Warn($"powercfg {args} : code {p.ExitCode} {output.Result.Trim()}");
                return null;
            }
            return output.Result;
        }
        catch (Exception ex)
        {
            Log.Error($"powercfg {args}", ex);
            return null;
        }
    }

    static Encoding OemEncoding()
    {
        try { return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage); }
        catch { return Encoding.Default; }
    }
}

/// <summary>
/// Active le plan demandé tant qu'au moins un processus concerné tourne, puis restaure le plan d'origine.
/// Si plusieurs processus demandent des plans différents, le dernier démarré l'emporte.
/// Le plan d'origine est noté dans un fichier pour être restauré après un plantage.
/// </summary>
public sealed class PowerPlanManager
{
    readonly IPowerPlanApi api;
    readonly string? stateFile;
    readonly List<(ProcKey Key, Guid Plan)> requests = new();
    Guid? original;
    Guid? applied;
    /// <summary>Restauration refusée par Windows : prochain essai (Environment.TickCount64), null si aucune n'est en attente.</summary>
    long? retryAt;

    public PowerPlanManager(IPowerPlanApi api, string? stateFile)
    {
        this.api = api;
        this.stateFile = stateFile;
        // RecoverFromCrash n'a pas réussi : le plan noté reste celui à restaurer, pas le plan actif
        if (ReadState(stateFile) is { } pending)
        {
            original = pending;
            applied = api.GetActive() ?? Guid.Empty;
            Postpone();
        }
    }

    /// <summary>Délai entre deux essais de restauration : powercfg peut bloquer le moteur 10 s à chaque fois.</summary>
    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromMinutes(1);

    void Postpone() => retryAt = Environment.TickCount64 + (long)RetryDelay.TotalMilliseconds;

    public void OnStart(ProcKey key, Guid plan)
    {
        if (requests.Count == 0 && original == null) // après Release, le plan d'origine est déjà connu
        {
            original = api.GetActive();
            if (original == null)
            {
                Log.Warn(Tr("Plan d'alimentation actif introuvable, changement ignoré", "Active power plan not found, change ignored"), LogCategory.Power);
                return;
            }
            WriteState(original.Value);
        }
        requests.Add((key, plan));
        Apply(plan);
    }

    public void OnExit(ProcKey key)
    {
        if (requests.RemoveAll(r => r.Key == key) == 0)
            return;
        if (requests.Count > 0)
            Apply(requests[^1].Plan);
        else
            RestoreAll();
    }

    /// <summary>Un autre demandeur (règle, Mode Jeu) impose déjà un plan.</summary>
    public bool HasRequestsOtherThan(ProcKey key) => requests.Any(r => r.Key != key);

    /// <summary>
    /// Oublie les demandes sans changer de plan : elles vont être refaites (réapplication des règles).
    /// <see cref="Settle"/> restaure ensuite si plus personne n'en demande. Évite un aller-retour de plan, qui fait saccader les jeux.
    /// </summary>
    public void Release() => requests.Clear();

    /// <summary>Plan à restaurer une fois les demandes finies ; null si aucune n'est en cours.</summary>
    public Guid? Original => original;

    /// <summary>
    /// Change le plan à restaurer sans toucher au plan actif : une demande en cours (Mode Jeu) reste prioritaire.
    /// Le fichier d'état est réécrit, pour qu'un plantage restaure aussi le nouveau plan.
    /// </summary>
    public void SetOriginal(Guid plan)
    {
        if (original == null)
            return;
        original = plan;
        if (retryAt != null)
            retryAt = 0; // choix de l'utilisateur pendant une restauration en attente : appliqué au prochain passage
        WriteState(plan);
    }

    /// <summary>Restaure le plan d'origine si plus aucune demande ne tient après <see cref="Release"/>.</summary>
    public void Settle()
    {
        if (requests.Count > 0 || original == null || retryAt > Environment.TickCount64)
            return;
        // Après un échec, l'utilisateur a pu choisir un autre plan lui-même : on n'y touche plus
        if (retryAt != null && api.GetActive() is { } active && applied != Guid.Empty && active != applied)
            applied = original;
        RestoreAll();
    }

    public void RestoreAll()
    {
        requests.Clear();
        if (original is { } o && applied != null && applied != o)
        {
            if (api.SetActive(o))
                Log.Info(Tr($"Plan d'alimentation restauré : {o}", $"Power plan restored: {o}"), LogCategory.Power);
            else if (!IsGone(api, o))
            {
                // Plan et fichier gardés : nouvel essai plus tard, ou au prochain démarrage
                Log.Warn(Tr($"Plan d'alimentation non restauré, nouvel essai plus tard : {o}", $"Power plan not restored, will retry later: {o}"), LogCategory.Power);
                Postpone();
                return;
            }
        }
        original = null;
        applied = null;
        retryAt = null;
        DeleteState();
    }

    /// <summary>À appeler au démarrage : restaure le plan laissé par une session précédente qui a planté.</summary>
    public static void RecoverFromCrash(IPowerPlanApi api, string stateFile)
    {
        try
        {
            if (!File.Exists(stateFile))
                return;
            if (ReadState(stateFile) is { } plan)
            {
                if (api.SetActive(plan))
                    Log.Info(Tr($"Plan d'alimentation d'origine restauré après un arrêt inattendu : {plan}", $"Original power plan restored after an unexpected stop: {plan}"), LogCategory.Power);
                else if (!IsGone(api, plan))
                    return; // fichier gardé : PowerPlanManager réessaiera
            }
            File.Delete(stateFile);
        }
        catch (Exception ex)
        {
            Log.Error("Restauration du plan d'alimentation", ex);
        }
    }

    /// <summary>Le plan n'existe plus : inutile de réessayer. Une liste vide veut dire que powercfg ne répond pas.</summary>
    static bool IsGone(IPowerPlanApi api, Guid plan)
    {
        var plans = api.Plans();
        return plans.Count > 0 && plans.All(p => p.Id != plan);
    }

    static Guid? ReadState(string? file)
    {
        try { return File.Exists(file) && Guid.TryParse(File.ReadAllText(file).Trim(), out var plan) ? plan : null; }
        catch { return null; }
    }

    void Apply(Guid plan)
    {
        if (applied == plan)
            return;
        if (api.SetActive(plan))
        {
            applied = plan;
            Log.Info(Tr($"Plan d'alimentation activé : {plan}", $"Power plan activated: {plan}"), LogCategory.Power);
        }
    }

    void WriteState(Guid plan)
    {
        if (stateFile == null) return;
        try { File.WriteAllText(stateFile, plan.ToString()); } catch (Exception ex) { Log.Error("Écriture état plan", ex); }
    }

    void DeleteState()
    {
        if (stateFile == null) return;
        try { File.Delete(stateFile); } catch { }
    }
}
