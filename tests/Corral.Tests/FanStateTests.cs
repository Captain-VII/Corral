using Corral.Core;

namespace Corral.Tests;

/// <summary>fan.json : aller-retour, écriture atomique, et rejet de tout fichier non fiable (C9, C15).</summary>
public class FanStateTests : IDisposable
{
    readonly string _dir = Path.Combine(Path.GetTempPath(), "corral-fanstate-" + Guid.NewGuid().ToString("N"));
    string Fichier => Path.Combine(_dir, "fan.json");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    static FanState Etat(FanChoice c = FanChoice.Quiet) => new(c, new[]
    {
        new FanOrigin(FanDeviceKind.Gpu, 0, FanOriginMode.Automatic, 0),
        new FanOrigin(FanDeviceKind.Gpu, 1, FanOriginMode.Manual, 35),
    });

    void Ecrit(string json)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Fichier, json);
    }

    static string Json(int choice = 1, int device = 0, int index = 0, int mode = 0, int value = 40, int version = 1) =>
        $"{{\"Version\":{version},\"Choice\":{choice},\"Origins\":[{{\"Device\":{device},\"Index\":{index},\"Mode\":{mode},\"Value\":{value}}}]}}";

    [Fact]
    public void AllerRetourRendLEtatIdentique()
    {
        var store = new FanStateStore(Fichier);
        Assert.True(store.Save(Etat(FanChoice.Performance)));

        var r = store.Load();
        Assert.Equal(FanStateStatus.Ok, r.Status);
        Assert.Equal(FanChoice.Performance, r.State!.Choice);
        Assert.Equal(Etat().Origins, r.State.Origins);
    }

    [Fact]
    public void FichierAbsentEstAbsent()
    {
        var r = new FanStateStore(Fichier).Load();
        Assert.Equal(FanStateStatus.Absent, r.Status);
        Assert.Null(r.State);
    }

    [Fact]
    public void DossierInexistantEstCree()
    {
        var store = new FanStateStore(Path.Combine(_dir, "a", "b", "fan.json"));
        Assert.True(store.Save(Etat()));
        Assert.Equal(FanStateStatus.Ok, store.Load().Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{")]
    [InlineData("{\"Version\":1,\"Choice\":1,\"Origins\":[{\"Device\":0,\"Ind")] // tronqué en plein milieu
    [InlineData("pas du json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"Version\":1,\"Choice\":\"Quiet\",\"Origins\":[{\"Device\":0,\"Index\":0,\"Mode\":0,\"Value\":40}]}")] // une chaîne n'est pas permise
    [InlineData("{\"Version\":1,\"Choice\":1,\"Origins\":[{\"Device\":0,\"Index\":0,\"Mode\":0,\"Value\":40,\"Adresse\":\"0x2e\"}]}")] // champ inconnu
    [InlineData("{\"Version\":2,\"Choice\":1,\"Origins\":[{\"Device\":0,\"Index\":0,\"Mode\":0,\"Value\":40}]}")] // version inconnue
    public void FichierCorrompuTronqueOuVideEstIllisible(string contenu)
    {
        Ecrit(contenu);
        var r = new FanStateStore(Fichier).Load();
        Assert.Equal(FanStateStatus.Corrupt, r.Status);
        Assert.Null(r.State);
    }

    [Fact]
    public void FichierVideDeZeroOctetEstIllisible()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Fichier, Array.Empty<byte>());
        Assert.Equal(FanStateStatus.Corrupt, new FanStateStore(Fichier).Load().Status);
    }

    [Fact]
    public void JsonValideMaisEtatDeReferenceSeLit()
    {
        Ecrit(Json()); // garde-fou du test : le gabarit lui-même est valide
        Assert.Equal(FanStateStatus.Ok, new FanStateStore(Fichier).Load().Status);
    }

    [Theory]
    [InlineData(99, 0, 0, 0, 40)]    // choix inconnu
    [InlineData(-1, 0, 0, 0, 40)]
    [InlineData(1, 99, 0, 0, 40)]    // appareil inconnu
    [InlineData(1, 0, 0, 99, 40)]    // mode inconnu
    [InlineData(1, 0, -1, 0, 40)]    // index négatif
    [InlineData(1, 0, 16, 0, 40)]    // index trop grand
    [InlineData(1, 0, 256, 0, 40)]   // dépasse un octet
    [InlineData(1, 0, 0, 0, 101)]    // valeur hors bornes
    [InlineData(1, 0, 0, 0, -1)]
    [InlineData(1, 0, 0, 0, 256)]
    public void ValeursHorsBornesOuEnumerationsInconnuesSontRefusees(int choice, int device, int index, int mode, int value)
    {
        Ecrit(Json(choice, device, index, mode, value));
        Assert.Equal(FanStateStatus.Corrupt, new FanStateStore(Fichier).Load().Status);
    }

    [Fact]
    public void ListeVideOuAbsenteEstIllisible()
    {
        Ecrit("{\"Version\":1,\"Choice\":1,\"Origins\":[]}");
        Assert.Equal(FanStateStatus.Corrupt, new FanStateStore(Fichier).Load().Status);
        Ecrit("{\"Version\":1,\"Choice\":1}");
        Assert.Equal(FanStateStatus.Corrupt, new FanStateStore(Fichier).Load().Status);
    }

    [Fact]
    public void DeuxFichesPourLeMemeVentilateurSontRefusees()
    {
        Ecrit("{\"Version\":1,\"Choice\":1,\"Origins\":[{\"Device\":0,\"Index\":0,\"Mode\":0,\"Value\":40},{\"Device\":0,\"Index\":0,\"Mode\":1,\"Value\":90}]}");
        Assert.Equal(FanStateStatus.Corrupt, new FanStateStore(Fichier).Load().Status);
    }

    [Fact]
    public void FichierDeDixMegaOctetsEstRefuse()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Fichier, new byte[10 * 1024 * 1024]);
        Assert.Equal(FanStateStatus.Corrupt, new FanStateStore(Fichier).Load().Status);
    }

    [Fact]
    public void FichierValideMaisTropGrosEstRefuse()
    {
        // JSON correct, rembourré d'espaces au-delà de la borne : refusé sur la taille seule.
        Ecrit(Json() + new string(' ', FanStateStore.MaxBytes));
        Assert.Equal(FanStateStatus.Corrupt, new FanStateStore(Fichier).Load().Status);
    }

    [Fact]
    public void SaveRefuseUnEtatQueLoadRefuserait()
    {
        var store = new FanStateStore(Fichier);
        Assert.False(store.Save(new FanState(FanChoice.Quiet, Array.Empty<FanOrigin>())));
        Assert.False(store.Save(new FanState(FanChoice.Quiet, new[] { new FanOrigin(FanDeviceKind.Gpu, 0, FanOriginMode.Manual, 101) })));
        Assert.False(store.Save(new FanState((FanChoice)99, Etat().Origins)));
        Assert.False(File.Exists(Fichier));
    }

    [Fact]
    public void EcritureInterrompueLaisseLAncienFichierIntact()
    {
        var store = new FanStateStore(Fichier);
        Assert.True(store.Save(Etat(FanChoice.Quiet)));

        // Coupure simulée entre la vidange du fichier voisin et le remplacement.
        var coupe = new FanStateStore(Fichier, e => { if (e == "flushed") throw new IOException("coupure"); });
        Assert.False(coupe.Save(Etat(FanChoice.FullSpeed)));
        Assert.False(File.Exists(Fichier + ".tmp")); // fan.json existe : le voisin est nettoyé

        var r = store.Load();
        Assert.Equal(FanStateStatus.Ok, r.Status);
        Assert.Equal(FanChoice.Quiet, r.State!.Choice);
    }

    [Fact]
    public void UnFichierVoisinTronqueLaisseParUnPlantageNeRemplacePasLAncien()
    {
        var store = new FanStateStore(Fichier);
        Assert.True(store.Save(Etat(FanChoice.Balanced)));
        File.WriteAllText(Fichier + ".tmp", "{\"Version\":1,\"Cho"); // reste d'un plantage en pleine écriture

        Assert.Equal(FanChoice.Balanced, store.Load().State!.Choice);
        Assert.True(store.Save(Etat(FanChoice.Performance))); // la sauvegarde suivante réécrit le voisin et remplace
        Assert.Equal(FanChoice.Performance, store.Load().State!.Choice);
    }

    [Fact]
    public void SansFanJsonLeVoisinEcritEstConserveApresUneCoupure()
    {
        // Coupure après la vidange, alors qu'il n'y a pas encore de fan.json : le voisin est peut-être la seule copie.
        var coupe = new FanStateStore(Fichier, e => { if (e == "flushed") throw new IOException("coupure"); });
        Assert.False(coupe.Save(Etat()));
        Assert.False(File.Exists(Fichier));
        Assert.True(File.Exists(Fichier + ".tmp"));
    }

    [Fact]
    public void UnFichierVoisinDejaPresentEstRemplaceSansEtreSuivi()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Fichier + ".tmp", "ancien voisin");
        var store = new FanStateStore(Fichier);
        Assert.True(store.Save(Etat(FanChoice.Balanced)));
        Assert.Equal(FanChoice.Balanced, store.Load().State!.Choice);
        Assert.False(File.Exists(Fichier + ".tmp"));
    }

    [Fact]
    public void UnLienPoseCommeVoisinNeFaitPasEcrireSaCible()
    {
        Directory.CreateDirectory(_dir);
        var victime = Path.Combine(_dir, "victime.txt");
        File.WriteAllText(victime, "intact");
        try { File.CreateSymbolicLink(Fichier + ".tmp", victime); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { return; } // pas le droit de créer un lien ici
        var store = new FanStateStore(Fichier);
        Assert.True(store.Save(Etat()));
        Assert.Equal("intact", File.ReadAllText(victime));
        Assert.Equal(FanStateStatus.Ok, store.Load().Status);
    }

    [Fact]
    public void UnLienPhysiquePoseCommeVoisinNeFaitPasEcrireSaCible()
    {
        // Le lien physique ne demande aucun droit particulier (contrairement au lien symbolique) : ce test tourne partout.
        Directory.CreateDirectory(_dir);
        var victime = Path.Combine(_dir, "victime.txt");
        File.WriteAllText(victime, "intact");
        var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /H \"{Fichier}.tmp\" \"{victime}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);

        var store = new FanStateStore(Fichier);
        Assert.True(store.Save(Etat()));
        Assert.Equal("intact", File.ReadAllText(victime));
        Assert.Equal(FanStateStatus.Ok, store.Load().Status);
    }

    [Theory]
    [InlineData("fan.json")]
    [InlineData(@"dossieran.json")]
    [InlineData("")]
    public void UnCheminRelatifOuVideEstRefuse(string chemin)
    {
        Assert.ThrowsAny<ArgumentException>(() => new FanStateStore(chemin));
    }

    [Fact]
    public void LaCauseDUnCorruptEstJournaleSansLeContenu()
    {
        Ecrit("{\"SECRET_XYZ\":1");
        Assert.Equal(FanStateStatus.Corrupt, new FanStateStore(Fichier).Load().Status);
        var entrees = Log.Recent().Where(e => e.Message.Contains("Fiche des ventilateurs illisible")).ToList();
        Assert.Contains(entrees, e => e.Level == LogLevel.Warning && e.Message.Contains("JsonException"));
        Assert.DoesNotContain(Log.Recent(), e => e.Message.Contains("SECRET_XYZ"));
    }

    [Fact]
    public void LaPremiereEcritureEstVidangeeAvantLeRemplacement()
    {
        var evenements = new List<string>();
        var store = new FanStateStore(Fichier, e =>
        {
            evenements.Add(e);
            // Au moment de la vidange, fan.json n'existe pas encore : rien de lisible avant le Flush.
            if (e == "flushed") Assert.False(File.Exists(Fichier));
        });

        Assert.True(store.Save(Etat()));
        Assert.Equal(new[] { "flushed", "replaced" }, evenements);
        Assert.True(File.Exists(Fichier));
        Assert.False(File.Exists(Fichier + ".tmp"));
    }

    [Fact]
    public void DeuxSaveDeSuiteLeDernierGagne()
    {
        var store = new FanStateStore(Fichier);
        Assert.True(store.Save(Etat(FanChoice.Quiet)));
        Assert.True(store.Save(Etat(FanChoice.FullSpeed)));
        Assert.Equal(FanChoice.FullSpeed, store.Load().State!.Choice);
    }

    [Fact]
    public void SaveRendFauxSansLeverQuandLeDisqueRefuse()
    {
        Directory.CreateDirectory(_dir);
        var fichierEnGuiseDeDossier = Path.Combine(_dir, "bloque");
        File.WriteAllText(fichierEnGuiseDeDossier, "x");
        Assert.False(new FanStateStore(Path.Combine(fichierEnGuiseDeDossier, "fan.json")).Save(Etat()));
    }

    [Fact]
    public void ClearEstIdempotent()
    {
        var store = new FanStateStore(Fichier);
        Assert.True(store.Clear()); // rien à effacer
        store.Save(Etat());
        Assert.True(store.Clear());
        Assert.True(store.Clear());
        Assert.Equal(FanStateStatus.Absent, store.Load().Status);
    }

    [Fact]
    public void LaFicheNEstEffaceeQueSiLaRestaurationEstConfirmee()
    {
        var store = new FanStateStore(Fichier);
        store.Save(Etat());

        Assert.False(store.ClearIfRestored(false)); // restauration non confirmée : la fiche reste
        Assert.Equal(FanStateStatus.Ok, store.Load().Status);

        Assert.True(store.ClearIfRestored(true));
        Assert.Equal(FanStateStatus.Absent, store.Load().Status);
    }

    [Fact]
    public void LeFormatNeContientQueDesNombres()
    {
        new FanStateStore(Fichier).Save(Etat());
        var texte = File.ReadAllText(Fichier);
        // Aucune valeur chaîne : pas de guillemet ouvert après un deux-points.
        Assert.DoesNotMatch("\":\\s*\"", texte);
    }
}
