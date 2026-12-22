using System.Text.Json;
using Corral.Core;
using Corral.Models;

namespace Corral.UI;

public sealed partial class MainForm : Form
{
    readonly IEngine engine;
    readonly ISettingsStore store;
    readonly Settings settings; // copie détenue par l'interface ; le moteur reçoit des clones

    readonly NavBar nav = new();
    readonly Panel pageHost = new() { Dock = DockStyle.Fill };
    readonly List<(string Title, Control Page)> pages = new();
    readonly ToolTip tips = Theme.CreateToolTip();
    // Sections de la barre latérale (ordre de la maquette) : chacune ouvre ses pages, en onglets si elle en a plusieurs
    readonly List<string[]> sections = new();
    readonly Dictionary<string, string> glyphs = new();
    readonly FlowLayoutPanel tabRow = new() { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(28, 8, 28, 0), BackColor = Color.Transparent, Visible = false };
    readonly FlowLayoutPanel commands = new() { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(28, 12, 28, 0), BackColor = Color.Transparent };
    string currentPage = "";

    IReadOnlyList<PowerPlanInfo>? plans;

    volatile bool shown;
    bool allowClose;
    bool loading = true;

    /// <summary>« Vérifier maintenant » : traité par l'icône de notification, qui gère les mises à jour.</summary>
    public event EventHandler? CheckUpdatesRequested;

    /// <summary>Bouton Pause de la barre latérale ; l'icône de notification garde l'état de référence.</summary>
    public event Action<bool>? PauseRequested;

    /// <summary>Les raccourcis globaux ont changé : l'icône de notification les réenregistre.</summary>
    public event Action? HotkeysChanged;

    public MainForm(IEngine engine, ISettingsStore store, Settings settings)
    {
        this.engine = engine;
        this.store = store;
        this.settings = settings;
        Profiles.Ensure(settings, Tr("Principal", "Main"));

        Text = "Corral";
        Font = Ui.Base;
        Icon = AppIcon.Load(new Size(32, 32));
        Size = new Size(1120, 760);
        MinimumSize = new Size(880, 690);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        chart = new CpuChart(cpuHistory);
        stats = new ProBalanceStats(Path.Combine(store.ConfigDirectory, "stats.json"));
        gameSessions = new GameSessions(Path.Combine(store.ConfigDirectory, "games.json"));
        // Interventions comptées même fenêtre cachée (événement levé sur le thread du moteur)
        engine.ProBalanceActed += (names, _) =>
        {
            stats.Record(names);
            if (shown && IsHandleCreated)
            {
                try { BeginInvoke(RefreshStats); }
                catch (InvalidOperationException) { } // fenêtre en cours de fermeture : l'erreur couperait la liaison avec le service
            }
        };
        // Icônes : codes communs à Segoe Fluent Icons et Segoe MDL2 Assets
        AddPage("", "Graphique", BuildChartPage());
        AddPage("", "Processus", BuildProcessPage());
        AddPage("", "Règles", BuildRulesPage());
        AddPage("", "ProBalance", BuildProBalancePage());
        AddPage("", "Mode Jeu", BuildGamePage());
        AddPage("\uE945", "Optimisations", BuildOptimizationPage());
        AddPage("", "Démarrage", BuildStartupPage());
        AddPage("", "Options", BuildOptionsPage());
        AddPage("", "Journal", BuildLogPage());
        AddPage("", "Refroidissement", BuildCoolingPage()); // thermomètre (Segoe Fluent Icons)
        // Les sept sections de la maquette ; les pages gardent leur titre français comme identifiant (verrous, dernière page)
        AddSection("Processus", "Processus", "Démarrage");
        AddSection("Performances", "Graphique");
        AddSection("Refroidissement", "Refroidissement");
        AddSection("Règles", "Règles", "ProBalance", "Optimisations");
        AddSection("Mode Jeu", "Mode Jeu");
        AddSection("Journal", "Journal");
        AddSection("Réglages", "Options");
        nav.PinBottom(sections.Count - 1); // épinglé au-dessus de l'état du bas, comme dans la maquette
        nav.SelectedChanged += SelectSection;
        nav.PauseRequested += paused => PauseRequested?.Invoke(paused);
        nav.GameRequested += OnGameButton;
        tips.SetToolTip(nav.GameButton, Tr("Plan Performances, ProBalance réactif et programmes de fond calmés le temps de jouer", "Performance plan, responsive ProBalance and background programs calmed while you play"));
        // Pause à gauche, Mode Jeu à droite (maquette) : la barre d'en-tête est la même sur toutes les pages
        commands.Controls.Add(nav.GameButton);
        commands.Controls.Add(nav.PauseButton);

        Controls.Add(pageHost);
        Controls.Add(tabRow);
        Controls.Add(commands);
        Controls.Add(nav);

        VisibleChanged += (_, _) =>
        {
            UpdateShown();
            if (!Visible)
                SaveWindow();
        };
        SizeChanged += (_, _) => UpdateShown();
        engine.SnapshotReady += OnSnapshot;
        Theme.Changed += OnThemeChanged;
        RefreshRules();
        LoadProBalance();
        RestoreWindow();
        Theme.Apply(this);
        A11y.NameIconButtons(this, tips);
        loading = false;
    }

    /// <summary>Historique CPU affiché par l'onglet Graphique (exposé pour les captures de test).</summary>
    public CpuHistory History => cpuHistory;
    public CpuHistory MemoryHistory => memHistory;
    public CpuHistory GpuHistory => gpuHistory;
    public CpuHistory DiskHistory => diskHistory;
    public CpuHistory NetworkHistory => netHistory;
    public CpuHistory DiskReadHistory => diskRead;
    public CpuHistory DiskWriteHistory => diskWrite;
    public CpuHistory NetworkReceivedHistory => netReceived;
    public CpuHistory NetworkSentHistory => netSent;
    public TopTracker TopUsage => topTracker;

    /// <summary>Ouvre une page par son identifiant (titre français) : sa section est sélectionnée et la page s'affiche.</summary>
    public void ShowPage(string title)
    {
        int s = sections.FindIndex(ids => ids.Contains(title));
        if (s < 0)
            return;
        currentPage = title; // la section ouvre cette page plutôt que sa première
        nav.Selected = s;
    }

    /// <summary>Identifiant de la page affichée (pour les tests).</summary>
    public string CurrentPage => currentPage;

    void AddPage(string glyph, string title, Control page)
    {
        page.Dock = DockStyle.Fill;
        page.Visible = false;
        if (Locked(title))
        {
            // Réglages imposés par l'organisation : visibles mais en lecture seule
            LockControls(page);
            // Cadenas en glyphe de la police d'icônes : un emoji s'affiche en carré vide sous GDI
            var banner = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, WrapContents = false, Padding = new Padding(0, 8, 0, 0) }; // la page a déjà sa marge
            banner.Controls.Add(new Label { Text = "", Font = Ui.Icons, AutoSize = true, Tag = Theme.HintTag, Margin = new Padding(0, 0, 8, 0) });
            banner.Controls.Add(new Label
            {
                Text = LockedText,
                AutoSize = true,
                Tag = Theme.HintTag,
            });
            page.Controls.Add(banner);
        }
        pageHost.Controls.Add(page);
        pages.Add((title, page));
        glyphs[title] = glyph;
        var tab = new ModernButton(PageLabel(title)) { Tag = title };
        tab.Click += (_, _) => OpenPage(title);
        tabRow.Controls.Add(tab);
    }

    /// <summary>Page verrouillée (stratégie, réglage géré ou compte standard). Les mises à jour d'état doivent la lire.</summary>
    bool Locked(string page) => Policies.Current.Locks(page, settings);

    static string LockedText => Policies.StandardUser && !Policies.Current.LockSettings
        ? Tr("Réservé aux administrateurs de ce PC : ces réglages sont en lecture seule.", "Restricted to administrators of this PC: these settings are read-only.")
        : Tr("Géré par votre organisation : ces réglages sont en lecture seule.", "Managed by your organization: these settings are read-only.");

    /// <summary>Action lancée hors de la page verrouillée (raccourci, menu, autre page) : on l'explique, le service la refuserait.</summary>
    bool Refused(string page)
    {
        if (!Locked(page))
            return false;
        MessageBox.Show(this, LockedText, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        return true;
    }

    /// <summary>
    /// Verrou : les commandes sont désactivées une à une, les libellés restent actifs. Un conteneur désactivé
    /// désactiverait aussi ses libellés, que Windows dessine alors en relief illisible.
    /// </summary>
    static void LockControls(Control parent)
    {
        foreach (Control c in parent.Controls)
        {
            if (c is Panel { Controls.Count: > 0 } panel)
                LockControls(panel);
            else if (c is not Label)
                c.Enabled = false;
        }
    }

    /// <summary>Section de la barre latérale : son icône est celle de sa première page.</summary>
    void AddSection(string title, params string[] ids)
    {
        sections.Add(ids);
        nav.Add(glyphs[ids[0]], PageLabel(title));
    }

    /// <summary>Clic sur une section : on garde la page courante si elle en fait partie, sinon la première.</summary>
    void SelectSection(int s) => OpenPage(sections[s].Contains(currentPage) ? currentPage : sections[s][0]);

    void OpenPage(string title)
    {
        currentPage = title;
        var ids = sections.First(s => s.Contains(title));
        foreach (var (t, page) in pages)
            page.Visible = t == title;
        // Onglets de la section (seulement s'il y en a plusieurs)
        tabRow.Visible = ids.Length > 1;
        foreach (ModernButton tab in tabRow.Controls)
        {
            tab.Visible = ids.Contains((string)tab.Tag!);
            tab.Toggled = (string)tab.Tag! == title;
        }
        settings.Window.LastPage = title;
        if (title == "Journal")
            RefreshLog(force: true);
        else if (title == "Démarrage")
            RefreshStartup();
        else if (title == "ProBalance")
            RefreshStats(); // frise des 24 h : l'heure a pu changer
        else if (title == "Processus" && lastSnapshot != null)
            ApplySnapshot(lastSnapshot);
        if (title == "Refroidissement") // la carte est lue en continu (gpuTimer) : ici seulement pour ne pas attendre 2 s
        {
            RefreshCoolingPlan();
            RefreshGpu();
        }
        if (pages.First(p => p.Title == title).Page.Contains(chart) && lastSnapshot != null)
            RefreshCharts(lastSnapshot);
    }

    /// <summary>Formulaire « Bug » du dépôt (.github/ISSUE_TEMPLATE/bug.yml), champs version et windows pré-remplis.</summary>
    public static string BugReportUrl()
    {
        string windows = Environment.OSVersion.Version.ToString();
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            int build = Environment.OSVersion.Version.Build;
            windows = $"Windows {(build >= 22000 ? 11 : 10)} {key?.GetValue("DisplayVersion")} ({build}, {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture})";
        }
        catch { }
        var repo = Updater.Repository ?? "Captain-VII/Corral";
        return $"https://github.com/{repo}/issues/new?template=bug.yml" +
               $"&version={Uri.EscapeDataString(Updater.CurrentVersion.ToString(3))}&windows={Uri.EscapeDataString(windows)}";
    }

    /// <summary>Nom affiché d'une page (les titres français servent d'identifiants).</summary>
    static string PageLabel(string id) => !English ? id : id switch
    {
        "Processus" => "Processes",
        "Graphique" => "Charts",
        "Règles" => "Rules",
        "Mode Jeu" => "Game Mode",
        "Optimisations" => "Optimizations",
        "Démarrage" => "Startup",
        "Journal" => "Log",
        "Performances" => "Performance",
        "Refroidissement" => "Cooling",
        "Réglages" => "Settings",
        _ => id,
    };

    /// <summary>Fenêtre cachée ou réduite : l'historique continue, l'affichage n'est plus rafraîchi.</summary>
    void UpdateShown() => shown = Visible && WindowState != FormWindowState.Minimized;

    bool IsPageVisible(string title) => pages.FirstOrDefault(p => p.Title == title).Page?.Visible == true;

    /// <summary>Page type : titre, phrase d'explication, actions à droite, contenu dessous.</summary>
    static Panel MakePage(string title, string description, Control content, params Control[] actions)
    {
        var page = new Panel { Padding = new Padding(28, 22, 28, 22) };
        var header = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 2, RowCount = 2, Padding = new Padding(0, 0, 0, 16) };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.Controls.Add(new Label { Text = title, Font = Ui.Title, AutoSize = true, Margin = new Padding(0) }, 0, 0);
        var hint = new Label { Text = description, AutoSize = true, Tag = Theme.HintTag, Margin = new Padding(2, 4, 0, 0) };
        // Une phrase sur une ligne ; elle ne passe sur deux que si la page est trop étroite pour elle
        header.Resize += (_, _) =>
        {
            int w = header.ClientSize.Width - 2;
            hint.MaximumSize = w > 0 && hint.PreferredSize.Width > w ? new Size(w, 0) : Size.Empty;
        };
        header.Controls.Add(hint, 0, 1);
        header.SetColumnSpan(hint, 2);
        var bar = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Anchor = AnchorStyles.Top | AnchorStyles.Right, Margin = new Padding(0, 6, 0, 0) };
        bar.Controls.AddRange(actions);
        header.Controls.Add(bar, 1, 0);

        content.Dock = DockStyle.Fill;
        page.Controls.Add(content);
        page.Controls.Add(header);
        return page;
    }

    /// <summary>Ligne de réglage : libellé (et description) à gauche, contrôle à droite.</summary>
    static Control SettingRow(string label, string? description, Control control)
    {
        var row = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill, Margin = new Padding(0, 4, 0, 8) };
        row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        // Sans description, le libellé est centré verticalement sur le contrôle, comme lui
        var text = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = description == null ? DockStyle.None : DockStyle.Fill, Anchor = AnchorStyles.Left, Margin = new Padding(0) };
        text.Controls.Add(new Label { Text = label, AutoSize = true, Margin = new Padding(0, 2, 0, 0) });
        if (description != null)
            text.Controls.Add(new Label { Text = description, AutoSize = true, Tag = Theme.HintTag, MaximumSize = new Size(520, 0), Margin = new Padding(0, 2, 0, 0) });
        control.Anchor = AnchorStyles.Right;
        A11y.Label(control, label, description);
        row.Controls.Add(text, 0, 0);
        row.Controls.Add(control, 1, 0);
        return row;
    }

    static TableLayoutPanel Rows(params Control[] rows)
    {
        var t = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Margin = new Padding(0) };
        t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var r in rows)
            t.Controls.Add(r);
        return t;
    }

    /// <summary>Champ numérique suivi de son unité.</summary>
    static Control WithUnit(NumericUpDown n, string unit)
    {
        var f = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
        f.Controls.Add(n);
        f.Controls.Add(new Label { Text = unit, AutoSize = true, Tag = Theme.HintTag, Margin = new Padding(4, 6, 0, 0) });
        return f;
    }

    void OnThemeChanged()
    {
        if (IsDisposed)
            return;
        if (InvokeRequired)
        {
            BeginInvoke(OnThemeChanged);
            return;
        }
        Theme.Apply(this);
        Invalidate(true);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.ApplyTitleBar(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Theme.Changed -= OnThemeChanged; // événement statique : éviter une fuite
            tips.Dispose();
            gpuTimer.Dispose();
            coolingRefresh.Dispose();
            systemSampler.Dispose();
            columnsMenu.Dispose();
            foreach (var img in iconCache.Values)
                img.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>Fermer la fenêtre la cache seulement ; on quitte via l'icône de notification.</summary>
    public void CloseForReal()
    {
        allowClose = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        SaveWindow();
        engine.SnapshotReady -= OnSnapshot;
        base.OnFormClosing(e);
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        updatingAutoStart = true;
        try { autoStart.Checked = Installation.IsMsi || AutoStart.IsEnabled(); }
        catch (Exception ex) { Log.Error("Lecture du démarrage automatique", ex); }
        finally { updatingAutoStart = false; }
    }

    // ---------- Fenêtre : position, taille, dernière page ----------

    void RestoreWindow()
    {
        var w = settings.Window;
        if (w.HasBounds)
        {
            var bounds = new Rectangle(w.X, w.Y, Math.Max(w.Width, MinimumSize.Width), Math.Max(w.Height, MinimumSize.Height));
            // Seulement si la fenêtre reste visible (écran débranché depuis, par exemple)
            if (Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(new Rectangle(bounds.X, bounds.Y, bounds.Width, 40))))
            {
                StartPosition = FormStartPosition.Manual;
                Bounds = bounds;
            }
        }
        // Appli de surveillance : toujours en plein écran à l'ouverture (la taille enregistrée sert quand on la restaure)
        WindowState = FormWindowState.Maximized;
        // Dernière page ouverte ; sinon, première ouverture : Processus, qui porte le message de bienvenue, ou Graphique, la page d'accueil
        string start = w.LastPage is { } last && pages.Any(p => p.Title == last) ? last : settings.WelcomeDismissed ? "Graphique" : "Processus";
        ShowPage(start);
    }

    void SaveWindow()
    {
        if (loading || WindowState == FormWindowState.Minimized)
            return;
        var b = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        var w = settings.Window;
        (w.X, w.Y, w.Width, w.Height) = (b.X, b.Y, b.Width, b.Height);
        SaveSettings(userEdit: false);
    }

    // ---------- Raccourcis clavier ----------

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Control | Keys.F:
                ShowPage("Processus");
                search.Focus();
                search.SelectAll();
                return true;
            case Keys.Control | Keys.N:
                AddRule(null);
                return true;
            case Keys.F5:
                if (IsPageVisible("Journal"))
                    RefreshLog(force: true);
                else if (IsPageVisible("Démarrage"))
                    RefreshStartup();
                else if (lastSnapshot != null)
                    ApplySnapshot(lastSnapshot);
                return true;
            case Keys.Escape when search.Focused && search.TextLength > 0:
                search.Clear();
                return true;
        }
        if ((keyData & Keys.Control) == Keys.Control)
        {
            int n = (int)(keyData & Keys.KeyCode) - (int)Keys.D1;
            if (n >= 0 && n < sections.Count)
            {
                nav.Selected = n;
                return true;
            }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    void SaveAndApply(int selectRule = -1)
    {
        SaveSettings();
        engine.UpdateSettings(RuleStore.Clone(settings));
        RefreshRules(selectRule);
    }

    /// <summary>Enregistre sans relancer le moteur (réglages purement visuels).</summary>
    /// <param name="userEdit">Vrai pour un vrai changement de réglage ; faux pour une simple position de fenêtre (ne remplace pas un fichier illisible).</param>
    void SaveSettings(bool userEdit = true)
    {
        if (loading) // contrôles en cours de remplissage (ReloadSettings) : rien de nouveau à enregistrer
            return;
        if (Policies.StandardUser)
            return; // le service refuserait (et noterait un refus à chaque fermeture de la fenêtre)
        try
        {
            if (userEdit)
                store.ConfirmUserEdit();
            store.Save(settings);
        }
        catch (Exception ex)
        {
            Log.Error("Enregistrement de la configuration", ex);
            MessageBox.Show(this, Tr("Impossible d'enregistrer la configuration : ", "Unable to save the settings: ") + ex.Message, Text,
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>
    /// Réglages modifiés ailleurs (ligne de commande, interface d'une autre session) : déjà appliqués par le service.
    /// Tout est repris, sinon notre prochain enregistrement remettrait nos anciennes valeurs. Une page n'est rechargée
    /// que si ses réglages ont changé, pour ne pas effacer une saisie en cours.
    /// </summary>
    public void ReloadSettings(Settings incoming)
    {
        incoming.Normalize();
        var before = RuleStore.Clone(settings);
        bool Changed(Func<Settings, object?> part) => JsonSerializer.Serialize(part(before)) != JsonSerializer.Serialize(part(incoming));
        foreach (var p in typeof(Settings).GetProperties())
            if (p.Name is not (nameof(Settings.Window) or nameof(Settings.Overlay))) // fenêtres de cette session
                p.SetValue(settings, p.GetValue(incoming));
        loading = true;
        try
        {
            if (Changed(s => new { s.Rules, s.Profiles, s.ActiveProfile }))
            {
                rulesBanner.Hide(); // « Annuler » remettrait les anciennes règles par-dessus celles-ci
                profileButton.Text = ProfileButtonText();
                RefreshRules();
            }
            if (Changed(s => new { s.ProBalance, s.NotifyProBalance }))
            {
                processBanner.Hide(); // son « Annuler » vise les anciennes exclusions
                LoadProBalance();
            }
            if (Changed(s => s.GameMode))
                LoadGameSettings();
            if (Changed(s => new { s.ForegroundBoost, s.IdleSaver, s.MemoryCleanup }))
                LoadOptimizations();
            reloadOptions?.Invoke();
        }
        finally { loading = false; }
        if (Changed(s => s.TrayCpuIcon))
            DisplayChanged?.Invoke();
        if (Changed(s => s.Hotkeys))
            HotkeysChanged?.Invoke();
    }

    static NumericUpDown Num(int min, int max) => new() { Minimum = min, Maximum = max, Width = 72, TextAlign = HorizontalAlignment.Right };

    static void SetNum(NumericUpDown n, double value) =>
        n.Value = Math.Clamp((decimal)value, n.Minimum, n.Maximum);
}
