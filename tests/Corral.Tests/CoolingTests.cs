using Corral.Core;
using Corral.Models;
using Corral.UI;

namespace Corral.Tests;

/// <summary>Faux powercfg : garde les plans connus, les créations et les valeurs posées, sans rien toucher sur le PC.</summary>
internal sealed class FakeCoolingPower : IPowerPlanApi
{
    public Guid Active;
    public readonly List<Guid> Known = new(); // plans listés par powercfg (le plan de l'utilisateur y est)
    public readonly List<Guid> Created = new();
    public readonly List<(Guid Plan, Guid Setting, int Value)> Values = new();

    public Guid? GetActive() => Active;

    public bool SetActive(Guid plan)
    {
        Active = plan;
        return true;
    }

    public IReadOnlyList<PowerPlanInfo> Plans() => Known.Append(Active).Distinct().Select(g => new PowerPlanInfo(g, "", g == Active)).ToList(); // comme powercfg, le plan actif est listé

    public bool Duplicate(Guid source, Guid plan, string name)
    {
        Created.Add(plan);
        Known.Add(plan);
        return true;
    }

    public bool SetValue(Guid plan, Guid subgroup, Guid setting, int value)
    {
        Values.Add((plan, setting, value));
        return true;
    }

    public bool Delete(Guid plan) => plan != Active && Known.Remove(plan);
}

public class CoolingTests
{
    static readonly Guid Balanced = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");
    static readonly Guid High = Guid.Parse("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

    static Guid PlanOf(CoolingProfile p) => CoolingPlans.PlanOf(p)!.Value;

    static Engine NewEngine(FakeCoolingPower api) => new(new Settings(), api, foregroundPid: () => -1);

    [Fact]
    public void PlanIsCreatedOnlyOnFirstChoice()
    {
        var api = new FakeCoolingPower { Active = Balanced, Known = { Balanced } };
        var engine = NewEngine(api);

        engine.SetCooling(CoolingProfile.Quiet);
        engine.SetCooling(CoolingProfile.Quiet);

        Assert.Equal(PlanOf(CoolingProfile.Quiet), Assert.Single(api.Created));
        Assert.Equal(PlanOf(CoolingProfile.Quiet), api.Active);
    }

    [Fact]
    public void ValuesComeFromTheFixedTable()
    {
        var api = new FakeCoolingPower { Active = Balanced, Known = { Balanced } };
        NewEngine(api).SetCooling(CoolingProfile.Performance);

        var plan = PlanOf(CoolingProfile.Performance);
        Assert.Equal(new[] { 1, 100, 50, 2 }, api.Values.Select(v => v.Value));
        Assert.All(api.Values, v => Assert.Equal(plan, v.Plan)); // jamais le plan de l'utilisateur
    }

    [Fact]
    public void NoneRestoresTheUserPlanAndMemorisesIt()
    {
        var api = new FakeCoolingPower { Active = Balanced, Known = { Balanced } };
        var engine = NewEngine(api);
        Guid? persisted = null;
        engine.CoolingOriginalChanged += o => persisted = o;

        engine.SetCooling(CoolingProfile.Quiet);
        Assert.Equal(Balanced, persisted);
        Assert.Equal(PlanOf(CoolingProfile.Quiet), api.Active);

        engine.SetCooling(CoolingProfile.None);
        Assert.Equal(Balanced, api.Active);
    }

    [Fact]
    public void AnUnknownMemorisedPlanIsNeverActivated()
    {
        var api = new FakeCoolingPower { Active = PlanOf(CoolingProfile.Quiet) };
        var engine = new Engine(new Settings { CoolingOriginal = Guid.NewGuid() }, api, foregroundPid: () => -1); // GUID inventé dans config.json
        engine.SetCooling(CoolingProfile.None);
        Assert.Equal(PlanOf(CoolingProfile.Quiet), api.Active);
    }

    [Fact]
    public void ChoosingAProfileDuringAnImposedPlanChangesTheOriginal()
    {
        var file = Path.Combine(Path.GetTempPath(), "corral_cool_" + Guid.NewGuid().ToString("N"));
        var api = new FakeCoolingPower { Active = Balanced, Known = { Balanced } };
        var manager = new PowerPlanManager(api, file);
        var game = new ProcKey(1, "jeu", 1);
        manager.OnStart(game, High);

        manager.SetOriginal(PlanOf(CoolingProfile.Quiet));

        Assert.Equal(High, api.Active); // le Mode Jeu reste prioritaire
        Assert.Equal(PlanOf(CoolingProfile.Quiet).ToString(), File.ReadAllText(file)); // le plan de secours suit
        manager.OnExit(game);
        Assert.Equal(PlanOf(CoolingProfile.Quiet), api.Active);
    }

    [Fact]
    public void ProfileFromActivePlan()
    {
        Assert.Equal(CoolingProfile.Balanced, CoolingPlans.ProfileOf(PlanOf(CoolingProfile.Balanced)));
        Assert.Equal(CoolingProfile.None, CoolingPlans.ProfileOf(Balanced));
        Assert.Equal(CoolingProfile.None, CoolingPlans.ProfileOf(null));
    }

    [Fact]
    public void UninstallGivesThePlanBackAndRemovesCorralPlans()
    {
        var api = new FakeCoolingPower { Active = High };
        api.Known.AddRange(new[] { High, Balanced });
        Guid? original = null;
        var engine = NewEngine(api);
        engine.CoolingOriginalChanged += o => original = o;
        engine.SetCooling(CoolingProfile.Performance);
        engine.SetCooling(CoolingProfile.Quiet);

        CoolingPlans.Remove(api, original);
        Assert.Equal(High, api.Active);
        Assert.Equal(new[] { High, Balanced }, api.Known);

        CoolingPlans.Remove(api, Balanced); // aucun plan Corral actif : on ne touche pas au choix de l'utilisateur
        Assert.Equal(High, api.Active);
    }

    [Fact]
    public void CoolingMenuIsRefusedUnderLockOrForStandardUser()
    {
        var settings = new Settings();
        Assert.True(TrayContext.CoolingAllowed(settings));

        settings.Managed = new List<string> { "Refroidissement" }; // réglage géré : le menu est grisé
        Assert.False(TrayContext.CoolingAllowed(settings));

        settings.Managed = new List<string> { "Mode Jeu" }; // un autre verrou ne touche pas le refroidissement
        Assert.True(TrayContext.CoolingAllowed(settings));

        Policies.StandardUser = true;
        try { Assert.False(TrayContext.CoolingAllowed(new Settings())); }
        finally { Policies.StandardUser = false; }
    }

    [Fact]
    public void GameModeIsRefusedUnderLockOrForStandardUser()
    {
        var settings = new Settings();
        Assert.True(TrayContext.GameModeAllowed(settings));

        settings.Managed = new List<string> { "Mode Jeu" }; // réglage géré : le menu, le raccourci et le bouton sont refusés
        Assert.False(TrayContext.GameModeAllowed(settings));

        settings.Managed = new List<string> { "Refroidissement" }; // un autre verrou ne touche pas le Mode Jeu
        Assert.True(TrayContext.GameModeAllowed(settings));

        Policies.StandardUser = true; // même fichier de tests : pas de course avec CoolingMenuIsRefused…
        try { Assert.False(TrayContext.GameModeAllowed(new Settings())); }
        finally { Policies.StandardUser = false; }
    }
}
