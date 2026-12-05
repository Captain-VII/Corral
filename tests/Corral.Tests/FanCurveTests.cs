using Corral.Core;

namespace Corral.Tests;

public class FanCurveTests
{
    [Theory]
    [InlineData(FanPreset.Quiet, 20.0, 20)]      // sous le premier point : plancher
    [InlineData(FanPreset.Quiet, 40.0, 20)]
    [InlineData(FanPreset.Quiet, 47.5, 25)]    // milieu de 40→20 et 55→30
    [InlineData(FanPreset.Quiet, 55.0, 30)]
    [InlineData(FanPreset.Quiet, 60.0, 38)]      // 37,5 arrondi vers le haut
    [InlineData(FanPreset.Quiet, 85.0, 100)]
    [InlineData(FanPreset.Quiet, 95.0, 100)]     // au-dessus du dernier point : 100
    [InlineData(FanPreset.Balanced, 40.0, 30)]
    [InlineData(FanPreset.Balanced, 75.0, 85)]
    [InlineData(FanPreset.Performance, 20.0, 50)] // plancher de Performance
    [InlineData(FanPreset.Performance, 60.0, 90)]
    [InlineData(FanPreset.Performance, 70.0, 100)]
    public void CourbeDonneLesValeursDeLEtude(FanPreset preset, double temp, int expected)
    {
        Assert.Equal(expected, FanCurves.PercentAt(preset, temp));
    }

    [Theory]
    [InlineData(FanPreset.Quiet)]
    [InlineData(FanPreset.Balanced)]
    [InlineData(FanPreset.Performance)]
    public void VitesseNeDescendJamaisEtResteDansLesBornes(FanPreset preset)
    {
        int last = 0;
        for (double t = FanCurves.MinValidC; t <= FanCurves.MaxValidC; t += 0.5)
        {
            var p = FanCurves.PercentAt(preset, t)!.Value;
            Assert.InRange(p, 0, 100);
            Assert.True(p >= last, $"la vitesse baisse à {t} °C");
            last = p;
        }
    }

    [Fact]
    public void PleinRegimeVautCentPourcentQuelleQueSoitLaTemperature()
    {
        Assert.Equal(100, FanCurves.PercentAt(FanPreset.FullSpeed, 30));
        Assert.Equal(100, FanCurves.PercentAt(FanPreset.FullSpeed, double.NaN));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-5.0)]
    [InlineData(0.0)]    // capteur absent
    [InlineData(255.0)]  // valeur aberrante
    [InlineData(121.0)]
    public void TemperatureAbsurdeDonneNullPourLesCourbes(double temp)
    {
        Assert.Null(FanCurves.PercentAt(FanPreset.Quiet, temp));
        Assert.Null(FanCurves.PercentAt(FanPreset.Balanced, temp));
        Assert.Null(FanCurves.PercentAt(FanPreset.Performance, temp));
    }

    [Fact]
    public void ConstantesDeSecuriteSignees()
    {
        Assert.Equal(20, FanCurves.FloorPercent);
        Assert.Equal(83, FanCurves.GpuOverheatC);
        Assert.Equal(85, FanCurves.CpuOverheatC);
        Assert.Equal(3, FanCurves.OverheatReleaseMarginC);
        Assert.Equal(3, FanCurves.HysteresisC);
    }

    // Réécrit (M1) : l'ancien test figeait une hystérésis dans les deux sens, donc une montée retardée (C7).
    [Fact]
    public void HysteresisMonteToutDeSuiteEtNeBaisseQuaPartirDe3Degres()
    {
        var f = new FanCurveFollower(FanPreset.Quiet);
        Assert.Equal(27, f.Update(50));    // 26,67 arrondi
        Assert.Equal(27, f.Update(49));    // baisse de 1 °C : inchangé
        Assert.Equal(27, f.Update(47.1));  // baisse de 2,9 °C depuis 50 : inchangé
        Assert.Equal(25, f.Update(47));    // baisse de 3,0 °C : recalculé
        Assert.Equal(27, f.Update(50));    // montée : tout de suite
    }

    [Theory]
    [InlineData(82.1, 85.0, 91, 100)]  // la montée de 2,9 °C n'est plus retardée
    [InlineData(67.0, 67.4, 50, 51)]   // montée de 0,4 °C
    [InlineData(80.0, 77.1, 85, 85)]   // baisse de 2,9 °C : inchangé
    [InlineData(80.0, 77.0, 85, 76)]   // baisse de 3,0 °C : recalculé
    [InlineData(64.1, 61.1, 44, 39)]   // 64,1 - 61,1 vaut 2,99999… en flottant : la tolérance le rattrape
    public void HysteresisSilencieuxDeuxTemperatures(double avant, double apres, int attenduAvant, int attenduApres)
    {
        var f = new FanCurveFollower(FanPreset.Quiet);
        Assert.Equal(attenduAvant, f.Update(avant));
        Assert.Equal(attenduApres, f.Update(apres));
    }

    [Fact]
    public void DescenteLenteSuivieDepuisLaDerniereTemperatureCalculee()
    {
        var f = new FanCurveFollower(FanPreset.Quiet);
        Assert.Equal(new int?[] { 85, 85, 85, 76 }, new[] { 80.0, 79, 78, 77 }.Select(t => f.Update(t)).ToArray());
    }

    [Fact]
    public void CliquetMonteEtTientLaBaisse()
    {
        var f = new FanCurveFollower(FanPreset.Quiet);
        Assert.Equal(new int?[] { 50, 55, 55, 55, 60 }, new[] { 67.0, 69, 67, 69, 71 }.Select(t => f.Update(t)).ToArray());
    }

    [Theory]
    [InlineData(FanPreset.Quiet)]
    [InlineData(FanPreset.Balanced)]
    [InlineData(FanPreset.Performance)]
    public void SortieToujoursEntreCourbeReelleEtCourbeReellePlus3(FanPreset preset)
    {
        var rnd = new Random(20261205);
        for (int suite = 0; suite < 5000; suite++)
        {
            var f = new FanCurveFollower(preset);
            double t = 20 + 0.5 * rnd.Next(0, 161);
            for (int tick = 0; tick < 20; tick++)
            {
                t = Math.Clamp(t + 0.5 * rnd.Next(-8, 9), 20, 100);
                var sortie = f.Update(t)!.Value;
                Assert.True(sortie >= FanCurves.PercentAt(preset, t), $"suite {suite}, {t} °C : refroidit moins que la courbe");
                Assert.True(sortie <= FanCurves.PercentAt(preset, t + 3), $"suite {suite}, {t} °C : suit une température trop ancienne");
            }
        }
    }

    [Fact]
    public void CapteurAbsentRendLaMainPuisLaCourbeRepart()
    {
        var f = new FanCurveFollower(FanPreset.Quiet);
        Assert.Equal(27, f.Update(50));
        Assert.Null(f.Update(double.NaN));
        Assert.Equal(27, f.Update(50)); // recalculé après la coupure, pas une valeur figée
    }

    [Fact]
    public void PleinRegimeSuitSansCapteur()
    {
        var f = new FanCurveFollower(FanPreset.FullSpeed);
        Assert.Equal(100, f.Update(30));
        Assert.Equal(100, f.Update(double.NaN));
    }
}
