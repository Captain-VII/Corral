using Corral.Core;
using Corral.Models;
using Corral.UI;

namespace Corral.Tests;

/// <summary>
/// Captures de la mission M2 (onglets Processus et Démarrage) par DrawToBitmap, sur un moteur de test, sans l'appli installée.
/// Désactivé par défaut : CORRAL_CAPTURE_DIR=&lt;dossier&gt; dotnet test --filter "Category=Capture"
/// </summary>
[Trait("Category", "Capture")]
public class ProcessPageCaptureTests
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
            form.Show();
            engine.Start();
            Pump(2500);
            form.ShowPage("Processus");
            Pump(800);
            // Panneau de droite rempli : première ligne sélectionnée (les actions n'apparaissent qu'avec une sélection)
            if (FindAll<BufferedListView>(form).FirstOrDefault(l => l.Visible && l.Items.Count > 0) is { } list)
                list.Items[0].Selected = true;
            Pump(500);
            DrawTo(form, Path.Combine(outDir, "processus.png"));
            form.ShowPage("Démarrage");
            Pump(800);
            DrawTo(form, Path.Combine(outDir, "demarrage.png"));
            engine.Stop();
            form.CloseForReal();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    /// <summary>Fenêtre entière en 1280 × 800 (mission M1) : une capture par section et par onglet, dans l'ordre de la barre latérale.</summary>
    [Fact]
    public void WindowSections()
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
            Pump(2500);
            string[] pages = { "Processus", "Démarrage", "Graphique", "Refroidissement", "Règles", "ProBalance", "Optimisations", "Mode Jeu", "Journal", "Options" };
            string[] names = { "processus", "demarrage", "graphique", "refroidissement", "regles", "probalance", "optimisations", "mode-jeu", "journal", "options" };
            for (int i = 0; i < pages.Length; i++)
            {
                form.ShowPage(pages[i]); // l'ouverture des pages est vérifiée par UiSmokeTests
                Pump(800);
                DrawTo(form, Path.Combine(outDir, $"{i:00}-{names[i]}.png"));
            }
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
