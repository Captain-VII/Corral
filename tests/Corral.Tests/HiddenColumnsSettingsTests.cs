using Corral.Core;

namespace Corral.Tests;

/// <summary>Colonnes masquées de la liste des processus : lecture du fichier de réglages (ancien, nul, saisi).</summary>
public class HiddenColumnsSettingsTests
{
    static string[] Read(string json)
    {
        var dir = Path.Combine(Path.GetTempPath(), "CorralCols_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "config.json");
            File.WriteAllText(file, json);
            return new RuleStore(file).Load().HiddenProcessColumns.ToArray();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void AncienFichierSansChampMasqueDisqueEtGpu() =>
        Assert.Equal(new[] { "disk", "gpu" }, Read("{ \"Language\": \"fr\" }"));

    [Fact]
    public void ValeurNulleRevientAuDefaut() =>
        Assert.Equal(new[] { "disk", "gpu" }, Read("{ \"HiddenProcessColumns\": null }"));

    [Fact]
    public void ChoixDeLUtilisateurEstLuTelQuelSansVidesNiNuls() =>
        Assert.Equal(new[] { "gpu", "rule" }, Read("{ \"HiddenProcessColumns\": [\"gpu\", \" \", null, \"rule\"] }"));

    [Fact]
    public void ListeVideEstRespectee() =>
        Assert.Empty(Read("{ \"HiddenProcessColumns\": [] }"));
}
