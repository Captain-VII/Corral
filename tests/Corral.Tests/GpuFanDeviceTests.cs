using System.Text.RegularExpressions;
using Corral.Core;

namespace Corral.Tests;

/// <summary>GpuFanDevice (M7a) sur un faux NVML, et règles de sources (M7b) : aucun test n'écrit sur la vraie carte.</summary>
public class GpuFanDeviceTests
{
    sealed class FauxNvml : INvmlControl
    {
        public uint InitCode, Fans = 2, Policy, Min = 30, Max = 100, Temp = 55;
        public uint? FailSetOnFan;
        public uint SetCode = GpuFanDevice.NoPermission;
        public bool NoDll, NoPolicyFunction;
        public readonly List<string> Journal = new();
        public readonly Dictionary<uint, uint> Speeds = new();
        public int Shutdowns;

        public uint Init() { if (NoDll) throw new DllNotFoundException("nvml.dll"); Journal.Add("Init"); return InitCode; }
        public uint Shutdown() { Shutdowns++; return 0; }
        public uint GetCount(out uint count) { count = 1; return 0; }
        public uint GetHandle(uint index, out IntPtr device) { device = new IntPtr(42); return 0; }
        public uint GetTemperature(IntPtr device, out uint tempC) { tempC = Temp; return 0; }
        public uint GetNumFans(IntPtr device, out uint fans) { fans = Fans; return 0; }
        public uint GetFanSpeed(IntPtr device, uint fan, out uint percent) { percent = Speeds.TryGetValue(fan, out var v) ? v : 33; return 0; }
        public uint GetFanControlPolicy(IntPtr device, uint fan, out uint policy)
        {
            if (NoPolicyFunction) throw new EntryPointNotFoundException("nvmlDeviceGetFanControlPolicy_v2");
            policy = Policy; return 0;
        }
        public uint GetMinMaxFanSpeed(IntPtr device, out uint min, out uint max) { min = Min; max = Max; return 0; }
        public uint SetFanSpeed(IntPtr device, uint fan, uint percent)
        {
            Journal.Add($"Set{fan}:{percent}");
            if (FailSetOnFan == fan) return SetCode;
            Speeds[fan] = percent; return 0;
        }
        public uint SetDefaultFanSpeed(IntPtr device, uint fan) { Journal.Add($"Default{fan}"); return 0; }
    }

    static (FauxNvml, GpuFanDevice) Ouvert(uint min = 20)
    {
        var nvml = new FauxNvml { Min = min };
        var dev = new GpuFanDevice(nvml);
        Assert.Null(dev.Open());
        return (nvml, dev);
    }

    [Theory]
    [InlineData(0, 20)]
    [InlineData(19, 20)]
    [InlineData(20, 20)]
    [InlineData(50, 50)]
    [InlineData(100, 100)]
    public void SetPercentBorneAuPlancherEtRegleTousLesVentilateurs(int demande, int ecrit)
    {
        var (nvml, dev) = Ouvert();
        Assert.True(dev.SetPercent(demande));
        Assert.Equal(new[] { $"Set0:{ecrit}", $"Set1:{ecrit}" }, nvml.Journal.Where(j => j.StartsWith("Set")));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    [InlineData(1000)]
    public void SetPercentHorsBornesNeRegleRien(int demande)
    {
        var (nvml, dev) = Ouvert();
        Assert.False(dev.SetPercent(demande));
        Assert.DoesNotContain(nvml.Journal, j => j.StartsWith("Set"));
    }

    [Fact]
    public void LeMinimumAnnonceParLaCarteReleveLePlancher()
    {
        var (nvml, dev) = Ouvert(min: 30);
        Assert.Equal(30, dev.Floor);
        Assert.True(dev.SetPercent(20));
        Assert.Contains("Set0:30", nvml.Journal);
    }

    [Fact]
    public void LeSecondVentilateurRefuseRendLaMainSurLesDeux()
    {
        var (nvml, dev) = Ouvert();
        nvml.FailSetOnFan = 1;
        Assert.False(dev.SetPercent(60));
        Assert.Equal(new[] { "Set0:60", "Set1:60", "Default0", "Default1" }, nvml.Journal.Skip(1));
    }

    [Fact]
    public void PolitiqueDejaManuelleRefuse()
    {
        var dev = new GpuFanDevice(new FauxNvml { Policy = 1 });
        Assert.Contains("autre logiciel", dev.Open());
    }

    [Fact]
    public void FonctionDePolitiqueAbsenteNeBloquePas() => Assert.Null(new GpuFanDevice(new FauxNvml { NoPolicyFunction = true }).Open());

    [Fact]
    public void NvmlAbsentDonneUnMotifSansException()
    {
        var dev = new GpuFanDevice(new FauxNvml { NoDll = true });
        Assert.Contains("NVML absent", dev.Open());
        Assert.False(dev.Restore(null));
        Assert.Null(dev.Sample());
        dev.Dispose();
    }

    [Fact]
    public void AucunVentilateurOuNvmlMuet()
    {
        Assert.Contains("pas de ventilateur", new GpuFanDevice(new FauxNvml { Fans = 0 }).Open());
        Assert.Contains("ne répond pas", new GpuFanDevice(new FauxNvml { InitCode = 999 }).Open());
    }

    [Fact]
    public void RestoreSansOpenRendLaMainEtSeRepete()
    {
        var nvml = new FauxNvml();
        using var dev = new GpuFanDevice(nvml);
        Assert.True(dev.Restore(null));
        Assert.True(dev.Restore(new[] { new FanOrigin(FanDeviceKind.Gpu, 0, FanOriginMode.Manual, 77) })); // jamais la valeur de la fiche (D4)
        Assert.Equal(new[] { "Init", "Default0", "Default1", "Default0", "Default1" }, nvml.Journal);
    }

    [Fact]
    public void OriginesEtLecture()
    {
        var (nvml, dev) = Ouvert();
        nvml.Speeds[0] = 40;
        Assert.Equal(2, dev.ReadOrigins()!.Count);
        Assert.All(dev.ReadOrigins()!, o => Assert.Equal(FanOriginMode.Automatic, o.Mode));
        var s = dev.Sample()!;
        Assert.Equal(55, Assert.Single(s.TempsC));
        Assert.Equal(new[] { 40, 33 }, s.FanPercents);
    }

    [Fact]
    public void DisposeFermeNvmlUneFois()
    {
        var (nvml, dev) = Ouvert();
        dev.Dispose();
        dev.Dispose();
        Assert.Equal(1, nvml.Shutdowns);
        Assert.False(dev.SetPercent(50));
    }

    // ------------------------------------------------------------------ règles de sources (M7b, C4)

    static IEnumerable<(string Name, string Text)> Sources()
    {
        var src = Path.GetDirectoryName(Path.GetDirectoryName(FanRegulatorTests.Source("x")))!;
        return Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories).Select(f => (Path.GetFileName(f), File.ReadAllText(f)));
    }

    [Fact]
    public void LesFonctionsDEcritureNeSontQueDansNvmlControlNative()
    {
        foreach (var (name, text) in Sources())
            if (name != "NvmlControlNative.cs")
            {
                Assert.DoesNotContain("nvmlDeviceSetFanSpeed", text);
                Assert.DoesNotContain("nvmlDeviceSetDefaultFanSpeed", text);
                Assert.DoesNotContain("SetFanControlPolicy", text);
            }
    }

    [Fact]
    public void ChaqueImportNvmlVientDeSystem32()
    {
        foreach (var (name, text) in Sources())
            foreach (Match m in Regex.Matches(text, @"\[DllImport\(""nvml\.dll"""))
            {
                var previousLine = text[..m.Index].TrimEnd().Split('\n')[^1]; // l'attribut juste au-dessus
                Assert.Contains("DllImportSearchPath.System32", previousLine);
            }
    }

    [Fact]
    public void AucunPiloteNiOutilSysteme()
    {
        foreach (var (name, text) in Sources())
            foreach (var interdit in new[] { "WinRing0", "R0LibreHardwareMonitor", "pnputil", "bcdedit", "sc create", "VulnerableDriverBlocklistEnable" })
                Assert.DoesNotContain(interdit, text);
    }

    [Fact]
    public void AucunTestNInstancieLeVraiNvml()
    {
        var tests = Path.GetDirectoryName(FanRegulatorTests.TestFile())!;
        foreach (var f in Directory.EnumerateFiles(tests, "*.cs"))
            Assert.DoesNotContain("new " + nameof(NvmlControlNative), File.ReadAllText(f));
    }
}
