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
    }

    protected override void OnStart(string[] args) => host = ServiceHost.StartService();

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
    /// <summary>Le dossier du service n'a pas pu être protégé : aucune mise à jour (l'installeur pourrait y être remplacé).</summary>
    bool unprotected;

    string RelaunchFile => Path.Combine(dir, "relaunch.json");
    /// <summary>Présent dès qu'une interface a envoyé sa configuration : avant, celle de l'exe portable peut être reprise.</summary>
    string ConfiguredFlag => Path.Combine(dir, "configured");

    /// <param name="powerApi">Plans d'alimentation (les tests en passent un factice).</param>
    /// <param name="isAdmin">Détermine si un client est administrateur (les tests simulent un compte standard).</param>
    public ServiceHost(string dataDirectory, string pipeName, PolicySet policies, bool firstInstance = true, IPowerPlanApi? powerApi = null,
        Func<WindowsIdentity, bool>? isAdmin = null)
    {
        dir = dataDirectory;
        this.policies = policies;
        Directory.CreateDirectory(dir);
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
        bool secured = Secure(dir); // avant le journal : ses fichiers héritent des droits du dossier
        Log.Init(dir);
        Log.EnableEventLog();
        Log.Info(Tr($"Service Corral {Updater.CurrentVersion.ToString(3)} démarré", $"Corral service {Updater.CurrentVersion.ToString(3)} started"));
        var host = new ServiceHost(dir, Protocol.PipeName, Policies.Current) { unprotected = !secured };
        Lang.Set(host.settings.Language);
        host.Start();
        host.RelaunchInterfaces("--updated");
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

    /// <summary>
    /// Seuls SYSTEM et les administrateurs écrivent dans le dossier ; les utilisateurs le lisent (journal).
    /// Tout compte peut créer un dossier dans ProgramData : s'il a créé celui-ci avant l'installation, il en reste
    /// propriétaire (donc maître des droits). Ce dossier est alors écarté, jamais réutilisé.
    /// Renvoie faux si le dossier n'est pas sûr.
    /// </summary>
    /// <param name="trusted">Le dossier appartient-il à SYSTEM ou aux administrateurs ? (remplacé par les tests)</param>
    internal static bool Secure(string dir, Func<string, bool>? trusted = null)
    {
        trusted ??= OwnedByAdministrators;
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
            if (Directory.Exists(dir) && !trusted(dir))
            {
                var aside = dir + ".ecarte-" + Guid.NewGuid().ToString("N");
                Directory.Move(dir, aside);
                Log.Warn(Tr($"Dossier du service créé par un compte non administrateur : écarté dans {aside}", $"Service folder created by a non-administrator account: moved aside to {aside}"));
            }
            if (!Directory.Exists(dir))
            {
                security.CreateDirectory(dir); // droits posés dès la création : personne n'y glisse de sous-dossier
                if (!trusted(dir))
                    throw new UnauthorizedAccessException(Tr("Le dossier du service a été recréé par un autre compte.", "The service folder was recreated by another account."));
            }
            new DirectoryInfo(dir).SetAccessControl(security);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Protection du dossier du service", ex);
            return false;
        }
    }

    static bool OwnedByAdministrators(string dir)
    {
        if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
            return false; // lien vers un autre dossier : le propriétaire lu serait celui de la cible
        var owner = (SecurityIdentifier?)new DirectoryInfo(dir).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        return owner != null && (owner.IsWellKnown(WellKnownSidType.LocalSystemSid) || owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid));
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

    /// <summary>Refuse une commande d'un compte standard (journalisé une fois par minute et par commande : il ne doit pas pouvoir noyer le journal).</summary>
    bool Refuse(PipeClient client, string command, bool adminOnly = false)
    {
        if (!(adminOnly ? !client.IsAdmin : Restricted(client)))
            return false;
        Log.WarnLimited($"{client.Sid}/{command}", Tr($"Commande « {command} » refusée : compte standard (session {client.SessionId})",
            $"Command “{command}” refused: standard account (session {client.SessionId})"));
        return true;
    }

    /// <summary>
    /// Exécute une commande, sauf si l'organisation verrouille <paramref name="page"/> ou si le compte n'y a pas droit.
    /// La ligne de commande (Id non nul) attend la réponse.
    /// </summary>
    void Command(PipeClient client, PipeMessage m, string? page, Action run)
    {
        var error = page != null && policies.Enforces(page, Current) ? Locked : Refuse(client, m.Type) ? AdminOnly : null;
        if (error == null)
            run();
        if (m.Id != 0)
            client.Send(new PipeMessage { Type = MessageType.Result, Id = m.Id, Text = error });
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
                // La pause suspendrait aussi les règles posées par un administrateur ou imposées par l'organisation
                Command(client, m, "Règles", () => engine.SetPaused(m.Flag));
                break;
            case MessageType.Game:
                Command(client, m, "Mode Jeu", () => engine.SetGameMode(m.Flag));
                break;
            case MessageType.Cooling:
                Command(client, m, "Refroidissement", () =>
                {
                    if (Enum.IsDefined(m.Cooling))
                        engine.SetCooling(m.Cooling);
                    else
                        Log.Warn(Tr("Profil de refroidissement inconnu : commande refusée", "Unknown cooling profile: command refused"));
                });
                break;
            case MessageType.Clean:
                // Vide le cache et allège les programmes de toutes les sessions, sans délai entre deux demandes
                Command(client, m, null, engine.CleanMemoryNow);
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

    /// <summary>Configuration en vigueur.</summary>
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
        if (unprotected)
            error = Tr("Mise à jour refusée : le dossier du service n'est pas protégé (voir le journal).", "Update refused: the service folder is not protected (see the log).");
        else if (policies.DisableUpdates)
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
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true); // recréé avec les droits du dossier du service, quels que soient ceux d'avant
            using var limit = new CancellationTokenSource(DownloadTimeout); // un réseau figé bloquerait toute mise à jour suivante
            string msi;
            try { msi = await Updater.DownloadMsiAsync(info, folder, limit.Token); }
            catch (OperationCanceledException) { throw new System.TimeoutException(Tr("Téléchargement trop long, abandonné.", "Download took too long, cancelled.")); }
            Log.Info(Tr($"Installation de la version {info.Version.ToString(3)}", $"Installing version {info.Version.ToString(3)}"), LogCategory.Update);
            client.Send(new PipeMessage { Type = MessageType.Result, Id = id });
            await InstallAsync(msi);
        }
        catch (Exception ex)
        {
            Log.Error("Mise à jour par le service", ex);
            client.Send(new PipeMessage { Type = MessageType.Result, Id = id, Text = ex.Message });
            Interlocked.Exchange(ref updating, 0);
        }
    }

    static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Ferme les interfaces puis lance l'installeur. S'il réussit, il arrête ce service et le nouveau relance les interfaces.
    /// S'il se termine alors que ce service tourne encore (autre installation en cours…), rien n'a été remplacé :
    /// les interfaces sont relancées ici.
    /// </summary>
    internal async Task InstallAsync(string msi)
    {
        var sessions = server.Clients.Select(c => c.SessionId).Where(s => s > 0).Distinct().ToArray();
        File.WriteAllText(RelaunchFile, JsonSerializer.Serialize(sessions));
        server.Broadcast(new PipeMessage { Type = MessageType.Updating });
        await Task.Delay(2000); // laisse les interfaces se fermer (fichier en cours d'utilisation sinon)
        try
        {
            var code = await RunInstaller(msi);
            Log.Warn(Tr($"L'installeur s'est terminé sans remplacer le service (code {code})", $"The installer ended without replacing the service (code {code})"), LogCategory.Update);
        }
        catch (Exception ex) { Log.Error("Lancement de l'installeur", ex); }
        lock (sync)
            if (disposed)
                return;
        Updating = false;
        RelaunchInterfaces("--minimized");
    }

    /// <summary>Lance l'installeur et renvoie son code de sortie (remplacé par les tests).</summary>
    internal Func<string, Task<int>> RunInstaller { get; set; } = async msi =>
    {
        using var p = Process.Start(new ProcessStartInfo("msiexec.exe", $"/i \"{msi}\" /qn /norestart /l*v \"{Path.Combine(Path.GetDirectoryName(msi)!, "install.log")}\"")
        {
            UseShellExecute = false,
        })!;
        await p.WaitForExitAsync();
        return p.ExitCode;
    };

    /// <summary>Lance l'interface dans une session, avec un argument (remplacé par les tests).</summary>
    internal Action<string, int> LaunchInterface { get; set; } = (args, session) => SessionLauncher.Launch(Environment.ProcessPath!, args, session);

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

    /// <summary>Après une mise à jour, réussie ou non : relance l'interface dans les sessions où elle tournait.</summary>
    void RelaunchInterfaces(string args)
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
                try { LaunchInterface(args, session); }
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
        Log.Written -= OnLog;
        fleetTimer?.Dispose();
        server.Dispose();
        engine.Stop();
        gpu.Dispose();
        Log.Info(Tr("Service Corral arrêté", "Corral service stopped"));
    }
}
