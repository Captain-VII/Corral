using System.Diagnostics;
using Corral.Models;

namespace Corral.Core;

/// <param name="RuleSummary">Effet de la règle en clair (« Priorité haute · 8 cœurs »), pour l'infobulle.</param>
public sealed record ProcessRow(int Pid, string Name, double Cpu, long MemoryBytes, string? Rule, bool Restrained,
    string? Path = null, string? RuleSummary = null, long IoBytesPerSec = 0, double Gpu = 0);

public sealed record EngineSnapshot(double SystemCpu, bool Paused, IReadOnlyList<ProcessRow> Rows,
    bool GameMode = false, string? GameTrigger = null, long MemoryUsed = 0, long MemoryTotal = 0,
    IReadOnlyList<SessionUsage>? Sessions = null)
{
    /// <summary>Mémoire physique utilisée, en % (0 si inconnue).</summary>
    public double MemoryPercent => MemoryTotal > 0 ? MemoryUsed * 100.0 / MemoryTotal : 0;
}

/// <summary>
/// Moteur : un seul thread (timer non réentrant) sous verrou. À chaque passage il liste les processus,
/// applique les règles aux nouveaux, fait tourner ProBalance et publie un instantané pour l'interface.
/// Toute modification est mémorisée pour être annulée à l'arrêt, en pause ou au changement de règles.
/// </summary>
public sealed class Engine : IEngine, IDisposable
{
    sealed class Tracked
    {
        public Tracked(string name) => Name = name;
        public readonly string Name;
        public Rule? Rule;
        public ProcessPriorityClass? OrigPriority;
        public IntPtr? OrigAffinity;
        /// <summary>CPU Sets d'origine (vide = aucun) si une règle en a posé.</summary>
        public uint[]? OrigCpuSets;
        public ProcessPriorityClass? ProBalanceOrig;
        /// <summary>Abaissé par l'équité entre sessions (et non par ProBalance) : <see cref="ProBalanceOrig"/> garde la priorité d'origine.</summary>
        public bool ByFairness;
        /// <summary>Session Windows du processus (0 = services).</summary>
        public int Session;
        public TimeSpan? LastCpu;
        public ulong? LastIo;
        public bool IoDenied;
        public bool CpuDenied;
        public string? Path;
        public IoPriorityLevel? OrigIo;
        public MemoryPriorityLevel? OrigMemory;
        public bool EfficiencySet;
        /// <summary>Priorité d'origine si le boost du premier plan l'a relevée.</summary>
        public ProcessPriorityClass? BoostOrig;
        public DateTime? AlertSince;
        public bool AlertFired;
        /// <summary>Jeu reconnu sans règle (voir <see cref="GameDetector"/>).</summary>
        public bool AutoGame;
        /// <summary>Nom du jeu reconnu (dossier), affiché à la place du nom de l'exe.</summary>
        public string? GameTitle;
    }

    /// <summary>Clé fictive pour la demande de plan d'alimentation du Mode Jeu.</summary>
    static readonly ProcKey GameKey = new(-1, "__mode_jeu", 0);
    public const string GameModeRuleName = "Mode Jeu";

    readonly object sync = new();
    readonly PowerPlanManager power;
    readonly IPowerPlanApi powerApi;
    /// <summary>Plan d'alimentation de l'utilisateur, gardé pour le profil « Aucun » (voir <see cref="SetCooling"/>).</summary>
    Guid? coolingOriginal;
    readonly ProBalanceLogic proBalance = new();
    readonly SystemCpuSampler systemCpu = new();
    readonly Func<int> foregroundPid;
    readonly Dictionary<ProcKey, Tracked> tracked = new();
    /// <summary>Processus placés dans un job limité (règle CPU / mémoire), avec le handle du job pour lever les limites.</summary>
    readonly Dictionary<ProcKey, IntPtr> jobLimited = new();
    /// <summary>
    /// Actions refusées par un processus (anti-triche, PPL) : plus aucune tentative ni avertissement. Retenues une par une :
    /// un refus sur une limite ne doit pas empêcher de restaurer la priorité.
    /// </summary>
    readonly HashSet<(ProcKey Key, string What)> denied = new();
    /// <summary>Processus dont l'heure de démarrage est inaccessible (voir <see cref="KeyOf"/>), oubliés à leur fermeture.</summary>
    readonly HashSet<(int Pid, string Name)> startTimeDenied = new();
    readonly List<string> pendingActed = new();
    readonly List<(string Title, string Message)> pendingNotifications = new();
    readonly KeepAwake keepAwake = new();
    string? keepAwakeFailed;
    readonly Func<DateTime> now;
    readonly Stopwatch clock = new();
    readonly int ownPid = Environment.ProcessId;
    /// <summary>Nom de l'exe de Corral (service et interface sont le même exe).</summary>
    static readonly string OwnName = Process.GetCurrentProcess().ProcessName;
    readonly int cores = Environment.ProcessorCount;
    Settings settings;
    bool reapply;
    bool paused;
    bool stopped;
    bool gameManual;
    bool gameActive;
    string? gameTrigger;
    bool gamePlanApplied;
    (bool Active, string? Trigger)? pendingGameEvent;
    System.Threading.Timer? timer;

    /// <summary>
    /// Dernier passage au premier plan de chaque jeu reconnu sans règle. Il ne déclenche le Mode Jeu que s'il a été
    /// au premier plan depuis moins de <see cref="AutoGameGrace"/> : un logiciel de fond rangé dans une bibliothèque
    /// de jeux ne l'active pas. Gardé hors de <see cref="tracked"/>, qui est vidé à chaque réapplication.
    /// </summary>
    readonly Dictionary<ProcKey, DateTime> autoGameForeground = new();
    static readonly TimeSpan AutoGameGrace = TimeSpan.FromMinutes(10);

    static readonly ProcKey IdleKey = new(-2, "__economie_au_repos", 0);
    ProcKey? boosted;
    bool idleActive;
    DateTime lastCleanup = DateTime.MinValue;
    bool cleanupRequested;
    static readonly TimeSpan CleanupCooldown = TimeSpan.FromMinutes(5);

    /// <summary>Règles dont la condition est remplie au dernier passage, et leur empreinte (pour voir un changement).</summary>
    List<Rule> activeRules = new();
    string? conditionState;

    static readonly IReadOnlyDictionary<int, double> NoGpu = new Dictionary<int, double>();

    readonly Dictionary<string, (DateTime Since, int Hidden)> ruleLog = new();

    readonly SessionFairnessLogic fairness = new();
    readonly Dictionary<int, string> sessionNames = new();

    /// <param name="clock">Horloge (les tests de surveillance l'avancent à la main).</param>
    public Engine(Settings settings, IPowerPlanApi powerApi, string? powerStateFile = null, Func<int>? foregroundPid = null, Func<DateTime>? clock = null)
    {
        this.settings = settings;
        this.powerApi = powerApi;
        coolingOriginal = settings.CoolingOriginal;
        power = new PowerPlanManager(powerApi, powerStateFile);
        this.foregroundPid = foregroundPid ?? Native.GetForegroundPid;
        now = clock ?? (() => DateTime.UtcNow);
    }

    /// <summary>Message à afficher à l'utilisateur (programme bloqué, alerte de surveillance). Levé hors verrou.</summary>
    public event Action<string, string>? Notification;

    /// <summary>Raison de la demande « empêcher la veille » en cours, ou null.</summary>
    public string? KeepAwakeReason { get; private set; }

    /// <summary>Levé sur le thread du moteur après chaque passage.</summary>
    public event Action<EngineSnapshot>? SnapshotReady;

    /// <summary>ProBalance vient d'abaisser des programmes (noms, CPU système). Levé sur le thread du moteur.</summary>
    public event Action<IReadOnlyList<string>, double>? ProBalanceActed;

    /// <summary>Le Mode Jeu vient de s'activer ou de se désactiver (jeu déclencheur, ou null si manuel).</summary>
    public event Action<bool, string?>? GameModeChanged;

    /// <summary>Active ou désactive le Mode Jeu manuellement (en plus du déclenchement automatique).</summary>
    public void SetGameMode(bool enabled)
    {
        lock (sync)
        {
            gameManual = enabled;
            Log.Info(enabled ? Tr("Mode Jeu activé manuellement", "Game Mode turned on manually") : Tr("Mode Jeu manuel désactivé", "Manual Game Mode turned off"), LogCategory.Rule);
        }
    }

    public bool GameModeManual
    {
        get { lock (sync) return gameManual; }
    }

    /// <summary>Le plan d'origine de l'utilisateur vient de changer : à enregistrer dans la configuration.</summary>
    public event Action<Guid?>? CoolingOriginalChanged;

    /// <summary>
    /// Applique un profil de refroidissement. Si le Mode Jeu ou une règle impose déjà un plan, il reste prioritaire :
    /// seul le plan à restaurer ensuite change.
    /// </summary>
    public void SetCooling(CoolingProfile profile)
    {
        Guid? changed = null;
        lock (sync)
        {
            // Le plan de l'utilisateur est celui qu'une demande a remplacé, s'il y en a une
            var current = power.Original ?? powerApi.GetActive();
            if (current is { } c && !CoolingPlans.IsCorralPlan(c) && c != coolingOriginal)
                changed = coolingOriginal = c;
            // Un plan mémorisé (config.json) qui n'existe plus, ou un GUID inventé, n'est jamais activé
            var original = coolingOriginal is { } o && powerApi.Plans().Any(p => p.Id == o) ? coolingOriginal : null;
            Guid? plan = profile == CoolingProfile.None
                ? original
                : CoolingPlans.Prepare(powerApi, profile, original ?? CoolingPlans.WindowsBalanced);
            if (plan is not { } target)
                Log.Warn(Tr("Profil de refroidissement non appliqué : plan introuvable", "Cooling profile not applied: plan not found"), LogCategory.Power);
            else if (power.Original != null)
                power.SetOriginal(target);
            else if (powerApi.SetActive(target))
                Log.Info(Tr($"Profil de refroidissement : {profile}", $"Cooling profile: {profile}"), LogCategory.Power);
        }
        if (changed != null)
            CoolingOriginalChanged?.Invoke(changed); // hors verrou : le service enregistre la configuration sous le sien
    }

    public void Start()
    {
        lock (sync)
        {
            if (stopped || timer != null)
                return;
            timer = new System.Threading.Timer(_ => OnTimer(), null, 0, Timeout.Infinite);
            Log.Info(Tr("Moteur démarré", "Engine started"));
        }
    }

    /// <summary>Remplace la configuration ; tout est restauré puis réappliqué au prochain passage.</summary>
    public void UpdateSettings(Settings newSettings)
    {
        lock (sync)
        {
            settings = newSettings;
            reapply = true;
        }
    }

    public void SetPaused(bool value)
    {
        lock (sync)
        {
            if (paused == value)
                return;
            paused = value;
            reapply = true;
            Log.Info(value ? "Pause" : "Reprise");
        }
    }

    /// <summary>Arrête le moteur et restaure priorités, affinités et plan d'alimentation. Idempotent.</summary>
    public void Stop()
    {
        lock (sync)
        {
            if (stopped)
                return;
            stopped = true;
            timer?.Dispose();
            timer = null;
            keepAwake.Dispose();
            KeepAwakeReason = null;
            try { RestoreAll(); }
            catch (Exception ex) { Log.Error(Tr("Restauration à l'arrêt", "Restore on stop"), ex); }
            Log.Info(Tr("Moteur arrêté", "Engine stopped"));
        }
    }

    public void Dispose() => Stop();

    /// <summary>Nombre de processus bridés par une limite CPU / mémoire (tests).</summary>
    internal int LimitedCount
    {
        get { lock (sync) return jobLimited.Count; }
    }

    /// <summary>Un passage synchrone (utilisé par les tests).</summary>
    public EngineSnapshot TickOnce()
    {
        lock (sync)
            return Tick();
    }

    void OnTimer()
    {
        EngineSnapshot? snapshot = null;
        List<string>? acted = null;
        (bool Active, string? Trigger)? game;
        List<(string Title, string Message)> notifications;
        lock (sync)
        {
            if (stopped)
                return;
            try { snapshot = Tick(); }
            catch (Exception ex) { Log.Error(Tr("Erreur moteur", "Engine error"), ex); }
            finally { timer?.Change(settings.PollIntervalMs, Timeout.Infinite); }
            if (pendingActed.Count > 0)
            {
                acted = new List<string>(pendingActed);
                pendingActed.Clear();
            }
            game = pendingGameEvent;
            pendingGameEvent = null;
            notifications = pendingNotifications.ToList();
            pendingNotifications.Clear();
        }
        // Événements levés hors verrou : un abonné lent ne bloque pas le moteur.
        try
        {
            if (snapshot != null)
                SnapshotReady?.Invoke(snapshot);
            if (acted != null && snapshot != null)
                ProBalanceActed?.Invoke(acted, snapshot.SystemCpu);
            if (game is { } g)
                GameModeChanged?.Invoke(g.Active, g.Trigger);
            foreach (var (title, message) in notifications)
                Notification?.Invoke(title, message);
        }
        catch (Exception ex) { Log.Error("Affichage", ex); }
    }

    /// <summary>
    /// Change la priorité d'un processus une seule fois, sans règle (menu « Priorité maintenant »).
    /// Renvoie un message d'erreur, ou null si c'est fait.
    /// </summary>
    public string? SetPriorityOnce(int pid, string name, ProcessPriorityClass priority)
    {
        lock (sync)
        {
            if (Exclusions.IsProtected(name, pid, ownPid))
                return Tr("Processus système : Corral n'y touche pas.", "System process: Corral does not touch it.");
            var key = tracked.Keys.FirstOrDefault(k => k.Pid == pid && string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase));
            using var p = key.Name == null ? null : OpenSame(key);
            if (p == null)
                return Tr("Le processus n'existe plus.", "The process no longer exists.");
            if (priority == ProcessPriorityClass.RealTime)
                priority = ProcessPriorityClass.High;
            try
            {
                p.PriorityClass = priority;
            }
            catch (Exception ex)
            {
                return Tr("Accès refusé : ", "Access denied: ") + ex.Message;
            }
            // ProBalance ne doit pas « restaurer » par-dessus le choix de l'utilisateur.
            if (tracked.TryGetValue(key, out var t))
                (t.ProBalanceOrig, t.ByFairness) = (null, false);
            Log.Info(Tr($"{name} ({pid}) : priorité changée en {RuleText.PriorityLabel(priority)} (ponctuel)", $"{name} ({pid}): priority changed to {RuleText.PriorityLabel(priority)} (one-off)"), LogCategory.Rule);
            return null;
        }
    }

    EngineSnapshot Tick()
    {
        var s = settings;
        UpdateConditions(s);
        if (reapply)
        {
            reapply = false;
            RestoreAll(keepPowerPlan: true);
            tracked.Clear();
            CleanUpGpuPreferences(s);
        }

        double elapsedMs = clock.IsRunning ? clock.Elapsed.TotalMilliseconds : 0;
        clock.Restart();
        double sysCpu = systemCpu.Sample();
        int fg = foregroundPid();
        var pb = EffectiveProBalance(s);
        bool pbActive = pb.Enabled && !paused;
        var userExclusions = pb.Exclusions;

        var procs = Process.GetProcesses();

        // Compteurs GPU lus seulement quand Corral est au premier plan : les interroger chaque seconde fait saccader les jeux.
        IReadOnlyDictionary<int, double> gpu = NoGpu;
        try { if (GpuUsage != null && Array.Exists(procs, p => p.Id == fg && p.ProcessName == OwnName)) gpu = GpuUsage(); }
        catch (Exception ex) { GpuUsage = null; Log.Error(Tr("Usage GPU", "GPU usage"), ex); }

        var live = new Dictionary<ProcKey, Process>(procs.Length);
        var rows = new List<ProcessRow>(procs.Length);
        var samples = new List<ProBalanceLogic.Sample>();
        var cpuByKey = new Dictionary<ProcKey, double>();
        var sessionCpu = new Dictionary<int, double>();
        var fairnessCandidates = new List<(ProcKey Key, double Cpu)>();
        try
        {
            foreach (var p in procs)
            {
                ProcKey key;
                try { key = KeyOf(p); }
                catch { continue; } // processus terminé entre-temps
                if (!live.TryAdd(key, p))
                    continue;

                if (!tracked.TryGetValue(key, out var t))
                {
                    t = new Tracked(key.Name);
                    tracked[key] = t;
                    try { t.Session = p.SessionId; } catch { }
                    // Chemin lu avant la règle : la préférence GPU et la détection des jeux en ont besoin
                    t.Path = Native.GetProcessPath(key.Pid);
                    t.AutoGame = s.GameMode.DetectGames && !HasOwnRule(s, key.Name) && Games.IsGame(t.Path);
                    t.GameTitle = t.AutoGame ? Games.Title(t.Path) : null;
                    if (!paused)
                        ApplyRule(p, key, t, s);
                }

                if (t.AutoGame && key.Pid == fg)
                    autoGameForeground[key] = now();
                double cpu = SampleCpu(p, t, elapsedMs);
                if (t.Rule?.HasAlert == true)
                    cpuByKey[key] = cpu;
                if (pbActive)
                {
                    bool eligible = CanLower(key, t, fg, userExclusions);
                    // On ne lit la priorité (appel système) que pour les candidats.
                    if (eligible && !proBalance.IsRestrained(key) && cpu >= pb.ProcessThreshold)
                        eligible = HasNormalPriority(p);
                    samples.Add(new ProBalanceLogic.Sample(key, cpu, eligible));
                }

                if (t.Session > 0)
                {
                    sessionCpu[t.Session] = sessionCpu.GetValueOrDefault(t.Session) + cpu;
                    if (cpu >= 1 && CanLower(key, t, fg, userExclusions))
                        fairnessCandidates.Add((key, cpu));
                }

                long mem = 0;
                try { mem = p.WorkingSet64; } catch { }
                rows.Add(new ProcessRow(key.Pid, key.Name, cpu, mem, t.Rule?.Pattern, t.ProBalanceOrig != null, t.Path, RuleText.Summary(t.Rule),
                    SampleIo(key.Pid, t, elapsedMs), gpu.GetValueOrDefault(key.Pid)));
            }

            foreach (var gone in tracked.Keys.Where(k => !live.ContainsKey(k)).ToList())
            {
                power.OnExit(gone);
                tracked.Remove(gone);
                if (jobLimited.Remove(gone, out var job))
                    ReleaseJob(gone, job);
            }
            denied.RemoveWhere(d => !live.ContainsKey(d.Key));
            foreach (var gone in autoGameForeground.Keys.Where(k => !live.ContainsKey(k)).ToList())
                autoGameForeground.Remove(gone);
            startTimeDenied.RemoveWhere(d => !live.ContainsKey(new ProcKey(d.Pid, d.Name, 0)));

            if (pbActive)
                RunProBalance(sysCpu, samples, live, pb);
            else
                proBalance.Reset();
            RunSessionFairness(pbActive && pb.SessionFairness, sysCpu, sessionCpu, fairnessCandidates, live, pb);

            UpdateGameMode(s);
            if (!paused)
            {
                EnforceSingleInstance(live);
                RunAlerts(live, cpuByKey);
            }
            UpdateKeepAwake();
            UpdateForegroundBoost(s, live, fg);
            UpdateIdleSaver(s);
            power.Settle();
            RunMemoryCleanup(s, live, rows);
        }
        finally
        {
            foreach (var p in procs)
                p.Dispose();
        }

        var (memUsed, memTotal) = Native.GetMemoryUsage();
        return new EngineSnapshot(sysCpu, paused, rows, gameActive, gameTrigger, memUsed, memTotal, SessionUsages(sessionCpu));
    }

    /// <summary>ProBalance tel qu'appliqué : les seuils « Réactif » remplacent les réglages pendant le Mode Jeu.</summary>
    ProBalanceSettings EffectiveProBalance(Settings s)
    {
        if (!gameActive || !s.GameMode.ReactiveProBalance)
            return s.ProBalance;
        var pb = new ProBalanceSettings { Enabled = s.ProBalance.Enabled, Exclusions = s.ProBalance.Exclusions };
        pb.ApplyPreset(ProBalanceSettings.Presets[^1]);
        return pb;
    }

    /// <summary>
    /// Le Mode Jeu est actif s'il est demandé manuellement, ou (option automatique) si un programme
    /// dont la règle est marquée « jeu » tourne, ou un jeu reconnu sans règle passé au premier plan
    /// récemment. Tout changement d'état déclenche une réapplication complète au passage suivant
    /// (programmes de fond abaissés ou restaurés).
    /// </summary>
    void UpdateGameMode(Settings s)
    {
        string? trigger = null;
        if (!paused && s.GameMode.Automatic)
        {
            var n = now();
            trigger = tracked.FirstOrDefault(kv => kv.Value.Rule?.IsGame == true
                || (kv.Value.AutoGame && autoGameForeground.TryGetValue(kv.Key, out var seen) && n - seen <= AutoGameGrace)).Value is { } t
                ? t.GameTitle ?? t.Name : null;
        }
        bool want = !paused && (gameManual || trigger != null);

        if (want != gameActive)
        {
            gameActive = want;
            gameTrigger = want ? trigger : null;
            pendingGameEvent = (want, gameTrigger);
            reapply = true;
            Log.Info(want ? Tr("Mode Jeu activé", "Game Mode on") + (trigger != null ? $" ({trigger})" : "") : Tr("Mode Jeu désactivé", "Game Mode off"), LogCategory.Rule);
            return;
        }
        if (gameActive && !gamePlanApplied && s.GameMode.PowerPlan is { } plan && plan != Guid.Empty)
        {
            power.OnStart(GameKey, plan);
            gamePlanApplied = true;
        }
    }

    /// <summary>« Une seule instance » : on garde la plus ancienne de chaque exécutable, les autres sont fermées.</summary>
    void EnforceSingleInstance(Dictionary<ProcKey, Process> live)
    {
        var groups = tracked
            .Where(kv => kv.Value.Rule?.Block == BlockMode.SingleInstance && live.ContainsKey(kv.Key))
            .GroupBy(kv => (kv.Value.Rule, Name: kv.Key.Name.ToLowerInvariant()))
            .Where(g => g.Count() > 1);
        foreach (var group in groups)
        {
            foreach (var (key, _) in group.OrderBy(kv => kv.Key.StartTicks).Skip(1))
            {
                if (TryDo(key, Tr("fermeture (une seule instance)", "close (single instance)"), () => live[key].Kill()))
                {
                    Log.Info(Tr($"{key.Name} ({key.Pid}) fermé : une seule instance autorisée", $"{key.Name} ({key.Pid}) closed: only one instance allowed"), LogCategory.Rule);
                    pendingNotifications.Add((Tr("Programme bloqué", "Program blocked"), Tr($"Une seule instance de « {key.Name} » est autorisée : la nouvelle a été fermée.", $"Only one instance of “{key.Name}” is allowed: the new one was closed.")));
                }
            }
        }
    }

    /// <summary>
    /// Surveillance : si un programme dépasse son seuil CPU ou mémoire pendant la durée prévue,
    /// on prévient, on abaisse sa priorité ou on le ferme — une fois, jusqu'à ce qu'il repasse sous le seuil.
    /// </summary>
    void RunAlerts(Dictionary<ProcKey, Process> live, Dictionary<ProcKey, double> cpuByKey)
    {
        var t0 = now();
        foreach (var (key, cpu) in cpuByKey)
        {
            if (!tracked.TryGetValue(key, out var t) || t.Rule is not { HasAlert: true } rule || !live.TryGetValue(key, out var p))
                continue;
            long privateBytes = 0;
            try { privateBytes = p.PrivateMemorySize64; } catch { }
            string? reason = null;
            if (rule.AlertCpuPercent is > 0 and var c && cpu >= c)
                reason = Tr($"{cpu:0} % du processeur", $"{cpu:0} % of the CPU");
            else if (rule.AlertMemoryMB is > 0 and var m && privateBytes >= (long)m * 1024 * 1024)
                reason = Tr($"{privateBytes / (1024 * 1024):N0} Mo de mémoire", $"{privateBytes / (1024 * 1024):N0} MB of memory");

            if (reason == null)
            {
                t.AlertSince = null;
                t.AlertFired = false;
                continue;
            }
            t.AlertSince ??= t0;
            if (t.AlertFired || t0 - t.AlertSince.Value < TimeSpan.FromMinutes(rule.AlertMinutes))
                continue;
            t.AlertFired = true;

            var duration = Tr($"depuis {rule.AlertMinutes} min", $"for {rule.AlertMinutes} min");
            switch (rule.AlertAction)
            {
                case AlertAction.Lower:
                    if (SetPriority(key, p, ProcessPriorityClass.Idle, Tr("surveillance : abaissement", "monitoring: lowering")) is { } before)
                    {
                        // Déjà abaissé par ProBalance ou boosté : la vraie priorité d'origine est la leur, et ils ne doivent plus y toucher
                        t.OrigPriority ??= t.ProBalanceOrig ?? t.BoostOrig ?? before;
                        (t.ProBalanceOrig, t.BoostOrig, t.ByFairness) = (null, null, false);
                        Notify(key, Tr($"« {key.Name} » utilise {reason} {duration} : sa priorité a été baissée.", $"“{key.Name}” has been using {reason} {duration}: its priority was lowered."));
                    }
                    break;
                case AlertAction.Close:
                    if (TryDo(key, Tr("surveillance : fermeture", "monitoring: close"), () => p.Kill()))
                        Notify(key, Tr($"« {key.Name} » utilisait {reason} {duration} : il a été fermé.", $"“{key.Name}” was using {reason} {duration}: it was closed."));
                    break;
                default:
                    Notify(key, Tr($"« {key.Name} » utilise {reason} {duration}.", $"“{key.Name}” has been using {reason} {duration}."));
                    break;
            }
        }

        void Notify(ProcKey key, string message)
        {
            Log.Warn(Tr($"Surveillance : {message} (PID {key.Pid})", $"Monitoring: {message} (PID {key.Pid})"), LogCategory.Rule);
            pendingNotifications.Add(("Surveillance", message));
        }
    }

    // ---------- Optimisations (v1.6) ----------

    /// <summary>Temps d'inactivité de l'utilisateur (remplaçable pour les tests).</summary>
    public Func<TimeSpan> IdleTimeSource { get; set; } = Idle.UserIdleTime;

    /// <summary>Heure locale, pour les plages horaires des règles (remplaçable pour les tests).</summary>
    public Func<DateTime> LocalTime { get; set; } = () => DateTime.Now;

    /// <summary>Le PC fonctionne sur batterie (remplaçable pour les tests).</summary>
    public Func<bool> OnBattery { get; set; } = Native.OnBattery;

    /// <summary>Une vidéo ou une présentation demande l'écran (remplaçable pour les tests).</summary>
    public Func<bool> DisplayRequiredSource { get; set; } = Idle.DisplayRequired;

    /// <summary>Préférences GPU par programme (null = fonction désactivée, par exemple dans les tests).</summary>
    public GpuPreferences? Gpu { get; set; }

    /// <summary>Reconnaissance des jeux sans règle (le service lui donne la ruche de l'utilisateur connecté).</summary>
    public GameDetector Games { get; set; } = new();

    /// <summary>Usage du GPU par PID, appelé à chaque passage sur le thread du moteur (null = colonne GPU à 0).</summary>
    public Func<IReadOnlyDictionary<int, double>>? GpuUsage { get; set; }

    public bool IdleSaverActive
    {
        get { lock (sync) return idleActive; }
    }

    /// <summary>Demande un nettoyage mémoire au prochain passage (bouton « Nettoyer maintenant »).</summary>
    public void CleanMemoryNow()
    {
        lock (sync)
            cleanupRequested = true;
    }

    /// <summary>
    /// Boost du premier plan : la fenêtre active passe en priorité supérieure (si elle est en priorité normale
    /// et qu'aucune règle ne fixe sa priorité) ; la précédente retrouve sa priorité.
    /// </summary>
    void UpdateForegroundBoost(Settings s, Dictionary<ProcKey, Process> live, int fg)
    {
        bool enabled = s.ForegroundBoost.Enabled && !paused;
        if (boosted is { } b && (!enabled || b.Pid != fg || !live.ContainsKey(b)))
        {
            if (tracked.TryGetValue(b, out var bt) && bt.BoostOrig is { } orig && live.TryGetValue(b, out var bp))
                TryDo(b, Tr("fin du boost", "end of boost"), () =>
                {
                    if (bp.PriorityClass == ProcessPriorityClass.AboveNormal) // inchangé depuis le boost
                        bp.PriorityClass = orig;
                });
            if (tracked.TryGetValue(b, out var t0))
                t0.BoostOrig = null;
            boosted = null;
        }
        if (!enabled || boosted != null)
            return;
        var key = live.Keys.FirstOrDefault(k => k.Pid == fg);
        if (key.Name == null || !tracked.TryGetValue(key, out var t) || t.Rule?.Priority != null
            || Exclusions.IsProtected(key.Name, key.Pid, ownPid) || t.ProBalanceOrig != null)
            return;
        var p = live[key];
        if (TryDo(key, Tr("boost du premier plan", "foreground boost"), () =>
            {
                if (p.PriorityClass != ProcessPriorityClass.Normal)
                    return;
                p.PriorityClass = ProcessPriorityClass.AboveNormal;
                t.BoostOrig = ProcessPriorityClass.Normal;
            }) && t.BoostOrig != null)
            boosted = key;
    }

    /// <summary>
    /// Économie au repos : plan économique après N minutes sans clavier ni souris, sauf pendant le Mode Jeu,
    /// une vidéo (écran demandé) ou quand une règle impose déjà un plan.
    /// </summary>
    void UpdateIdleSaver(Settings s)
    {
        var cfg = s.IdleSaver;
        bool want = cfg.Enabled && !paused && !gameActive
                    && IdleTimeSource() >= TimeSpan.FromMinutes(cfg.Minutes)
                    && !DisplayRequiredSource()
                    && !power.HasRequestsOtherThan(IdleKey);
        if (want == idleActive)
            return;
        idleActive = want;
        if (want)
        {
            power.OnStart(IdleKey, cfg.Plan);
            Log.Info(Tr($"Économie au repos : aucune activité depuis {cfg.Minutes} min, plan économique activé", $"Idle saver: no activity for {cfg.Minutes} min, power-saving plan on"), LogCategory.Power);
        }
        else
        {
            power.OnExit(IdleKey);
            Log.Info(Tr("Économie au repos : retour au plan habituel", "Idle saver: back to the usual plan"), LogCategory.Power);
        }
    }

    /// <summary>
    /// Nettoyage mémoire au-delà du seuil (au plus toutes les 5 min) ou sur demande : liste de veille vidée
    /// et programmes inactifs allégés (ni premier plan, ni jeu, ni système, moins de 1 % de CPU).
    /// </summary>
    void RunMemoryCleanup(Settings s, Dictionary<ProcKey, Process> live, List<ProcessRow> rows)
    {
        var cfg = s.MemoryCleanup;
        var (usedBefore, total) = Native.GetMemoryUsage();
        bool auto = cfg.Enabled && !paused && total > 0 && usedBefore * 100.0 / total >= cfg.ThresholdPercent
                    && now() - lastCleanup >= CleanupCooldown;
        if (!auto && !cleanupRequested)
            return;
        bool manual = cleanupRequested;
        cleanupRequested = false;
        lastCleanup = now();

        var done = new List<string>();
        if (cfg.PurgeStandby || manual)
        {
            try
            {
                MemoryCleaner.PurgeStandbyList();
                done.Add(Tr("cache vidé", "cache emptied"));
            }
            catch (Exception ex)
            {
                Log.Warn(Tr($"Nettoyage mémoire : liste de veille non vidée ({ex.Message})", $"Memory cleanup: standby list not emptied ({ex.Message})"), LogCategory.Power);
            }
        }
        if (cfg.TrimIdle || manual)
        {
            int fg = foregroundPid();
            var cpu = rows.ToDictionary(r => r.Pid, r => r.Cpu);
            int trimmed = 0;
            foreach (var (key, p) in live)
            {
                if (key.Pid == fg || Exclusions.IsProtected(key.Name, key.Pid, ownPid)
                    || (tracked.TryGetValue(key, out var t) && IsGame(t))
                    || cpu.GetValueOrDefault(key.Pid) >= 1)
                    continue;
                try
                {
                    MemoryCleaner.TrimWorkingSet(p);
                    trimmed++;
                }
                catch { } // processus protégé ou terminé : ignoré
            }
            done.Add(Tr($"{trimmed} programmes inactifs allégés", $"{trimmed} idle programs trimmed"));
        }

        var (usedAfter, _) = Native.GetMemoryUsage();
        long freed = Math.Max(0, usedBefore - usedAfter);
        var message = Tr($"{freed / (1024 * 1024):N0} Mo libérés ({string.Join(", ", done)}).", $"{freed / (1024 * 1024):N0} MB freed ({string.Join(", ", done)}).");
        Log.Info(Tr($"Nettoyage mémoire{(manual ? "" : " automatique")} : {message}", $"{(manual ? "Memory" : "Automatic memory")} cleanup: {message}"), LogCategory.Power);
        if (manual) // l'automatique reste discret : journal seulement
            pendingNotifications.Add((Tr("Nettoyage mémoire", "Memory cleanup"), message));
    }

    /// <summary>Retire les préférences GPU posées par Corral pour les programmes qu'aucune règle ne vise plus.</summary>
    void CleanUpGpuPreferences(Settings s)
    {
        if (Gpu == null)
            return;
        try
        {
            var wanted = Gpu.Managed.Where(path => s.Rules.Any(r =>
                r.Enabled && r.GpuPreference != null && RuleMatcher.Matches(r.Pattern, Path.GetFileNameWithoutExtension(path))));
            foreach (var removed in Gpu.RemoveExcept(wanted.ToList()))
                Log.Info(Tr($"Préférence GPU retirée : {removed}", $"GPU preference removed: {removed}"), LogCategory.Rule);
        }
        catch (Exception ex)
        {
            Log.Error(Tr("Nettoyage des préférences GPU", "GPU preference cleanup"), ex);
        }
    }

    /// <summary>Demande « pas de mise en veille » tant qu'un programme dont la règle l'exige tourne.</summary>
    void UpdateKeepAwake()
    {
        string? reason = null;
        if (!paused)
        {
            var names = tracked.Values.Where(t => t.Rule?.KeepAwake == true).Select(t => t.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (names.Count > 0)
                reason = Tr($"Corral : {string.Join(", ", names.Take(3))} en cours", $"Corral: {string.Join(", ", names.Take(3))} running");
        }
        if (reason == KeepAwakeReason || (keepAwakeFailed != null && reason == keepAwakeFailed))
            return; // échec déjà noté pour cette raison : pas une nouvelle tentative (et une erreur) chaque seconde
        try
        {
            keepAwake.Set(reason);
            if ((reason == null) != (KeepAwakeReason == null))
                Log.Info(reason == null ? Tr("Mise en veille de nouveau autorisée", "Sleep allowed again") : Tr($"Mise en veille empêchée ({reason})", $"Sleep prevented ({reason})"), LogCategory.Power);
            KeepAwakeReason = reason;
            keepAwakeFailed = null;
        }
        catch (Exception ex)
        {
            keepAwakeFailed = reason;
            Log.Error(Tr("Empêcher la mise en veille", "Prevent sleep"), ex);
        }
    }

    /// <summary>Motif qui viserait tous les programmes : jamais de blocage avec (sécurité).</summary>
    public static bool IsCatchAll(string pattern) =>
        RuleMatcher.Normalize(pattern).Trim('*', '?').Length == 0;

    static bool IsBackgroundApp(Settings s, string name) =>
        s.GameMode.BackgroundApps.Any(x => RuleMatcher.Matches(x, name));

    static bool IsGame(Tracked t) => t.Rule?.IsGame == true || t.AutoGame;

    /// <summary>Une règle vise ce programme (même inactive) : c'est elle qui dit s'il est un jeu, pas la détection.</summary>
    static bool HasOwnRule(Settings s, string name) =>
        s.Rules.Any(r => !IsCatchAll(r.Pattern) && RuleMatcher.Matches(r.Pattern, name));

    /// <summary>
    /// Évalue les conditions des règles. Si l'une change d'état, tout est restauré puis réappliqué
    /// (les règles qui ne s'appliquent plus sont ainsi annulées).
    /// </summary>
    void UpdateConditions(Settings s)
    {
        bool conditional = s.Rules.Any(r => r.When != null);
        bool battery = false;
        if (conditional && s.Rules.Any(r => r.When?.Power is PowerSource.AC or PowerSource.Battery))
        {
            try { battery = OnBattery(); }
            catch (Exception ex) { OnBattery = () => false; Log.Error(Tr("État de la batterie", "Battery status"), ex); }
        }
        var local = LocalTime();
        var active = conditional ? s.Rules.Where(r => r.When?.IsMet(local, battery) ?? true).ToList() : s.Rules;
        var state = conditional ? string.Concat(s.Rules.Select(r => r.When == null ? '-' : r.When.IsMet(local, battery) ? '1' : '0')) : "";
        if (conditionState != null && state != conditionState && !reapply)
        {
            reapply = true;
            Log.Info(Tr("Conditions des règles modifiées : règles réappliquées", "Rule conditions changed: rules reapplied"), LogCategory.Rule);
        }
        conditionState = state;
        activeRules = active;
    }

    void ApplyRule(Process p, ProcKey key, Tracked t, Settings s)
    {
        if (Exclusions.IsProtected(key.Name, key.Pid, ownPid))
            return;
        var rule = RuleMatcher.Find(activeRules, key.Name);
        // Mode Jeu : les programmes de fond sans règle propre passent en priorité basse + mode efficacité
        if (rule == null && gameActive && s.GameMode.LowerBackground && IsBackgroundApp(s, key.Name))
            rule = new Rule { Pattern = GameModeRuleName, Priority = ProcessPriorityClass.BelowNormal, EfficiencyMode = true };
        t.Rule = rule;
        if (rule == null)
            return;

        if (rule.Block == BlockMode.Always && !IsCatchAll(rule.Pattern))
        {
            if (TryDo(key, "blocage", () => p.Kill()))
            {
                Log.Info(Tr($"{key.Name} ({key.Pid}) bloqué par la règle « {rule.Pattern} »", $"{key.Name} ({key.Pid}) blocked by rule “{rule.Pattern}”"), LogCategory.Rule);
                pendingNotifications.Add((Tr("Programme bloqué", "Program blocked"), Tr($"« {key.Name} » a été fermé : la règle « {rule.Pattern} » l'interdit.", $"“{key.Name}” was closed: rule “{rule.Pattern}” forbids it.")));
            }
            return;
        }

        var done = new List<string>();
        if (rule.Priority is { } priority)
        {
            if (priority == ProcessPriorityClass.RealTime)
                priority = ProcessPriorityClass.High; // temps réel peut bloquer le système
            if (SetPriority(key, p, priority, Tr("priorité", "priority")) is { } before)
            {
                t.OrigPriority ??= before;
                done.Add(Tr($"priorité {priority}", $"priority {priority}"));
            }
        }

        if (rule.AffinityMask is { } mask)
        {
            if (!RuleMatcher.IsValidAffinity(mask, cores))
                Log.Warn(Tr($"Règle « {rule.Pattern} » : masque d'affinité 0x{mask:X} invalide pour {cores} CPU", $"Rule “{rule.Pattern}”: affinity mask 0x{mask:X} invalid for {cores} CPUs"), LogCategory.Rule);
            else if (rule.UseCpuSets)
            {
                var ids = ProcessTweaks.CpuSetIdsFor(mask);
                if (ids.Length == 0)
                    Log.Warn(Tr($"Règle « {rule.Pattern} » : aucun CPU Set pour le masque 0x{mask:X}", $"Rule “{rule.Pattern}”: no CPU Set for mask 0x{mask:X}"), LogCategory.Rule);
                else if (TryDo(key, "CPU Sets", () =>
                         {
                             var current = ProcessTweaks.GetCpuSets(p.Handle);
                             ProcessTweaks.SetCpuSets(p.Handle, ids);
                             t.OrigCpuSets ??= current;
                         }))
                    done.Add($"CPU Sets 0x{mask:X}");
            }
            else if (TryDo(key, Tr("affinité", "affinity"), () =>
                     {
                         var current = p.ProcessorAffinity;
                         p.ProcessorAffinity = (IntPtr)mask;
                         t.OrigAffinity ??= current;
                     }))
                done.Add(Tr($"affinité 0x{mask:X}", $"affinity 0x{mask:X}"));
        }

        if ((rule.CpuLimitPercent is > 0 || rule.MemoryLimitMB is > 0) && !jobLimited.ContainsKey(key))
        {
            var job = IntPtr.Zero;
            if (TryDo(key, "limites", () => job = JobLimiter.Apply(p, rule.CpuLimitPercent, rule.MemoryLimitMB)))
            {
                jobLimited[key] = job;
                done.Add(Tr("limites", "limits") + $" CPU {rule.CpuLimitPercent?.ToString() ?? "-"}% / RAM {rule.MemoryLimitMB?.ToString() ?? "-"} {Tr("Mo", "MB")}");
            }
        }

        if (rule.GpuPreference is { } gpuPref && t.Path != null && Gpu != null
            && TryDo(key, Tr("préférence GPU", "GPU preference"), () => Gpu.Set(t.Path, gpuPref)))
            done.Add(Tr($"carte graphique « {GpuPreferences.Label(gpuPref)} » (au prochain lancement)", $"graphics card “{GpuPreferences.Label(gpuPref)}” (at next start)"));

        if (rule.PowerPlan is { } plan)
        {
            power.OnStart(key, plan);
            done.Add(Tr("plan d'alimentation", "power plan"));
        }

        if (rule.EfficiencyMode is { } eco && TryDo(key, Tr("mode efficacité", "efficiency mode"), () =>
            {
                ProcessTweaks.SetEfficiencyMode(p.Handle, eco);
                t.EfficiencySet = true;
            }))
            done.Add(eco ? Tr("mode efficacité", "efficiency mode") : Tr("mode efficacité interdit", "efficiency mode forbidden"));

        if (rule.IoPriority is { } io && TryDo(key, Tr("priorité disque", "disk priority"), () =>
            {
                var current = ProcessTweaks.GetIoPriority(p.Handle);
                ProcessTweaks.SetIoPriority(p.Handle, io);
                t.OrigIo ??= current;
            }))
            done.Add(Tr($"disque {io}", $"disk {io}"));

        if (rule.MemoryPriority is { } memPrio && TryDo(key, Tr("priorité mémoire", "memory priority"), () =>
            {
                var current = ProcessTweaks.GetMemoryPriority(p.Handle);
                ProcessTweaks.SetMemoryPriority(p.Handle, memPrio);
                t.OrigMemory ??= current;
            }))
            done.Add(Tr($"mémoire {memPrio}", $"memory {memPrio}"));

        if (done.Count > 0)
            LogRule(key, rule, string.Join(", ", done));
    }

    /// <summary>Fenêtre pendant laquelle une même application de règle n'est notée qu'une fois.</summary>
    public static readonly TimeSpan RuleLogWindow = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Note l'application d'une règle. Un programme qui lance beaucoup de processus (navigateur…) n'est noté qu'une fois
    /// par <see cref="RuleLogWindow"/> ; la ligne suivante indique combien de fois la règle s'est appliquée entre-temps.
    /// </summary>
    void LogRule(ProcKey key, Rule rule, string effects)
    {
        var id = $"{key.Name}|{rule.Pattern}|{effects}";
        var t = now();
        if (ruleLog.TryGetValue(id, out var entry) && t - entry.Since < RuleLogWindow)
        {
            ruleLog[id] = (entry.Since, entry.Hidden + 1);
            return;
        }
        if (ruleLog.Count > 500)
            ruleLog.Clear();
        ruleLog[id] = (t, 0);
        var more = entry.Hidden switch
        {
            0 => "",
            1 => Tr(" (et 1 autre processus depuis)", " (and 1 other process since)"),
            _ => Tr($" (et {entry.Hidden} autres processus depuis)", $" (and {entry.Hidden} other processes since)"),
        };
        Log.Info(Tr($"{key.Name} ({key.Pid}) : règle « {rule.Pattern} » → {effects}{more}", $"{key.Name} ({key.Pid}): rule “{rule.Pattern}” → {effects}{more}"), LogCategory.Rule);
    }

    void RunProBalance(double sysCpu, List<ProBalanceLogic.Sample> samples, Dictionary<ProcKey, Process> live, ProBalanceSettings cfg)
    {
        var toRestrain = new List<ProcKey>();
        var toRestore = new List<ProcKey>();
        proBalance.Evaluate(DateTime.UtcNow, sysCpu, samples, cfg, toRestrain, toRestore);

        foreach (var key in toRestrain)
        {
            if (!live.TryGetValue(key, out var p) || !tracked.TryGetValue(key, out var t) || t.ProBalanceOrig != null)
                continue;
            if (SetPriority(key, p, ProcessPriorityClass.BelowNormal, "ProBalance") is { } before)
            {
                t.ProBalanceOrig = before;
                Log.Info(Tr($"ProBalance : {key.Name} ({key.Pid}) abaissé (CPU système {sysCpu:0}%)", $"ProBalance: {key.Name} ({key.Pid}) lowered (system CPU {sysCpu:0}%)"), LogCategory.ProBalance);
                pendingActed.Add(key.Name);
            }
        }

        foreach (var key in toRestore)
        {
            if (!tracked.TryGetValue(key, out var t) || t.ProBalanceOrig is not { } orig)
                continue;
            t.ProBalanceOrig = null;
            if (live.TryGetValue(key, out var p) && TryDo(key, Tr("ProBalance restauration", "ProBalance restore"), () => p.PriorityClass = orig))
                Log.Info(Tr($"ProBalance : {key.Name} ({key.Pid}) restauré en {orig}", $"ProBalance: {key.Name} ({key.Pid}) restored to {orig}"), LogCategory.ProBalance);
        }
    }

    /// <summary>Sessions utilisateur et leur charge (seulement s'il y en a plusieurs : serveur RDS, changement rapide d'utilisateur).</summary>
    IReadOnlyList<SessionUsage>? SessionUsages(Dictionary<int, double> sessionCpu)
    {
        if (sessionCpu.Count < 2)
            return null;
        return sessionCpu.OrderByDescending(kv => kv.Value).Select(kv =>
        {
            if (!sessionNames.TryGetValue(kv.Key, out var name))
            {
                try { name = Sessions.UserName(kv.Key); }
                catch { name = $"Session {kv.Key}"; }
                sessionNames[kv.Key] = name;
            }
            return new SessionUsage(kv.Key, name, kv.Value, fairness.IsLimited(kv.Key));
        }).ToList();
    }

    /// <summary>Abaisse les programmes actifs des sessions trop gourmandes ; restaure ceux des sessions revenues dans leur part.</summary>
    void RunSessionFairness(bool enabled, double sysCpu, Dictionary<int, double> sessionCpu, List<(ProcKey Key, double Cpu)> candidates,
        Dictionary<ProcKey, Process> live, ProBalanceSettings cfg)
    {
        if (enabled)
            fairness.Evaluate(DateTime.UtcNow, sysCpu, sessionCpu, cfg);
        else
            fairness.Reset();
        if (sessionNames.Count > 64)
            sessionNames.Clear(); // sessions fermées : les numéros sont réutilisés

        foreach (var (key, t) in tracked)
        {
            if (!t.ByFairness || fairness.IsLimited(t.Session))
                continue;
            var orig = t.ProBalanceOrig;
            (t.ProBalanceOrig, t.ByFairness) = (null, false);
            if (orig is { } o && live.TryGetValue(key, out var p) && TryDo(key, Tr("Équité entre sessions", "Session fairness"), () => p.PriorityClass = o))
                Log.Info(Tr($"Équité entre sessions : {key.Name} ({key.Pid}) restauré en {o}", $"Session fairness: {key.Name} ({key.Pid}) restored to {o}"), LogCategory.ProBalance);
        }
        if (!enabled)
            return;
        foreach (var (key, cpu) in candidates)
        {
            if (!tracked.TryGetValue(key, out var t) || !fairness.IsLimited(t.Session) || t.ProBalanceOrig != null
                || !live.TryGetValue(key, out var p) || !HasNormalPriority(p))
                continue;
            if (SetPriority(key, p, ProcessPriorityClass.BelowNormal, Tr("Équité entre sessions", "Session fairness")) is { } before)
            {
                (t.ProBalanceOrig, t.ByFairness) = (before, true);
                Log.Info(Tr($"Équité entre sessions : {key.Name} ({key.Pid}, session {t.Session}) abaissé ({cpu:0} % du processeur)",
                    $"Session fairness: {key.Name} ({key.Pid}, session {t.Session}) lowered ({cpu:0}% of the CPU)"), LogCategory.ProBalance);
                pendingActed.Add(key.Name);
            }
        }
    }

    /// <param name="keepPowerPlan">Réapplication : le plan reste en place jusqu'à <see cref="PowerPlanManager.Settle"/>.</param>
    void RestoreAll(bool keepPowerPlan = false)
    {
        foreach (var (key, t) in tracked)
        {
            var priority = t.OrigPriority ?? t.ProBalanceOrig ?? t.BoostOrig;
            t.BoostOrig = null;
            var affinity = t.OrigAffinity;
            var cpuSets = t.OrigCpuSets;
            var io = t.OrigIo;
            var memory = t.OrigMemory;
            bool efficiency = t.EfficiencySet;
            (t.OrigPriority, t.OrigAffinity, t.OrigCpuSets, t.ProBalanceOrig, t.OrigIo, t.OrigMemory, t.EfficiencySet, t.ByFairness) = (null, null, null, null, null, null, false, false);
            if (priority == null && affinity == null && cpuSets == null && io == null && memory == null && !efficiency)
                continue;
            using var p = OpenSame(key);
            if (p == null)
                continue;
            if (priority is { } pr)
                TryDo(key, Tr("restauration priorité", "priority restore"), () => p.PriorityClass = pr);
            if (affinity is { } af)
                TryDo(key, Tr("restauration affinité", "affinity restore"), () => p.ProcessorAffinity = af);
            if (cpuSets != null)
                TryDo(key, Tr("restauration CPU Sets", "CPU Sets restore"), () => ProcessTweaks.SetCpuSets(p.Handle, cpuSets));
            if (io is { } i)
                TryDo(key, Tr("restauration priorité disque", "disk priority restore"), () => ProcessTweaks.SetIoPriority(p.Handle, i));
            if (memory is { } m)
                TryDo(key, Tr("restauration priorité mémoire", "memory priority restore"), () => ProcessTweaks.SetMemoryPriority(p.Handle, m));
            if (efficiency)
                TryDo(key, Tr("restauration mode efficacité", "efficiency mode restore"), () => ProcessTweaks.SetEfficiencyMode(p.Handle, null));
        }
        // Les limites CPU / mémoire aussi : sans cela un programme restait bridé après la suppression de sa règle,
        // la pause ou l'arrêt du service, jusqu'à sa fermeture
        foreach (var (key, job) in jobLimited)
            ReleaseJob(key, job);
        jobLimited.Clear();
        if (keepPowerPlan)
            power.Release();
        else
            power.RestoreAll();
        gamePlanApplied = false;
        boosted = null;
        idleActive = false;
        proBalance.Reset();
        fairness.Reset();
    }

    /// <summary>Lève les limites avant de fermer le job : un programme resté dedans serait bridé jusqu'à sa fermeture.</summary>
    static void ReleaseJob(ProcKey key, IntPtr job)
    {
        try { JobLimiter.Lift(job); }
        catch (Exception ex)
        {
            Log.Warn(Tr($"{key.Name} ({key.Pid}) : échec levée des limites : {Log.Reason(ex)}", $"{key.Name} ({key.Pid}): lifting limits failed: {Log.Reason(ex)}"));
        }
        finally { JobLimiter.Close(job); }
    }

    double SampleCpu(Process p, Tracked t, double elapsedMs)
    {
        if (t.CpuDenied)
            return 0;
        TimeSpan current;
        try { current = p.TotalProcessorTime; }
        catch
        {
            t.CpuDenied = true;
            return 0;
        }
        double pct = 0;
        if (t.LastCpu is { } last && elapsedMs > 0)
            pct = Math.Clamp((current - last).TotalMilliseconds / (elapsedMs * cores) * 100, 0, 100);
        t.LastCpu = current;
        return pct;
    }

    static long SampleIo(int pid, Tracked t, double elapsedMs)
    {
        if (t.IoDenied)
            return 0;
        var current = ProcessIo.Read(pid);
        if (current == null)
        {
            t.IoDenied = true;
            return 0;
        }
        long rate = 0;
        if (t.LastIo is { } last && elapsedMs > 0 && current >= last)
            rate = (long)((current.Value - last) * 1000 / elapsedMs);
        t.LastIo = current;
        return rate;
    }

    static bool HasNormalPriority(Process p)
    {
        try { return p.PriorityClass is ProcessPriorityClass.Normal or ProcessPriorityClass.AboveNormal; }
        catch { return false; }
    }

    static long StartTicks(Process p)
    {
        try { return p.StartTime.Ticks; }
        catch { return 0; } // processus protégé : heure inaccessible
    }

    /// <summary>
    /// Clé d'un processus. L'heure de démarrage d'un processus protégé (système, anti-triche) est inaccessible :
    /// le refus est retenu pour ne pas relancer une exception à chaque passage. La clé reste la même (heure 0).
    /// </summary>
    ProcKey KeyOf(Process p)
    {
        var name = p.ProcessName;
        if (startTimeDenied.Contains((p.Id, name)))
            return new ProcKey(p.Id, name, 0);
        try { return new ProcKey(p.Id, name, p.StartTime.Ticks); }
        catch (System.ComponentModel.Win32Exception)
        {
            startTimeDenied.Add((p.Id, name));
            return new ProcKey(p.Id, name, 0);
        }
        catch { return new ProcKey(p.Id, name, 0); } // terminé entre-temps
    }

    /// <summary>Rouvre le processus seulement s'il s'agit toujours du même (PID non réutilisé).</summary>
    static Process? OpenSame(ProcKey key)
    {
        Process? p = null;
        try
        {
            p = Process.GetProcessById(key.Pid);
            if (string.Equals(p.ProcessName, key.Name, StringComparison.OrdinalIgnoreCase) && StartTicks(p) == key.StartTicks)
                return p;
        }
        catch { }
        p?.Dispose();
        return null;
    }

    /// <summary>
    /// ProBalance et l'équité entre sessions peuvent-ils abaisser ce processus ? Jamais le premier plan, un processus
    /// dont une règle fixe la priorité, un processus protégé ou exclu par l'utilisateur (jokers acceptés), ni un jeu
    /// (même en arrière-plan : il saccaderait au retour).
    /// </summary>
    bool CanLower(ProcKey key, Tracked t, int fg, IEnumerable<string> exclusions) =>
        key.Pid != fg && t.Rule?.Priority == null && !IsGame(t) && !Exclusions.IsProtected(key.Name, key.Pid, ownPid)
        && !exclusions.Any(x => RuleMatcher.Matches(x, key.Name));

    /// <summary>Change la priorité d'un processus ; renvoie celle d'avant (à restaurer), ou null en cas d'échec.</summary>
    ProcessPriorityClass? SetPriority(ProcKey key, Process p, ProcessPriorityClass priority, string what)
    {
        ProcessPriorityClass? before = null;
        TryDo(key, what, () =>
        {
            var current = p.PriorityClass;
            p.PriorityClass = priority;
            before = current;
        });
        return before;
    }

    internal bool TryDo(ProcKey key, string what, Action action)
    {
        if (denied.Contains((key, what)))
            return false;
        try
        {
            action();
            return true;
        }
        catch (InvalidOperationException)
        {
            return false; // le programme s'est fermé entre-temps : rien d'anormal
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5)
        {
            denied.Add((key, what));
            Log.Warn(Tr($"{key.Name} ({key.Pid}) : échec {what} : {Log.Reason(ex)} Processus protégé, plus de nouvel essai jusqu'à sa fermeture.", $"{key.Name} ({key.Pid}): {what} failed: {Log.Reason(ex)} Protected process, not retried until it exits."));
            return false;
        }
        catch (Exception ex)
        {
            Log.Warn(Tr($"{key.Name} ({key.Pid}) : échec {what} : {Log.Reason(ex)}", $"{key.Name} ({key.Pid}): {what} failed: {Log.Reason(ex)}"));
            return false;
        }
    }
}
