using Corral.Core;
using Corral.Models;
using Corral.UI;

namespace Corral.Tests;

/// <summary>
/// Captures d'écran de l'interface (thèmes clair et sombre) dans tools/.
/// Désactivé par défaut : CORRAL_SCREENSHOTS=1 dotnet test --filter Screenshot
/// </summary>
public class ScreenshotTests
{
    [Fact]
    public void Screenshot()
    {
        if (Environment.GetEnvironmentVariable("CORRAL_SCREENSHOTS") != "1")
            return;
        var outDir = Environment.GetEnvironmentVariable("CORRAL_SCREENSHOTS_DIR") ?? Path.GetTempPath();
        var configDir = Path.Combine(Path.GetTempPath(), "CorralShots_" + Guid.NewGuid().ToString("N"));
        Lang.Set(Environment.GetEnvironmentVariable("CORRAL_SCREENSHOTS_LANG") ?? "fr");
        var thread = new Thread(() =>
        {
            foreach (var mode in new[] { ThemeMode.Dark, ThemeMode.Light })
            {
                Theme.Set(mode);
                var settings = new Settings { Theme = mode };
                settings.ProBalance.Enabled = false;
                settings.Rules.Add(new Rule { Pattern = "chrome*", Priority = System.Diagnostics.ProcessPriorityClass.BelowNormal, AffinityMask = 0xFF, UseCpuSets = true });
                settings.Rules.Add(new Rule { Pattern = "jeu.exe", Priority = System.Diagnostics.ProcessPriorityClass.High, IsGame = true, EfficiencyMode = false });
                settings.Rules.Add(new Rule { Pattern = "sauvegarde*", Enabled = false, Priority = System.Diagnostics.ProcessPriorityClass.Idle, CpuLimitPercent = 20, MemoryLimitMB = 2048 });
                using var engine = new Engine(RuleStore.Clone(settings), new NoPower(), foregroundPid: () => -1);
                settings.ProBalance.Enabled = true; // seulement côté interface : affiche le seuil sans que le moteur agisse
                using var form = new MainForm(engine, new RuleStore(Path.Combine(configDir, "config.json")), settings) { TopMost = true, StartPosition = FormStartPosition.Manual, Location = Origin + new Size(40, 40), WindowState = FormWindowState.Normal };
                form.Show();
                engine.Start();
                Pump(2500);
                Capture(form, Path.Combine(outDir, $"shot-{mode}.png"));

                using (var overlay = new OverlayWindow(new OverlaySettings { X = Origin.X + 1200, Y = Origin.Y + 40 }))
                {
                    overlay.Show();
                    overlay.SetSnapshot(new EngineSnapshot(67, false, Array.Empty<ProcessRow>(), GameMode: true, MemoryUsed: 11L << 30, MemoryTotal: 32L << 30));
                    Pump(300);
                    Capture(overlay, Path.Combine(outDir, $"shot-{mode}-overlay.png"));
                    overlay.Close();
                }

                // Onglet Graphique avec 5 min de données de démonstration (dont un pic au-dessus du seuil)
                var start = DateTime.UtcNow.AddMinutes(-5);
                var rnd = new Random(42);
                for (int s = 0; s < 297; s++)
                {
                    double v = 18 + 8 * Math.Sin(s / 20.0) + rnd.NextDouble() * 6;
                    if (s is > 150 and < 190) v = 80 + rnd.NextDouble() * 15;
                    form.History.Add(start.AddSeconds(s), v);
                    form.MemoryHistory.Add(start.AddSeconds(s), 46 + 6 * Math.Sin(s / 60.0) + (s > 150 ? 8 : 0));
                    form.GpuHistory.Add(start.AddSeconds(s), s is > 150 and < 190 ? 85 + rnd.NextDouble() * 10 : 4 + rnd.NextDouble() * 3);
                    double read = (s % 40 < 5 ? 40 : 1) * (1 << 20) * (0.5 + rnd.NextDouble()), write = (0.6 + 0.4 * Math.Sin(s / 9.0)) * (1 << 20);
                    form.DiskReadHistory.Add(start.AddSeconds(s), read);
                    form.DiskWriteHistory.Add(start.AddSeconds(s), write);
                    form.DiskHistory.Add(start.AddSeconds(s), read + write);
                    double down = (2 + 1.5 * Math.Sin(s / 15.0)) * (1 << 20), up = (0.2 + 0.1 * Math.Sin(s / 7.0)) * (1 << 20);
                    form.NetworkReceivedHistory.Add(start.AddSeconds(s), down);
                    form.NetworkSentHistory.Add(start.AddSeconds(s), up);
                    form.NetworkHistory.Add(start.AddSeconds(s), down + up);
                    double gpuTemp = s is > 150 and < 190 ? 72 + rnd.NextDouble() * 3 : 44 + 3 * Math.Sin(s / 25.0);
                    form.GpuTempHistory.Add(start.AddSeconds(s), gpuTemp);
                    form.GpuFanHistory.Add(start.AddSeconds(s), gpuTemp > 60 ? 58 : 32);
                    form.TopUsage.Add(start.AddSeconds(s), new[]
                    {
                        new ProcessRow(1, "jeu", s is > 150 and < 190 ? 70 : 8, 6L << 30, null, false, IoBytesPerSec: 700L << 10, Gpu: s is > 150 and < 190 ? 84 : 3),
                        new ProcessRow(2, "brave", 6, 2L << 30, null, false, IoBytesPerSec: 120L << 10, Gpu: 1.5),
                        new ProcessRow(3, "Discord", 2.5, 900L << 20, null, false, IoBytesPerSec: 40L << 10, Gpu: 0.8),
                        new ProcessRow(4, "steamwebhelper", 1.2, 600L << 20, null, false),
                        new ProcessRow(5, "OneDrive", 0.4, 200L << 20, null, false),
                    });
                }
                form.ShowPage("Graphique");
                Pump(1200);
                Capture(form, Path.Combine(outDir, $"shot-{mode}-chart.png"));

                // Survol simulé au milieu du pic
                var chart = Find<CpuChart>(form)!;
                typeof(Control).GetMethod("OnMouseMove", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(chart, new object[] { new MouseEventArgs(MouseButtons.None, 0, chart.Width * 6 / 10, chart.Height / 2, 0) });
                Pump(300);
                Capture(form, Path.Combine(outDir, $"shot-{mode}-chart-hover.png"));

                // Détail de chaque autre mesure (mémoire, GPU, disques, réseau), puis retour au processeur
                for (int gauge = 1; gauge <= 4; gauge++)
                {
                    form.SelectGauge(gauge);
                    Pump(400);
                    Capture(form, Path.Combine(outDir, $"shot-{mode}-chart-{gauge}.png"));
                }
                form.SelectGauge(0);

                Log.Info("chrome (1234) : règle « chrome* » → priorité BelowNormal", LogCategory.Rule);
                Log.Info("ProBalance : jeu (4321) abaissé (CPU système 91%)", LogCategory.ProBalance);
                Log.Warn("powercfg : délai dépassé", LogCategory.Power);
                foreach (var page in new[] { "Refroidissement", "Règles", "ProBalance", "Mode Jeu", "Optimisations", "Démarrage", "Options", "Journal" })
                {
                    form.ShowPage(page);
                    Pump(400);
                    Capture(form, Path.Combine(outDir, $"shot-{mode}-{page}.png"));
                    if (page == "Refroidissement")
                    {
                        // Carte « Ventilateurs » entière, comme avec le service installé : Silencieux actif
                        form.FanServiceAvailable = true;
                        form.ShowFan(new FanView(true, FanChoice.Quiet, true, "actif : 38 %"));
                        var height = form.Height;
                        form.Height = 1080;
                        Pump(400);
                        Capture(form, Path.Combine(outDir, $"shot-{mode}-{page}-ventilateurs.png"));
                        form.Height = height;
                        form.FanServiceAvailable = false;
                    }
                    if (page == "Options")
                    {
                        form.ShowOptionSection("Raccourcis");
                        Pump(300);
                        Capture(form, Path.Combine(outDir, $"shot-{mode}-{page}-raccourcis.png"));
                        form.ShowOptionSection("Apparence");
                    }
                }

                // Grande fenêtre : les cartes se répartissent en colonnes et la courbe remplit la hauteur
                form.Size = new Size(1900, 1040);
                foreach (var page in new[] { "Graphique", "Processus", "Règles", "ProBalance", "Mode Jeu", "Optimisations", "Démarrage", "Journal" })
                {
                    form.ShowPage(page);
                    Pump(400);
                    // Panneau de droite rempli : première ligne sélectionnée
                    if (FindAll<BufferedListView>(form).FirstOrDefault(l => l.Visible && l.Items.Count > 0) is { } list && page is "Processus" or "Règles")
                    {
                        list.Items[0].Selected = true;
                        Pump(300);
                    }
                    Capture(form, Path.Combine(outDir, $"shot-{mode}-grand-{page}.png"));
                    if (page == "Graphique")
                    {
                        // Vue « Tout » : toutes les mesures en grand
                        var all = FindAll<ModernButton>(form).First(b => b.Visible && b.Text == "Tout");
                        all.PerformClick();
                        Pump(400);
                        Capture(form, Path.Combine(outDir, $"shot-{mode}-grand-Graphique-tout.png"));
                        all.PerformClick();
                    }
                }
                form.Size = new Size(1120, 760);

                settings.Rules[0].When = new RuleCondition { Power = PowerSource.Battery, From = new TimeOnly(9, 0), To = new TimeOnly(18, 0), Days = new() { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday } };
                using var dlg = new RuleDialog(settings.Rules[0], PowerCfg.List(), isNew: false, new[] { "chrome", "chrome", "chrome", "code", "System" }) { TopMost = true, StartPosition = FormStartPosition.Manual, Location = Origin + new Size(1200, 40) };
                dlg.Show();
                Pump(500);
                Capture(dlg, Path.Combine(outDir, $"shot-{mode}-dialog.png"));
                dlg.Close();

                // Fiche d'un processus (ici, Explorer)
                var explorer = System.Diagnostics.Process.GetProcessesByName("explorer").FirstOrDefault();
                if (explorer != null)
                {
                    var hist = new ProcessHistory(TimeSpan.FromMinutes(5));
                    var t0 = DateTime.UtcNow.AddMinutes(-5);
                    for (int s = 0; s <= 300; s++)
                        hist.Add(t0.AddSeconds(s), new[] { new ProcessRow(explorer.Id, explorer.ProcessName, 3 + 2 * Math.Sin(s / 15.0), (180L << 20) + s * (1L << 18), null, false, IoBytesPerSec: s % 40 < 5 ? 3L << 20 : 20_000, Gpu: s > 200 ? 12 : 1) });
                    using var details = new ProcessDetailsDialog(ProcessDetails.Read(explorer.Id), null, canCreateRule: true, hist) { TopMost = true, StartPosition = FormStartPosition.Manual, Location = Origin + new Size(1200, 40) };
                    details.Show();
                    Pump(500);
                    Capture(details, Path.Combine(outDir, $"shot-{mode}-details.png"));
                    details.Close();
                }
                engine.Stop();
                form.CloseForReal();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    /// <summary>Fenêtres sur l'écran secondaire s'il y en a un : l'écran principal reste libre (jeu en cours).</summary>
    static readonly Point Origin = Screen.AllScreens.FirstOrDefault(s => !s.Primary)?.WorkingArea.Location ?? Point.Empty;

    static T? Find<T>(Control root) where T : Control =>
        root is T match ? match : root.Controls.Cast<Control>().Select(Find<T>).FirstOrDefault(c => c != null);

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

    /// <summary>
    /// Rendu de la fenêtre elle-même (PrintWindow) plutôt qu'une copie de l'écran : la fenêtre entière, même quand elle
    /// dépasse de l'écran (1024 × 768 sur les runners GitHub), sans ce qu'il y a derrière.
    /// </summary>
    static void Capture(Form f, string path)
    {
        using var bmp = new Bitmap(f.Width, f.Height);
        using (var g = Graphics.FromImage(bmp))
        {
            var hdc = g.GetHdc();
            try
            {
                if (!PrintWindow(f.Handle, hdc, PW_RENDERFULLCONTENT))
                    throw new System.ComponentModel.Win32Exception();
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }
        // Sans les bordures invisibles de redimensionnement (rendues en noir) : seulement le cadre visible
        var visible = new Rectangle(Point.Empty, bmp.Size);
        if (DwmGetWindowAttribute(f.Handle, DWMWA_EXTENDED_FRAME_BOUNDS, out var frame, System.Runtime.InteropServices.Marshal.SizeOf<RECT>()) == 0)
            visible = Rectangle.Intersect(visible, new Rectangle(frame.Left - f.Left, frame.Top - f.Top, frame.Right - frame.Left, frame.Bottom - frame.Top));
        using var cropped = bmp.Clone(visible, bmp.PixelFormat);
        cropped.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }

    const uint PW_RENDERFULLCONTENT = 2;
    const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);

    sealed class NoPower : IPowerPlanApi
    {
        public Guid? GetActive() => null;
        public bool SetActive(Guid plan) => true;
    }
}
