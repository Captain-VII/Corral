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
    public void HysteresisNeChangeLaVitesseQuaPartirDe3Degres()
    {
        var f = new FanCurveFollower(FanPreset.Quiet);
        Assert.Equal(27, f.Update(50));    // 26,67 arrondi
        Assert.Equal(27, f.Update(51.5));  // variation de 1,5 °C : pas de changement
        Assert.Equal(27, f.Update(52.9));
        Assert.Equal(29, f.Update(53));    // variation de 3 °C : nouvelle vitesse
        Assert.Equal(29, f.Update(50.5));  // 2,5 °C depuis 53 : pas de changement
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
