using Corral.Core;

namespace Corral.UI;

// Page « Refroidissement » : trois plans Corral et « Aucun », courbes des ventilateurs (lecture seule pour l'instant).
public sealed partial class MainForm
{
    readonly Dictionary<CoolingProfile, ModernButton> coolingButtons = new();
    readonly Dictionary<CoolingProfile, Label> coolingTitles = new();
    readonly ModernButton coolingNone = new(Tr("Aucun", "None"));
    readonly Label coolingActive = new() { AutoSize = true, Font = Ui.Strong, Margin = new Padding(0, 6, 0, 0) };
    readonly Label coolingGpuTemp = new() { AutoSize = true, Margin = new Padding(0, 2, 0, 6) };
    readonly MiniChart gpuTempChart = new() { Title = Tr("Température de la carte", "Graphics card temperature"), Format = v => $"{v:0} °C", Dock = DockStyle.Fill, Margin = new Padding(0, 0, 8, 0) };
    readonly MiniChart gpuFanChart = new() { Title = Tr("Ventilateurs de la carte", "Graphics card fans"), Dock = DockStyle.Fill, Margin = new Padding(0) };
    // 5 dernières minutes ; la vitesse retenue est celle du ventilateur le plus rapide, le détail est sous la courbe
    internal readonly CpuHistory GpuTempHistory = new(TimeSpan.FromMinutes(5), FanCurves.MaxValidC);
    internal readonly CpuHistory GpuFanHistory = new(TimeSpan.FromMinutes(5));
    // Lecture de la carte toutes les 2 s tant que la fenêtre est visible (NVML est interrogé hors du thread d'interface)
    readonly System.Windows.Forms.Timer gpuTimer = new() { Interval = 2000 };
    // Le plan est lu après un choix : le service l'applique de son côté, pas toujours avant la lecture
    readonly System.Windows.Forms.Timer coolingRefresh = new() { Interval = 1500 };
    bool gpuBusy;
    // Vitesse des ventilateurs : un bouton par choix, l'état vient du service (fan-state)
    readonly Dictionary<FanChoice, ModernButton> fanButtons = new();
    readonly Label fanState = new() { AutoSize = true, Font = Ui.Strong, MaximumSize = new Size(640, 0), Margin = new Padding(0, 8, 0, 0) };
    FanView fanView = FanView.Unknown;
    /// <summary>Le service installé pilote les ventilateurs (l'exe portable non) ; les captures de test le forcent.</summary>
    internal bool FanServiceAvailable { get; set; }

    Control BuildCoolingPage()
    {
        var tiles = new TableLayoutPanel { AutoSize = true, ColumnCount = 3, Margin = new Padding(0) };
        for (int i = 0; i < 3; i++)
            tiles.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33.33f));
        foreach (var (profile, text) in new[]
        {
            (CoolingProfile.Quiet, Tr("Refroidissement privilégié, au calme.\nBoost du processeur désactivé.\nPour bureautique, navigation, vidéo.", "Cooling first, quiet.\nProcessor boost off.\nFor office work, browsing, video.")),
            (CoolingProfile.Balanced, Tr("Le compromis par défaut.\nBoost limité, ventilation normale.\nPour la plupart des usages.", "The default trade-off.\nLimited boost, normal fans.\nFor most uses.")),
            (CoolingProfile.Performance, Tr("Boost autorisé, ventilation active.\nLe processeur garde sa vitesse.\nPour le jeu, le rendu, la compilation.", "Boost allowed, active fans.\nThe processor keeps its speed.\nFor gaming, rendering, compiling.")),
        })
        {
            var button = new ModernButton(Tr("Activer", "Enable"));
            button.Click += (_, _) => ApplyCooling(profile);
            coolingButtons[profile] = button;
            var tile = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Fill, Margin = new Padding(0, 0, 16, 0) };
            var title = new Label { Text = CoolingName(profile), Font = Ui.Section, AutoSize = true };
            coolingTitles[profile] = title;
            tile.Controls.Add(title);
            tile.Controls.Add(new Label { Text = text, AutoSize = true, MaximumSize = new Size(260, 0), Tag = Theme.HintTag, Margin = new Padding(0, 4, 0, 12) });
            tile.Controls.Add(button);
            tiles.Controls.Add(tile);
        }
        coolingNone.Click += (_, _) => ApplyCooling(CoolingProfile.None);
        var none = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 8, 0, 0) };
        none.Controls.Add(coolingNone);
        none.Controls.Add(new Label { Text = Tr("Aucun : retour au plan d'origine de Windows, sans changement.", "None: back to your original Windows plan, unchanged."), AutoSize = true, Tag = Theme.HintTag, Margin = new Padding(8, 8, 0, 0) });
        var plans = new Card(Rows(tiles, none), Tr("Plan de refroidissement", "Cooling plan"));

        var fanRow = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 10, 0, 0) };
        foreach (var choice in Enum.GetValues<FanChoice>())
        {
            var button = new ModernButton(FanChoiceName(choice)) { Margin = new Padding(0, 0, 8, 6) };
            button.Click += (_, _) => engine.SetFan(choice);
            tips.SetToolTip(button, FanChoiceHint(choice));
            fanButtons[choice] = button;
            fanRow.Controls.Add(button);
        }
        engine.FanStateChanged += OnFanState;
        var gpuCharts = new TableLayoutPanel { ColumnCount = 2, RowCount = 1, Height = 110, Dock = DockStyle.Fill, Margin = new Padding(0) };
        gpuCharts.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        gpuCharts.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        gpuCharts.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        gpuCharts.Controls.Add(gpuTempChart, 0, 0);
        gpuCharts.Controls.Add(gpuFanChart, 1, 0);
        var curves = new Card(Rows(
            coolingGpuTemp,
            gpuCharts,
            fanState,
            fanRow,
            new Label { Text = Tr("Automatique : la carte règle seule ses ventilateurs. Les autres choix suivent la température : jamais sous 20 %, 100 % dès 83 °C. Corral rend la main à la carte à l'arrêt, en veille, ou si un autre logiciel (MSI Afterburner) règle les ventilateurs.",
                "Automatic: the card sets its own fan speed. The other choices follow the temperature: never below 20% or the card's minimum, 100% from 83 °C. Corral hands control back to the card when it stops, during sleep, or if another program (MSI Afterburner) sets the fans."),
                AutoSize = true, MaximumSize = new Size(640, 0), Tag = Theme.HintTag, Margin = new Padding(0, 2, 0, 0) }),
            Tr("Ventilateurs de la carte graphique", "Graphics card fans"));
        ShowFan(FanView.Unknown);

        gpuTimer.Tick += (_, _) => { if (Visible && WindowState != FormWindowState.Minimized) RefreshGpu(); };
        gpuTimer.Start();
        coolingRefresh.Tick += (_, _) => { coolingRefresh.Stop(); RefreshCoolingPlan(); };

        var stack = new CardStack();
        stack.Wide.UnionWith(new Control[] { plans, curves });
        stack.Controls.Add(plans);
        stack.Controls.Add(curves);
        return MakePage(Tr("Refroidissement", "Cooling"), Tr("Un plan Windows dédié par profil. Votre plan d'origine n'est jamais modifié.", "A dedicated Windows plan per profile. Your original plan is never changed."), stack, coolingActive);
    }

    /// <summary>Applique un profil (ou « Aucun ») par le moteur, puis relit le plan actif peu après.</summary>
    void ApplyCooling(CoolingProfile profile)
    {
        engine.SetCooling(profile);
        coolingRefresh.Stop();
        coolingRefresh.Start();
    }

    /// <summary>Plan actif : le profil dont le plan est actif, ou « Aucun » s'il n'y a pas de plan Corral. Le bouton du plan actif est désactivé.</summary>
    void RefreshCoolingPlan()
    {
        if (!IsHandleCreated)
            return;
        // powercfg lance un processus : hors du thread d'interface, retour par BeginInvoke
        Task.Run(() => CoolingPlans.ProfileOf(new PowerCfg().GetActive())).ContinueWith(t =>
        {
            try { BeginInvoke(new Action<CoolingProfile>(ShowCoolingPlan), t.IsFaulted ? CoolingProfile.None : t.Result); }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { } // fenêtre fermée pendant la lecture
        }, TaskScheduler.Default);
    }

    void ShowCoolingPlan(CoolingProfile active)
    {
        coolingActive.Text = Tr("Plan actif : ", "Active plan: ") + (active == CoolingProfile.None ? Tr("votre plan d'origine", "your original plan") : CoolingName(active));
        bool locked = Locked("Refroidissement"); // page verrouillée : les boutons restent désactivés à chaque rafraîchissement
        foreach (var (profile, button) in coolingButtons)
        {
            // Le plan actif se lit au titre (« actif ») et au bouton désactivé, pas seulement à la couleur
            coolingTitles[profile].Text = CoolingName(profile) + (profile == active ? " · " + Tr("actif", "active") : "");
            button.Enabled = !locked && profile != active;
            button.Text = profile == active ? Tr("Profil actif", "Active profile") : Tr("Activer", "Enable");
        }
        coolingNone.Enabled = !locked && active != CoolingProfile.None;
    }

    /// <summary>Lit la carte graphique hors du thread d'interface ; le résultat revient par BeginInvoke.</summary>
    void RefreshGpu()
    {
        if (gpuBusy || !IsHandleCreated)
            return;
        gpuBusy = true;
        // Pas d'await ici : sans contexte de synchronisation, la suite tournerait sur le pool de threads
        Task.Run(GpuFans.Read).ContinueWith(t =>
        {
            try { BeginInvoke(new Action<GpuReading?>(ShowGpu), t.IsFaulted ? null : t.Result); }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { gpuBusy = false; } // fenêtre fermée pendant la lecture
        }, TaskScheduler.Default);
    }

    /// <summary>Ajoute la lecture aux courbes ; null (« indisponible ») si la carte ou NVML manque : la courbe s'interrompt.</summary>
    internal void ShowGpu(GpuReading? reading)
    {
        gpuBusy = false;
        var now = DateTime.UtcNow;
        if (reading is null)
            coolingGpuTemp.Text = Tr("Carte graphique NVIDIA : indisponible", "NVIDIA graphics card: unavailable");
        else
        {
            coolingGpuTemp.Text = Tr("Carte graphique : ", "Graphics card: ") + reading.Name;
            GpuTempHistory.Add(now, reading.TempC);
            if (reading.FanPercents.Count > 0)
                GpuFanHistory.Add(now, reading.FanPercents.Max());
            gpuFanChart.Caption = reading.FanPercents.Count == 0 ? Tr("Vitesse non lue", "Speed not read")
                : reading.FanPercents.Count == 1 ? null
                : string.Join(" · ", reading.FanPercents.Select(f => $"{f} %"));
        }
        var from = now - gpuTempChart.Range;
        gpuTempChart.SetData(GpuTempHistory.Since(from));
        gpuFanChart.SetData(GpuFanHistory.Since(from));
    }

    void OnFanState(FanView view)
    {
        if (!IsHandleCreated)
            return;
        try { BeginInvoke(new Action<FanView>(ShowFan), view); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { } // fenêtre fermée
    }

    /// <summary>Le choix en cours se lit au bouton enfoncé et au texte, pas seulement à la couleur.</summary>
    internal void ShowFan(FanView view)
    {
        fanView = view;
        bool remote = FanServiceAvailable || engine is Corral.Service.RemoteEngine;
        fanState.Text = !remote ? Tr("Réglage de la vitesse : nécessite le service Corral installé (MSI).", "Speed control: requires the installed Corral service (MSI).")
            : !view.Known ? Tr("Réglage de la vitesse : en attente du service…", "Speed control: waiting for the service…")
            : Tr("Vitesse : ", "Speed: ") + FanChoiceName(view.Choice) + (view.Reason.Length > 0 ? " · " + view.Reason : "");
        bool locked = Locked("Refroidissement");
        foreach (var (choice, button) in fanButtons)
        {
            button.Toggled = view.Known && choice == view.Choice;
            button.Enabled = remote && view.Known && !locked && choice != view.Choice;
        }
    }

    static string FanChoiceName(FanChoice choice) => choice switch
    {
        FanChoice.Quiet => Tr("Silencieux", "Quiet"),
        FanChoice.Balanced => Tr("Équilibré", "Balanced"),
        FanChoice.Performance => Tr("Performance", "Performance"),
        FanChoice.FullSpeed => Tr("Plein régime", "Full speed"),
        _ => Tr("Automatique", "Automatic"),
    };

    static string FanChoiceHint(FanChoice choice) => choice switch
    {
        FanChoice.Quiet => Tr("Ventilation douce, monte avec la température.", "Gentle fans, rising with temperature."),
        FanChoice.Balanced => Tr("Le compromis entre bruit et température.", "The trade-off between noise and temperature."),
        FanChoice.Performance => Tr("Ventilation plus forte pour garder la carte au frais.", "Stronger fans to keep the card cool."),
        FanChoice.FullSpeed => Tr("100 % en permanence.", "100% all the time."),
        _ => Tr("La carte règle seule ses ventilateurs (Corral n'y touche pas).", "The card sets its own fans (Corral leaves them alone)."),
    };

    static string CoolingName(CoolingProfile profile) => profile switch
    {
        CoolingProfile.Quiet => Tr("Silencieux", "Quiet"),
        CoolingProfile.Balanced => Tr("Équilibré", "Balanced"),
        CoolingProfile.Performance => Tr("Performance", "Performance"),
        _ => Tr("Aucun", "None"),
    };
}
