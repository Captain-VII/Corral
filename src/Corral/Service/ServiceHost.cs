using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using Microsoft.Win32;
using Corral.Core;
using Corral.Models;

namespace Corral.Service;

/// <summary>Service Windows « Corral » (installé par le MSI) : héberge le moteur, sans fenêtre ni session.</summary>
public sealed class CorralService : ServiceBase
{
    public const string Name = "Corral";

    ServiceHost? host;

    public CorralService()
    {
        ServiceName = Name;
        CanStop = true;
        CanShutdown = true;
        CanHandlePowerEvent = true;
    }

    protected override void OnStart(string[] args) => host = ServiceHost.StartService();

    // Veille : les ventilateurs sont rendus à la carte ; à la reprise, le choix revient au tick suivant
    protected override bool OnPowerEvent(PowerBroadcastStatus status)
    {
        if (status == PowerBroadcastStatus.Suspend)
            host?.SuspendFans();
        else if (status is PowerBroadcastStatus.ResumeSuspend or PowerBroadcastStatus.ResumeAutomatic)
            host?.ResumeFans();
        return true;
    }

    // Arrêt du service ou de Windows : tout ce que Corral a modifié est restauré
    protected override void OnStop() => host?.Dispose();

    protected override void OnShutdown() => host?.Dispose();
}

/// <summary>Moteur + pipe : reçoit les commandes des interfaces et leur diffuse instantanés, notifications et journal.</summary>
public sealed class ServiceHost : IDisposable
{
    public static string DataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Corral");

    readonly string dir;
    readonly PolicySet policies;
    readonly PipeServer server;
    readonly RuleStore store;
    readonly Engine engine;
    readonly GpuSampler gpu = new();
    readonly object sync = new();
    Settings settings;
    FleetConfig? fleet;
    System.Threading.Timer? fleetTimer;
    bool fresh;
    /// <summary>Lecture de la configuration de parc qui n'a pas abouti à temps au démarrage.</summary>
    Task<FleetConfig?>? lateFleet;
    int updating;
    bool disposed;

    // Ventilateurs : null hors du service installé (tests, ou dossier du service non protégé)
    readonly FanRegulator? fans;
    readonly string fanUnavailable;
    readonly ManualResetEventSlim fanStop = new(false);
    Thread? fanLoop;
    FanWatchdog? fanWatchdog;
    (FanChoice, FanRegulatorState, string)? lastFanState;
    int fanPaused; // 1 de la mise en veille jusqu'au premier tick après la reprise : le surveillant ne compte pas la veille

    string RelaunchFile => Path.Combine(dir, "relaunch.json");
    /// <summary>Présent dès qu'une interface a envoyé sa configuration : avant, celle de l'exe portable peut être reprise.</summary>
    string ConfiguredFlag => Path.Combine(dir, "configured");

    /// <param name="powerApi">Plans d'alimentation (les tests en passent un factice).</param>
    /// <param name="isAdmin">Détermine si un client est administrateur (les tests simulent un compte standard).</param>
    /// <param name="fanFactory">Régulateur des ventilateurs (reçoit la fonction de notification) ; null = pilotage indisponible.</param>
    /// <param name="fanUnavailable">Motif donné aux interfaces quand il n'y a pas de régulateur.</param>
    internal ServiceHost(string dataDirectory, string pipeName, PolicySet policies, bool firstInstance = true, IPowerPlanApi? powerApi = null,
        Func<WindowsIdentity, bool>? isAdmin = null, Func<Action<string, string>, FanRegulator>? fanFactory = null, string? fanUnavailable = null)
    {
        dir = dataDirectory;
        this.policies = policies;
        Directory.CreateDirectory(dir);
        this.fanUnavailable = fanUnavailable ?? Tr("indisponible sans le service installé", "unavailable without the installed service");
        // Avant tout le reste (plan d'alimentation, configuration de parc qui peut attendre 5 s) : après un arrêt brutal,
        // les ventilateurs sont rendus à la carte (C9) et le choix reste éteint (D6)
        if (fanFactory != null)
        {
            fans = fanFactory((title, message) => server?.Broadcast(new PipeMessage { Type = MessageType.Notify, Text = title, Text2 = message }));
            fans.Recover();
        }
        powerApi ??= new PowerCfg();
        var powerStateFile = Path.Combine(dir, "powerplan.restore");
        PowerPlanManager.RecoverFromCrash(powerApi, powerStateFile);
        store = new RuleStore(Path.Combine(dir, "config.json"));
        fresh = !File.Exists(ConfiguredFlag);
        // Partage réseau pas encore joignable au démarrage du PC : le gestionnaire de services n'attend que 30 s. Au-delà
        // de FleetStartTimeout, la dernière version reçue s'applique et la lecture se termine en arrière-plan.
        var load = Task.Run(() => policies.LoadFleet(dir));
        if (load.Wait(FleetStartTimeout))
            fleet = load.Result;
        else
        {
            fleet = policies.CachedFleet(dir);
            lateFleet = load;
            Log.Warn(Tr("Configuration de parc lente à répondre : dernière version reçue appliquée en attendant", "Fleet configuration slow to respond: last received version applied meanwhile"));
        }
        settings = Program.PrepareSettings(store, policies, fleet);

        PushToEngine = s => engine!.UpdateSettings(s);
        server = new PipeServer(pipeName, firstInstance, isAdmin);
        engine = new Engine(RuleStore.Clone(settings), powerApi, powerStateFile, () => server.ActiveClient()?.Session?.ForegroundPid ?? 0)
        {
            Gpu = new GpuPreferences(Path.Combine(dir, "gpu-managed.json")) { Hive = OpenUserHive },
            Games = new GameDetector { Hive = OpenUserHive },
            GpuUsage = gpu.Sample,
            // Sans interface connectée, personne n'est devant l'écran à mesurer : on ne passe jamais en économie
            IdleTimeSource = () => TimeSpan.FromSeconds(server.ActiveClient()?.Session?.IdleSeconds ?? 0),
            DisplayRequiredSource = () => server.ActiveClient()?.Session?.DisplayRequired ?? false,
        };
        engine.SnapshotReady += snap =>
        {
            if (server.Clients.Count > 0)
                server.Broadcast(new PipeMessage { Type = MessageType.Snapshot, Snapshot = snap, Flag = engine.GameModeManual, Text = engine.KeepAwakeReason });
        };
        engine.ProBalanceActed += (names, cpu) => server.Broadcast(new PipeMessage { Type = MessageType.Acted, Names = names.ToArray(), Value = cpu });
        engine.GameModeChanged += (active, trigger) => server.Broadcast(new PipeMessage { Type = MessageType.GameChanged, Flag = active, Text = trigger });
        engine.Notification += (title, message) => server.Broadcast(new PipeMessage { Type = MessageType.Notify, Text = title, Text2 = message });
        engine.CoolingOriginalChanged += original =>
        {
            lock (sync) // le service garde le plan d'origine dans sa configuration, comme les autres réglages
            {
                settings.CoolingOriginal = original;
                try { store.Save(settings); }
                catch (Exception ex) { Log.Error("Enregistrement de la configuration", ex); }
            }
        };
        Log.Written += OnLog;
        server.Connected += OnConnected;
        server.Received += OnReceived;
    }

    /// <summary>Démarrage en tant que service : dossier protégé, journal, Observateur d'événements.</summary>
    public static ServiceHost StartService()
    {
        var dir = DataDirectory;
        Directory.CreateDirectory(dir);
        bool secured = Secure(dir); // avant le journal : ses fichiers héritent des droits du dossier
        Log.Init(dir);
        Log.EnableEventLog();
        Log.Info(Tr($"Service Corral {Updater.CurrentVersion.ToString(3)} démarré", $"Corral service {Updater.CurrentVersion.ToString(3)} started"));
        // Dossier non protégé : quelqu'un d'autre que SYSTEM et les administrateurs pourrait réécrire fan.json
        var host = secured
            ? new ServiceHost(dir, Protocol.PipeName, Policies.Current, fanFactory: notify => FanComposition.Build(dir, notify))
            : new ServiceHost(dir, Protocol.PipeName, Policies.Current, fanUnavailable: Tr("droits du dossier du service non vérifiés", "service folder permissions not verified"));
        Lang.Set(host.settings.Language);
        host.Start();
        host.RelaunchInterfaces();
        return host;
    }

    /// <summary>Intervalle de relecture de la configuration de parc.</summary>
    public static TimeSpan FleetInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Attente maximale de la configuration de parc au démarrage du service.</summary>
    public static TimeSpan FleetStartTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public void Start()
    {
        server.Start();
        engine.Start();
        if (fans != null)
        {
            fans.Tick(); // premier battement : le démarrage (configuration de parc, jusqu'à 5 s) ne compte pas comme un blocage
            fanLoop = new Thread(FanLoop) { IsBackground = true, Name = "Corral.Fans" };
            fanLoop.Start();
            // Boucle muette 5 s : on rend la main sans l'attendre (ReleaseAsync), jamais pendant la veille
            fanWatchdog = new FanWatchdog(() => fans.LastBeat, FanWatchdog.Timestamp,
                () => { if (Volatile.Read(ref fanPaused) == 0) _ = fans.ReleaseAsync(Tr("boucle des ventilateurs bloquée", "fan loop stuck")); },
                TimeSpan.FromSeconds(5));
        }
        if (policies.HasFleet)
            fleetTimer = new System.Threading.Timer(_ => RefreshFleet(), null, FleetInterval, FleetInterval);
        lateFleet?.ContinueWith(_ => RefreshFleet(), TaskScheduler.Default); // relit la source une fois la première lecture finie
    }

    /// <summary>Relit la configuration de parc ; si elle a changé, l'applique et prévient les interfaces.</summary>
    public void RefreshFleet()
    {
        var next = policies.LoadFleet(dir);
        lock (sync)
        {
            if (disposed || JsonSerializer.Serialize(next, RuleStore.Options) == JsonSerializer.Serialize(fleet, RuleStore.Options))
                return;
            fleet = next;
            Fleet.Apply(settings, fleet);
            try { store.Save(settings); }
            catch (Exception ex) { Log.Error("Enregistrement de la configuration", ex); }
            server.Broadcast(new PipeMessage { Type = MessageType.Settings, Settings = settings });
            PushToEngine(RuleStore.Clone(settings)); // sous le verrou : l'ordre d'application suit l'ordre d'enregistrement
        }
        Log.Info(Tr($"Configuration de parc n° {next?.Serial} appliquée", $"Fleet configuration #{next?.Serial} applied"));
    }

    /// <summary>Un tick par seconde ; l'état est rediffusé aux interfaces quand il change.</summary>
    void FanLoop()
    {
        while (!fanStop.Wait(1000))
        {
            fans!.Tick();
            Interlocked.CompareExchange(ref fanPaused, 0, 2); // premier tick après la reprise : le surveillant reprend
            BroadcastFanState();
        }
    }

    /// <summary>Mise en veille : rend la main tout de suite (le choix est gardé).</summary>
    public void SuspendFans()
    {
        Volatile.Write(ref fanPaused, 1);
        fans?.Suspend();
    }

    public void ResumeFans()
    {
        fans?.Resume();
        Interlocked.CompareExchange(ref fanPaused, 2, 1);
    }

    PipeMessage FanStateMessage()
    {
        if (fans == null)
            return new PipeMessage { Type = MessageType.FanState, Text = fanUnavailable };
        var status = fans.Status;
        return new PipeMessage { Type = MessageType.FanState, Fan = fans.Choice, Flag = status.State == FanRegulatorState.Active, Text = status.Reason };
    }

    void BroadcastFanState()
    {
        var m = FanStateMessage();
        var key = (m.Fan, fans!.Status.State, m.Text ?? "");
        if (lastFanState == key)
            return;
        lastFanState = key;
        server.Broadcast(m);
    }

    /// <summary>Choix de ventilation : administrateurs seulement (même avec AllowStandardUsers), jamais sous verrou ni stratégie.</summary>
    string? ApplyFan(PipeClient client, PipeMessage m)
    {
        if (Refuse(client, m.Type, adminOnly: true))
            return AdminOnly;
        if (policies.LockSettings)
            return Locked;
        if (policies.DisableFanControl)
            return Tr("Pilotage des ventilateurs interdit par votre organisation.", "Fan control disabled by your organization.");
        if (!Enum.IsDefined(m.Fan))
        {
            Log.Warn(Tr("Choix de ventilation inconnu : commande refusée", "Unknown fan choice: command refused"));
            return Tr("Choix de ventilation inconnu.", "Unknown fan choice.");
        }
        if (fans == null)
            return Tr("Pilotage des ventilateurs ", "Fan control ") + fanUnavailable + ".";
        fans.Apply(m.Fan); // Value, Flag, Text de la demande sont ignorés : le service ne lit que l'énumération (C5)
        return null;
    }

    /// <summary>Seuls SYSTEM et les administrateurs écrivent dans le dossier ; les utilisateurs le lisent (journal). Faux si ce n'est pas fait.</summary>
    static bool Secure(string dir)
    {
        try
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            void Allow(WellKnownSidType who, FileSystemRights rights) =>
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(who, null), rights, inherit, PropagationFlags.None, AccessControlType.Allow));
            Allow(WellKnownSidType.LocalSystemSid, FileSystemRights.FullControl);
            Allow(WellKnownSidType.BuiltinAdministratorsSid, FileSystemRights.FullControl);
            Allow(WellKnownSidType.BuiltinUsersSid, FileSystemRights.ReadAndExecute);
            new DirectoryInfo(dir).SetAccessControl(security);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Protection du dossier du service", ex);
            return false;
        }
    }

    RegistryKey? OpenUserHive()
    {
        var sid = server.ActiveClient()?.Sid;
        try { return sid == null ? null : Registry.Users.OpenSubKey(sid, writable: true); }
        catch { return null; }
    }

    void OnLog(LogEntry entry) => server.Broadcast(new PipeMessage { Type = MessageType.Log, Log = new[] { entry } });

    /// <summary>Le service installe une mise à jour (il va s'arrêter).</summary>
    public bool Updating
    {
        get => Volatile.Read(ref updating) == 1;
        internal set => Volatile.Write(ref updating, value ? 1 : 0);
    }

    static string Locked => Tr("Réglage verrouillé par votre organisation.", "Setting locked by your organization.");

    static string AdminOnly => Tr("Réservé aux administrateurs de ce PC.", "Restricted to administrators of this PC.");

    /// <summary>
    /// Compte standard sans la stratégie AllowStandardUsers : il consulte, mais ne modifie rien. Le service agit avec les
    /// droits de SYSTEM sur les processus de toutes les sessions, un utilisateur standard ne doit pas pouvoir s'en servir
    /// pour bloquer, brider ou fermer les programmes des autres.
    /// </summary>
    bool Restricted(PipeClient client) => !client.IsAdmin && !policies.AllowStandardUsers;

    /// <summary>Refuse une commande d'un compte standard (journalisé une fois par commande refusée).</summary>
    bool Refuse(PipeClient client, string command, bool adminOnly = false)
    {
        if (!(adminOnly ? !client.IsAdmin : Restricted(client)))
            return false;
        Log.Warn(Tr($"Commande « {command} » refusée : compte standard (session {client.SessionId})",
            $"Command “{command}” refused: standard account (session {client.SessionId})"));
        return true;
    }

    /// <summary>Texte pour l'utilisateur quand le fichier des règles était illisible (le service n'a pas de fenêtre pour le dire).</summary>
    string UnreadableText(bool replaced)
    {
        var state = replaced ? Tr("L'ancien fichier de règles était illisible.", "The old rules file was unreadable.")
            : store.FromBackup ? Tr("Le fichier des règles est illisible : vos règles ont été reprises de la dernière sauvegarde.", "The rules file is unreadable: your rules were restored from the last backup.")
            : Tr("Le fichier des règles est illisible : réglages par défaut utilisés, le fichier n'est pas touché tant que vous ne modifiez rien.", "The rules file is unreadable: default settings are used and the file is left alone until you change something.");
        return store.CopyPath == null ? state : state + Tr(" Copie gardée ici : ", " Copy kept here: ") + store.CopyPath;
    }

    void OnConnected(PipeClient client)
    {
        if (Updating && client.SessionId > 0)
            AddToRelaunch(client.SessionId); // interface ouverte pendant la mise à jour : le nouveau service la relancera
        lock (sync)
            client.Send(new PipeMessage { Type = MessageType.Welcome, Updating = Updating, StandardUser = Restricted(client), Settings = settings, Flag = fresh, Text = Updater.CurrentVersion.ToString(3), Log = Log.Recent().TakeLast(200).ToArray() });
        client.Send(FanStateMessage()); // les comptes standard le reçoivent aussi : lecture seule
        if (store.Unreadable)
            client.Send(new PipeMessage { Type = MessageType.Notify, Text = "Corral", Text2 = UnreadableText(replaced: false) });
    }

    /// <summary>Un client peut envoyer n'importe quoi : inactivité bornée à un an (TimeSpan.FromSeconds(1e300) lève une exception dans le moteur), PID positif.</summary>
    internal static SessionState? Bound(SessionState? s) => s == null ? null : s with
    {
        IdleSeconds = double.IsFinite(s.IdleSeconds) ? Math.Clamp(s.IdleSeconds, 0, 365 * 86400) : 0,
        ForegroundPid = Math.Max(s.ForegroundPid, 0),
    };

    void OnReceived(PipeClient client, PipeMessage m)
    {
        switch (m.Type)
        {
            case MessageType.Session:
                client.Session = Bound(m.Session);
                client.SessionTime = DateTime.UtcNow;
                break;
            case MessageType.Save:
            case MessageType.Apply:
                if (m.Settings != null)
                {
                    var error = policies.LockSettings ? Locked
                        : Refuse(client, m.Type) ? AdminOnly
                        : Save(m.Settings, apply: m.Type == MessageType.Apply, userEdit: m.Type == MessageType.Apply || m.Flag);
                    if (m.Id != 0) // ligne de commande : elle attend la réponse
                        client.Send(new PipeMessage { Type = MessageType.Result, Id = m.Id, Text = error });
                    if (error == null) // les autres interfaces affichent les nouvelles règles
                        lock (sync)
                            server.Broadcast(new PipeMessage { Type = MessageType.Settings, Settings = settings }, except: client);
                }
                break;
            case MessageType.Pause:
                if (!Refuse(client, m.Type)) // la pause suspendrait aussi les règles posées par un administrateur
                    engine.SetPaused(m.Flag);
                break;
            case MessageType.Game:
                if (!Refuse(client, m.Type))
                    engine.SetGameMode(m.Flag);
                break;
            case MessageType.Cooling:
                if (Refuse(client, m.Type))
                    break;
                if (Enum.IsDefined(m.Cooling))
                    engine.SetCooling(m.Cooling);
                else
                    Log.Warn(Tr("Profil de refroidissement inconnu : commande refusée", "Unknown cooling profile: command refused"));
                break;
            case MessageType.Fan:
                var fanError = ApplyFan(client, m);
                if (m.Id != 0)
                    client.Send(new PipeMessage { Type = MessageType.Result, Id = m.Id, Text = fanError });
                else if (fanError != null)
                    client.Send(new PipeMessage { Type = MessageType.Notify, Text = "Corral", Text2 = fanError });
                break;
            case MessageType.Clean:
                // Vide le cache et allège les programmes de toutes les sessions, sans délai entre deux demandes
                if (!Refuse(client, m.Type))
                    engine.CleanMemoryNow();
                break;
            case MessageType.Priority:
                client.Send(new PipeMessage
                {
                    Type = MessageType.Result,
                    Id = m.Id,
                    Text = policies.LockSettings ? Locked
                        : Refuse(client, m.Type) ? AdminOnly
                        : engine.SetPriorityOnce(m.Pid, m.Text ?? "", m.Priority),
                });
                break;
            case MessageType.Update:
                // Le MSI s'installe avec les droits de SYSTEM et redémarre le service : réservé aux administrateurs,
                // même avec AllowStandardUsers (cette stratégie ne concerne que les réglages)
                if (Refuse(client, m.Type, adminOnly: true))
                    client.Send(new PipeMessage { Type = MessageType.Result, Id = m.Id, Text = AdminOnly });
                else
                    _ = UpdateAsync(client, m.Id);
                break;
        }
    }

    /// <summary>Remplace la configuration du moteur (les tests y branchent un espion).</summary>
    internal Action<Settings> PushToEngine { get; set; } = _ => { };

    /// <summary>Configuration en vigueur (tests).</summary>
    internal Settings Current { get { lock (sync) return settings; } }

    /// <summary>Enregistre (et applique) la configuration reçue ; renvoie un message d'erreur ou null.</summary>
    internal string? Save(Settings incoming, bool apply, bool userEdit = false)
    {
        incoming.Normalize();
        Policies.Apply(incoming, policies);
        string? error = null;
        lock (sync)
        {
            Fleet.Apply(incoming, fleet); // les sections imposées par le parc ne se modifient pas depuis le poste
            incoming.CoolingOriginal = settings.CoolingOriginal; // tenu par le service (SetCooling), une interface peut avoir une copie ancienne
            settings = incoming;
            if (fresh)
            {
                try { File.WriteAllText(ConfiguredFlag, ""); }
                catch (Exception ex) { Log.Error("Configuration du service", ex); }
                fresh = false;
            }
            try
            {
                if (userEdit)
                    store.ConfirmUserEdit(); // seul un vrai changement de réglages permet de remplacer le fichier illisible (pas la position d'une fenêtre)
                var replaced = store.Unreadable;
                store.Save(incoming);
                if (replaced && !store.Unreadable)
                    server.Broadcast(new PipeMessage { Type = MessageType.Notify, Text = "Corral", Text2 = UnreadableText(replaced: true) });
            }
            catch (Exception ex)
            {
                Log.Error("Enregistrement de la configuration", ex);
                // Sans cela, la règle s'applique mais disparaît au prochain démarrage sans que personne le voie
                error = Tr($"Configuration appliquée mais non enregistrée : {ex.Message}", $"Settings applied but not saved: {ex.Message}");
                server.Broadcast(new PipeMessage { Type = MessageType.Notify, Text = "Corral", Text2 = error });
            }
            if (apply)
                PushToEngine(RuleStore.Clone(incoming)); // même verrou que l'enregistrement : deux Apply proches finissent sur la dernière version
        }
        return error;
    }

    /// <summary>Télécharge l'installeur signé, prévient les interfaces puis lance msiexec (qui arrête et relance le service).</summary>
    async Task UpdateAsync(PipeClient client, long id)
    {
        string? error = null;
        if (policies.DisableUpdates)
            error = Tr("Mises à jour désactivées par votre organisation.", "Updates disabled by your organization.");
        else if (Interlocked.Exchange(ref updating, 1) == 1)
            error = Tr("Une mise à jour est déjà en cours.", "An update is already in progress.");
        if (error != null)
        {
            client.Send(new PipeMessage { Type = MessageType.Result, Id = id, Text = error });
            return;
        }
        try
        {
            var info = await Updater.CheckAsync() ?? throw new InvalidOperationException(Tr("Corral est déjà à jour.", "Corral is already up to date."));
            var folder = Path.Combine(dir, "update");
            var msi = await Updater.DownloadMsiAsync(info, folder);
            // Les interfaces vont se fermer : le nouveau service les relancera dans leurs sessions
            var sessions = server.Clients.Select(c => c.SessionId).Where(s => s > 0).Distinct().ToArray();
            File.WriteAllText(RelaunchFile, JsonSerializer.Serialize(sessions));
            client.Send(new PipeMessage { Type = MessageType.Result, Id = id });
            server.Broadcast(new PipeMessage { Type = MessageType.Updating });
            Log.Info(Tr($"Installation de la version {info.Version.ToString(3)}", $"Installing version {info.Version.ToString(3)}"), LogCategory.Update);
            await Task.Delay(2000); // laisse les interfaces se fermer (fichier en cours d'utilisation sinon)
            Process.Start(new ProcessStartInfo("msiexec.exe", $"/i \"{msi}\" /qn /norestart /l*v \"{Path.Combine(folder, "install.log")}\"")
            {
                UseShellExecute = false,
            });
        }
        catch (Exception ex)
        {
            Log.Error("Mise à jour par le service", ex);
            client.Send(new PipeMessage { Type = MessageType.Result, Id = id, Text = ex.Message });
            Interlocked.Exchange(ref updating, 0);
        }
    }

    void AddToRelaunch(int session)
    {
        lock (sync)
        {
            try
            {
                var sessions = File.Exists(RelaunchFile) ? JsonSerializer.Deserialize<int[]>(File.ReadAllText(RelaunchFile)) ?? Array.Empty<int>() : Array.Empty<int>();
                if (!sessions.Contains(session))
                    File.WriteAllText(RelaunchFile, JsonSerializer.Serialize(sessions.Append(session).ToArray()));
            }
            catch (Exception ex) { Log.Error("Relance des interfaces", ex); }
        }
    }

    /// <summary>Après une mise à jour : relance l'interface dans les sessions où elle tournait.</summary>
    void RelaunchInterfaces()
    {
        try
        {
            if (!File.Exists(RelaunchFile))
                return;
            bool recent = DateTime.UtcNow - File.GetLastWriteTimeUtc(RelaunchFile) < TimeSpan.FromMinutes(15);
            var sessions = JsonSerializer.Deserialize<int[]>(File.ReadAllText(RelaunchFile)) ?? Array.Empty<int>();
            File.Delete(RelaunchFile);
            if (!recent)
                return;
            foreach (var session in sessions)
            {
                try { SessionLauncher.Launch(Environment.ProcessPath!, "--updated", session); }
                catch (Exception ex) { Log.Warn(Tr($"Relance de l'interface (session {session}) : {ex.Message}", $"Interface relaunch (session {session}): {ex.Message}")); }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Relance des interfaces", ex);
        }
    }

    public void Dispose()
    {
        lock (sync)
        {
            if (disposed)
                return;
            disposed = true;
        }
        try
        {
            // Ventilateurs d'abord : rendus à la carte avant tout le reste (arrêt, mise à jour, arrêt de Windows)
            fanStop.Set();
            fanWatchdog?.Dispose();
            fans?.Dispose();
            fanLoop?.Join(TimeSpan.FromSeconds(5));
        }
        finally
        {
            Log.Written -= OnLog;
            fleetTimer?.Dispose();
            server.Dispose();
            engine.Stop();
            gpu.Dispose();
            Log.Info(Tr("Service Corral arrêté", "Corral service stopped"));
        }
    }
}
