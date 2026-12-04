using Corral.Core;
using Xunit.Abstractions;

namespace Corral.Tests;

/// <summary>Faux NVML : simule une bibliothèque absente, un point d'entrée manquant ou une carte lue.</summary>
internal sealed class FakeNvml : INvml
{
    readonly Func<GpuReading?> _read;
    public FakeNvml(Func<GpuReading?> read) => _read = read;
    public GpuReading? ReadFirst() => _read();
}

public class GpuFansTests
{
    readonly ITestOutputHelper _out;
    public GpuFansTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void SansNvmlIndisponibleSansErreur()
    {
        Assert.Null(GpuFans.Read(new FakeNvml(() => throw new DllNotFoundException("nvml.dll"))));
        Assert.Null(GpuFans.Read(new FakeNvml(() => throw new EntryPointNotFoundException("nvmlDeviceGetFanSpeed_v2"))));
        Assert.Null(GpuFans.Read(new FakeNvml(() => null)));
    }

    [Fact]
    public void LaLectureEstRenduePourLaCarte()
    {
        var reading = new GpuReading("Fausse carte", 45, new[] { 40, 42 });
        Assert.Same(reading, GpuFans.Read(new FakeNvml(() => reading)));
    }

    [Fact]
    public void LectureDeLaVraieCarteNeLeveRien()
    {
        // Lecture seule sur la machine de test. Affiche la valeur lue : dotnet test --filter GpuFansTests --logger "console;verbosity=detailed"
        var reading = GpuFans.Read();
        if (reading is null)
        {
            _out.WriteLine("GPU NVIDIA indisponible (pas de carte ou pas de nvml.dll)");
            return;
        }
        _out.WriteLine($"{reading.Name} : {reading.TempC} °C, ventilateurs {string.Join(", ", reading.FanPercents)} %");
        Assert.True(FanCurves.IsPlausible(reading.TempC));
        Assert.All(reading.FanPercents, p => Assert.InRange(p, 0, 100));
    }
}
