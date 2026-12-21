using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading.Channels;
using Corral.Core;

namespace Corral.Service;

/// <summary>Une interface connectée au service.</summary>
public sealed class PipeClient : IDisposable
{
    readonly NamedPipeServerStream pipe;
    // Un client lent ne doit jamais bloquer le moteur : au-delà de 64 messages en attente, les plus anciens sont perdus.
    readonly Channel<byte[]> outbox = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });

    public PipeClient(NamedPipeServerStream pipe, int sessionId, string? sid, bool admin)
    {
        this.pipe = pipe;
        SessionId = sessionId;
        Sid = sid;
        IsAdmin = admin;
    }

    public int SessionId { get; }
    /// <summary>Compte administrateur (y compris non élevé sous UAC) : seul autorisé à modifier les réglages par défaut.</summary>
    public bool IsAdmin { get; }
    /// <summary>SID de l'utilisateur (pour sa ruche de registre), ou null s'il n'a pas pu être lu.</summary>
    public string? Sid { get; }
    public SessionState? Session { get; set; }
    public DateTime SessionTime { get; set; }

    public void Send(PipeMessage message) => Send(Protocol.Encode(message));

    internal void Send(byte[] bytes) => outbox.Writer.TryWrite(bytes);

    internal async Task PumpAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var bytes in outbox.Reader.ReadAllAsync(ct))
            {
                await pipe.WriteAsync(bytes, ct);
                await pipe.FlushAsync(ct);
            }
        }
        catch
        {
            Dispose(); // client parti : la boucle de lecture se termine aussi
        }
    }

    internal LineReader Reader() => new(pipe);

    public void Dispose()
    {
        outbox.Writer.TryComplete();
        try { pipe.Dispose(); } catch { }
    }
}

/// <summary>
/// Serveur du pipe nommé. Accès : SYSTEM et administrateurs, plus les utilisateurs connectés localement ou en bureau à distance
/// (INTERACTIVE). Les accès réseau sont refusés et personne d'autre ne peut créer d'instance du pipe.
/// </summary>
public sealed class PipeServer : IDisposable
{
    const int MaxClients = 32;
    /// <summary>Connexions simultanées d'un même compte standard (les administrateurs ne sont pas limités).</summary>
    public const int MaxPerStandardUser = 8;

    readonly string name;
    readonly Func<WindowsIdentity, bool> isAdmin;
    readonly CancellationTokenSource cts = new();
    readonly List<PipeClient> clients = new();
    NamedPipeServerStream? listening;
    bool first;

    /// <param name="firstInstance">Attend son tour si un autre programme a déjà créé le pipe (protection contre l'usurpation).</param>
    /// <param name="isAdmin">Détermine si un client est administrateur (remplaçable par les tests).</param>
    public PipeServer(string name, bool firstInstance = true, Func<WindowsIdentity, bool>? isAdmin = null)
    {
        this.name = name;
        first = firstInstance;
        this.isAdmin = isAdmin ?? IsAdministrator;
    }

    const string AdministratorsSid = "S-1-5-32-544";

    /// <summary>
    /// Membre du groupe Administrateurs. Sous UAC, le jeton non élevé d'un administrateur porte ce groupe en « refus
    /// seulement » : il compte aussi, puisque ce compte peut s'élever lui-même.
    /// </summary>
    public static bool IsAdministrator(WindowsIdentity id) =>
        id.IsSystem
        || new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator)
        || id.Claims.Any(c => c.Type == ClaimTypes.DenyOnlySid && c.Value == AdministratorsSid);

    public event Action<PipeClient>? Connected;
    public event Action<PipeClient, PipeMessage>? Received;

    public List<PipeClient> Clients
    {
        get { lock (clients) return clients.ToList(); }
    }

    /// <summary>
    /// Crée la première instance, puis accepte les clients en arrière-plan. Si un autre programme occupe le nom, le moteur
    /// doit démarrer quand même (les règles s'appliquent sans interface) : on réessaie jusqu'à ce que le nom se libère.
    /// </summary>
    public void Start()
    {
        try { listening = Create(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error(Tr($"Le pipe « {name} » est occupé par un autre programme : interface indisponible, nouvel essai chaque seconde", $"Pipe “{name}” is taken by another program: interface unavailable, retrying every second"), ex);
        }
        _ = Task.Run(AcceptLoop);
    }

    NamedPipeServerStream Create()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        // Le compte du serveur lui-même (SYSTEM pour le service) : il crée les instances suivantes
        using (var self = WindowsIdentity.GetCurrent())
            security.AddAccessRule(new PipeAccessRule(self.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        // Lecture/écriture sans « créer une instance » (le client demande ces droits exacts, voir RemoteEngine.ClientRights)
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), RemoteEngine.ClientRights, AccessControlType.Allow));
        var options = PipeOptions.Asynchronous | (first ? PipeOptions.FirstPipeInstance : 0);
        var created = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, MaxClients, PipeTransmissionMode.Byte, options, 0, 0, security);
        first = false; // seulement après une création réussie : sinon l'essai suivant rejoindrait le pipe d'un autre programme
        return created;
    }

    async Task AcceptLoop()
    {
        while (listening == null)
        {
            try { await Task.Delay(1000, cts.Token); }
            catch (OperationCanceledException) { return; }
            lock (clients)
            {
                if (cts.IsCancellationRequested)
                    return;
                try { listening = Create(); }
                catch { continue; } // déjà signalé par Start
            }
            Log.Info(Tr("Pipe du service disponible : interface de nouveau accessible", "Service pipe available: interface reachable again"));
        }
        while (!cts.IsCancellationRequested)
        {
            try
            {
                var pipe = listening!;
                await pipe.WaitForConnectionAsync(cts.Token);
                lock (clients)
                {
                    if (cts.IsCancellationRequested)
                        break;
                    listening = Create(); // une instance reste toujours à l'écoute : le nom du pipe n'est jamais libéré
                }
                Accept(pipe);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                // Client parti avant l'acceptation (erreur 232) : cette instance est morte, on la remplace
                // (la nouvelle d'abord, pour ne jamais libérer le nom du pipe)
                bool replaced = false;
                lock (clients)
                {
                    if (cts.IsCancellationRequested)
                        break;
                    try
                    {
                        var dead = listening;
                        listening = Create();
                        dead?.Dispose();
                        replaced = true;
                    }
                    catch (Exception create) { Log.Error("Pipe du service", create); }
                }
                if (replaced && ex is IOException)
                    continue;
                Log.Error("Pipe du service", ex);
                try { await Task.Delay(1000, cts.Token); } catch { break; }
            }
        }
    }

    void Accept(NamedPipeServerStream pipe)
    {
        string? sid = null;
        bool admin = false; // identité illisible : traité comme un compte standard
        Exception? failure = null;
        // Thread jetable : un emprunt d'identité resté actif ne doit pas atteindre le pool (journal et moteur en échec sinon).
        // RunAsClient rend pourtant l'identité (RevertToSelf dans un finally, voir ImpersonationTests) : la cause des
        // erreurs 1346 de la 3.1.3 reste inconnue, d'où l'erreur journalisée ci-dessous au lieu d'être avalée.
        var identify = new Thread(() =>
        {
            try
            {
                pipe.RunAsClient(() =>
                {
                    using var id = WindowsIdentity.GetCurrent();
                    sid = id.User?.Value;
                    admin = isAdmin(id);
                });
            }
            catch (Exception ex) { failure = ex; }
        });
        identify.Start();
        identify.Join();
        if (failure != null) // journalisé hors du thread jetable : il peut être resté sous l'identité du client
            Log.WarnLimited("identité", $"Pipe du service : identité du client illisible, traité comme un compte standard ({failure.GetType().Name} : {Log.Reason(failure)})");
        var client = new PipeClient(pipe, Protocol.ClientSession(pipe.SafePipeHandle), sid, admin);
        lock (clients)
        {
            // Un compte standard ne doit pas pouvoir occuper toutes les instances du pipe : plus aucune interface
            // ne pourrait se connecter. Une interface et quelques scripts restent largement possibles.
            if (!admin && clients.Count(c => c.Sid == sid) >= MaxPerStandardUser)
            {
                client.Dispose();
                return;
            }
            clients.Add(client);
        }
        _ = Task.Run(() => client.PumpAsync(cts.Token));
        try { Connected?.Invoke(client); }
        catch (Exception ex) { Log.Error("Connexion d'un client", ex); }
        _ = Task.Run(() => ReadLoop(client));
    }

    async Task ReadLoop(PipeClient client)
    {
        try
        {
            var reader = client.Reader();
            string? line;
            while ((line = await reader.ReadAsync(cts.Token)) != null)
            {
                if (Protocol.Decode(line) is not { } message)
                    continue;
                try { Received?.Invoke(client, message); }
                catch (Exception ex) { Log.Error($"Message « {message.Type} »", ex); }
            }
        }
        catch
        {
            // client parti, ou message trop long : on le déconnecte
        }
        finally
        {
            lock (clients)
                clients.Remove(client);
            client.Dispose();
        }
    }

    public void Broadcast(PipeMessage message, PipeClient? except = null)
    {
        var targets = Clients.Where(c => c != except).ToList();
        if (targets.Count == 0)
            return;
        var bytes = Protocol.Encode(message);
        foreach (var c in targets)
            c.Send(bytes);
    }

    /// <summary>Client de la session affichée à l'écran (sinon le dernier actif), dont l'état récent sert au moteur.</summary>
    public PipeClient? ActiveClient()
    {
        var recent = Clients.Where(c => c.Session != null && DateTime.UtcNow - c.SessionTime < TimeSpan.FromSeconds(5)).ToList();
        int console = Protocol.ConsoleSession;
        return recent.Where(c => c.SessionId == console).MaxBy(c => c.SessionTime) ?? recent.MaxBy(c => c.SessionTime);
    }

    public void Dispose()
    {
        lock (clients)
        {
            cts.Cancel();
            listening?.Dispose();
        }
        foreach (var c in Clients)
            c.Dispose();
    }
}
