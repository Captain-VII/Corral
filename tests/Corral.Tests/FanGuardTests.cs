using Corral.Core;

namespace Corral.Tests;

// Seuils et cas signés par Hugo (Corral - Ventilateurs (seuils signés par Hugo)), S1 à S6.
// B(x) = bonne lecture GPU (seuil 83), L = capteur perdu ou aberrant.
public class FanGuardTests
{
    const double Gpu = FanCurves.GpuOverheatC;
    static readonly FanPreset Q = FanPreset.Quiet, E = FanPreset.Balanced, P = FanPreset.Performance;

    static TempReading R(double? temp, double seuil = Gpu) => new(temp, seuil);
    static int? Tick(FanGuard g, double? temp, double seuil = Gpu) => g.Decide(new[] { R(temp, seuil) }).Percent;
    static int?[] Suite(FanPreset preset, params double?[] temps)
    {
        var g = new FanGuard(preset);
        return temps.Select(t => Tick(g, t)).ToArray();
    }
    const double L = double.NaN;

    // S1 : plancher
    [Theory]
    [InlineData(FanPreset.Quiet, 20)]
    [InlineData(FanPreset.Balanced, 30)]
    [InlineData(FanPreset.Performance, 50)]
    public void PlancherDuPrereglage(FanPreset preset, int attendu)
        => Assert.Equal(attendu, Tick(new FanGuard(preset), 1));

    [Theory]
    [InlineData(FanPreset.Quiet)]
    [InlineData(FanPreset.Balanced)]
    [InlineData(FanPreset.Performance)]
    public void SortieToujoursEntre20Et100(FanPreset preset)
    {
        for (double t = 1; t <= 120; t += 0.5)
        {
            // un garde-fou neuf à chaque température, puis une descente : le plancher tient dans les deux cas
            var p = Tick(new FanGuard(preset), t);
            Assert.InRange(p!.Value, FanCurves.FloorPercent, 100);
        }
        var g = new FanGuard(preset);
        for (double t = 120; t >= 1; t -= 0.5)
            Assert.InRange(Tick(g, t)!.Value, FanCurves.FloorPercent, 100);
    }

    [Fact]
    public void PleinRegimeVaut100MemeSansLecture()
    {
        var g = new FanGuard(FanPreset.FullSpeed);
        Assert.Equal(new FanDecision(100, FanReason.FullSpeed), g.Decide(new[] { R(L) }));
        Assert.Equal(100, Tick(g, 30));
        Assert.Equal(100, g.Decide(Array.Empty<TempReading>()).Percent);
    }

    // S2 : surchauffe GPU à 83 °C
    [Fact]
    public void Silencieux_82_9DonneLaCourbe_83DonneCent()
    {
        Assert.Equal(94, Suite(Q, 82.9)[0]);
        Assert.Equal(100, Suite(Q, 83.0)[0]);
    }

    [Fact]
    public void Equilibre_82_9DonneLaCourbe_83DonneCent()
    {
        Assert.Equal(97, Suite(E, 82.9)[0]);
        Assert.Equal(100, Suite(E, 83.0)[0]);
    }

    [Fact]
    public void Performance_83DonneCent() => Assert.Equal(100, Suite(P, 83.0)[0]);

    [Fact]
    public void Limite83Entier()
    {
        Assert.Equal(100, Suite(Q, 83)[0]);
        Assert.Equal(91, Suite(Q, 82)[0]);
    }

    [Fact]
    public void SurchauffeVerrouilleLe100MemeSiLaCourbeBaisse()
        => Assert.Equal(new int?[] { 100, 100 }, Suite(Q, 84.0, 81.0));   // la courbe tenue donnerait 88

    [Fact]
    public void RaisonDeLaDecision()
    {
        var g = new FanGuard(Q);
        Assert.Equal(FanReason.Curve, g.Decide(new[] { R(60) }).Reason);
        Assert.Equal(FanReason.Overheat, g.Decide(new[] { R(84) }).Reason);
    }

    // S4 : relâchement à seuil - 3 °C
    [Fact]
    public void RelachementGpuA80_Strictement()
        => Assert.Equal(new int?[] { 100, 100, 100, 88 }, Suite(Q, 84.0, 81.0, 80.0, 79.9));

    [Fact]
    public void RelachementGpuA80_80EntierGardeLeVerrou()
        => Assert.Equal(100, Suite(Q, 83.0, 80.0)[1]);

    [Fact]
    public void ApresLeverLaSortieResteAuMoinsLaCourbeReelle()
    {
        var g = new FanGuard(Q);
        Tick(g, 85);
        int? p = null;
        for (double t = 84; t >= 60; t -= 0.5)
        {
            p = Tick(g, t);
            Assert.True(p >= FanCurves.PercentAt(Q, t), $"{t} °C");
        }
    }

    // S3 : seuil CPU à 85 °C, plusieurs lectures
    [Fact]
    public void SeuilCpuDe85_RelachementA82()
    {
        var g = new FanGuard(Q);
        Assert.Equal(new int?[] { 100, 100, 100, 94 },
            new double[] { 86.0, 83.0, 82.0, 81.9 }.Select(t => Tick(g, t, FanCurves.CpuOverheatC)).ToArray());
    }

    [Fact]
    public void ChaqueSeuilJoueSeul()
    {
        // GPU à son seuil, CPU encore sous le sien : 100 (la courbe sur 84,0 donnerait 97)
        Assert.Equal(100, new FanGuard(Q).Decide(new[] { R(83.0), R(84.0, FanCurves.CpuOverheatC) }).Percent);
        Assert.Equal(97, new FanGuard(Q).Decide(new[] { R(82.9), R(84.0, FanCurves.CpuOverheatC) }).Percent);
    }

    [Fact]
    public void LaPlusHauteLecturePiloteLaCourbe()
        => Assert.Equal(45, new FanGuard(Q).Decide(new[] { R(50), R(65, 85), R(40) }).Percent);

    [Fact]
    public void VerrouTenuJusquAuRelachementDeToutesLesLecturesDeclencheuses()
    {
        var g = new FanGuard(Q);
        Assert.Equal(100, g.Decide(new[] { R(83.0), R(85.0, 85) }).Percent);
        // GPU sous 80 mais CPU encore à 82 (>= 82) : toujours verrouillé
        Assert.Equal(100, g.Decide(new[] { R(70.0), R(82.0, 85) }).Percent);
        Assert.NotEqual(100, g.Decide(new[] { R(70.0), R(81.9, 85) }).Percent);
    }

    // S5/S6 : capteurs aberrants
    [Fact]
    public void LecturesAberrantesSontPerdues()
    {
        foreach (var bad in new double[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, 0, -1, 255 })
            Assert.Null(Suite(Q, bad)[0]);
    }

    [Fact]
    public void LectureNulleEstPerdue() => Assert.Null(Tick(new FanGuard(Q), null));

    [Fact]
    public void PremierTickPerduSansDecisionPrecedenteRendLaMain()
        => Assert.Equal(new int?[] { null, null }, Suite(Q, L, L));

    [Fact]
    public void DeuxTicksPerdusRendentLaMain_PremierGardeLaDecision()
        => Assert.Equal(new int?[] { 45, 45, null }, Suite(Q, 65, L, L));

    [Fact]
    public void RepriseApresTroisBonsDeSuite()
        => Assert.Equal(new int?[] { 45, 45, null, null, null, 45 }, Suite(Q, 65, L, L, 65, 65, 65));

    [Fact]
    public void BonInterrompuRecommenceLeCompte()
        => Assert.Equal(new int?[] { 45, 45, null, null, null, null, null, null, 45 },
            Suite(Q, 65, L, L, 65, 65, L, 65, 65, 65));

    [Fact]
    public void CapteurQuiClignoteNeRendJamaisLaMain()
        => Assert.Equal(new int?[] { 45, 45, 45, 45, 45 }, Suite(Q, 65, L, 65, L, 65));

    [Fact]
    public void Lecture1DegreEstPlausible() => Assert.Equal(20, Suite(Q, 1)[0]);

    [Fact]
    public void PerteEffaceLeVerrou()
    {
        // verrou posé, puis 2 ticks perdus, puis 3 bons à 81 : page blanche, la courbe seule (88)
        Assert.Equal(new int?[] { 100, 100, null, null, null, 88 }, Suite(Q, 84, L, L, 81, 81, 81));
        // avec 84 au retour : nouveau verrou
        Assert.Equal(100, Suite(Q, 84, L, L, 84, 84, 84)[5]);
    }

    // C8 : lectures multiples
    [Fact]
    public void CpuAbsentEtGpuLisiblePiloteParLeGpu()
        => Assert.Equal(45, new FanGuard(Q).Decide(new[] { R(null, 85), R(65) }).Percent);

    [Fact]
    public void CpuEtGpuIllisiblesRendentLaMain()
        => Assert.Null(new FanGuard(Q).Decide(new[] { R(null, 85), R(L) }).Percent);

    [Fact]
    public void AucuneLectureRendLaMain() => Assert.Null(new FanGuard(Q).Decide(Array.Empty<TempReading>()).Percent);

    [Fact]
    public void RaisonsDePerte()
    {
        var g = new FanGuard(Q);
        Tick(g, 65);
        Assert.Equal(FanReason.SensorHeld, g.Decide(new[] { R(L) }).Reason);
        Assert.Equal(FanReason.SensorLost, g.Decide(new[] { R(L) }).Reason);
        Assert.Equal(FanReason.Recovering, g.Decide(new[] { R(65) }).Reason);
    }

    // Relecture PR-1
    [Fact]
    public void PreregalgeNonDefiniRefuse()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new FanGuard((FanPreset)99));

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void SeuilNonFiniVerrouneAu100(double seuil)
    {
        var g = new FanGuard(Q);
        Assert.Equal(100, Tick(g, 50, seuil));
        Assert.Equal(100, Tick(g, 30, seuil));   // jamais relâché
    }

    [Fact]
    public void TickPerduPuisBonDonneLaCourbeToutDeSuite()
        => Assert.Equal(new int?[] { null, 45 }, Suite(Q, L, 65));

    [Fact]
    public void DeuxPerdusPuisTroisBons()
        => Assert.Equal(new int?[] { null, null, null, null, 45 }, Suite(Q, L, L, 65, 65, 65));

    [Fact]
    public void VerrouTenuQuandSaLectureDevientIllisible()
    {
        var g = new FanGuard(Q);
        Assert.Equal(100, g.Decide(new[] { R(84.0), R(60.0, 85) }).Percent);
        Assert.Equal(100, g.Decide(new[] { R(null), R(60.0, 85) }).Percent);   // illisible ne vaut pas redescendue
        Assert.Equal(100, g.Decide(new[] { R(80.0), R(60.0, 85) }).Percent);
        Assert.NotEqual(100, g.Decide(new[] { R(79.9), R(60.0, 85) }).Percent);
    }

    [Fact]
    public void PendantLaRepriseUneLectureChaudeRendNull()
    {
        var g = new FanGuard(Q);
        Tick(g, L); Tick(g, L);
        Assert.Null(Tick(g, 90));
        Assert.Null(Tick(g, 90));
        Assert.Equal(100, Tick(g, 90));
    }

    // Garde-fou pur : aucune dépendance au système, au journal ni à l'heure
    [Fact]
    public void LeFichierSourceResteDeLaLogiquePure()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "src", "Corral", "Core", "FanGuard.cs")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var src = File.ReadAllText(Path.Combine(dir!, "src", "Corral", "Core", "FanGuard.cs"));
        foreach (var interdit in new[] { "System.IO", "Log.", "DateTime", "Stopwatch", "Environment.TickCount" })
            Assert.DoesNotContain(interdit, src);
    }
}
