using System.Diagnostics;
using Corral.Core;
using Corral.Models;
using Corral.UI;

namespace Corral.Tests;

/// <summary>
/// Capture de la page Règles (mission M4) par DrawToBitmap, en 1280 × 800, sur un moteur de test.
/// Désactivé par défaut : CORRAL_CAPTURE_DIR=&lt;dossier&gt; dotnet test --filter "Category=Capture"
/// Deux règles de démonstration, la première sélectionnée pour que le panneau de détail s'affiche.
/// </summary>
[Trait("Category", "Capture")]
public class RulesPageCaptureTests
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
            settings.Rules.Add(new Rule { Pattern = "chrome*", Priority = ProcessPriorityClass.BelowNormal, CpuLimitPercent = 40 });
            settings.Rules.Add(new Rule { Pattern = "Discord", Enabled = false, Priority = ProcessPriorityClass.Idle });
            using var engine = new Engine(RuleStore.Clone(settings), new NoPower(), foregroundPid: () => -1);
            using var form = new MainForm(engine, new RuleStore(Path.Combine(configDir, "config.json")), settings) { TopMost = true, StartPosition = FormStartPosition.Manual, Location = Origin + new Size(40, 40) };
            form.WindowState = FormWindowState.Normal; // la fenêtre se restaure maximisée : taille fixe pour la capture
            form.Size = new Size(1280, 800);
            form.Show();
            engine.Start();
            Pump(1000);
            form.ShowPage("Règles");
            // Première règle sélectionnée : le panneau de détail et « Processus concernés » sont remplis
            FindAll<BufferedListView>(form).First(l => l.Visible && l.Items.Count > 0).Items[0].Selected = true;
            Pump(800);
            DrawTo(form, Path.Combine(outDir, "regles.png"));
            engine.Stop();
            form.CloseForReal();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    /// <summary>Fenêtres sur l'écran secondaire s'il y en a un : l'écran principal reste libre.</summary>
    static readonly Point Origin = Screen.AllScreens.FirstOrDefault(s => !s.Primary)?.WorkingArea.Location ?? Point.Empty;

    static IEnumerable<T> FindAll<T>(Control root) where T : Control =>
        (root is T match ? new[] { match } : Enumerable.Empty<T>()).Concat(root.Controls.Cast<Control>().SelectMany(FindAll<T>));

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
