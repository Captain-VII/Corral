using System.Collections.Concurrent;
using System.Diagnostics;
using Corral.Core;

namespace Corral.Tests;

public class FanIoTests
{
    static readonly TimeSpan Limite = TimeSpan.FromMilliseconds(200);
    static readonly TimeSpan Attente = TimeSpan.FromSeconds(5);

    static FakeFanDevice Carte() => new() { Reading = new FanSample(new[] { 61.0 }, new[] { 40 }) };

    static int NombreDeFils()
    {
        using var processus = Process.GetCurrentProcess();
        return processus.Threads.Count;
    }

    [Fact]
    public void AppelNormalRenduLaValeur()
    {
        var io = new FanIo();
        var r = io.Call(() => Carte().Sample(), Limite);

        Assert.Equal(FanCallStatus.Ok, r.Status);
        Assert.Equal(40, r.Value!.FanPercents[0]);
        Assert.False(io.Stuck);
    }

    [Fact]
    public void AppelQuiDureRendLaMainEtMarqueBloque()
    {
        // Un appel de 5 s est simulé par un événement libéré en fin de test : la classe reste courte.
        using var gate = new ManualResetEventSlim(false);
        var dev = new FakeFanDevice { Gate = gate };
        var io = new FanIo();
        var chrono = Stopwatch.StartNew();
        try
        {
            var r = io.Call(() => dev.Sample(), Limite);

            Assert.Equal(FanCallStatus.TimedOut, r.Status);
            Assert.True(chrono.ElapsedMilliseconds <= 400, $"main rendue en {chrono.ElapsedMilliseconds} ms");
            Assert.True(io.Stuck);
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public void AprèsBlocageUnDeuxièmeAppelNExécuteRien()
    {
        using var gate = new ManualResetEventSlim(false);
        var dev = new FakeFanDevice { Gate = gate };
        var io = new FanIo();
        try
        {
            Assert.Equal(FanCallStatus.TimedOut, io.Call(() => dev.Sample(), Limite).Status);
            // Le délai peut expirer avant même que l'appel n'entre dans le faux : on attend l'entrée, pas un compte de temps.
            Assert.True(dev.AppelDemarre.Wait(Attente));
            var r = io.Call(() => dev.Sample(), Limite);

            Assert.Equal(FanCallStatus.Refused, r.Status);
            Assert.Equal(1, dev.Journal.Count(a => a == "Sample"));
        }
        finally
        {
            gate.Set();
        }
    }

    [Fact]
    public void BloquéResteBloquéMêmeSiLaFonctionFinitPlusTard()
    {
        using var gate = new ManualResetEventSlim(false);
        var dev = new FakeFanDevice { Gate = gate };
        var io = new FanIo();

        Assert.Equal(FanCallStatus.TimedOut, io.Call(() => dev.Sample(), Limite).Status);
        gate.Set(); // la fonction finit enfin, tardivement : son résultat est ignoré
        Assert.True(dev.AppelTermine.Wait(Attente));

        Assert.True(io.Stuck);
        var suivant = io.Call(() => dev.Sample(), Limite);
        Assert.Equal(FanCallStatus.Refused, suivant.Status);
        Assert.Null(suivant.Value);
        Assert.Equal(1, dev.Journal.Count(a => a == "Sample"));
    }

    [Fact]
    public void ExceptionLeveeDevientEchecTypeSansCrash()
    {
        var dev = new FakeFanDevice { Fault = new InvalidOperationException("pilote en panne") };
        var io = new FanIo();

        var r = io.Call(() => dev.Sample(), Limite);

        Assert.Equal(FanCallStatus.Threw, r.Status);
        Assert.False(io.Stuck);
    }

    [Fact]
    public void ThrewPorteLExceptionDOrigine()
    {
        var erreur = new InvalidOperationException("pilote en panne");
        var dev = new FakeFanDevice { Fault = erreur };

        var r = new FanIo().Call(() => dev.Sample(), Limite);

        Assert.Equal(FanCallStatus.Threw, r.Status);
        Assert.Same(erreur, r.Error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void DelaiNulOuNegatifEstRefuséSansRienLancer(int millisecondes)
    {
        var dev = Carte();
        var io = new FanIo();

        Assert.Throws<ArgumentOutOfRangeException>(() => io.Call(() => dev.Sample(), TimeSpan.FromMilliseconds(millisecondes)));
        Assert.True(dev.Journal.IsEmpty);
        Assert.False(io.Stuck);
    }

    [Fact]
    public void DelaiInfiniEstRefuséSansRienLancer()
    {
        var dev = Carte();
        var io = new FanIo();

        Assert.Throws<ArgumentOutOfRangeException>(() => io.Call(() => dev.Sample(), Timeout.InfiniteTimeSpan));
        Assert.True(dev.Journal.IsEmpty);
    }

    [Fact]
    public void DeuxAppelantsEnParallèleNeFontPasPlanter()
    {
        var io = new FanIo();
        var dev = Carte();
        var statuts = new ConcurrentBag<FanCallStatus>();

        Parallel.For(0, 2, _ =>
        {
            for (int i = 0; i < 50; i++)
                statuts.Add(io.Call(() => dev.Sample(), TimeSpan.FromSeconds(2)).Status);
        });

        Assert.Equal(100, statuts.Count);
        Assert.All(statuts, s => Assert.Equal(FanCallStatus.Ok, s));
        Assert.False(io.Stuck);
    }

    [Fact]
    public void MilleAppelsDeSuiteNeLaissentPasDeFilVivant()
    {
        var io = new FanIo();
        var dev = Carte();
        int avant = NombreDeFils();

        // Chaque appel a son fil dédié : il doit disparaître une fois la fonction finie.
        for (int i = 0; i < 1000; i++)
            Assert.Equal(FanCallStatus.Ok, io.Call(() => dev.Sample(), Limite).Status);

        // Les autres classes de test tournent en parallèle : on laisse retomber les fils transitoires.
        var chrono = Stopwatch.StartNew();
        int apres = NombreDeFils();
        while (apres - avant > 5 && chrono.Elapsed < TimeSpan.FromSeconds(10))
        {
            Thread.Sleep(50);
            apres = NombreDeFils();
        }

        Assert.True(apres - avant <= 5, $"fils : {avant} avant, {apres} après 1000 appels");
        Assert.Equal(1000, dev.Journal.Count);
    }

    [Fact]
    public void UneSeuleExceptionNeBloquePasLAppareil()
    {
        // Choix de test : seul un dépassement de délai met l'appareil hors service ; une panne passagère non.
        var dev = new FakeFanDevice { Fault = new InvalidOperationException("passager") };
        var io = new FanIo();
        Assert.Equal(FanCallStatus.Threw, io.Call(() => dev.Sample(), Limite).Status);

        dev.Fault = null;
        dev.Reading = new FanSample(new[] { 50.0 }, new[] { 30 });

        Assert.Equal(FanCallStatus.Ok, io.Call(() => dev.Sample(), Limite).Status);
        Assert.False(io.Stuck);
    }

    [Fact]
    public void SetPercentHorsBornesEstRefuséEtJournalisé()
    {
        var dev = new FakeFanDevice();

        Assert.False(dev.SetPercent(-1));
        Assert.False(dev.SetPercent(101));
        Assert.True(dev.SetPercent(0));
        Assert.True(dev.SetPercent(100));
        Assert.Equal(new[] { "SetPercent:-1", "SetPercent:101", "SetPercent:0", "SetPercent:100" }, dev.Journal.ToArray());
    }
}
