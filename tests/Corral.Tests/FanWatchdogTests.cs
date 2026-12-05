using System.Diagnostics;
using Corral.Core;

namespace Corral.Tests;

/// <summary>Surveillant de la boucle de régulation : horloge simulée pour les règles, vraie horloge pour le fil de fond.</summary>
public class FanWatchdogTests
{
    // Horloge monotone : ticks de Stopwatch (la fréquence varie selon la machine, tout passe par S()).
    static readonly long T0 = S(100);
    static long S(double secondes) => (long)(secondes * Stopwatch.Frequency);
    static readonly TimeSpan Limite = TimeSpan.FromSeconds(5);

    sealed class Banc : IDisposable
    {
        public long Now = T0, Beat = T0;
        public int Stalls;
        public FanWatchdog Dog;
        // Période très longue : seul Check() fait avancer le surveillant, le fil ne se réveille pas pendant le test.
        public Banc() => Dog = new FanWatchdog(() => Beat, () => Now, () => Stalls++, Limite, TimeSpan.FromHours(1));
        public void Dispose() => Dog.Dispose();
    }

    [Fact]
    public void BattementARecentQuaranteNeufDixiemesDeSecondeNeDeclenchePas()
    {
        using var b = new Banc();
        b.Now = (T0 + S(4.9));
        b.Dog.Check();
        Assert.Equal(0, b.Stalls);
    }

    [Fact]
    public void BattementAcinqSecondesPileNeDeclenchePas()
    {
        using var b = new Banc();
        b.Now = (T0 + S(5));
        b.Dog.Check();
        Assert.Equal(0, b.Stalls);
    }

    [Fact]
    public void BattementACinqVirguleUneSecondeDeclencheUneFois()
    {
        using var b = new Banc();
        b.Now = (T0 + S(5.1));
        b.Dog.Check();
        Assert.Equal(1, b.Stalls);
    }

    [Fact]
    public void DixControlesPendantLeBlocageNeDeclenchentQuUneFois()
    {
        using var b = new Banc();
        b.Now = (T0 + S(6));
        for (var i = 0; i < 10; i++)
        {
            b.Dog.Check();
            b.Now += S(1);
        }
        Assert.Equal(1, b.Stalls);
    }

    [Fact]
    public void BlocageRepriseNouveauBlocageDeclenchentDeuxFois()
    {
        using var b = new Banc();
        b.Now = (T0 + S(6));
        b.Dog.Check();
        Assert.Equal(1, b.Stalls);

        b.Beat = b.Now; // la boucle bat de nouveau
        b.Now += S(1);
        b.Dog.Check();
        Assert.Equal(1, b.Stalls);

        b.Now += S(6); // elle se bloque encore
        b.Dog.Check();
        Assert.Equal(2, b.Stalls);
    }

    [Fact]
    public void UnOnStallEnEchecNEstPasRejoueEnBoucle()
    {
        var n = 0;
        using var dog = new FanWatchdog(() => T0, () => (T0 + S(9)), () => { n++; throw new InvalidOperationException("échec"); }, Limite, TimeSpan.FromHours(1));
        Assert.Throws<InvalidOperationException>(dog.Check);
        dog.Check();
        Assert.Equal(1, n);
    }

    [Theory]
    [InlineData(true)]  // lastBeat lève
    [InlineData(false)] // now lève
    public void UnBattementIllisibleRendLaMainUneFoisPuisSeRearme(bool beatLeve)
    {
        var casse = true;
        var stalls = 0;
        long Lit(bool leve) => casse && leve ? throw new InvalidOperationException("illisible") : T0;
        using var dog = new FanWatchdog(() => Lit(beatLeve), () => Lit(!beatLeve), () => stalls++, Limite, TimeSpan.FromHours(1));

        dog.Check();
        dog.Check();
        Assert.Equal(1, stalls); // rien ne sort de Check, et une seule fois par panne

        casse = false;
        dog.Check(); // la lecture revient : réarmé
        casse = true;
        dog.Check();
        Assert.Equal(2, stalls);
    }

    [Fact]
    public void DisposeDepuisOnStallNeBloquePas()
    {
        FanWatchdog? dog = null;
        using var pret = new ManualResetEventSlim(false);
        using var fini = new ManualResetEventSlim(false);
        dog = new FanWatchdog(() => T0, () => (T0 + S(60)), () => { pret.Wait(); dog!.Dispose(); fini.Set(); },
            Limite, TimeSpan.FromMilliseconds(20));
        pret.Set();
        Assert.True(fini.Wait(TimeSpan.FromSeconds(2)));
        var sw = Stopwatch.StartNew();
        while (dog.IsRunning && sw.Elapsed < TimeSpan.FromSeconds(2)) Thread.Sleep(10);
        Assert.False(dog.IsRunning);
    }

    [Fact]
    public void LeConstructeurRefuseLesDelegesNuls()
    {
        Assert.Throws<ArgumentNullException>(() => new FanWatchdog(null!, () => 0, () => { }, Limite));
        Assert.Throws<ArgumentNullException>(() => new FanWatchdog(() => 0, null!, () => { }, Limite));
        Assert.Throws<ArgumentNullException>(() => new FanWatchdog(() => 0, () => 0, null!, Limite));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1000)]
    [InlineData(-1)] // Timeout.InfiniteTimeSpan
    [InlineData(2_000_000_000)] // plus d'un jour : conversion en ticks hors de propos
    public void LeConstructeurRefuseUneLimiteInvalide(long ms)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FanWatchdog(() => 0, () => 0, () => { }, TimeSpan.FromMilliseconds(ms)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1000)]
    [InlineData(-1)] // Timeout.InfiniteTimeSpan
    [InlineData(long.MaxValue / 20000)] // dépasse ce que Wait accepte
    public void LeConstructeurRefuseUnePeriodeInvalide(long ms)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FanWatchdog(() => 0, () => 0, () => { }, Limite, TimeSpan.FromMilliseconds(ms)));
    }

    [Fact]
    public void LeConstructeurRefuseUnePeriodeSousLaMilliseconde()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new FanWatchdog(() => 0, () => 0, () => { }, Limite, TimeSpan.FromTicks(5000)));
    }

    [Fact]
    public void UneHorlogeQuiReculeNeDeclenchePas()
    {
        using var b = new Banc();
        b.Now = T0 - S(60); // now < lastBeat : jamais un faux blocage
        b.Dog.Check();
        Assert.Equal(0, b.Stalls);
    }

    [Fact]
    public void LeFilDeFondDeclencheAvecLaVraieHorlogeEtSeTait()
    {
        var stalls = 0;
        var beat = FanWatchdog.Timestamp();
        var sw = Stopwatch.StartNew();
        using var dog = new FanWatchdog(() => beat, () => FanWatchdog.Timestamp(), () => Interlocked.Increment(ref stalls),
            TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(50));

        // Personne ne bat : le surveillant doit déclencher une fois, sous 2 s.
        while (Volatile.Read(ref stalls) == 0 && sw.Elapsed < TimeSpan.FromSeconds(2)) Thread.Sleep(10);
        Assert.Equal(1, Volatile.Read(ref stalls));
        Assert.InRange(sw.ElapsedMilliseconds, 250, 1999);

        Thread.Sleep(300); // plusieurs périodes de plus : toujours une seule fois
        Assert.Equal(1, Volatile.Read(ref stalls));
    }

    [Fact]
    public void DisposeArreteLeFil()
    {
        var stalls = 0;
        var dog = new FanWatchdog(() => T0, () => (T0 + S(60)), () => Interlocked.Increment(ref stalls),
            Limite, TimeSpan.FromHours(1));
        Assert.True(dog.IsRunning);
        dog.Dispose();
        Assert.False(dog.IsRunning);
        dog.Dispose(); // idempotent
    }

    [Fact]
    public void ApresDisposeLeFilNeDeclencheJamais()
    {
        var stalls = 0;
        var dog = new FanWatchdog(() => T0, () => FanWatchdog.Timestamp(), () => Interlocked.Increment(ref stalls),
            TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500));
        dog.Dispose(); // avant la première période
        Thread.Sleep(700);
        Assert.Equal(0, Volatile.Read(ref stalls));
    }

    [Fact]
    public void AucuneApiNAccepteUnBattementExterne()
    {
        // Seules méthodes publiques : Check() et Dispose(), aucun paramètre venant de l'appelant.
        var methodes = typeof(FanWatchdog).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName).ToList();
        Assert.All(methodes, m => Assert.Empty(m.GetParameters()));
        Assert.Equal(new[] { "Check", "Dispose" }, methodes.Select(m => m.Name).OrderBy(n => n).ToArray());
    }
}
