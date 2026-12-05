using System.Xml.Linq;
using Corral.Core;
using Microsoft.Win32;

namespace Corral.Tests;

/// <summary>M10 : stratégie « Interdire le pilotage des ventilateurs » (C14).</summary>
public class FanPolicyTests
{
    static bool Lire(int? valeur)
    {
        var chemin = @"Software\CorralTests\FanPolicy_" + Guid.NewGuid().ToString("N");
        try
        {
            using var cle = Registry.CurrentUser.CreateSubKey(chemin);
            if (valeur is int v) cle.SetValue("DisableFanControl", v, RegistryValueKind.DWord);
            return Policies.Read(cle).DisableFanControl;
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(chemin, false); }
    }

    [Fact]
    public void CleAbsenteVautPermis()
    {
        Assert.False(Lire(null));
        Assert.False(Policies.Read(null).DisableFanControl);
        Assert.False(new PolicySet().DisableFanControl);
    }

    [Fact]
    public void ValeurUnInterdit() => Assert.True(Lire(1));

    [Fact]
    public void ValeurZeroPermet() => Assert.False(Lire(0));

    [Fact]
    public void AdmxEtLesDeuxAdmlPortentLaStrategie()
    {
        var dossier = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(FanRegulatorTests.Source("x"))!, "..", "..", "..", "packaging", "policies"));
        var politique = XDocument.Load(Path.Combine(dossier, "Corral.admx")).Descendants()
            .Single(e => e.Name.LocalName == "policy" && (string?)e.Attribute("valueName") == "DisableFanControl");
        Assert.Equal(Policies.KeyPath, (string?)politique.Attribute("key"));
        Assert.Equal("Machine", (string?)politique.Attribute("class"));

        foreach (var langue in new[] { "fr-FR", "en-US" })
        {
            var ids = XDocument.Load(Path.Combine(dossier, langue, "Corral.adml")).Descendants()
                .Where(e => e.Name.LocalName == "string").Select(e => (string?)e.Attribute("id")).ToHashSet();
            Assert.Contains("DisableFanControl", ids);
            Assert.Contains("DisableFanControl_Help", ids);
            Assert.Contains("SUPPORTED_Corral39", ids);
        }
    }
}
