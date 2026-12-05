using System.Diagnostics;
using Corral.Core;

namespace Corral.Tests;

public class FanIoTests
{
    static readonly TimeSpan Limite = TimeSpan.FromMilliseconds(200);

    static FakeFanDevice Carte() => new() { Reading = new FanSample(new[] { 61.0 }, new[] { 40 }) };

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
            io.Call(() => dev.Sample(), Limite);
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
    public void ExceptionLeveeDevientEchecTypeSansCrash()
    {
        var dev = new FakeFanDevice { Fault = new InvalidOperationException("pilote en panne") };
        var io = new FanIo();

        var r = io.Call(() => dev.Sample(), Limite);

        Assert.Equal(FanCallStatus.Threw, r.Status);
        Assert.False(io.Stuck);
    }

    [Fact]
    public void MilleAppelsDeSuiteNeFuientPasDeFil()
    {
        var io = new FanIo();
        var dev = Carte();
        io.Call(() => dev.Sample(), Limite); // échauffement du pool de fils

        // Les fils distincts qui ont servi, et non le compteur du processus : les autres classes de test tournent en parallèle.
        var fils = new HashSet<int>();
        for (int i = 0; i < 1000; i++)
            Assert.Equal(FanCallStatus.Ok, io.Call(() => { fils.Add(Environment.CurrentManagedThreadId); return dev.Sample(); }, Limite).Status);

        Assert.True(fils.Count <= 10, $"{fils.Count} fils distincts pour 1000 appels de suite");
        Assert.Equal(1001, dev.Journal.Count);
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
}
