using Corral.Core;
using Corral.Models;
using Corral.UI;

namespace Corral.Tests;

/// <summary>
/// Capture de la section Performances (page Graphique, mission M5) par DrawToBitmap, en 1280 × 800, sur un moteur de test.
/// Désactivé par défaut : CORRAL_CAPTURE_DIR=&lt;dossier&gt; dotnet test --filter "Category=Capture"
/// </summary>
[Trait("Category", "Capture")]
public class ChartPageCaptureTests
{
    [Fact]
    public void Capture()
    {
        var outDir = Environment.GetEnvironmentVariable("CORRAL_CAPTURE_DIR");
        if (string.IsNullOrEmpty(outDir))
            return;
        Directory.CreateDirectory(outDir);
        var configDir = Path.Combine(Path.GetTempPath(), "CorralCapture_" + Guid.NewGuid().ToString("N"));
        Lang.Set("fr");
        var thread = new Thread(() =>
        {
            Theme.Set(ThemeMode.Light);
            var settings = new Settings { Theme = ThemeMode.Light, WelcomeDismissed = true };
            settings.ProBalance.Enabled = false;
            using var engine = new Engine(RuleStore.Clone(settings), new NoPower(), foregroundPid: () => -1);
            using var form = new MainForm(engine, new RuleStore(Path.Combine(configDir, "config.json")), settings) { TopMost = true, StartPosition = FormStartPosition.Manual, Location = Origin + new Size(40, 40) };
            form.WindowState = FormWindowState.Normal; // la fenêtre se restaure maximisée : taille fixe pour la capture
            form.Size = new Size(1280, 800);
            form.Show();
            engine.Start();
            Pump(1000);
            form.ShowPage("Graphique");
            Pump(4000); // quelques secondes de mesures pour les trois cartes et la courbe
            DrawTo(form, Path.Combine(outDir, "performances.png"));
            engine.Stop();
            form.CloseForReal();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    /// <summary>Fenêtres sur l'écran secondaire s'il y en a un : l'écran principal reste libre.</summary>
    static readonly Point Origin = Screen.AllScreens.FirstOrDefault(s => !s.Primary)?.WorkingArea.Location ?? Point.Empty;

    static void Pump(int ms)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (DateTime.UtcNow < end)
        {
            Application.DoEvents();
            Thread.Sleep(20);
        }
    }

    static void DrawTo(Form form, string path)
    {
        using var bmp = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bmp, new Rectangle(0, 0, form.Width, form.Height));
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    sealed class NoPower : IPowerPlanApi
    {
        public Guid? GetActive() => null;
        public bool SetActive(Guid plan) => true;
    }
}

/// <summary>Les trois cartes de résumé de la section Performances (sans capture : tourne avec dotnet test).</summary>
public class ChartSummaryTests
{
    [Fact]
    public void SummarizeGivesNowAverageAndPeak()
    {
        Lang.Set("fr");
        var t = DateTime.UtcNow;
        var points = new List<(DateTime Time, double Value)> { (t, 10), (t.AddSeconds(1), 30), (t.AddSeconds(2), 50) };
        var tiles = MainForm.Summarize(points, v => $"{v:0} %");
        Assert.Equal(3, tiles.Count);
        Assert.Equal(new[] { "50 %", "30 %", "50 %" }, tiles.Select(x => x.Item2));
        Assert.All(MainForm.Summarize(Array.Empty<(DateTime Time, double Value)>(), v => $"{v:0} %"), x => Assert.Equal("—", x.Item2));
    }
}
