using Corral.Core;
using Corral.Models;

namespace Corral.UI;

// Page « Règles » : liste des règles, profils, import et export.
public sealed partial class MainForm
{
    readonly BufferedListView ruleList = new() { View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false };
    readonly Label rulesEmpty = new()
    {
        Dock = DockStyle.Fill,
        TextAlign = ContentAlignment.MiddleCenter,
        Tag = Theme.HintTag,
        Text = Tr("Aucune règle pour l'instant.\nCliquez sur « Ajouter une règle », ou double-cliquez sur un processus.",
            "No rules yet.\nClick “Add a rule”, or double-click a process."),
    };
    readonly ModernButton editRule = new(Tr("Modifier", "Edit")) { Enabled = false };
    readonly ModernButton deleteRule = new(Tr("Supprimer", "Delete")) { Enabled = false };
    readonly ModernButton moveUp = new("↑") { Enabled = false };
    readonly ModernButton moveDown = new("↓") { Enabled = false };
    readonly UndoBanner rulesBanner = new();

    Control BuildRulesPage()
    {
        ruleList.Columns.Add(Tr("Processus", "Process"), 150);
        ruleList.Columns.Add(Tr("En cours", "Running"), 130, HorizontalAlignment.Right);
        ruleList.Columns.Add(Tr("État", "Status"), 130);
        ruleList.Columns.Add(Tr("Priorité", "Priority"), 230);
        ruleList.Columns.Add(Tr("Cœurs", "Cores"), 110);
        ruleList.Columns.Add(Tr("Autres réglages", "Other settings"), 170);
        Theme.StyleList(ruleList, (item, col) => col == 2
            ? new Theme.CellStyle(Text: item.SubItems[2].Text == "Inactive" ? "○ Inactive" : "● Active",
                Fore: item.SubItems[2].Text == "Inactive" ? Theme.Current.Muted : Theme.Current.Accent)
            : null);
        tips.SetToolTip(ruleList, Tr("« En cours » : processus auxquels la règle s'applique en ce moment.", "“Running”: processes the rule applies to right now."));
        ruleList.DoubleClick += (_, _) => EditRule();
        ruleList.SelectedIndexChanged += (_, _) => UpdateRuleButtons();
        ruleList.MouseClick += (_, e) =>
        {
            // Un clic sur l'état active ou désactive la règle
            var hit = ruleList.HitTest(e.Location);
            if (e.Button == MouseButtons.Left && hit.Item != null && hit.Item.SubItems.IndexOf(hit.SubItem) == 2)
                ToggleRule(hit.Item.Index);
        };
        ruleList.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Delete) { DeleteRule(); e.Handled = true; }
            else if (e.KeyCode == Keys.Enter) { EditRule(); e.Handled = true; }
            else if (e.KeyCode == Keys.Space && SelectedRule >= 0) { ToggleRule(SelectedRule); e.Handled = true; }
        };
        ruleList.ContextMenuStrip = BuildRuleMenu();

        editRule.Click += (_, _) => EditRule();
        deleteRule.Click += (_, _) => DeleteRule();
        moveUp.Click += (_, _) => MoveRule(-1);
        moveDown.Click += (_, _) => MoveRule(1);
        var add = new ModernButton(Tr("Ajouter une règle", "Add a rule"), primary: true);
        add.Click += (_, _) => AddRule(null);
        var more = new ModernButton("⋯");
        var moreMenu = new ContextMenuStrip();
        moreMenu.Items.Add(Tr("Importer des règles…", "Import rules…"), null, (_, _) => ImportRules());
        moreMenu.Items.Add(Tr("Exporter les règles…", "Export rules…"), null, (_, _) => ExportRules());
        profileButton.Text = ProfileButtonText();
        profileButton.Click += (_, _) => ShowProfileMenu();
        tips.SetToolTip(profileButton, Tr("Profils : plusieurs jeux de règles (Travail, Jeu, Silencieux…) entre lesquels basculer en un clic, ici ou depuis l'icône de notification.",
            "Profiles: several rule sets (Work, Gaming, Quiet…) you can switch between in one click, here or from the notification icon."));
        more.ContextMenuStrip = moreMenu; // ainsi le thème lui est appliqué avec le reste
        more.Click += (_, _) => moreMenu.Show(more, new Point(0, more.Height + 2));

        tips.SetToolTip(add, Tr("Nouvelle règle (Ctrl+N)", "New rule (Ctrl+N)"));
        tips.SetToolTip(editRule, Tr("Modifier la règle sélectionnée (Entrée ou double-clic)", "Edit the selected rule (Enter or double-click)"));
        tips.SetToolTip(deleteRule, Tr("Supprimer la règle sélectionnée (Suppr). Vous pourrez annuler.", "Delete the selected rule (Del). You can undo."));
        tips.SetToolTip(moveUp, Tr("Monter : la première règle qui correspond l'emporte", "Move up: the first matching rule wins"));
        tips.SetToolTip(moveDown, Tr("Descendre", "Move down"));
        tips.SetToolTip(more, Tr("Importer ou exporter les règles", "Import or export rules"));

        var host = new Panel();
        host.Controls.Add(ruleList);
        host.Controls.Add(rulesEmpty);
        ruleList.Dock = DockStyle.Fill;
        var body = new Panel();
        body.Controls.Add(new Card(host, fill: true) { Dock = DockStyle.Fill });
        body.Controls.Add(BuildRulePanel());
        body.Controls.Add(rulesBanner);
        // Sélecteur de profil en tête de page ; ajouté en dernier, il se pose en haut (l'ordre de dock est inverse)
        var profileRow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(0, 0, 0, 12) };
        profileRow.Controls.Add(profileButton);
        body.Controls.Add(profileRow);

        return MakePage(Tr("Règles", "Rules"), Tr("La première règle active qui correspond s'applique, y compris aux processus déjà lancés. Cliquez sur l'état pour activer ou désactiver une règle.",
                "The first matching active rule applies, including to processes already running. Click the status to enable or disable a rule."),
            body, moveUp, moveDown, deleteRule, more, add);
    }

    // ---------- Panneau de droite : la règle sélectionnée en un coup d'œil ----------

    readonly StatGrid ruleStats = new() { TileWidth = 140 };
    readonly TopList ruleMatches = new() { EmptyText = Tr("Aucun processus concerné en ce moment.", "No process affected right now.") };
    readonly ModernButton toggleRule = new(Tr("Désactiver", "Disable"));
    Card ruleCard = null!, ruleMatchCard = null!, ruleActions = null!;

    Control BuildRulePanel()
    {
        var duplicate = new ModernButton(Tr("Dupliquer", "Duplicate"));
        duplicate.Click += (_, _) => DuplicateRule();
        toggleRule.Click += (_, _) => ToggleRule(SelectedRule);
        var buttons = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(0) };
        foreach (var b in new[] { editRule, toggleRule, duplicate })
        {
            b.Margin = new Padding(0, 0, 8, 8);
            buttons.Controls.Add(b);
        }
        ruleCard = new Card(ruleStats, "");
        ruleMatchCard = new Card(ruleMatches, Tr("Processus concernés", "Affected processes"));
        ruleActions = new Card(buttons, Tr("Actions", "Actions"));
        var side = new CardStack { Dock = DockStyle.Right, Width = 400, Padding = new Padding(14, 0, 0, 0) };
        side.Controls.AddRange(new Control[] { ruleCard, ruleActions, ruleMatchCard });
        side.ParentChanged += (_, _) => side.Parent!.Resize += (_, _) => side.Visible = side.Parent.Width >= 900;
        return side;
    }

    /// <summary>Panneau et colonne « En cours » : appelé à la sélection et à chaque instantané (page affichée).</summary>
    void RefreshRulePanel()
    {
        var rows = lastSnapshot?.Rows ?? Array.Empty<ProcessRow>();
        for (int k = 0; k < ruleList.Items.Count && k < settings.Rules.Count; k++)
            SetText(ruleList.Items[k], 1, settings.Rules[k].Enabled ? rows.Count(x => x.Rule == settings.Rules[k].Pattern).ToString() : "—");
        int i = SelectedRule;
        ruleMatchCard.Visible = ruleActions.Visible = i >= 0;
        if (i < 0)
        {
            ruleCard.Title = Tr("Sélectionnez une règle", "Select a rule");
            ruleStats.SetItems(Array.Empty<(string, string, double?)>());
            return;
        }
        var r = settings.Rules[i];
        var matched = rows.Where(x => x.Rule == r.Pattern).OrderByDescending(x => x.Cpu).ToList();
        ruleCard.Title = r.Pattern;
        toggleRule.Text = r.Enabled ? Tr("Désactiver", "Disable") : Tr("Activer", "Enable");
        string limits = string.Join(" · ", new[] { r.CpuLimitPercent is { } c ? $"CPU {c} %" : null, r.MemoryLimitMB is { } m ? $"RAM {m} {Units.MB}" : null }.Where(x => x != null));
        ruleStats.SetItems(new List<(string, string, double?)>
        {
            (Tr("État", "Status"), r.Enabled ? Tr("Active", "Active") : Tr("Inactive", "Inactive"), null),
            (Tr("En cours", "Running"), matched.Count.ToString(), null),
            (Tr("Priorité", "Priority"), r.Priority is { } p ? RuleText.PriorityLabel(p) : "—", null),
            (Tr("Cœurs", "Cores"), r.AffinityMask is { } mask ? $"{System.Numerics.BitOperations.PopCount((ulong)mask)} / {Environment.ProcessorCount}" + (r.UseCpuSets ? " (CPU Sets)" : "") : Tr("Tous", "All"), null),
            (Tr("Quand", "When"), r.When?.Describe() is { Length: > 0 } when ? when : Tr("Toujours", "Always"), null),
            (Tr("Limites", "Limits"), limits.Length > 0 ? limits : Tr("Aucune", "None"), null),
            (Tr("Plan d'alimentation", "Power plan"), r.PowerPlan is { } g ? PlanName(g) : "—", null),
            (Tr("Autres réglages", "Other settings"), RuleOptions(r), null),
        });
        // Panneau réduit : cinq processus au plus (le nombre exact reste dans la colonne « En cours »)
        ruleMatches.SetItems(matched.Take(5).Select(x => ($"{x.Name} ({x.Pid})", x.Cpu, $"{x.Cpu:0.0} %")).ToList());
        ruleCard.Parent?.PerformLayout();
    }

    // ---------- Profils ----------

    readonly ModernButton profileButton = new("");

    /// <summary>Le profil actif a changé (l'icône de notification met son menu à jour).</summary>
    public event Action? ProfileChanged;

    string ProfileButtonText() => Tr($"Profil : {settings.ActiveProfile} ▾", $"Profile: {settings.ActiveProfile} ▾");

    void ShowProfileMenu()
    {
        var menu = new ContextMenuStrip();
        foreach (var p in settings.Profiles)
        {
            var name = p.Name;
            var item = new ToolStripMenuItem(name) { Checked = name == settings.ActiveProfile };
            item.Click += (_, _) => SwitchProfile(name);
            menu.Items.Add(item);
        }
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(Tr("Nouveau profil…", "New profile…"), null, (_, _) => NewProfile());
        menu.Items.Add(Tr("Renommer ce profil…", "Rename this profile…"), null, (_, _) => RenameProfile());
        var delete = new ToolStripMenuItem(Tr("Supprimer un profil", "Delete a profile")) { Enabled = settings.Profiles.Count > 1 };
        foreach (var p in settings.Profiles.Where(p => p.Name != settings.ActiveProfile))
        {
            var name = p.Name;
            delete.DropDownItems.Add(name, null, (_, _) => DeleteProfile(name));
        }
        menu.Items.Add(delete);
        Theme.ApplyTo(menu);
        menu.Closed += (_, _) => BeginInvoke(menu.Dispose);
        menu.Show(profileButton, new Point(0, profileButton.Height + 2));
    }

    /// <summary>Active un profil : ses règles remplacent les règles actuelles (rangées dans l'ancien profil).</summary>
    public void SwitchProfile(string name)
    {
        if (!Profiles.Switch(settings, name))
            return;
        SaveAndApply();
        profileButton.Text = ProfileButtonText();
        Log.Info(Tr($"Profil « {settings.ActiveProfile} » activé", $"Profile “{settings.ActiveProfile}” activated"), LogCategory.Rule);
        rulesBanner.Show(Tr($"Profil « {settings.ActiveProfile} » actif : {settings.Rules.Count} règle(s).", $"Profile “{settings.ActiveProfile}” active: {settings.Rules.Count} rule(s)."));
        ProfileChanged?.Invoke();
    }

    void NewProfile()
    {
        var name = InputBox.Ask(this, Tr("Nouveau profil", "New profile"), Tr("Nom du profil (par exemple Travail, Jeu, Silencieux) :", "Profile name (for example Work, Gaming, Quiet):"), "");
        if (name == null)
            return;
        if (Profiles.Find(settings, name) != null || name.Trim().Length == 0)
        {
            MessageBox.Show(this, Tr("Ce nom est vide ou déjà utilisé.", "This name is empty or already used."), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var copy = settings.Rules.Count > 0 && MessageBox.Show(this,
            Tr("Copier les règles actuelles dans le nouveau profil ?\n\nNon : il commence vide.", "Copy the current rules into the new profile?\n\nNo: it starts empty."),
            Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
        var created = Profiles.Create(settings, name, copy);
        if (created != null)
            SwitchProfile(created.Name);
    }

    void RenameProfile()
    {
        var old = settings.ActiveProfile;
        var name = InputBox.Ask(this, Tr("Renommer le profil", "Rename profile"), Tr("Nouveau nom :", "New name:"), old);
        if (name == null || name.Trim() == old)
            return;
        if (!Profiles.Rename(settings, old, name))
        {
            MessageBox.Show(this, Tr("Ce nom est vide ou déjà utilisé.", "This name is empty or already used."), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        SaveSettings();
        profileButton.Text = ProfileButtonText();
        ProfileChanged?.Invoke();
    }

    void DeleteProfile(string name)
    {
        var p = Profiles.Find(settings, name);
        if (p == null || MessageBox.Show(this, Tr($"Supprimer le profil « {name} » et ses {p.Rules.Count} règle(s) ?", $"Delete profile “{name}” and its {p.Rules.Count} rule(s)?"),
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        Profiles.Delete(settings, name);
        SaveSettings();
        ProfileChanged?.Invoke();
    }

    ContextMenuStrip BuildRuleMenu()
    {
        var menu = new ContextMenuStrip();
        var edit = new ToolStripMenuItem(Tr("Modifier…", "Edit…"), null, (_, _) => EditRule());
        var duplicate = new ToolStripMenuItem(Tr("Dupliquer", "Duplicate"), null, (_, _) => DuplicateRule());
        var toggle = new ToolStripMenuItem(Tr("Désactiver", "Disable"), null, (_, _) => ToggleRule(SelectedRule));
        var delete = new ToolStripMenuItem(Tr("Supprimer", "Delete"), null, (_, _) => DeleteRule());
        menu.Items.AddRange(new ToolStripItem[] { edit, duplicate, toggle, new ToolStripSeparator(), delete });
        menu.Opening += (_, e) =>
        {
            int i = SelectedRule;
            if (i < 0)
            {
                e.Cancel = true;
                return;
            }
            toggle.Text = settings.Rules[i].Enabled ? Tr("Désactiver", "Disable") : Tr("Activer", "Enable");
        };
        Theme.ApplyTo(menu);
        return menu;
    }

    void UpdateRuleButtons()
    {
        int i = SelectedRule;
        bool free = !Locked("Règles"); // page verrouillée : une sélection programmatique ne doit pas réactiver les boutons
        editRule.Enabled = deleteRule.Enabled = free && i >= 0;
        moveUp.Enabled = free && i > 0;
        moveDown.Enabled = free && i >= 0 && i < settings.Rules.Count - 1;
        RefreshRulePanel();
    }

    void RefreshRules(int select = -1)
    {
        ruleList.BeginUpdate();
        ruleList.Items.Clear();
        foreach (var r in settings.Rules)
        {
            ruleList.Items.Add(new ListViewItem(new[]
            {
                r.Pattern,
                "",
                r.Enabled ? "Active" : "Inactive",
                r.Priority is { } prio ? RuleText.PriorityLabel(prio) : "—",
                r.AffinityMask is { } m ? $"{System.Numerics.BitOperations.PopCount((ulong)m)}" + (r.UseCpuSets ? " (CPU Sets)" : "") : Tr("Tous", "All"),
                RuleOptions(r),
            }));
        }
        if (select >= 0 && select < ruleList.Items.Count)
        {
            ruleList.Items[select].Selected = true;
            ruleList.Items[select].EnsureVisible();
        }
        ruleList.EndUpdate();
        bool empty = settings.Rules.Count == 0;
        ruleList.Visible = !empty;
        rulesEmpty.Visible = empty;
        Theme.FitColumns(ruleList);
        UpdateRuleButtons();
        UpdateGameList();
    }

    string PlanName(Guid id) =>
        (plans ??= PowerCfg.List()).FirstOrDefault(p => p.Id == id)?.Name ?? id.ToString();

    int SelectedRule => ruleList.SelectedIndices.Count == 1 ? ruleList.SelectedIndices[0] : -1;

    void AddRule(Rule? template)
    {
        plans = PowerCfg.List();
        using var dlg = new RuleDialog(template, plans, isNew: true, RunningNames());
        if (dlg.ShowDialog(this) != DialogResult.OK)
            return;
        settings.Rules.Add(dlg.Result);
        SaveAndApply(settings.Rules.Count - 1);
        ShowPage("Règles");
    }

    void EditRule()
    {
        int i = SelectedRule;
        if (i < 0)
            return;
        plans = PowerCfg.List();
        var (profile, rule) = (settings.ActiveProfile, settings.Rules[i]);
        using var dlg = new RuleDialog(rule, plans, isNew: false, RunningNames());
        if (dlg.ShowDialog(this) != DialogResult.OK)
            return;
        // Le profil (zone de notification) ou les règles (ligne de commande) ont pu changer pendant l'édition
        i = Profiles.IndexOf(settings, profile, rule);
        if (i < 0)
        {
            MessageBox.Show(this, Tr("Cette règle n'est plus dans le profil actif : vos modifications n'ont pas été enregistrées.", "This rule is no longer in the active profile: your changes were not saved."), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        settings.Rules[i] = dlg.Result;
        SaveAndApply(i);
    }

    void DuplicateRule()
    {
        int i = SelectedRule;
        if (i < 0)
            return;
        var copy = RuleStore.Clone(new Settings { Rules = { settings.Rules[i] } }).Rules[0];
        settings.Rules.Insert(i + 1, copy);
        SaveAndApply(i + 1);
    }

    void ToggleRule(int i)
    {
        if (i < 0 || i >= settings.Rules.Count)
            return;
        settings.Rules[i].Enabled = !settings.Rules[i].Enabled;
        SaveAndApply(i);
    }

    /// <summary>Suppression immédiate, avec « Annuler » pendant quelques secondes plutôt qu'une confirmation.</summary>
    void DeleteRule()
    {
        int i = SelectedRule;
        if (i < 0)
            return;
        var removed = settings.Rules[i];
        settings.Rules.RemoveAt(i);
        SaveAndApply(Math.Min(i, settings.Rules.Count - 1));
        rulesBanner.Show(Tr($"Règle « {removed.Pattern} » supprimée.", $"Rule “{removed.Pattern}” deleted."), () =>
        {
            settings.Rules.Insert(Math.Min(i, settings.Rules.Count), removed);
            SaveAndApply(i);
        });
    }

    void MoveRule(int delta)
    {
        int i = SelectedRule, j = i + delta;
        if (i < 0 || j < 0 || j >= settings.Rules.Count)
            return;
        (settings.Rules[i], settings.Rules[j]) = (settings.Rules[j], settings.Rules[i]);
        SaveAndApply(j);
    }

    void ExportRules()
    {
        if (settings.Rules.Count == 0)
        {
            MessageBox.Show(this, Tr("Il n'y a aucune règle à exporter.", "There are no rules to export."), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var dlg = new SaveFileDialog { Filter = Tr("Règles Corral (*.json)|*.json", "Corral rules (*.json)|*.json"), FileName = Tr("regles-corral.json", "corral-rules.json") };
        if (dlg.ShowDialog(this) != DialogResult.OK)
            return;
        try
        {
            RuleStore.ExportRules(settings.Rules, dlg.FileName);
            rulesBanner.Show(Tr($"{settings.Rules.Count} règle(s) exportée(s).", $"{settings.Rules.Count} rule(s) exported."));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, Tr("Export impossible : ", "Export failed: ") + ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    void ImportRules()
    {
        using var dlg = new OpenFileDialog { Filter = Tr("Règles Corral (*.json)|*.json|Tous les fichiers|*.*", "Corral rules (*.json)|*.json|All files|*.*") };
        if (dlg.ShowDialog(this) != DialogResult.OK)
            return;
        List<Rule> imported;
        try
        {
            imported = RuleStore.ImportRules(dlg.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (imported.Count == 0)
        {
            MessageBox.Show(this, Tr("Ce fichier ne contient aucune règle utilisable.", "This file contains no usable rule."), Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        bool replace = false;
        if (settings.Rules.Count > 0)
        {
            var answer = MessageBox.Show(this,
                Tr($"{imported.Count} règle(s) trouvée(s).\n\nOui : les ajouter aux règles actuelles.\nNon : remplacer les règles actuelles.",
                    $"{imported.Count} rule(s) found.\n\nYes: add them to the current rules.\nNo: replace the current rules."),
                Text, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (answer == DialogResult.Cancel)
                return;
            replace = answer == DialogResult.No;
        }
        var before = settings.Rules.ToList();
        if (replace)
            settings.Rules.Clear();
        settings.Rules.AddRange(imported);
        SaveAndApply();
        rulesBanner.Show(Tr($"{imported.Count} règle(s) importée(s).", $"{imported.Count} rule(s) imported."), () =>
        {
            settings.Rules.Clear();
            settings.Rules.AddRange(before);
            SaveAndApply();
        });
    }

    /// <summary>Règles et profils modifiés ailleurs (ligne de commande) : déjà appliqués par le service, on les affiche.</summary>
    public void ReloadRules(Settings incoming)
    {
        settings.Rules = incoming.Rules;
        settings.Profiles = incoming.Profiles;
        settings.ActiveProfile = incoming.ActiveProfile;
        rulesBanner.Hide(); // « Annuler » remettrait les anciennes règles par-dessus celles-ci
        RefreshRules();
    }

    string RuleOptions(Rule r)
    {
        var parts = new List<string>();
        if (r.IsGame) parts.Add(Tr("Jeu", "Game"));
        if (r.GpuPreference is { } gpu) parts.Add("GPU " + GpuPreferences.Label(gpu).ToLowerInvariant());
        if (r.PowerPlan is { } g) parts.Add(Tr("Plan ", "Plan ") + PlanName(g));
        if (r.CpuLimitPercent is { } c) parts.Add($"CPU max {c} %");
        if (r.MemoryLimitMB is { } mem) parts.Add($"RAM max {mem} {Units.MB}");
        if (r.EfficiencyMode == true) parts.Add(Tr("Efficacité", "Efficiency"));
        if (r.EfficiencyMode == false) parts.Add(Tr("Jamais efficacité", "Never efficiency"));
        if (r.IoPriority is { } io) parts.Add(Tr("Disque ", "Disk ") + RuleText.IoLabel(io).ToLowerInvariant());
        if (r.MemoryPriority is { } m) parts.Add(Tr("Mémoire ", "Memory ") + RuleText.MemoryLabel(m).ToLowerInvariant());
        return parts.Count == 0 ? "—" : string.Join(" · ", parts);
    }
}
