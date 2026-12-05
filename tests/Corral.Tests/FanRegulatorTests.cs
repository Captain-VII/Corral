using System.Collections.Concurrent;
using System.Diagnostics;
using Corral.Core;

namespace Corral.Tests;

/// <summary>
/// FanRegulator (M4b noyau, M4c compléments) : tout passe par FakeFanDevice et une horloge injectée, aucun appel au vrai matériel.
/// Courbe Silencieux : 60 °C = 38 %.
/// </summary>
public class FanRegulatorTests : IDisposable
{
    readonly List<Banc> _bancs = new();

    public void Dispose()
    {
        foreach (var b in _bancs) b.Dispose();
    }

    Banc Nouveau(TimeSpan? limite = null, string? fichier = null)
    {
        var b = new Banc(limite, fichier);
        _bancs.Add(b);
        return b;
    }

    /// <summary>Un régulateur, son faux appareil, un fichier d'état dans un dossier jetable et une horloge à la main.</summary>
    sealed class Banc : IDisposable
    {
        public readonly string Dossier = Path.Combine(Path.GetTempPath(), "corral-fanreg-" + Guid.NewGuid().ToString("N"));
        public readonly string Fichier;
        public readonly FakeFanDevice Faux = new() { Reading = Lecture(60) };
        public readonly FanStateStore Magasin;
        public readonly FanRegulator Reg;
        public readonly ConcurrentQueue<(string, string)> Notifs = new();
        public volatile bool Porte = true, Politique;
        public volatile string? Conflit;
        public int Sondes;
        public DateTime T = new(2026, 1, 1, 12, 0, 0);

        public Banc(TimeSpan? limite, string? fichier)
        {
            Directory.CreateDirectory(Dossier);
            Fichier = fichier ?? Path.Combine(Dossier, "fan.json");
            Magasin = new FanStateStore(Fichier);
            Reg = new FanRegulator(Faux, Magasin, () => Porte, () => Politique, () => T,
                (t, m) => Notifs.Enqueue((t, m)), () => { Interlocked.Increment(ref Sondes); return Conflit; },
                limite ?? TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(1));
        }

        /// <summary>Avance l'horloge de s secondes, puis un tick.</summary>
        public void Tick(double s = 1)
        {
            T = T.AddSeconds(s);
            Reg.Tick();
        }

        public void Ticks(int n) { for (int i = 0; i < n; i++) Tick(); }
        public string[] Appels => Faux.Journal.ToArray();
        public int Nb(string debut) => Appels.Count(a => a.StartsWith(debut, StringComparison.Ordinal));
        public FanStateStatus Fiche => Magasin.Load().Status;

        /// <summary>Demande Silencieux et fait le premier tick : engagé à 38 %.</summary>
        public void Engage()
        {
            Reg.Apply(FanChoice.Quiet);
            Tick();
            Assert.Equal(FanRegulatorState.Active, Reg.Status.State);
        }

        public void Dispose()
        {
            Faux.Gate?.Set();
            Reg.Dispose();
            try { Directory.Delete(Dossier, true); } catch { }
        }
    }

    static FanSample Lecture(double tempC, int vitesse = 38) => new(new[] { tempC }, new[] { vitesse });

    static bool Attend(Func<bool> condition) => SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(5));

    // ------------------------------------------------------------------ M4b : noyau

    [Fact]
    public void ChoixEteintSansFicheNeTouchePasLeMateriel()
    {
        var b = Nouveau();
        b.Ticks(100);
        Assert.Empty(b.Appels);
        Assert.Equal(FanRegulatorState.Inactive, b.Reg.Status.State);
    }

    [Fact]
    public void OrdreOpenOriginesFichierPuisEcriture()
    {
        var b = Nouveau();
        FanStateLoad? vuAuMomentDeLEcriture = null;
        b.Faux.OnSetPercent = _ => vuAuMomentDeLEcriture = b.Magasin.Load();

        b.Engage();

        Assert.Equal(new[] { "Open", "ReadOrigins", "SetPercent:38" }, b.Appels.Where(a => a != "Sample"));
        Assert.Equal(FanStateStatus.Ok, vuAuMomentDeLEcriture!.Value.Status);
        Assert.Equal(b.Faux.Origins, vuAuMomentDeLEcriture.Value.State!.Origins);
        Assert.Equal(FanChoice.Quiet, vuAuMomentDeLEcriture.Value.State.Choice);
    }

    [Fact]
    public void SoixanteTicksATemperatureStableFontUneSeuleEcriture()
    {
        var b = Nouveau();
        b.Reg.Apply(FanChoice.Quiet);
        b.Ticks(60);
        Assert.Equal(1, b.Nb("SetPercent"));
    }

    [Fact]
    public void DixMilleApplyPuisUnTickFontAuPlusUneEcriture()
    {
        var b = Nouveau();
        for (int i = 0; i < 10_000; i++) b.Reg.Apply(i % 2 == 0 ? FanChoice.Quiet : FanChoice.FullSpeed);
        Assert.Empty(b.Appels);   // Apply n'agit pas
        b.Tick();
        Assert.True(b.Nb("SetPercent") <= 1);
    }

    [Fact]
    public void ApplyHorsDeLEnumerationVautEteint()
    {
        var b = Nouveau();
        b.Reg.Apply((FanChoice)99);
        b.Ticks(3);
        Assert.Equal(FanChoice.Off, b.Reg.Choice);
        Assert.Empty(b.Appels);
    }

    [Fact]
    public void PorteRefuseeNeTouchePasLeMateriel()
    {
        var b = Nouveau();
        b.Porte = false;
        b.Reg.Apply(FanChoice.Quiet);
        b.Ticks(3);
        Assert.Empty(b.Appels);
        Assert.Equal(FanRegulatorState.OutOfService, b.Reg.Status.State);
        Assert.Contains("hors du service", b.Reg.Status.Reason);
    }

    [Fact]
    public void StrategiePoseeEnCoursRestaureAuTickSuivantEtEteintLeChoix()
    {
        var b = Nouveau();
        b.Engage();
        b.Politique = true;
        b.Tick();

        Assert.Equal(1, b.Nb("Restore"));
        Assert.Equal(FanChoice.Off, b.Reg.Choice);
        Assert.Equal(FanStateStatus.Absent, b.Fiche);
        b.Politique = false;
        b.Ticks(5);
        Assert.Equal(1, b.Nb("SetPercent"));   // rien ne repart tout seul
    }

    [Fact]
    public void ExceptionDuFauxRestaureEtNeSortPasDuTick()
    {
        var b = Nouveau();
        b.Engage();
        b.Faux.Fault = new InvalidOperationException(new string('x', 500));

        b.Tick();   // ne lève pas

        Assert.Equal(1, b.Nb("Restore"));   // tenté (le faux en panne l'échoue : la fiche reste)
        Assert.Equal(FanRegulatorState.Error, b.Reg.Status.State);
        Assert.True(b.Reg.Status.Reason.Length < 300);   // message coupé, jamais une trace de pile
        Assert.DoesNotContain(" at ", b.Reg.Status.Reason);
        Assert.Equal(FanStateStatus.Ok, b.Fiche);
        Assert.Single(b.Notifs, n => n.Item2.StartsWith("erreur"));
    }

    [Fact]
    public void AppelBloqueMarqueBloqueSansFigerLeTick()
    {
        var b = Nouveau(TimeSpan.FromMilliseconds(200));
        b.Faux.Gate = new ManualResetEventSlim(false);
        b.Reg.Apply(FanChoice.Quiet);

        var chrono = Stopwatch.StartNew();
        b.Tick();
        Assert.True(chrono.ElapsedMilliseconds < 1000, $"tick en {chrono.ElapsedMilliseconds} ms");
        Assert.Equal(FanRegulatorState.Blocked, b.Reg.Status.State);

        int avant = b.Appels.Length;
        b.Ticks(5);
        Assert.Equal(avant, b.Appels.Length);   // plus aucun appel
        Assert.Single(b.Notifs);                // signalé une seule fois
    }

    [Fact]
    public void BlocageEnCoursDeRouteUneSeuleRestaurationMemeSiElleEchoue()
    {
        var b = Nouveau(TimeSpan.FromMilliseconds(200));
        b.Engage();
        b.Faux.RestoreResult = false;
        b.Faux.GateCall = "SetPercent";
        b.Faux.Gate = new ManualResetEventSlim(false);
        b.Faux.Reading = Lecture(80);   // la consigne monte : une écriture, qui reste bloquée

        b.Tick();
        Assert.True(Attend(() => b.Faux.AppelTermine.IsSet));   // le Restore (non bloqué) est sorti du faux
        b.Ticks(5);

        Assert.Equal(FanRegulatorState.Blocked, b.Reg.Status.State);
        Assert.Equal(1, b.Nb("Restore"));       // la seule tentative, passée malgré le blocage
        Assert.Equal(FanStateStatus.Ok, b.Fiche);   // restauration échouée : la fiche reste
        b.Reg.Dispose();
        Assert.DoesNotContain("Dispose", b.Appels);   // jamais de Dispose d'un appareil bloqué
        Assert.Equal(1, b.Nb("Restore"));
    }

    [Fact]
    public void DisposeDeuxFoisFaitUneSeuleRestaurationAvantLeDisposeDuFaux()
    {
        var b = Nouveau();
        b.Engage();

        b.Reg.Dispose();
        b.Reg.Dispose();

        Assert.Equal(1, b.Nb("Restore"));
        Assert.Equal(1, b.Nb("Dispose"));
        var appels = b.Appels;
        Assert.True(Array.IndexOf(appels, "Restore") < Array.IndexOf(appels, "Dispose"));
        Assert.True(b.Faux.Disposed);
        Assert.Equal(FanStateStatus.Absent, b.Fiche);
    }

    [Fact]
    public void SaveQuiEchoueNEcritRien()
    {
        var dossier = Path.Combine(Path.GetTempPath(), "corral-fanreg-bloc-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(dossier, "je suis un fichier, pas un dossier");   // le dossier de fan.json est impossible à créer
        try
        {
            var b = Nouveau(fichier: Path.Combine(dossier, "fan.json"));
            b.Reg.Apply(FanChoice.Quiet);
            b.Ticks(3);

            Assert.Equal(0, b.Nb("SetPercent"));
            Assert.Equal(FanRegulatorState.Refused, b.Reg.Status.State);
        }
        finally { File.Delete(dossier); }
    }

    [Fact]
    public void OpenRefuseNEcritRienEtUnNouvelApplyReessaie()
    {
        var b = Nouveau();
        b.Faux.OpenResult = "droits administrateur manquants";
        b.Reg.Apply(FanChoice.Quiet);
        b.Ticks(3);
        Assert.Equal(1, b.Nb("Open"));   // pas d'acharnement
        Assert.Equal(FanRegulatorState.Refused, b.Reg.Status.State);
        Assert.Contains("droits administrateur", b.Reg.Status.Reason);

        b.Faux.OpenResult = null;
        b.Reg.Apply(FanChoice.Quiet);
        b.Tick();
        Assert.Equal(FanRegulatorState.Active, b.Reg.Status.State);
    }

    [Fact]
    public void JamaisDeValeurSousLePlancherNiAuDessusDeCent()
    {
        var b = Nouveau();
        b.Reg.Apply(FanChoice.Quiet);
        for (int t = 1; t <= 120; t++) { b.Faux.Reading = Lecture(t); b.Tick(); }
        for (int t = 120; t >= 1; t--) { b.Faux.Reading = Lecture(t); b.Tick(); }

        var valeurs = b.Appels.Where(a => a.StartsWith("SetPercent:")).Select(a => int.Parse(a["SetPercent:".Length..])).ToList();
        Assert.NotEmpty(valeurs);
        Assert.All(valeurs, v => Assert.InRange(v, FanCurves.FloorPercent, 100));
    }

    [Fact]
    public void RecoverAvecFicheRestaureEffaceLaFicheEtRemetOff()
    {
        var b = Nouveau();
        var fiche = new[] { new FanOrigin(FanDeviceKind.Gpu, 0, FanOriginMode.Manual, 35) };
        Assert.True(b.Magasin.Save(new FanState(FanChoice.Quiet, fiche)));
        b.Reg.Apply(FanChoice.Quiet);

        b.Reg.Recover();

        Assert.Equal(new[] { "Restore" }, b.Appels);   // ni Open ni ReadOrigins : la fiche existe déjà
        Assert.Equal(fiche, b.Faux.LastRestoreOrigins);
        Assert.Equal(FanStateStatus.Absent, b.Fiche);
        Assert.Equal(FanChoice.Off, b.Reg.Choice);
        b.Ticks(5);
        Assert.Equal(0, b.Nb("SetPercent"));   // pas de réengagement après un arrêt brutal
    }

    [Fact]
    public void RecoverSansFichierNeTouchePasLeMateriel()
    {
        var b = Nouveau();
        b.Reg.Recover();
        Assert.Empty(b.Appels);
    }

    [Fact]
    public void RecoverReessaieTroisFoisPuisGardeLaFicheEtPrevient()
    {
        var b = Nouveau();
        Assert.True(b.Magasin.Save(new FanState(FanChoice.Quiet, b.Faux.Origins!)));
        b.Faux.RestoreResult = false;

        b.Reg.Recover();

        Assert.Equal(3, b.Nb("Restore"));
        Assert.Equal(FanStateStatus.Ok, b.Fiche);
        Assert.Single(b.Notifs);
        Assert.Equal(FanChoice.Off, b.Reg.Choice);

        // Tant que la restauration n'est pas faite, rien n'est engagé : l'origine relue serait déjà la valeur manuelle.
        b.Reg.Apply(FanChoice.Quiet);
        b.Tick();
        Assert.Equal(4, b.Nb("Restore"));   // une tentative par tick
        Assert.Equal(0, b.Nb("Open"));
        b.Faux.RestoreResult = true;
        b.Tick();
        Assert.Equal(0, b.Nb("ReadOrigins"));   // le tick qui restaure s'arrête là
        b.Tick();
        var appels = b.Appels;
        Assert.Equal(5, b.Nb("Restore"));
        Assert.True(Array.LastIndexOf(appels, "Restore") < Array.IndexOf(appels, "ReadOrigins"));
    }

    [Fact]
    public void RecoverAvecFichierCorrompuRestaureParDefautEtPrevient()
    {
        var b = Nouveau();
        File.WriteAllText(b.Fichier, "{ pas du json");

        b.Reg.Recover();

        Assert.Equal(new[] { "Restore" }, b.Appels);
        Assert.Null(b.Faux.LastRestoreOrigins);
        Assert.Single(b.Notifs);
        Assert.Equal(FanChoice.Off, b.Reg.Choice);
    }

    [Fact]
    public void RecoverHorsDuServiceNeTouchePasLeMateriel()
    {
        var b = Nouveau();
        Assert.True(b.Magasin.Save(new FanState(FanChoice.Quiet, b.Faux.Origins!)));
        b.Porte = false;
        b.Reg.Recover();
        Assert.Empty(b.Appels);
        Assert.Equal(FanStateStatus.Ok, b.Fiche);
    }

    [Fact]
    public void LastBeatAvanceACHaqueTickTermineEtSeulementLa()
    {
        var b = Nouveau();
        long avant = b.Reg.LastBeat;
        long b0 = avant;
        for (int i = 0; i < 3; i++)
        {
            Thread.Sleep(2);
            b.Tick();
            Assert.True(b.Reg.LastBeat > b0);
            b0 = b.Reg.LastBeat;
        }

        Thread.Sleep(2);
        b.Reg.Apply(FanChoice.Quiet);
        b.Reg.Suspend();
        b.Reg.Resume();
        b.Reg.Release("test");
        Assert.Equal(b0, b.Reg.LastBeat);   // aucun appel venu d'ailleurs ne bat
    }

    [Fact]
    public void LastBeatVientDeLaVraieSourceDuSurveillant()
    {
        long avant = FanWatchdog.Timestamp();
        var b = Nouveau();
        long apres = FanWatchdog.Timestamp();
        Assert.InRange(b.Reg.LastBeat, avant, apres);   // jamais 0, jamais long.MaxValue, jamais un DateTime

        avant = FanWatchdog.Timestamp();
        b.Tick();
        apres = FanWatchdog.Timestamp();
        Assert.InRange(b.Reg.LastBeat, avant, apres);
    }

    [Fact]
    public void RestoreFauxLaisseLaFicheEtLeTickSuivantReessaie()
    {
        var b = Nouveau();
        b.Engage();
        b.Faux.RestoreResult = false;

        b.Reg.Release("test");
        Assert.Equal(1, b.Nb("Restore"));
        Assert.Equal(FanStateStatus.Ok, b.Fiche);

        b.Faux.RestoreResult = true;
        b.Tick();
        Assert.Equal(2, b.Nb("Restore"));
        Assert.Equal(FanStateStatus.Absent, b.Fiche);
        b.Tick();
        Assert.Equal(2, b.Nb("Restore"));
    }

    [Fact]
    public void UnVentilateurSurPlusieursQuiEchoueLaisseLaFiche()
    {
        var b = Nouveau();
        b.Faux.Origins = new[]
        {
            new FanOrigin(FanDeviceKind.Gpu, 0, FanOriginMode.Automatic, 0),
            new FanOrigin(FanDeviceKind.Gpu, 1, FanOriginMode.Automatic, 0),
        };
        b.Engage();
        Assert.Equal(2, b.Magasin.Load().State!.Origins.Count);
        b.Faux.RestoreResult = false;   // le faux répond pour l'ensemble : l'un des deux a échoué

        b.Reg.Release("test");

        Assert.Equal(FanStateStatus.Ok, b.Fiche);
        Assert.Equal(2, b.Faux.LastRestoreOrigins!.Count);
    }

    [Fact]
    public async Task ReleaseDepuisUnAutreFilAttendLEcritureEnCoursPuisRestaure()
    {
        var b = Nouveau();
        b.Faux.GateCall = "SetPercent";
        b.Faux.Gate = new ManualResetEventSlim(false);
        b.Reg.Apply(FanChoice.Quiet);

        var tick = Task.Run(() => b.Tick());
        Assert.True(Attend(() => b.Appels.Contains("SetPercent:38")));   // l'écriture est en vol
        var release = b.Reg.ReleaseAsync("surveillant");
        Thread.Sleep(100);
        Assert.Equal(0, b.Nb("Restore"));   // le Release attend la fin de l'écriture : jamais l'inverse

        b.Faux.Gate.Set();
        await Task.WhenAll(tick, release).WaitAsync(TimeSpan.FromSeconds(10));

        var appels = b.Appels.Where(a => a != "Sample").ToArray();
        Assert.Equal("Restore", appels[^1]);
        Assert.Equal(1, b.Nb("SetPercent"));
        Assert.Equal(FanStateStatus.Absent, b.Fiche);
        Assert.Equal(FanChoice.Off, b.Reg.Choice);
    }

    [Fact]
    public async Task AucuneEcritureApresUnReleaseVenuPendantLeTick()
    {
        var b = Nouveau();
        b.Faux.GateCall = "ReadOrigins";
        b.Faux.Gate = new ManualResetEventSlim(false);
        b.Reg.Apply(FanChoice.Quiet);

        var tick = Task.Run(() => b.Tick());
        Assert.True(Attend(() => b.Appels.Contains("ReadOrigins")));   // le tick est coincé avant d'écrire
        b.Reg.Release("surveillant");                                  // rien à restaurer : retour immédiat
        b.Faux.Gate.Set();
        await tick.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, b.Nb("SetPercent"));
        Assert.Equal(FanStateStatus.Absent, b.Fiche);   // pas de fiche d'un engagement abandonné
        b.Ticks(3);
        Assert.Equal(0, b.Nb("SetPercent"));            // et le choix est éteint
    }

    [Fact]
    public async Task ReleasePendantLaRestaurationEnAttenteDuTickNeLaissePasEcrire()
    {
        var b = Nouveau();
        b.Engage();
        b.Faux.RestoreResult = false;
        b.Reg.Suspend();                 // restauration ratée : elle sera retentée au début du prochain tick
        b.Reg.Resume();
        b.Faux.RestoreResult = true;
        b.Faux.GateCall = "Restore";
        b.Faux.Gate = new ManualResetEventSlim(false);
        b.Faux.AppelDemarre.Reset();

        var tick = Task.Run(() => b.Tick());   // le tick a lu le choix (Silencieux), puis reste coincé dans Restore
        Assert.True(b.Faux.AppelDemarre.Wait(TimeSpan.FromSeconds(5)));
        var release = Task.Run(() => b.Reg.Release("utilisateur"));
        Assert.True(Attend(() => b.Reg.Choice == FanChoice.Off));
        Thread.Sleep(50);                      // le Release attend le verrou matériel
        b.Faux.Gate.Set();
        await Task.WhenAll(tick, release).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, b.Nb("SetPercent"));   // seulement l'engagement du début
        Assert.Equal(FanStateStatus.Absent, b.Fiche);
    }

    [Fact]
    public async Task ReleaseDepuisUnAutreFilNAppellePasRestorePendantUnSample()
    {
        var b = Nouveau();
        b.Engage();
        b.Faux.GateCall = "Sample";
        b.Faux.Gate = new ManualResetEventSlim(false);
        b.Faux.AppelDemarre.Reset();

        var tick = Task.Run(() => b.Tick());
        Assert.True(b.Faux.AppelDemarre.Wait(TimeSpan.FromSeconds(5)));   // Sample en vol
        var release = b.Reg.ReleaseAsync("surveillant");
        Thread.Sleep(100);
        Assert.Equal(0, b.Nb("Restore"));      // un seul appelant à la fois sur l'appareil

        b.Faux.Gate.Set();
        await Task.WhenAll(tick, release).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, b.Nb("Restore"));
        Assert.Equal(1, b.Nb("SetPercent"));
        Assert.Equal(FanStateStatus.Absent, b.Fiche);
    }

    // ------------------------------------------------------------------ M4c : compléments

    [Fact]
    public void ConflitAuDemarrageNEcritRien()
    {
        var b = Nouveau();
        b.Conflit = "MSI Afterburner est ouvert";
        b.Reg.Apply(FanChoice.Quiet);
        b.Ticks(3);

        Assert.Empty(b.Appels);
        Assert.Contains("MSI Afterburner", b.Reg.Status.Reason);
        Assert.Single(b.Notifs);
    }

    [Fact]
    public void ConflitApparuApresSoixanteSecondesRestaure()
    {
        var b = Nouveau();
        b.Engage();
        b.Ticks(59);   // 60 s depuis la première sonde : elle est due au tick suivant
        b.Conflit = "MSI Afterburner est ouvert";
        b.Tick();

        Assert.Equal(1, b.Nb("Restore"));
        Assert.Equal(FanStateStatus.Absent, b.Fiche);
        Assert.Equal(FanRegulatorState.Released, b.Reg.Status.State);
    }

    [Fact]
    public void PasDeSondeEntreZeroEtCinquanteNeufSecondes()
    {
        var b = Nouveau();
        b.Engage();
        b.Conflit = "MSI Afterburner est ouvert";   // posé tout de suite, mais personne ne regarde avant 60 s
        b.Ticks(59);   // 59 s écoulées depuis la première sonde

        Assert.Equal(1, b.Sondes);
        Assert.Equal(0, b.Nb("Restore"));
        b.Tick();      // 60 s
        Assert.Equal(2, b.Sondes);
        Assert.Equal(1, b.Nb("Restore"));
    }

    [Fact]
    public void ConflitDisparuLeRegulateurReengageAvecUneNouvelleFiche()
    {
        var b = Nouveau();
        b.Conflit = "MSI Afterburner est ouvert";
        b.Reg.Apply(FanChoice.Quiet);
        b.Tick();
        b.Conflit = null;
        b.Ticks(60);

        Assert.Equal(FanRegulatorState.Active, b.Reg.Status.State);
        Assert.Equal(1, b.Nb("ReadOrigins"));
    }

    [Fact]
    public void CapteurPerduDeuxTicksRestaureEtTroisBonsReengagentAvecLaMemeFiche()
    {
        var b = Nouveau();
        b.Engage();
        var fiche = b.Magasin.Load().State!.Origins;

        b.Faux.Reading = new FanSample(new[] { double.NaN }, new[] { 38 });
        b.Tick();
        Assert.Equal(0, b.Nb("Restore"));   // un premier tick perdu : la décision précédente tient
        b.Tick();
        Assert.Equal(1, b.Nb("Restore"));
        Assert.Equal(FanStateStatus.Ok, b.Fiche);   // la fiche reste

        b.Faux.Reading = Lecture(60);
        b.Ticks(2);
        Assert.Equal(1, b.Nb("SetPercent"));        // deux bons ticks : toujours rendu
        b.Tick();
        Assert.Equal(2, b.Nb("SetPercent"));        // le troisième réengage
        Assert.Equal(1, b.Nb("ReadOrigins"));       // sans relire l'origine
        Assert.Equal(fiche, b.Magasin.Load().State!.Origins);
        Assert.Equal(FanRegulatorState.Active, b.Reg.Status.State);
    }

    [Fact]
    public void VeilleRestaureEtLaReprisePermetUneEcritureAuTickSuivant()
    {
        var b = Nouveau();
        b.Engage();

        b.Reg.Suspend();
        Assert.Equal(1, b.Nb("Restore"));
        Assert.Equal(FanStateStatus.Absent, b.Fiche);
        int avant = b.Appels.Length;
        b.Ticks(3);
        Assert.Equal(avant, b.Appels.Length);   // en veille : aucun appel

        b.Reg.Resume();
        b.Tick();
        Assert.Equal(2, b.Nb("SetPercent"));
        Assert.Equal(2, b.Nb("ReadOrigins"));   // l'origine est relue
        Assert.Equal(FanStateStatus.Ok, b.Fiche);
    }

    [Fact]
    public void TroisEcartsDeOnzePointsRendentLaMainJusquAuNouvelApply()
    {
        var b = Nouveau();
        b.Engage();
        b.Faux.Reading = Lecture(60, vitesse: 27);   // 11 points sous la consigne de 38

        b.Tick(5);
        b.Tick();
        Assert.Equal(0, b.Nb("Restore"));
        b.Tick();
        Assert.Equal(1, b.Nb("Restore"));
        Assert.Single(b.Notifs);
        Assert.Equal(FanStateStatus.Absent, b.Fiche);

        b.Tick(10);
        b.Tick(10);
        Assert.Equal(1, b.Nb("SetPercent"));   // plus d'écriture

        b.Faux.Reading = Lecture(60);
        b.Reg.Apply(FanChoice.Quiet);
        b.Tick();
        Assert.Equal(2, b.Nb("SetPercent"));   // un nouvel Apply rouvre
    }

    [Fact]
    public void LaConsigneNeDescendPasSousLeMinimumDeLaCarte()
    {
        // Mesure réelle (RTX 5070 Ti, minimum 30 %) : Silencieux demandait 20 %, la carte tenait 32 %, Corral rendait la main.
        var b = Nouveau();
        b.Faux.Floor = 45;
        b.Faux.Reading = Lecture(60, vitesse: 46);
        b.Reg.Apply(FanChoice.Quiet);   // 38 % à 60 °C
        b.Tick();
        b.Tick(5);
        b.Ticks(5);

        Assert.Equal(new[] { "SetPercent:45" }, b.Appels.Where(a => a.StartsWith("SetPercent", StringComparison.Ordinal)));
        Assert.Equal(0, b.Nb("Restore"));
        Assert.Equal("actif : 45 %", b.Reg.Status.Reason);
    }

    [Fact]
    public void UneMonteeLenteVersLaConsigneNeRendPasLaMain()
    {
        // Mesure réelle (RTX 5070 Ti) : 32 → 100 % passe par 85, 87, 89 entre 5 et 7 s après l'écriture.
        var b = Nouveau();
        b.Engage();
        b.Faux.Reading = Lecture(60, vitesse: 20);
        b.Tick(5);
        foreach (int v in new[] { 22, 24, 26, 28, 30, 38 })
        {
            b.Faux.Reading = Lecture(60, vitesse: v);
            b.Tick();
        }
        Assert.Equal(0, b.Nb("Restore"));

        b.Faux.Reading = Lecture(60, vitesse: 20);   // puis un écart qui ne se réduit plus : trois relectures et rendu
        b.Ticks(2);
        Assert.Equal(0, b.Nb("Restore"));
        b.Tick();
        Assert.Equal(1, b.Nb("Restore"));
    }

    [Fact]
    public void DeuxEcartsPuisUnBonNeFontRien()
    {
        var b = Nouveau();
        b.Engage();

        for (int tour = 0; tour < 3; tour++)
        {
            b.Faux.Reading = Lecture(60, vitesse: 27);
            b.Tick(tour == 0 ? 5 : 1);
            b.Tick();
            b.Faux.Reading = Lecture(60, vitesse: 38);
            b.Tick();
        }

        Assert.Equal(0, b.Nb("Restore"));
        Assert.Equal(FanRegulatorState.Active, b.Reg.Status.State);
    }

    [Fact]
    public void ChoixEteintConserveApresVeilleEtReprise()
    {
        var b = Nouveau();
        b.Reg.Apply(FanChoice.Off);
        b.Reg.Suspend();
        b.Reg.Resume();
        b.Ticks(5);

        Assert.Equal(FanChoice.Off, b.Reg.Choice);
        Assert.Empty(b.Appels);
    }

    [Fact]
    public void LeFichierSourceNeContientNiNvmlNiDllImportNiProcess()
    {
        // Depuis ce fichier de test, pas depuis bin : les binaires peuvent être hors du dépôt (--artifacts-path).
        var source = File.ReadAllText(Source("FanRegulator.cs"));
        foreach (var interdit in new[] { "NvmlNative", "DllImport", "Process", "ToString()" })
            Assert.DoesNotContain(interdit, source);
    }

    internal static string TestFile([System.Runtime.CompilerServices.CallerFilePath] string ici = "") => ici;

    internal static string Source(string fichier, [System.Runtime.CompilerServices.CallerFilePath] string ici = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(ici)!, "..", "..", "src", "Corral", "Core", fichier));
}
