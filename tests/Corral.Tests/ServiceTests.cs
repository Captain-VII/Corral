using System.Diagnostics;
using System.Text;
using Microsoft.Win32;
using Corral.Core;
using Corral.Models;
using Corral.Service;

namespace Corral.Tests;

public class ServiceTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "CorralSvc_" + Guid.NewGuid().ToString("N"));
    readonly string pipe = "CorralTest_" + Guid.NewGuid().ToString("N");

    public ServiceTests() => Directory.CreateDirectory(dir);

    public void Dispose()
    {
        try { Directory.Delete(dir, true); } catch { }
    }

    sealed class NoPower : IPowerPlanApi
    {
        public Guid? GetActive() => null;
        public bool SetActive(Guid plan) => true;
    }

    /// <param name="admin">Le client est-il administrateur ? Fixé par le test, quel que soit le compte qui le lance.</param>
    ServiceHost StartHost(PolicySet? policies = null, bool admin = true)
    {
        var host = new ServiceHost(dir, pipe, policies ?? new PolicySet(), powerApi: new NoPower(), isAdmin: _ => admin);
        host.Start();
        return host;
    }

    /// <summary>Configuration sans ProBalance ni Mode Jeu automatique : le service ne touche à rien d'autre pendant le test.</summary>
    void WriteQuietConfig()
    {
        var s = new Settings();
        s.ProBalance.Enabled = false;
        s.GameMode.Automatic = false;
        s.GameMode.PowerPlan = Guid.Empty;
        new RuleStore(Path.Combine(dir, "config.json")).Save(s);
    }

    // Large : les machines de GitHub peuvent être lentes, et un succès ne fait pas attendre
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    static T Wait<T>(Func<T?> probe, string what) where T : class
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < Timeout)
        {
            if (probe() is { } value)
                return value;
            Thread.Sleep(50);
        }
        throw new TimeoutException(what);
    }

    [Fact]
    public void InterfaceDrivesEngineThroughPipe()
    {
        WriteQuietConfig();
        using var procs = new TestProcesses();
        var name = procs.Name("svc");
        var ping = procs.Ping(name);
        using var host = StartHost();

        using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        Assert.NotNull(remote);
        Assert.True(remote.Fresh); // aucune interface ne lui a encore envoyé de configuration
        Assert.False(remote.InitialSettings.ProBalance.Enabled);

        EngineSnapshot? snap = null;
        remote.SnapshotReady += s => { if (s.Rows.Any(r => r.Pid == ping.Id)) snap = s; };
        remote.Start();
        var row = Wait(() => snap, "instantané").Rows.Single(r => r.Pid == ping.Id);

        // Commande avec réponse
        Assert.Null(remote.SetPriorityOnce(ping.Id, row.Name, ProcessPriorityClass.BelowNormal));
        ping.Refresh();
        Assert.Equal(ProcessPriorityClass.BelowNormal, ping.PriorityClass);
        Assert.NotNull(remote.SetPriorityOnce(4, "System", ProcessPriorityClass.High));

        // Configuration appliquée et enregistrée par le service
        var settings = remote.InitialSettings;
        settings.Rules.Add(new Rule { Pattern = name, Priority = ProcessPriorityClass.AboveNormal });
        remote.UpdateSettings(settings);
        Wait(() => { ping.Refresh(); return ping.PriorityClass == ProcessPriorityClass.AboveNormal ? "" : null; }, "règle appliquée");
        var saved = new RuleStore(Path.Combine(dir, "config.json")).Load();
        Assert.Contains(saved.Rules, r => r.Pattern == name);
        using (var second = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!)
            Assert.False(second.Fresh); // la configuration de l'exe portable ne sera plus reprise
    }

    [Fact]
    public void InterfaceReconnectsWhenServiceRestarts()
    {
        WriteQuietConfig();
        var host = StartHost();
        using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        var states = new List<bool>();
        remote.ConnectionChanged += c => { lock (states) states.Add(c); };
        remote.Start();

        host.Dispose();
        Wait(() => { lock (states) return states.Contains(false) ? "" : null; }, "déconnexion");
        Assert.NotNull(remote.SetPriorityOnce(1, "x", ProcessPriorityClass.Normal)); // service absent : erreur, pas de blocage

        using var again = StartHost();
        Wait(() => { lock (states) return states.LastOrDefault() ? "" : null; }, "reconnexion");
        Assert.True(remote.Connected);
    }

    [Fact]
    public void ClientsLeavingAtOnceDoNotBreakThePipe()
    {
        using var host = StartHost();
        // Un client qui se ferme avant que le service se remette à l'écoute cassait l'instance du pipe pour de bon
        Parallel.For(0, 300, _ => Protocol.OpenClient(pipe, RemoteEngine.ClientRights, 100)?.Dispose());
        using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false);
        Assert.NotNull(remote);
    }

    [Fact]
    public void MalformedMessagesDoNotBreakTheService()
    {
        // Surface SYSTEM ouverte aux comptes standard : rien de ce qu'un client envoie ne doit arrêter le service
        WriteQuietConfig();
        using var host = StartHost();
        using (var junk = Protocol.OpenClient(pipe, RemoteEngine.ClientRights, 5000)!)
        {
            var lines = string.Join("\n",
                "pas du JSON",
                "{\"Type\":",                                                                   // tronqué
                "{\"Type\":\"save\",\"Settings\":{\"Rules\":[{\"Pattern\":\"x\",\"Priority\":\"Pirate\"}]}}", // valeur inconnue
                "{\"Type\":\"inconnu\"}",
                "{\"Type\":\"priority\",\"Pid\":-1}",
                "{\"Type\":\"session\",\"Session\":null}",
                new string('[', 10_000) + new string(']', 10_000));                             // imbrication profonde
            junk.Write(Encoding.UTF8.GetBytes(lines + "\n\u00e9\u00e9\u00e9")); // et une fin coupée au milieu d'une ligne
            junk.Flush();
        }
        using (var flood = Protocol.OpenClient(pipe, RemoteEngine.ClientRights, 5000)!)
        {
            // Ligne sans fin au-delà de la taille maximale : ce client est déconnecté, pas le service
            var chunk = new byte[1 << 20];
            Array.Fill(chunk, (byte)'a');
            try
            {
                for (int i = 0; i <= Protocol.MaxMessage / chunk.Length + 1; i++)
                    flood.Write(chunk);
            }
            catch (IOException) { } // le service a coupé la connexion
        }
        var (code, output, _) = Cli("status");
        Assert.Equal(Corral.Cli.Ok, code);
        Assert.Contains("Corral", output);
    }

    [Fact]
    public async Task OneStandardAccountCannotTakeEveryConnection()
    {
        WriteQuietConfig();
        using var host = StartHost(admin: false);
        var open = new List<System.IO.Pipes.NamedPipeClientStream>();
        try
        {
            for (int i = 0; i < PipeServer.MaxPerStandardUser; i++)
            {
                var c = Protocol.OpenClient(pipe, RemoteEngine.ClientRights, 5000)!;
                open.Add(c);
                using var wait = new CancellationTokenSource(Timeout);
                Assert.NotNull(await new LineReader(c).ReadAsync(wait.Token)); // accueil du service
            }
            using var extra = Protocol.OpenClient(pipe, RemoteEngine.ClientRights, 5000)!;
            using var waitExtra = new CancellationTokenSource(Timeout);
            string? line;
            try { line = await new LineReader(extra).ReadAsync(waitExtra.Token); }
            catch (IOException) { line = null; } // connexion fermée par le service
            Assert.Null(line);
        }
        finally
        {
            foreach (var c in open)
                c.Dispose();
        }
    }

    [Fact]
    public void ServerSessionIsReadFromThePipe()
    {
        using var host = StartHost();
        using var client = Protocol.OpenClient(pipe, RemoteEngine.ClientRights, 1000)!;
        // Serveur de test dans la session de l'utilisateur : ce n'est pas le service, la vraie interface le refuserait
        Assert.Equal(System.Diagnostics.Process.GetCurrentProcess().SessionId, Protocol.ServerSession(client.SafePipeHandle));
        Assert.False(Protocol.ServedByService(client.SafePipeHandle));
        Assert.Null(RemoteEngine.Connect(TimeSpan.Zero, pipe, requireService: true, mirrorLog: false));
    }

    [Fact]
    public void FreshServiceAndLockedSettings()
    {
        using var host = StartHost(new PolicySet(LockSettings: true));
        using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        Assert.True(remote.Fresh); // aucune configuration : l'interface lui transmettra celle de l'exe portable
        remote.Start();
        var s = remote.InitialSettings;
        s.Rules.Add(new Rule { Pattern = "interdit.exe" });
        remote.UpdateSettings(s);
        Assert.NotNull(remote.SetPriorityOnce(Environment.ProcessId, "x", ProcessPriorityClass.Normal)); // verrouillé
        var saved = new RuleStore(Path.Combine(dir, "config.json")).Load();
        Assert.DoesNotContain(saved.Rules, r => r.Pattern == "interdit.exe");
    }

    [Fact]
    public async Task OrganizationLockAlsoCoversPauseGameModeAndCooling()
    {
        WriteQuietConfig();
        var plan = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e");
        var power = new FakeCoolingPower { Active = plan };
        using var host = new ServiceHost(dir, pipe, new PolicySet(LockSettings: true), powerApi: power, isAdmin: _ => true);
        host.Start();
        Assert.Equal(Corral.Cli.Failed, Cli("pause").Code);
        Assert.Equal(Corral.Cli.Failed, Cli("game", "on").Code);
        Assert.Contains("\"Paused\": false", Cli("status", "--json").Out);
        using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        remote.Start();
        remote.SetCooling(CoolingProfile.Quiet);
        Assert.NotNull(await remote.CommandAsync(MessageType.Game, true)); // barrière : même pipe, dans l'ordre
        Assert.Equal(plan, power.Active);
    }

    [Fact]
    public void CommandsAreConfirmedWithoutLock()
    {
        WriteQuietConfig();
        using var host = StartHost();
        Assert.Equal(Corral.Cli.Ok, Cli("pause").Code);
        Assert.Equal(Corral.Cli.Ok, Cli("resume").Code);
        Assert.Equal(Corral.Cli.Ok, Cli("game", "off").Code);
    }

    [Fact]
    public void ServiceStartsWhilePipeNameIsTakenThenTakesItBack()
    {
        WriteQuietConfig();
        ServiceHost host;
        using (new System.IO.Pipes.NamedPipeServerStream(pipe, System.IO.Pipes.PipeDirection.InOut, 1))
            host = StartHost(); // ne lève pas : les règles s'appliquent même sans interface
        using (host)
        using (var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false))
            Assert.NotNull(remote);
    }

    [Fact]
    public void RepeatedWarningIsLoggedOnce()
    {
        var key = Guid.NewGuid().ToString("N");
        for (int i = 0; i < 5; i++)
            Log.WarnLimited(key, "refus " + key);
        Assert.Single(Log.Recent(), e => e.Message == "refus " + key);
    }

    [Fact]
    public void StandardAccountIsReadOnly()
    {
        WriteQuietConfig();
        using var host = StartHost(admin: false);
        using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        Assert.True(remote.StandardUser);
        remote.Start();
        var s = remote.InitialSettings;
        s.Rules.Add(new Rule { Pattern = "victime.exe", Block = BlockMode.Always });
        remote.UpdateSettings(s);
        // La réponse arrive après le traitement de la configuration envoyée juste avant (même pipe, dans l'ordre)
        Assert.Contains("administr", remote.SetPriorityOnce(Environment.ProcessId, "x", ProcessPriorityClass.Idle) ?? "");
        Assert.DoesNotContain(new RuleStore(Path.Combine(dir, "config.json")).Load().Rules, r => r.Pattern == "victime.exe");

        var (code, _, err) = Cli("pause");
        Assert.Equal(Corral.Cli.Failed, code);
        Assert.Contains("administr", err);
        Assert.Equal(Corral.Cli.Failed, Cli("clean").Code); // nettoyage de la mémoire de toutes les sessions
        Assert.Equal(Corral.Cli.Failed, Cli("rules", "add", "victime.exe", "--priority", "idle").Code);
        Assert.DoesNotContain(new RuleStore(Path.Combine(dir, "config.json")).Load().Rules, r => r.Pattern == "victime.exe");
    }

    [Fact]
    public async Task UpdateIsRefusedForStandardAccount()
    {
        WriteQuietConfig();
        using var host = StartHost(admin: false);
        using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        remote.Start();
        Assert.Contains("administr", await remote.InstallUpdateAsync() ?? "");
        Assert.False(host.Updating); // aucune installation lancée
    }

    [Fact]
    public async Task UpdateStaysAdminOnlyEvenWithAllowStandardUsers()
    {
        WriteQuietConfig();
        using (var host = StartHost(new PolicySet(AllowStandardUsers: true), admin: false))
        {
            using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
            remote.Start();
            Assert.Contains("administr", await remote.InstallUpdateAsync() ?? "");
            Assert.False(host.Updating);
        }
        // Un administrateur passe la porte : sans réseau, DisableUpdates donne un refus d'une autre nature
        using (StartHost(new PolicySet(AllowStandardUsers: true, DisableUpdates: true), admin: true))
        {
            using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
            remote.Start();
            Assert.DoesNotContain("administr", await remote.InstallUpdateAsync() ?? "");
        }
    }

    [Fact]
    public void SessionStateIsBounded()
    {
        var wild = ServiceHost.Bound(new SessionState(-5, 1e300, true))!;
        Assert.Equal(0, wild.ForegroundPid);
        Assert.Equal(365 * 86400, wild.IdleSeconds);
        Assert.Equal(0, ServiceHost.Bound(new SessionState(4, double.NaN, false))!.IdleSeconds);
        Assert.Equal(0, ServiceHost.Bound(new SessionState(4, -1, false))!.IdleSeconds);
        Assert.Equal(12.5, ServiceHost.Bound(new SessionState(4, 12.5, false))!.IdleSeconds);
        Assert.Null(ServiceHost.Bound(null));
        TimeSpan.FromSeconds(wild.IdleSeconds); // ne lève plus OverflowException
    }

    [Fact]
    public void ConcurrentApplyEndsOnTheLastSavedVersion()
    {
        WriteQuietConfig();
        using var host = StartHost();
        var pushed = new List<Settings>();
        host.PushToEngine = s => { lock (pushed) pushed.Add(s); };
        for (int round = 0; round < 50; round++)
        {
            lock (pushed) pushed.Clear();
            Parallel.For(0, 2, i =>
            {
                var s = new Settings();
                s.Rules.Add(new Rule { Pattern = $"r{round}_{i}.exe" });
                host.Save(s, apply: true);
            });
            // Le moteur doit avoir reçu en dernier ce que le service a enregistré en dernier
            lock (pushed)
                Assert.Equal(host.Current.Rules.Single().Pattern, pushed.Last().Rules.Single().Pattern);
        }
    }

    [Fact]
    public void AllowStandardUsersPolicyRestoresChanges()
    {
        WriteQuietConfig();
        using var host = StartHost(new PolicySet(AllowStandardUsers: true), admin: false);
        using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        Assert.False(remote.StandardUser);
        Assert.Equal(Corral.Cli.Ok, Cli("rules", "add", "permis.exe", "--priority", "belownormal").Code);
        Assert.Contains(new RuleStore(Path.Combine(dir, "config.json")).Load().Rules, r => r.Pattern == "permis.exe");
    }

    [Fact]
    public async Task CoolingProfileIsRefusedForStandardAccountAndValidatedForAdmin()
    {
        WriteQuietConfig();
        var power = new FakeCoolingPower { Active = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e") };
        using var host = new ServiceHost(dir, pipe, new PolicySet(), powerApi: power, isAdmin: _ => false);
        host.Start();
        using var standard = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        standard.Start();
        standard.SetCooling(CoolingProfile.Quiet);
        Assert.Contains("administr", await standard.ApplyAsync(standard.InitialSettings) ?? ""); // barrière : même pipe, dans l'ordre
        Assert.Empty(power.Created);
        Assert.Empty(power.Values);
    }

    [Fact]
    public async Task CoolingProfileOutsideTheEnumIsRefused()
    {
        WriteQuietConfig();
        var power = new FakeCoolingPower { Active = Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e") };
        using var host = new ServiceHost(dir, pipe, new PolicySet(), powerApi: power, isAdmin: _ => true);
        host.Start();
        using var admin = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        admin.Start();
        admin.SetCooling((CoolingProfile)99);
        Assert.Null(await admin.ApplyAsync(admin.InitialSettings)); // barrière
        Assert.Empty(power.Created);
        Assert.Empty(power.Values);
        Assert.Equal(Guid.Parse("381b4222-f694-41f0-9685-ff5bb260df2e"), power.Active);

        admin.SetCooling(CoolingProfile.Quiet);
        Assert.Null(await admin.ApplyAsync(admin.InitialSettings));
        Assert.Equal(CoolingPlans.PlanOf(CoolingProfile.Quiet), power.Active);
    }

    [Fact]
    public void FailedSaveIsReportedNotSilent()
    {
        WriteQuietConfig();
        using var host = StartHost();
        using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        var notes = new List<string>();
        remote.Notification += (_, message) => { lock (notes) notes.Add(message); };
        remote.Start();
        Directory.CreateDirectory(Path.Combine(dir, "config.json.tmp")); // l'écriture atomique échoue

        var (code, _, err) = Cli("rules", "add", "perdu.exe", "--priority", "belownormal");
        Assert.Equal(Corral.Cli.Failed, code);
        Assert.NotEmpty(err);
        Wait(() => { lock (notes) return notes.FirstOrDefault(); }, "notification aux interfaces");
    }

    [Fact]
    public void SaveFromInterfaceReplacesUnreadableFileAndSurvivesRestart()
    {
        File.WriteAllText(Path.Combine(dir, "config.json"), "{ pas du json");
        using (var host = StartHost())
            Assert.Equal(Corral.Cli.Ok, Cli("rules", "add", "survit.exe", "--priority", "belownormal").Code);
        Assert.Contains(new RuleStore(Path.Combine(dir, "config.json")).Load().Rules, r => r.Pattern == "survit.exe");
        Assert.Single(Directory.GetFiles(dir, "config.json.*.bak")); // la copie de l'ancien fichier est gardée
    }

    [Fact]
    public void SaveWithoutApplyLeavesUnreadableFileAndInterfaceIsWarned()
    {
        var path = Path.Combine(dir, "config.json");
        File.WriteAllText(path, "{ pas du json");
        using var host = StartHost();
        using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        var notes = new List<string>();
        remote.Notification += (_, message) => { lock (notes) notes.Add(message); };
        remote.Start();
        Wait(() => { lock (notes) return notes.FirstOrDefault(); }, "avertissement à la connexion");

        remote.Save(new Settings()); // position de fenêtre : pas un changement de règles
        Assert.NotNull(remote.SetPriorityOnce(4, "System", ProcessPriorityClass.High)); // aller-retour : le Save précédent est traité
        Assert.Equal("{ pas du json", File.ReadAllText(path));
    }

    [Fact]
    public void UserEditSaveReplacesUnreadableFile()
    {
        var path = Path.Combine(dir, "config.json");
        File.WriteAllText(path, "{ pas du json");
        using var host = StartHost();
        using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        remote.Start();
        var s = new Settings();
        s.Rules.Add(new Rule { Pattern = "option.exe" });
        remote.ConfirmUserEdit(); // réglage modifié par l'utilisateur (Save sans Apply)
        remote.Save(s);
        Wait(() => File.ReadAllText(path).Contains("option.exe") ? "" : null, "fichier remplacé");
    }

    (int Code, string Out, string Err) Cli(params string[] args)
    {
        var (o, e) = (new StringWriter(), new StringWriter());
        int code = Corral.Cli.Run(args, o, e, pipe, requireService: false);
        return (code, o.ToString(), e.ToString());
    }

    [Fact]
    public async Task CommandLineEditsRulesAndOpenInterfacesFollow()
    {
        WriteQuietConfig();
        using var host = StartHost();
        using var ui = RemoteEngine.Connect(TimeSpan.FromSeconds(30), pipe, requireService: false, mirrorLog: false)!;
        var changed = new TaskCompletionSource<Settings>();
        ui.SettingsChanged += s => changed.TrySetResult(s);
        ui.Start();

        Assert.Equal(Corral.Cli.Ok, Cli("rules", "add", "outil.exe", "--priority", "belownormal", "--efficiency", "on").Code);
        Assert.Same(changed.Task, await Task.WhenAny(changed.Task, Task.Delay(TimeSpan.FromSeconds(30))));
        Assert.Contains((await changed.Task).Rules, r => r.Pattern == "outil.exe" && r.Priority == ProcessPriorityClass.BelowNormal);

        var (code, json, _) = Cli("rules", "--json");
        Assert.Equal(0, code);
        var rules = System.Text.Json.JsonSerializer.Deserialize<List<Rule>>(json, RuleStore.Options)!;
        Assert.True(rules.Single(r => r.Pattern == "outil.exe").EfficiencyMode);

        Assert.Equal(0, Cli("rules", "disable", "OUTIL.EXE").Code);
        var file = Path.Combine(dir, "export.json");
        Assert.Equal(0, Cli("rules", "export", file).Code);
        Assert.False(RuleStore.ImportRules(file).Single(r => r.Pattern == "outil.exe").Enabled);
        Assert.Equal(0, Cli("rules", "remove", "outil.exe").Code);
        Assert.DoesNotContain(new RuleStore(Path.Combine(dir, "config.json")).Load().Rules, r => r.Pattern == "outil.exe");
        Assert.Equal(0, Cli("rules", "import", file, "--replace").Code);
        Assert.Contains(new RuleStore(Path.Combine(dir, "config.json")).Load().Rules, r => r.Pattern == "outil.exe");

        (code, json, _) = Cli("status", "--json");
        Assert.Equal(0, code);
        Assert.Contains("\"Paused\": false", json);
    }

    [Fact]
    public void CommandLineReportsErrors()
    {
        Assert.Equal(Corral.Cli.NoService, Cli("status").Code); // aucun service sur ce pipe
        Assert.Equal(Corral.Cli.Ok, Cli("help").Code);
        using var host = StartHost(new PolicySet(LockSettings: true));
        Assert.Equal(Corral.Cli.Usage, Cli("rules", "add", "x.exe", "--priority", "RealTime").Code);
        Assert.Equal(Corral.Cli.Usage, Cli("game", "peut-être").Code);
        var (code, _, err) = Cli("rules", "add", "x.exe");
        Assert.Equal(Corral.Cli.Failed, code); // verrouillé : le service refuse et le dit
        Assert.False(string.IsNullOrWhiteSpace(err));
        Assert.Equal(Corral.Cli.Failed, Cli("rules", "remove", "absent.exe").Code);
    }

    [Fact]
    public void RuleOptionsAreParsed()
    {
        var r = Corral.Cli.ParseRule(" jeu.exe ", new[] { "--priority", "High", "--affinity", "0x3", "--cpu-limit", "50", "--game" });
        Assert.Equal(("jeu.exe", ProcessPriorityClass.High, 3L, 50, true), (r.Pattern, r.Priority, r.AffinityMask, r.CpuLimitPercent, r.IsGame));
        Assert.True(Corral.Cli.ParseRule("jeu.exe", new[] { "--affinity", "0x1", "--cpu-sets" }).UseCpuSets);
        Assert.False(r.UseCpuSets);
        Assert.ThrowsAny<Exception>(() => Corral.Cli.ParseRule("jeu.exe", new[] { "--cpu-sets" })); // --cpu-sets sans --affinity
        Assert.True(Corral.Cli.IsCommand(new[] { "status" }));
        Assert.False(Corral.Cli.IsCommand(new[] { "--minimized" }));
        Assert.False(Corral.Cli.IsCommand(Array.Empty<string>()));
    }

    [Fact]
    public void SlowFleetSourceDoesNotDelayTheService()
    {
        WriteQuietConfig();
        var (source, publicKey) = FleetTests.Publish(dir, serial: 1, "parc1.exe");
        Assert.NotNull(Fleet.Load(source, publicKey, dir)); // version reçue précédemment, gardée en cache

        // Source qui ne répond jamais (comme un partage réseau au démarrage du PC) : un pipe qui accepte sans rien envoyer
        var slow = "CorralSlowFleet_" + Guid.NewGuid().ToString("N");
        using var never = new System.IO.Pipes.NamedPipeServerStream(slow, System.IO.Pipes.PipeDirection.InOut, 2,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
        _ = never.WaitForConnectionAsync();
        var sw = Stopwatch.StartNew();
        using var host = StartHost(new PolicySet(ConfigFile: @"\\.\pipe\" + slow, ConfigPublicKey: publicKey));
        Assert.True(sw.Elapsed < ServiceHost.FleetStartTimeout + TimeSpan.FromSeconds(10), $"démarrage en {sw.Elapsed}");
        using var ui = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        Assert.Equal("parc1.exe", Assert.Single(ui.InitialSettings.Rules).Pattern); // le cache s'applique en attendant
    }

    [Fact]
    public async Task FleetConfigurationIsEnforcedAndRefreshed()
    {
        WriteQuietConfig();
        var (source, publicKey) = FleetTests.Publish(dir, serial: 1, "parc1.exe");
        using var host = StartHost(new PolicySet(ConfigFile: source, ConfigPublicKey: publicKey));
        using var ui = RemoteEngine.Connect(TimeSpan.FromSeconds(30), pipe, requireService: false, mirrorLog: false)!;
        Assert.Equal("parc1.exe", Assert.Single(ui.InitialSettings.Rules).Pattern);
        Assert.Equal(new[] { "Règles" }, ui.InitialSettings.Managed);

        // Modification depuis le poste : les règles du parc restent
        Assert.Equal(Corral.Cli.Failed, Cli("rules", "add", "local.exe").Code); // refusé par la ligne de commande
        ui.Listen();
        var forced = ui.InitialSettings;
        forced.Rules.Add(new Rule { Pattern = "local.exe" });
        Assert.Null(await ui.ApplyAsync(forced)); // et par le service, qui réimpose le parc
        Assert.DoesNotContain(new RuleStore(Path.Combine(dir, "config.json")).Load().Rules, r => r.Pattern == "local.exe");

        // Nouvelle version publiée : appliquée et transmise aux interfaces
        var changed = new TaskCompletionSource<Settings>();
        ui.SettingsChanged += s => changed.TrySetResult(s);
        FleetTests.Publish(dir, serial: 2, "parc2.exe");
        host.RefreshFleet();
        Assert.Same(changed.Task, await Task.WhenAny(changed.Task, Task.Delay(TimeSpan.FromSeconds(30))));
        Assert.Equal("parc2.exe", Assert.Single((await changed.Task).Rules).Pattern);
    }

    [Fact]
    public void InterfaceOpenedDuringUpdateStepsAside()
    {
        WriteQuietConfig();
        using var host = StartHost();
        host.Updating = true; // le service a lancé msiexec et va s'arrêter
        using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        Assert.True(remote.UpdateInProgress); // l'interface se ferme sans rien afficher

        // Sa session sera relancée par le nouveau service
        var sessions = System.Text.Json.JsonSerializer.Deserialize<int[]>(File.ReadAllText(Path.Combine(dir, "relaunch.json")))!;
        Assert.Contains(Process.GetCurrentProcess().SessionId, sessions);

        host.Updating = false;
        using var after = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        Assert.False(after.UpdateInProgress);
    }

    [Fact]
    public async Task FailedInstallerReopensTheInterfaces()
    {
        WriteQuietConfig();
        using var host = StartHost();
        var launched = new List<(string Args, int Session)>();
        host.LaunchInterface = (args, session) => launched.Add((args, session));
        host.RunInstaller = _ => Task.FromResult(1618); // une autre installation est en cours
        using var remote = RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!;
        host.Updating = true;

        await host.InstallAsync("Corral-update.msi");

        Assert.False(host.Updating);
        Assert.Equal(("--minimized", Process.GetCurrentProcess().SessionId), Assert.Single(launched));
        Assert.False(File.Exists(Path.Combine(dir, "relaunch.json")));
    }

    [Fact]
    public void FolderCreatedByAnotherAccountIsSetAside()
    {
        var data = Path.Combine(dir, "Corral");
        Directory.CreateDirectory(Path.Combine(data, "update")); // préparé avant l'installation
        int checks = 0;
        Assert.True(ServiceHost.Secure(data, _ => ++checks > 1)); // l'ancien n'est pas sûr, le nouveau l'est
        Assert.True(Directory.Exists(data));
        Assert.False(Directory.Exists(Path.Combine(data, "update")));
        Assert.Single(Directory.GetDirectories(dir, "Corral.ecarte-*"));
        Assert.True(new DirectoryInfo(data).GetAccessControl().AreAccessRulesProtected);

        Assert.False(ServiceHost.Secure(Path.Combine(dir, "Autre"), _ => false)); // recréé par un autre compte : pas de mise à jour
    }

    [Fact]
    public void PipeNameCannotBeSquatted()
    {
        WriteQuietConfig();
        var other = Path.Combine(dir, "autre");
        Directory.CreateDirectory(other);
        File.Copy(Path.Combine(dir, "config.json"), Path.Combine(other, "config.json"));
        var s = new RuleStore(Path.Combine(dir, "config.json")).Load();
        s.Rules.Add(new Rule { Pattern = "vrai-service.exe" });
        new RuleStore(Path.Combine(dir, "config.json")).Save(s);
        using var host = StartHost();
        using var intruder = new ServiceHost(other, pipe, new PolicySet(), powerApi: new NoPower());
        intruder.Start();
        Thread.Sleep(1500); // il a réessayé au moins une fois
        var remotes = Enumerable.Range(0, 4).Select(_ => RemoteEngine.Connect(Timeout, pipe, requireService: false, mirrorLog: false)!).ToList();
        Assert.All(remotes, r => Assert.Single(r.InitialSettings.Rules)); // aucun client n'arrive chez lui
        remotes.ForEach(r => r.Dispose());
    }

    [Fact]
    public async Task ProtocolRoundTripAndLineLimits()
    {
        var snap = new EngineSnapshot(12.5, false, new[] { new ProcessRow(42, "jeu", 30, 1 << 20, "Jeu", true, @"C:\Jeux\jeu.exe") }, GameMode: true);
        var bytes = Protocol.Encode(new PipeMessage { Type = "snapshot", Snapshot = snap, Text = "film\nen cours" });
        Assert.Equal(1, bytes.Count(b => b == '\n')); // une ligne par message, même avec un saut de ligne dans un texte
        var back = Protocol.Decode(Encoding.UTF8.GetString(bytes).TrimEnd('\n'))!;
        Assert.Equal("film\nen cours", back.Text);
        Assert.Equal(snap.Rows[0], back.Snapshot!.Rows[0]);
        Assert.Null(Protocol.Decode("{pas du json"));

        // Lignes découpées n'importe où
        var stream = new MemoryStream(Encoding.UTF8.GetBytes("un\ndeux\n"));
        var reader = new LineReader(stream);
        Assert.Equal("un", await reader.ReadAsync(default));
        Assert.Equal("deux", await reader.ReadAsync(default));
        Assert.Null(await reader.ReadAsync(default));

        var huge = new LineReader(new MemoryStream(new byte[Protocol.MaxMessage + 100_000]));
        await Assert.ThrowsAnyAsync<InvalidDataException>(() => huge.ReadAsync(default));
    }
}

public class PolicyTests
{
    static string SourceFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    [Fact]
    public void AdmxTemplatesMatchPolicies()
    {
        var root = SourceFile(); // les tests sont compilés ailleurs (--artifacts-path) : on part du fichier source
        while (!File.Exists(Path.Combine(root, "Corral.sln")))
            root = Path.GetDirectoryName(root)!;
        var folder = Path.Combine(root, "packaging", "policies");
        var admx = System.Xml.Linq.XDocument.Load(Path.Combine(folder, "Corral.admx"));
        var valueNames = admx.Descendants().Select(e => (string?)e.Attribute("valueName")).Where(v => v != null).ToHashSet();
        // Chaque valeur lue par Policies.Read a sa stratégie
        foreach (var name in new[] { "LockSettings", "DisableUpdates", "ProBalance", "RulesFile", "DisableProcessTermination", "DisableStartupManager", "ConfigFile", "ConfigPublicKey", "AllowStandardUsers" })
            Assert.Contains(name, valueNames);
        Assert.All(admx.Descendants().Select(e => (string?)e.Attribute("key")).Where(k => k != null), k => Assert.Equal(Policies.KeyPath, k));

        var refs = admx.Descendants().SelectMany(e => e.Attributes())
            .Select(a => System.Text.RegularExpressions.Regex.Match(a.Value, @"^\$\(string\.(\w+)\)$"))
            .Where(m => m.Success).Select(m => m.Groups[1].Value).ToHashSet();
        foreach (var lang in new[] { "fr-FR", "en-US" })
        {
            var adml = System.Xml.Linq.XDocument.Load(Path.Combine(folder, lang, "Corral.adml"));
            var ids = adml.Descendants().Where(e => e.Name.LocalName == "string").Select(e => (string)e.Attribute("id")!).ToHashSet();
            Assert.Empty(refs.Except(ids));
        }
    }

    [Fact]
    public void PoliciesAreReadAndApplied()
    {
        var keyPath = @"Software\CorralTests\Policies_" + Guid.NewGuid().ToString("N");
        var rulesFile = Path.Combine(Path.GetTempPath(), "CorralPolicyRules_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            using (var empty = Registry.CurrentUser.CreateSubKey(keyPath))
                Assert.False(Policies.Read(empty).Any);
            Assert.False(Policies.Read(null).Any);

            RuleStore.ExportRules(new[] { new Rule { Pattern = "impose.exe", Priority = ProcessPriorityClass.High } }, rulesFile);
            PolicySet set;
            using (var key = Registry.CurrentUser.CreateSubKey(keyPath))
            {
                key.SetValue("LockSettings", 1, RegistryValueKind.DWord);
                key.SetValue("DisableUpdates", 1, RegistryValueKind.DWord);
                key.SetValue("ProBalance", 0, RegistryValueKind.DWord);
                key.SetValue("RulesFile", rulesFile);
                key.SetValue("DisableStartupManager", 0, RegistryValueKind.DWord);
                key.SetValue("ConfigPublicKey", "  ");
                set = Policies.Read(key);
            }
            Assert.Equal(new PolicySet(LockSettings: true, DisableUpdates: true, ProBalance: false, RulesFile: rulesFile), set);
            Assert.False(set.HasFleet);

            var s = new Settings();
            s.Rules.Add(new Rule { Pattern = "local.exe" });
            Policies.Apply(s, set);
            Assert.False(s.ProBalance.Enabled);
            Assert.False(s.CheckUpdates);
            Assert.Equal("impose.exe", Assert.Single(s.Rules).Pattern);

            Assert.True(set.Locks("Règles"));
            Assert.True(set.Locks("Mode Jeu"));
            Assert.False(set.Locks("Processus"));
            Assert.False(set.Locks("Démarrage"));
            Assert.True(new PolicySet(DisableStartupManager: true).Locks("Démarrage"));
            Assert.True(new PolicySet(ProBalance: true).Locks("ProBalance"));
            Assert.False(new PolicySet(ProBalance: true).Locks("Règles"));

            // Fichier imposé introuvable : les règles locales sont gardées
            var keep = new Settings();
            keep.Rules.Add(new Rule { Pattern = "local.exe" });
            Policies.Apply(keep, new PolicySet(RulesFile: rulesFile + ".absent"));
            Assert.Equal("local.exe", Assert.Single(keep.Rules).Pattern);

            // Fichier qui ne répond jamais (partage réseau au démarrage du PC) : pas d'attente au-delà du délai
            var slow = "CorralSlowRules_" + Guid.NewGuid().ToString("N");
            using var never = new System.IO.Pipes.NamedPipeServerStream(slow, System.IO.Pipes.PipeDirection.InOut, 1,
                System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
            _ = never.WaitForConnectionAsync();
            var sw = Stopwatch.StartNew();
            Policies.Apply(keep, new PolicySet(RulesFile: @"\\.\pipe\" + slow));
            Assert.True(sw.Elapsed < Policies.RulesFileTimeout + TimeSpan.FromSeconds(5), $"{sw.Elapsed}");
            Assert.Equal("local.exe", Assert.Single(keep.Rules).Pattern);
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false);
            File.Delete(rulesFile);
        }
    }
}
