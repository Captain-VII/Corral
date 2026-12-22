using System.Diagnostics;
using Corral.Core;
using Corral.Models;
using Corral.UI;

namespace Corral.Tests;

public class UiSmokeTests
{
    static void RunSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { error = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null)
            throw new Exception("Erreur interface", error);
    }

    [Fact]
    public void MainFormAndDialogBuildAndShow()
    {
        var dir = Path.Combine(Path.GetTempPath(), "CorralUi_" + Guid.NewGuid().ToString("N"));
        RunSta(() =>
        {
            var settings = new Settings();
            settings.Rules.Add(new Rule { Pattern = "x.exe", Priority = ProcessPriorityClass.High, AffinityMask = 3, PowerPlan = Guid.NewGuid(), CpuLimitPercent = 10 });
            var engine = new Engine(RuleStore.Clone(settings), new NoPower(), foregroundPid: () => -1);
            using var form = new MainForm(engine, new RuleStore(Path.Combine(dir, "config.json")), settings);
            form.Show();
            Application.DoEvents();
            form.CloseForReal();

            using var dlg = new RuleDialog(settings.Rules[0], new[] { new PowerPlanInfo(Guid.NewGuid(), "Test", true) }, isNew: false);
            dlg.Show();
            Application.DoEvents();
            dlg.Close();
            engine.Stop();
        });
        try { Directory.Delete(dir, true); } catch { }
    }

    [Fact]
    public void SettingsChangedInAnotherSessionAreTakenOver()
    {
        var dir = Path.Combine(Path.GetTempPath(), "CorralSync_" + Guid.NewGuid().ToString("N"));
        RunSta(() =>
        {
            var settings = new Settings();
            var engine = new Engine(RuleStore.Clone(settings), new NoPower(), foregroundPid: () => -1);
            using var form = new MainForm(engine, new RuleStore(Path.Combine(dir, "config.json")), settings);
            var other = RuleStore.Clone(settings);
            other.ProBalance.SystemThreshold = 42;
            other.NotifyProBalance = true;
            other.CheckUpdates = false;
            other.TrayCpuIcon = true;
            other.Hotkeys.Pause = (int)(Keys.Control | Keys.F9);
            other.GameMode.BackgroundApps.Add("autre.exe");
            other.Rules.Add(new Rule { Pattern = "autre.exe" });
            other.Window.Width = 1234;
            int hotkeys = 0, display = 0;
            form.HotkeysChanged += () => hotkeys++;
            form.DisplayChanged += () => display++;

            form.ReloadSettings(RuleStore.Clone(other));
            Assert.False(File.Exists(Path.Combine(dir, "config.json"))); // rien à renvoyer au service
            Assert.NotEqual(1234, settings.Window.Width); // la fenêtre reste celle de cette session
            other.Window = settings.Window;
            other.Overlay = settings.Overlay;
            static string Json(Settings s) => System.Text.Json.JsonSerializer.Serialize(s);
            Assert.Equal(Json(other), Json(settings));
            Assert.Contains(All(form).OfType<NumericUpDown>(), n => n.Value == 42);
            Assert.Equal((1, 1), (hotkeys, display));
            form.ReloadSettings(RuleStore.Clone(settings)); // rien de changé
            Assert.Equal((1, 1), (hotkeys, display));
            form.CloseForReal();
            engine.Stop();
        });
        try { Directory.Delete(dir, true); } catch { }
    }

    static IEnumerable<Control> All(Control root) => root.Controls.Cast<Control>().SelectMany(c => All(c).Prepend(c));

    [Fact]
    public void AdvancedSwitchShowsAndHidesExpertRows()
    {
        var dir = Path.Combine(Path.GetTempPath(), "CorralAdv_" + Guid.NewGuid().ToString("N"));
        RunSta(() =>
        {
            var settings = new Settings();
            var engine = new Engine(RuleStore.Clone(settings), new NoPower(), foregroundPid: () => -1);
            using var form = new MainForm(engine, new RuleStore(Path.Combine(dir, "config.json")), settings);
            form.Show();
            Application.DoEvents();
            // Une ligne des Options et deux cartes ProBalance sont rangées en Avancé
            bool Visible(string page, string? section, Func<Control, bool> match)
            {
                form.ShowPage(page);
                if (section != null)
                    form.ShowOptionSection(section);
                Application.DoEvents();
                return All(form).Single(match).Visible;
            }
            bool StartMenuRow() => Visible("Options", "Démarrage", c => c is Label l && l.Text == Lang.Tr("Afficher Corral dans le menu Démarrer", "Show Corral in the Start menu"));
            bool Trigger() => Visible("ProBalance", null, c => c is Card k && k.Title == Lang.Tr("Déclenchement", "Trigger") && All(k).OfType<NumericUpDown>().Any());
            Assert.False(StartMenuRow());
            Assert.False(Trigger());
            form.SetAdvancedOptions(true);
            Assert.True(StartMenuRow());
            Assert.True(Trigger());
            form.SetAdvancedOptions(false);
            Assert.False(StartMenuRow());
            Assert.False(Trigger());
            form.CloseForReal();
            engine.Stop();
        });
        try { Directory.Delete(dir, true); } catch { }
    }

    [Fact]
    public void AdvancedSwitchStaysInSyncAtItsBounds()
    {
        var dir = Path.Combine(Path.GetTempPath(), "CorralAdvBornes_" + Guid.NewGuid().ToString("N"));
        RunSta(() =>
        {
            var settings = new Settings();
            var engine = new Engine(RuleStore.Clone(settings), new NoPower(), foregroundPid: () => -1);
            using var form = new MainForm(engine, new RuleStore(Path.Combine(dir, "config.json")), settings);
            form.Show();
            Application.DoEvents();
            form.ShowPage("Options");
            form.ShowOptionSection("Démarrage");
            Application.DoEvents();
            bool StartMenuRow() => All(form).Single(c => c is Label l && l.Text == Lang.Tr("Afficher Corral dans le menu Démarrer", "Show Corral in the Start menu")).Visible;
            // Bornes : éteindre alors qu'il est déjà éteint, puis allumer deux fois, puis éteindre deux fois
            form.SetAdvancedOptions(false);
            Assert.False(StartMenuRow());
            form.SetAdvancedOptions(true);
            form.SetAdvancedOptions(true);
            Assert.True(StartMenuRow());
            form.SetAdvancedOptions(false);
            form.SetAdvancedOptions(false);
            Assert.False(StartMenuRow());
            form.CloseForReal();
            engine.Stop();
        });
        try { Directory.Delete(dir, true); } catch { }
    }

    [Fact]
    public void ScreenReadersGetNamesForEveryControl()
    {
        var dir = Path.Combine(Path.GetTempPath(), "CorralA11y_" + Guid.NewGuid().ToString("N"));
        RunSta(() =>
        {
            var settings = new Settings();
            var engine = new Engine(RuleStore.Clone(settings), new NoPower(), foregroundPid: () => -1);
            using var form = new MainForm(engine, new RuleStore(Path.Combine(dir, "config.json")), settings);
            form.Show();
            Application.DoEvents();

            var unnamed = All(form)
                .Where(c => c is ToggleSwitch or ComboBox or NumericUpDown or TextBoxBase or ButtonBase && c.Parent is not NumericUpDown)
                .Where(c => string.IsNullOrWhiteSpace(c.AccessibleName) && (string.IsNullOrWhiteSpace(c.Text) || A11y.IsIconOnly(c.Text) || c is ComboBox or NumericUpDown or TextBoxBase))
                .Select(c => $"{c.GetType().Name} « {c.Text} » dans {c.Parent?.GetType().Name}")
                .ToList();
            Assert.True(unnamed.Count == 0, "Sans nom : " + string.Join(" | ", unnamed));

            // Barre de navigation : une liste d'onglets, une par section, que l'on peut ouvrir
            var nav = All(form).OfType<NavBar>().Single().AccessibilityObject;
            Assert.Equal(AccessibleRole.PageTabList, nav.Role);
            var tabs = Enumerable.Range(0, nav.GetChildCount()).Select(nav.GetChild).Where(c => c?.Role == AccessibleRole.PageTab).ToList();
            Assert.Equal(7, tabs.Count);
            Assert.All(tabs, t => Assert.False(string.IsNullOrEmpty(t!.Name)));
            tabs[3]!.DoDefaultAction();
            Assert.True((tabs[3]!.State & AccessibleStates.Selected) != 0);
            Assert.Equal("Règles", form.CurrentPage);

            form.CloseForReal();
            engine.Stop();
        });
        try { Directory.Delete(dir, true); } catch { }
    }

    [Fact]
    public void EachSectionOpensItsPageAndHeaderCommandsStillWork()
    {
        var dir = Path.Combine(Path.GetTempPath(), "CorralSections_" + Guid.NewGuid().ToString("N"));
        RunSta(() =>
        {
            var settings = new Settings { WelcomeDismissed = true };
            var engine = new Engine(RuleStore.Clone(settings), new NoPower(), foregroundPid: () => -1);
            using var form = new MainForm(engine, new RuleStore(Path.Combine(dir, "config.json")), settings);
            form.Show();
            Application.DoEvents();
            var nav = All(form).OfType<NavBar>().Single();

            string[] firstPages = { "Processus", "Graphique", "Refroidissement", "Règles", "Mode Jeu", "Journal", "Options" };
            for (int i = 0; i < firstPages.Length; i++)
            {
                nav.Selected = i;
                Assert.Equal(firstPages[i], form.CurrentPage);
            }
            // Pages dans une section : Démarrage sous Processus, ProBalance et Optimisations sous Règles
            form.ShowPage("Démarrage");
            Assert.Equal("Démarrage", form.CurrentPage);
            form.ShowPage("Optimisations");
            Assert.Equal("Optimisations", form.CurrentPage);
            nav.Selected = 3;
            Assert.Equal("Optimisations", form.CurrentPage); // la section garde la page courante
            nav.Selected = 0;
            Assert.Equal("Processus", form.CurrentPage);

            // Pause de la barre d'en-tête : le bouton remonte à la fenêtre
            bool? paused = null;
            form.PauseRequested += p => paused = p;
            ((Button)nav.PauseButton).PerformClick();
            Assert.True(paused);

            form.CloseForReal();
            engine.Stop();
        });
        try { Directory.Delete(dir, true); } catch { }
    }

    [Fact]
    public void GrowingCardIsNotResizedAtEachLayout()
    {
        RunSta(() =>
        {
            // La grande courbe de Graphique : relayout chaque seconde, elle ne doit pas repasser par sa hauteur minimale
            using var stack = new CardStack { Size = new Size(800, 900) };
            var grow = new Card(new Label(), fill: true) { MinimumSize = new Size(0, 300) };
            stack.Grow = grow;
            stack.Wide.Add(grow);
            stack.Controls.Add(grow);
            stack.Controls.Add(new Card(new Label()));
            stack.PerformLayout();
            Assert.True(grow.Height > 300);
            int resized = 0;
            grow.SizeChanged += (_, _) => resized++;
            stack.PerformLayout();
            stack.PerformLayout();
            Assert.Equal(0, resized);
        });
    }

    [Fact]
    public void BugReportLinkIsPrefilled()
    {
        var url = MainForm.BugReportUrl();
        Assert.StartsWith("https://github.com/Captain-VII/Corral/issues/new?template=bug.yml&version=", url);
        Assert.Contains("&windows=Windows%20", url);
    }

    [Fact]
    public void HighContrastPaletteUsesSystemColors()
    {
        var p = Theme.HighContrastPalette();
        Assert.Equal(SystemColors.WindowText, p.Fore);
        Assert.Equal(SystemColors.Window, p.Back);
        Assert.Equal(SystemColors.Highlight, p.Accent);
    }

    [Fact]
    public void EmbeddedIconLoads()
    {
        using var icon = AppIcon.Load(new Size(16, 16));
        Assert.NotSame(SystemIcons.Application, icon);
        Assert.Equal(16, icon.Width);
    }

    [Fact]
    public void LockedPageDisablesCommandsButKeepsLabelsActive()
    {
        var dir = Path.Combine(Path.GetTempPath(), "CorralLock_" + Guid.NewGuid().ToString("N"));
        RunSta(() =>
        {
            var settings = new Settings { Managed = new List<string> { "Refroidissement" } };
            var engine = new Engine(RuleStore.Clone(settings), new NoPower(), foregroundPid: () => -1);
            using var form = new MainForm(engine, new RuleStore(Path.Combine(dir, "config.json")), settings);
            // La bannière de verrou est un libellé directement dans la page : sa page est son grand-parent
            var banner = All(form).OfType<Label>().Single(l => l.Text.Contains("organisation"));
            var page = banner.Parent!.Parent!;
            var controls = All(page).ToList();

            var commands = controls.Where(c => c is ButtonBase or ComboBox or TextBoxBase or NumericUpDown or ListView or ListBox).ToList();
            Assert.NotEmpty(commands);
            Assert.All(commands, c => Assert.False(c.Enabled));
            Assert.All(controls.OfType<Label>(), l => Assert.True(l.Enabled));
            Assert.Contains(controls.OfType<Label>(), l => l.Text == ""); // cadenas
            Assert.DoesNotContain(banner.Text, c => char.IsSurrogate(c)); // pas d'emoji (carré vide sous GDI)
            form.CloseForReal();
            engine.Stop();
        });
        try { Directory.Delete(dir, true); } catch { }
    }

    [Fact]
    public void GpuReadingsFeedTheFanCharts()
    {
        var dir = Path.Combine(Path.GetTempPath(), "CorralGpuCharts_" + Guid.NewGuid().ToString("N"));
        RunSta(() =>
        {
            var settings = new Settings();
            var engine = new Engine(RuleStore.Clone(settings), new NoPower(), foregroundPid: () => -1);
            using var form = new MainForm(engine, new RuleStore(Path.Combine(dir, "config.json")), settings);
            var since = DateTime.UtcNow.AddMinutes(-1);

            form.ShowGpu(new GpuReading("Carte de test", 61, new[] { 38, 45 }));
            Assert.Equal(61, Assert.Single(form.GpuTempHistory.Since(since)).Value);
            Assert.Equal(45, Assert.Single(form.GpuFanHistory.Since(since)).Value); // le ventilateur le plus rapide
            Assert.Contains(All(form).OfType<Label>(), l => l.Text.EndsWith("Carte de test"));
            Assert.Contains(All(form).OfType<MiniChart>(), c => c.Caption == "38 % · 45 %");

            form.ShowGpu(null);                                               // NVML absent : rien n'est ajouté
            form.ShowGpu(new GpuReading("Carte de test", 62, Array.Empty<int>())); // vitesse non lue : seule la température
            Assert.Equal(2, form.GpuTempHistory.Since(since).Count);
            Assert.Single(form.GpuFanHistory.Since(since));
            form.CloseForReal();
            engine.Stop();
        });
        try { Directory.Delete(dir, true); } catch { }
    }

    sealed class NoPower : IPowerPlanApi
    {
        public Guid? GetActive() => null;
        public bool SetActive(Guid plan) => true;
    }
}
