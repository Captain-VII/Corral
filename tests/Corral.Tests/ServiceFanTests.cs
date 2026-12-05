using System.Collections.Concurrent;
using System.Diagnostics;
using Corral.Core;
using Corral.Models;
using Corral.Service;

namespace Corral.Tests;

/// <summary>
/// Pilotage des ventilateurs par le service (M8a, M8b, M9) : vrai tube, vrai RemoteEngine, régulateur sur FakeFanDevice.
/// Aucun test n'ouvre la vraie carte.
/// </summary>
public class ServiceFanTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "CorralSvcFan_" + Guid.NewGuid().ToString("N"));
    readonly string pipe = "CorralFanTest_" + Guid.NewGuid().ToString("N");
    readonly FakeFanDevice faux = new() { Reading = new FanSample(new[] { 60.0 }, new[] { 38 }) };
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public ServiceFanTests()
    {
        Directory.CreateDirectory(dir);
        var s = new Settings(); // le service ne touche à rien d'autre pendant le test
        s.ProBalance.Enabled = false;
        s.GameMode.Automatic = false;
        s.GameMode.PowerPlan = Guid.Empty;
        new RuleStore(Path.Combine(dir, "config.json")).Save(s);
    }

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch { }
    }

    sealed class NoPower : IPowerPlanApi
    {
        public Guid? GetActive() => null;
        public bool SetActive(Guid plan) => true;
    }

    string FanFile => Path.Combine(dir, "fan.json");

    ServiceHost Start(PolicySet? policies = null, bool admin = true, bool withFans = true)
    {
        var host = new ServiceHost(dir, pipe, policies ?? new PolicySet(), powerApi: new NoPower(), isAdmin: _ => admin,
            fanFactory: withFans ? notify => new FanRegulator(faux, new FanStateStore(FanFile), () => true, () => false,
                () => DateTime.UtcNow, notify, () => null) : null);
        host.Start();
        return host;
    }

    sealed class Client : IDisposable
    {
        public readonly RemoteEngine Remote;
        public readonly ConcurrentQueue<FanView> States = new();
        public readonly ConcurrentQueue<string> Notes = new();

        public Client(string pipe)
        {
            Remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
            Remote.FanStateChanged += v => States.Enqueue(v);
            Remote.Notification += (_, m) => Notes.Enqueue(m);
            Remote.Listen();
        }

        public void Dispose() => Remote.Dispose();
    }

    static void Until(Func<bool> condition, string what)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.Elapsed > Timeout) throw new TimeoutException(what);
            Thread.Sleep(50);
        }
    }

    int Writes => faux.Journal.Count(j => j.StartsWith("SetPercent", StringComparison.Ordinal));

    [Fact]
    public void AdministrateurChoisitEtLesVentilateursSuivent()
    {
        using var host = Start();
        using var c = new Client(pipe);
        Until(() => c.States.Any(s => s.Known && s.Choice == FanChoice.Off), "état initial");

        c.Remote.SetFan(FanChoice.Quiet);
        Until(() => Writes == 1, "première écriture");
        Until(() => c.States.Any(s => s.Active && s.Choice == FanChoice.Quiet && s.Reason.Contains("38")), "état actif");
        Assert.True(File.Exists(FanFile)); // fiche d'origine posée avant l'écriture

        c.Remote.SetFan(FanChoice.Off);
        Until(() => faux.RestoreCount == 1, "restauration");
        Until(() => c.States.LastOrDefault() is { Active: false, Choice: FanChoice.Off }, "éteint");
        Assert.False(File.Exists(FanFile));
    }

    [Fact]
    public void CompteStandardRefuseMemeAvecAllowStandardUsers()
    {
        using var host = Start(new PolicySet(AllowStandardUsers: true), admin: false);
        using var c = new Client(pipe);
        Until(() => c.States.Any(s => s.Known), "état reçu par un compte standard");
        c.Remote.SetFan(FanChoice.FullSpeed);
        Until(() => c.Notes.Any(n => n.Contains("administr")), "refus");
        Thread.Sleep(1500); // au moins un tick
        Assert.Empty(faux.Journal);
    }

    [Theory]
    [InlineData(true, false, "verrouillé")]
    [InlineData(false, true, "interdit")]
    public void VerrouEtStrategieRefusent(bool lockSettings, bool disableFans, string motif)
    {
        using var host = Start(new PolicySet(LockSettings: lockSettings, DisableFanControl: disableFans));
        using var c = new Client(pipe);
        c.Remote.SetFan(FanChoice.Quiet);
        Until(() => c.Notes.Any(n => n.Contains(motif)), motif);
        Thread.Sleep(1500);
        Assert.Empty(faux.Journal);
    }

    [Fact]
    public void ChoixHorsEnumerationRefuse()
    {
        using var host = Start();
        using var c = new Client(pipe);
        c.Remote.SetFan((FanChoice)99);
        Until(() => c.Notes.Any(n => n.Contains("inconnu")), "refus");
        c.Remote.SetFan((FanChoice)(-1));
        Thread.Sleep(1500);
        Assert.Empty(faux.Journal);
    }

    [Fact]
    public void SansRegulateurLePilotageEstIndisponible()
    {
        using var host = Start(withFans: false);
        using var c = new Client(pipe);
        Until(() => c.States.Any(s => s.Known && s.Reason.Contains("indisponible")), "indisponible à la connexion");
        c.Remote.SetFan(FanChoice.Quiet);
        Until(() => c.Notes.Any(n => n.Contains("indisponible")), "refus");
    }

    [Fact]
    public void ArretDuServiceRendLaMainEtLeClientPasseAInconnu()
    {
        var host = Start();
        using var c = new Client(pipe);
        c.Remote.SetFan(FanChoice.Performance);
        Until(() => Writes == 1, "engagé");

        host.Dispose();
        Assert.Equal(1, faux.RestoreCount);
        Assert.Equal("Restore", faux.Journal.Where(j => j != "Sample").Last(j => j != "Dispose"));
        Assert.False(File.Exists(FanFile));
        Until(() => c.States.LastOrDefault() is { Known: false }, "état inconnu après la coupure");
    }

    [Fact]
    public void FicheAuDemarrageRestaureeAvantToutEtChoixEteint()
    {
        Assert.True(new FanStateStore(FanFile).Save(new FanState(FanChoice.Quiet, faux.Origins!)));
        using var host = Start();
        Assert.Equal(1, faux.RestoreCount); // dès le constructeur, avant la première connexion
        using var c = new Client(pipe);
        Until(() => c.States.Any(s => s.Known), "état");
        Thread.Sleep(1500);
        Assert.Equal(0, Writes);           // pas de réengagement après un arrêt brutal (D6)
        Assert.False(File.Exists(FanFile));
    }

    [Fact]
    public void VeilleRendLaMainEtLaRepriseReprendLeChoix()
    {
        using var host = Start();
        using var c = new Client(pipe);
        c.Remote.SetFan(FanChoice.Quiet);
        Until(() => Writes == 1, "engagé");

        host.SuspendFans();
        Assert.Equal(1, faux.RestoreCount);
        host.ResumeFans();
        Until(() => Writes == 2, "réengagé après la reprise");
    }

    [Fact]
    public void HorsDuServiceInstalleLaCompositionReelleNOuvreRien()
    {
        Assert.False(FanComposition.IsInstalledService());
        using var reg = FanComposition.Build(dir, (_, _) => { });
        reg.Apply(FanChoice.Quiet);
        reg.Tick();
        Assert.Equal(FanRegulatorState.OutOfService, reg.Status.State);
    }

    [Fact]
    public void LeMsiRelanceLeServiceAuTroisiemeEchecEnCinqSecondes()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(FanRegulatorTests.Source("x"))!, "..", "..", ".."));
        var wxs = File.ReadAllText(Path.Combine(root, "packaging", "Corral.wxs"));
        Assert.Contains("ThirdFailureActionType=\"restart\"", wxs);   // C11 : après un plantage, la fiche est restaurée vite
        Assert.Contains("RestartServiceDelayInSeconds=\"5\"", wxs);
    }

    [Fact]
    public void LeMoteurLocalNePilotePas()
    {
        IEngine local = new Engine(new Settings(), new NoPower(), foregroundPid: () => -1);
        bool raised = false;
        local.FanStateChanged += _ => raised = true;
        local.SetFan(FanChoice.FullSpeed);
        Assert.False(raised);
    }
}
