using Corral.Core;

namespace Corral.Tests;

/// <summary>M5 : détection des logiciels concurrents (C13), liste fermée, jamais d'arrêt.</summary>
public class FanConflictTests
{
    sealed class Noms(params string[] noms) : IProcessNames
    {
        public IReadOnlySet<string> Running() => new HashSet<string>(noms, StringComparer.Ordinal);
    }

    [Fact]
    public void AucunLogicielConcurrent() => Assert.Null(FanConflicts.Detect(new Noms("explorer", "steam", "chrome")));

    [Fact]
    public void ListeVide() => Assert.Null(FanConflicts.Detect(new Noms()));

    [Theory]
    [InlineData("MSIAfterburner")]
    [InlineData("msiafterburner")]
    [InlineData("MSIAFTERBURNER")]
    public void AfterburnerQuelleQueSoitLaCasse(string nom) =>
        Assert.Equal("MSI Afterburner est ouvert", FanConflicts.Detect(new Noms("explorer", nom)));

    [Fact]
    public void NomVoisinNeComptePas() => Assert.Null(FanConflicts.Detect(new Noms("MSIAfterburnerSetup", "Afterburner", "RTSS")));

    [Fact]
    public void PlusieursNomsDonnentUnSeulMotif() =>
        Assert.Equal("MSI Afterburner est ouvert", FanConflicts.Detect(new Noms("msiafterburner", "MSIAfterburner")));

    [Fact]
    public void LesVraisProcessusSeLisentSansErreur()
    {
        var noms = new RunningProcessNames().Running();
        Assert.Contains(System.Diagnostics.Process.GetCurrentProcess().ProcessName, noms);
    }

    [Fact]
    public void LeFichierSourceNArreteNiNeFermeRien()
    {
        var source = File.ReadAllText(FanRegulatorTests.Source("FanConflicts.cs"));
        foreach (var interdit in new[] { "Kill", "Stop(", "CloseMainWindow", "ServiceController" })
            Assert.DoesNotContain(interdit, source);
    }
}
