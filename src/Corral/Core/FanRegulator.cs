namespace Corral.Core;

/// <summary>État du régulateur, pour l'affichage et les tests.</summary>
internal enum FanRegulatorState { Inactive, Active, Released, OutOfService, Refused, Error, Blocked }

/// <summary>État et motif lisible (en français, sans traduction : aucune interface dans ce chantier).</summary>
internal sealed record FanStatus(FanRegulatorState State, string Reason);

/// <summary>
/// Boucle de pilotage des ventilateurs : engage, règle, relâche, restaure. Elle ORDONNE seulement : tout le matériel
/// passe par IFanDevice (via FanIo, délai limite), tout l'état par FanStateStore, toute décision par FanGuard.
/// Fils : Tick et Recover un à la fois (_loop) ; Apply, Suspend, Resume, Release, Dispose peuvent venir d'ailleurs.
/// Aucune écriture matérielle après un Release : chaque Release change d'époque (_epoch), un tick qui a commencé
/// avant abandonne sans écrire, et tout appel à l'appareil, Save et effacement se font sous le même verrou (_hw).
/// shortcut: un appel natif bloqué ne se tue pas ; s'il aboutit après notre Restore, rien ne peut l'annuler
/// (D7 : l'appareil reste « bloqué » jusqu'au redémarrage du service, fan.json restaure au démarrage).
/// </summary>
internal sealed class FanRegulator : IDisposable
{
    /// <summary>Écart toléré (points de %) entre la consigne et la vitesse relue. Mesuré sur RTX 5070 Ti : ±3 une fois stable.</summary>
    internal const int ReadbackToleranceP = 10;

    const int ReadbackDelaySeconds = 5, ReadbackBadTimes = 3;
    static readonly TimeSpan MinWriteGap = TimeSpan.FromSeconds(1);   // D5 : une écriture par seconde au plus
    static readonly TimeSpan ProbeEvery = TimeSpan.FromSeconds(60);
    const string Title = "Corral : ventilateurs";

    sealed class HardwareStuck : Exception { public HardwareStuck() : base("appareil bloqué") { } }
    sealed class HardwareFault : Exception { public HardwareFault(Exception? inner) : base("appel matériel en échec", inner) { } }

    readonly IFanDevice _dev;
    readonly FanStateStore _store;
    readonly Func<bool> _allowed, _disabled;
    readonly Func<DateTime> _now;
    readonly Action<string, string> _notify;
    readonly Func<string?> _probe;
    readonly TimeSpan _limit, _lockWait, _retryDelay;
    readonly FanIo _io = new();          // un FanIo par régulateur : un dépassement bloque tout l'appareil
    readonly FanIo _restoreIo = new();   // la restauration passe même quand _io est bloqué (une seule tentative)

    readonly object _loop = new();       // un seul Tick / Recover à la fois
    readonly object _hw = new();         // appels à l'appareil, Save, effacement : jamais deux à la fois ni après un Release
    readonly object _sync = new();       // la demande de l'utilisateur ; rien de lent dedans

    // Demande (sous _sync)
    FanChoice _choice;
    bool _suspended;
    int _applySeq;

    int _epoch;                          // +1 à chaque Release
    int _disposed;
    long _lastBeat = FanWatchdog.Timestamp();
    volatile FanStatus _status = new(FanRegulatorState.Inactive, "éteint");
    readonly HashSet<string> _reported = new();   // pannes déjà journalisées et notifiées (vidé à chaque tick réussi)

    // État matériel (écrit sous _hw)
    volatile IReadOnlyList<FanOrigin>? _origins;   // la fiche d'origine enregistrée ; null = rien à restaurer
    volatile bool _active;                         // vitesse manuelle posée depuis le dernier Release
    volatile bool _restorePending;                 // une restauration a échoué : à retenter à chaque tick
    int _lastPercent = -1;                         // dernière consigne écrite ; -1 = aucune
    long _lastWriteTicks;                          // 0 = aucune écriture depuis le dernier Release
    int _badReadbacks;
    int _lastGap;                                  // écart relu précédent ; 0 depuis la dernière écriture
    bool _blockedRestoreTried;                     // appareil bloqué : une seule tentative de restauration, jamais deux

    // État de la boucle (fil du tick seulement)
    FanGuard? _guard;
    FanChoice _guardChoice;
    int _seenApply;
    FanStatus? _halt;                    // refus, panne : plus rien jusqu'à un nouvel Apply
    bool _opened;
    int _floor = FanCurves.FloorPercent;   // minimum accepté par l'appareil, lu à l'ouverture
    long _lastProbeTicks;
    string? _conflict;

    /// <param name="hardwareAllowed">Porte C1 : vrai seulement dans le service installé.</param>
    /// <param name="disabledByPolicy">Stratégie de groupe, lue à chaque tick (C14).</param>
    /// <param name="now">Horloge injectée (écritures, sonde, relecture).</param>
    /// <param name="notify">(titre, message) à l'utilisateur.</param>
    /// <param name="conflictProbe">Motif lisible si un autre logiciel pilote les ventilateurs, sinon null.</param>
    public FanRegulator(IFanDevice device, FanStateStore store, Func<bool> hardwareAllowed, Func<bool> disabledByPolicy,
        Func<DateTime> now, Action<string, string> notify, Func<string?> conflictProbe,
        TimeSpan? callLimit = null, TimeSpan? restoreRetryDelay = null)
    {
        _dev = device ?? throw new ArgumentNullException(nameof(device));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _allowed = hardwareAllowed ?? throw new ArgumentNullException(nameof(hardwareAllowed));
        _disabled = disabledByPolicy ?? throw new ArgumentNullException(nameof(disabledByPolicy));
        _now = now ?? throw new ArgumentNullException(nameof(now));
        _notify = notify ?? throw new ArgumentNullException(nameof(notify));
        _probe = conflictProbe ?? throw new ArgumentNullException(nameof(conflictProbe));
        _limit = callLimit ?? TimeSpan.FromSeconds(2);
        if (_limit <= TimeSpan.Zero || _limit > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(callLimit));
        _lockWait = _limit * 2;
        _retryDelay = restoreRetryDelay ?? TimeSpan.FromSeconds(1);
    }

    /// <summary>Dernier tick terminé, en ticks de FanWatchdog.Timestamp(). N'avance que dans Tick : jamais depuis l'extérieur.</summary>
    public long LastBeat => Interlocked.Read(ref _lastBeat);

    public FanStatus Status => _status;

    /// <summary>Le choix en cours (Off tant que personne ne l'a demandé, et après tout relâchement définitif).</summary>
    public FanChoice Choice { get { lock (_sync) return _choice; } }

    bool Blocked => _io.Stuck || _restoreIo.Stuck;

    // ---------------------------------------------------------------- demandes

    /// <summary>Enregistre la demande, sans toucher au matériel : c'est le tick qui agit (C5). Une valeur inconnue vaut Off.</summary>
    public void Apply(FanChoice choice)
    {
        if (!Enum.IsDefined(choice)) choice = FanChoice.Off;
        lock (_sync) { _choice = choice; _applySeq++; }
    }

    /// <summary>Mise en veille : rend la main. Le choix est gardé ; Resume relira l'origine au tick suivant.</summary>
    public void Suspend()
    {
        lock (_sync) _suspended = true;
        ReleaseCore("mise en veille", keepRecord: false);
        SetStatus(FanRegulatorState.Released, "en veille");
    }

    public void Resume()
    {
        lock (_sync) _suspended = false;   // la fiche a été effacée par Suspend : le prochain tick relit l'origine
    }

    /// <summary>Rend la main et éteint le choix : il faut un nouvel Apply pour repartir. Bloque jusqu'à la restauration.</summary>
    public void Release(string motif)
    {
        lock (_sync) _choice = FanChoice.Off;
        ReleaseCore(motif, keepRecord: false);
        SetStatus(FanRegulatorState.Released, "rendu : " + Cut(motif));
    }

    /// <summary>
    /// Comme Release mais sans attendre : à brancher sur le surveillant (onStall ne doit jamais attendre la boucle).
    /// L'époque change tout de suite, donc un tick bloqué qui reprend plus tard n'écrira plus rien.
    /// </summary>
    public Task ReleaseAsync(string motif)
    {
        lock (_sync) _choice = FanChoice.Off;
        Interlocked.Increment(ref _epoch);
        return Task.Factory.StartNew(() => Release(motif), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Restaure puis ferme l'appareil. Rappelable : une seule restauration, avant le Dispose de l'appareil.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        lock (_sync) _choice = FanChoice.Off;
        ReleaseCore("arrêt du service", keepRecord: false);
        // On ne ferme pas un appareil qu'un tick utilise encore, ni un appareil bloqué : on laisserait le fil natif sans sol.
        bool free = Monitor.TryEnter(_loop, _lockWait);
        try
        {
            if (free && !Blocked)
                new FanIo().Call(() => { _dev.Dispose(); return true; }, _limit);
        }
        finally { if (free) Monitor.Exit(_loop); }
        SetStatus(FanRegulatorState.Inactive, "arrêté");
    }

    // ---------------------------------------------------------------- démarrage

    /// <summary>
    /// À appeler avant tout : une fiche d'origine sur disque = arrêt brutal, on restaure puis on efface la fiche.
    /// Fichier illisible = Restore(null). Dans les deux cas le choix reste Off (D6 : pas de réengagement).
    /// </summary>
    public void Recover()
    {
        lock (_loop)
        {
            try { RecoverCore(); }
            catch (Exception ex) { Report("recover-exception", "Reprise après arrêt anormal en échec : " + Describe(ex)); }
            lock (_sync) _choice = FanChoice.Off;
        }
    }

    void RecoverCore()
    {
        var load = _store.Load();
        if (load.Status == FanStateStatus.Absent) return;
        if (!Safe(_allowed, false)) { SetStatus(FanRegulatorState.OutOfService, "hors du service installé"); return; }   // la fiche reste

        var origins = load.Status == FanStateStatus.Ok ? load.State!.Origins : null;
        bool ok = false;
        for (int i = 0; i < 3 && !ok && !Blocked; i++)
        {
            if (i > 0) Thread.Sleep(_retryDelay);
            ok = TryRestore(origins);
        }
        // Le fichier ne disparaît que si la restauration est confirmée ; sinon il reste et le tick réessaie, sans rien engager avant.
        if (ok) _store.ClearIfRestored(true);
        else { _origins = origins; _restorePending = !Blocked; }

        if (!ok) Report("recover", "Corral n'a pas pu rendre la main aux ventilateurs après un arrêt anormal ; nouvel essai au prochain démarrage.");
        else if (load.Status == FanStateStatus.Corrupt) Report("recover-corrupt", "La fiche des ventilateurs était illisible : ventilateurs rendus à la carte (mode par défaut).");
        else Log.Info("Ventilateurs rendus à la carte après un arrêt anormal.");
        SetStatus(FanRegulatorState.Inactive, ok ? "éteint (ventilateurs restaurés au démarrage)" : "éteint (restauration à refaire)");
    }

    // ---------------------------------------------------------------- la boucle

    /// <summary>Un passage de la boucle. Toute exception est attrapée ; LastBeat avance quand le tick est terminé, et seulement ici.</summary>
    public void Tick()
    {
        lock (_loop)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try { TickCore(); }
            catch (HardwareStuck) { Guarded(OnBlocked); }
            catch (Exception ex) { Guarded(() => Fail(Describe(ex is HardwareFault { InnerException: { } inner } ? inner : ex))); }
            finally { Interlocked.Exchange(ref _lastBeat, FanWatchdog.Timestamp()); }
        }
    }

    void TickCore()
    {
        var now = _now();
        // L'époque AVANT le choix : un Release qui passe ensuite (il éteint le choix puis change d'époque) annule ce tick.
        int ep = Volatile.Read(ref _epoch);
        FanChoice choice; bool suspended; int seq;
        lock (_sync) { choice = _choice; suspended = _suspended; seq = _applySeq; }
        if (seq != _seenApply) { _seenApply = seq; _halt = null; }   // un nouvel Apply rouvre ce qu'un refus avait fermé

        if (Blocked) { SetStatus(FanRegulatorState.Blocked, BlockedText); return; }

        // Une restauration qui avait échoué se retente avant tout, et le tick s'arrête là (D5 : un appel par tick).
        if (_restorePending)
        {
            ReleaseCore("restauration en attente", keepRecord: false);
            SetStatus(FanRegulatorState.Released, _restorePending ? "restauration impossible, nouvel essai au prochain tick" : "rendu à la carte");
            return;
        }

        if (!Safe(_allowed, false))   // C1 : hors du service installé, aucun appel matériel
        {
            if (_origins != null) ReleaseCore("hors du service", keepRecord: false);
            SetStatus(FanRegulatorState.OutOfService, "hors du service installé : pilotage refusé");
            return;
        }
        if (Safe(_disabled, true))    // C14 : lue à chaque tick ; erreur de lecture = désactivé
        {
            ReleaseCore("stratégie de groupe", keepRecord: false);
            lock (_sync) _choice = FanChoice.Off;
            SetStatus(FanRegulatorState.Released, "désactivé par la stratégie de groupe");
            return;
        }
        if (choice == FanChoice.Off)  // D13 : fonction inutilisée = aucun appel matériel, sauf pour restaurer une fiche
        {
            if (_origins != null) ReleaseCore("choix éteint", keepRecord: false);
            SetStatus(FanRegulatorState.Inactive, "éteint");
            return;
        }
        if (suspended) { SetStatus(FanRegulatorState.Released, "en veille"); return; }
        if (_halt != null) { SetStatus(_halt.State, _halt.Reason); return; }

        var conflict = Conflict(now);   // C13 : un autre logiciel pilote les ventilateurs
        if (conflict != null)
        {
            if (_origins != null) ReleaseCore("conflit", keepRecord: false);
            SetStatus(FanRegulatorState.Released, "conflit : " + conflict);
            Report("conflit:" + conflict, "Corral ne règle pas les ventilateurs : " + conflict);
            return;
        }

        if (_guard == null || _guardChoice != choice) { _guard = new FanGuard(ToPreset(choice)); _guardChoice = choice; }
        if (!_opened)
        {
            var refusal = Hw<string?>(_dev.Open);
            if (refusal != null) { Halt(FanRegulatorState.Refused, "refusé : " + Cut(refusal)); return; }
            _opened = true;
            _floor = Math.Clamp(Hw<int>(() => _dev.Floor), FanCurves.FloorPercent, 100);
        }

        var sample = Hw<FanSample?>(_dev.Sample);
        var decision = _guard.Decide(Readings(sample));
        if (_active && sample != null && ReadbackFailed(sample, now)) return;

        if (decision.Percent is not int wanted)   // capteur perdu : on rend la main, la fiche reste (reprise sans nouvelle origine)
        {
            if (_active) { ReleaseCore("capteur perdu", keepRecord: true); Report("capteur", "Capteur de température perdu : Corral rend la main aux ventilateurs."); }
            SetStatus(FanRegulatorState.Released, "capteur de température perdu");
            return;
        }
        // Jamais sous le plancher, ni sous le minimum de la carte (30 % sur une RTX 5070 Ti) : sinon la relecture s'écarte.
        int target = Math.Clamp(wanted, _floor, 100);

        if (_origins == null)   // première fois : origine relue, fiche sur disque, et SEULEMENT ALORS une écriture
        {
            var (step, why) = Engage(choice, ep);
            if (step == Step.Refused) { Halt(FanRegulatorState.Refused, "refusé : " + why); return; }
            if (step == Step.Aborted) return;
        }

        if (target != Volatile.Read(ref _lastPercent) && WriteGapElapsed(now))   // C6 : seulement si la valeur change
        {
            var (step, why) = Write(target, ep, now);
            if (step == Step.Refused) { Fail(why); return; }
            if (step == Step.Aborted) return;
        }

        if (Volatile.Read(ref _epoch) != ep) return;   // un Release a eu lieu pendant le tick : son statut prime
        lock (_reported) _reported.Clear();
        SetStatus(FanRegulatorState.Active, $"actif : {target} %");
    }

    enum Step { Done, Aborted, Refused }

    (Step, string) Engage(FanChoice choice, int ep)
    {
        var read = Hw<IReadOnlyList<FanOrigin>?>(_dev.ReadOrigins);
        if (read is null || read.Count == 0) return (Step.Refused, "origine des ventilateurs illisible");
        var origins = read.ToArray();   // copie : l'appareil ne doit pas pouvoir modifier la fiche après coup
        lock (_hw)
        {
            if (Volatile.Read(ref _epoch) != ep) return (Step.Aborted, "");
            if (!_store.Save(new FanState(choice, origins))) return (Step.Refused, "fiche d'origine impossible à enregistrer");
            _origins = origins;
        }
        return (Step.Done, "");
    }

    (Step, string) Write(int target, int ep, DateTime now)
    {
        lock (_hw)
        {
            if (Volatile.Read(ref _epoch) != ep) return (Step.Aborted, "");   // Release passé entre-temps : plus aucune écriture
            if (!Hw<bool>(() => _dev.SetPercent(target))) return (Step.Refused, "écriture refusée par l'appareil");
            Volatile.Write(ref _lastPercent, target);
            Interlocked.Exchange(ref _lastWriteTicks, now.Ticks);
            _badReadbacks = _lastGap = 0;
            _active = true;
        }
        return (Step.Done, "");
    }

    bool WriteGapElapsed(DateTime now)
    {
        long last = Interlocked.Read(ref _lastWriteTicks);
        if (last == 0) return true;
        var elapsed = now - new DateTime(last);
        return elapsed < TimeSpan.Zero || elapsed >= MinWriteGap;   // horloge reculée : on n'attend pas des heures
    }

    // Sonde au démarrage puis toutes les 60 s ; un échec de la sonde vaut un conflit (dans le doute, on n'écrit pas).
    string? Conflict(DateTime now)
    {
        if (_lastProbeTicks != 0)
        {
            var elapsed = now - new DateTime(_lastProbeTicks);
            if (elapsed >= TimeSpan.Zero && elapsed < ProbeEvery) return _conflict;
        }
        _lastProbeTicks = now.Ticks;
        try { _conflict = _probe() is { Length: > 0 } m ? Cut(m) : null; }
        catch (Exception ex) { _conflict = "détection des logiciels concurrents impossible (" + ex.GetType().Name + ")"; }
        return _conflict;
    }

    // Relecture (C13) : 5 s après une écriture, trois écarts de suite = un autre logiciel règle aussi : on rend la main.
    // shortcut: la relecture attend 5 s sans écriture ; une courbe qui bouge à chaque tick ne se relit pas.
    bool ReadbackFailed(FanSample sample, DateTime now)
    {
        long written = Interlocked.Read(ref _lastWriteTicks);
        int want = Volatile.Read(ref _lastPercent);
        if (written == 0 || want < 0 || sample.FanPercents.Count == 0) return false;
        var elapsed = now - new DateTime(written);
        if (elapsed < TimeSpan.Zero) { Interlocked.Exchange(ref _lastWriteTicks, now.Ticks); return false; }
        if (elapsed < TimeSpan.FromSeconds(ReadbackDelaySeconds)) return false;

        // Un écart qui se réduit est une montée en vitesse (32 → 100 % prend plus de 7 s sur une RTX 5070 Ti), pas un rival.
        int gap = sample.FanPercents.Max(p => Math.Abs(p - want));
        bool off = gap > ReadbackToleranceP && gap >= _lastGap;
        _lastGap = gap;
        _badReadbacks = off ? _badReadbacks + 1 : 0;
        if (_badReadbacks < ReadbackBadTimes) return false;

        ReleaseCore("vitesse relue différente de la consigne", keepRecord: false);
        Halt(FanRegulatorState.Released, "rendu : la vitesse relue s'écarte de la consigne (un autre logiciel règle peut-être les ventilateurs)");
        return true;
    }

    // ---------------------------------------------------------------- relâcher

    /// <summary>
    /// Rend la main : un seul chemin pour tous les motifs. Sans fiche, aucun appel matériel. La fiche n'est effacée
    /// que si la restauration est confirmée ; sinon elle reste et le tick réessaie. Ne lève jamais.
    /// </summary>
    void ReleaseCore(string motif, bool keepRecord)
    {
        Interlocked.Increment(ref _epoch);   // un tick commencé avant ne doit plus rien écrire
        bool? restored = null;
        bool locked = Monitor.TryEnter(_hw, _lockWait);   // si un tick tient le verrou trop longtemps (disque), on restaure quand même
        try
        {
            _active = false;
            Volatile.Write(ref _lastPercent, -1);
            Interlocked.Exchange(ref _lastWriteTicks, 0);
            _badReadbacks = _lastGap = 0;
            var origins = _origins;
            if (origins == null && !_restorePending) return;
            if (Blocked && _blockedRestoreTried) return;
            _blockedRestoreTried = Blocked;

            restored = TryRestore(origins);
            if (restored == true && !keepRecord && locked && _store.ClearIfRestored(true)) _origins = null;
            _restorePending = restored != true && !Blocked;   // appareil bloqué : une seule tentative
        }
        catch (Exception ex) { Log.Warn("Relâchement des ventilateurs en échec : " + Describe(ex)); }
        finally { if (locked) Monitor.Exit(_hw); }

        if (restored == null) return;
        Log.Info("Ventilateurs rendus à la carte : " + Cut(motif) + (restored == true ? "" : " (échec, fiche conservée)"));
        if (restored != true) Report("restauration", "Corral n'a pas pu rendre la main aux ventilateurs ; la fiche d'origine est conservée.");
    }

    bool TryRestore(IReadOnlyList<FanOrigin>? origins)
    {
        var r = _restoreIo.Call(() => _dev.Restore(origins), _limit);
        if (r.Status == FanCallStatus.Threw) Report("restauration-exception", "Restauration des ventilateurs en échec : " + Describe(r.Error), alert: false);
        return r.Status == FanCallStatus.Ok && r.Value;
    }

    // ---------------------------------------------------------------- pannes

    const string BlockedText = "bloqué : l'appareil ne répond plus (redémarrer le service)";

    void OnBlocked()
    {
        Report("bloqué", "Ventilateurs bloqués : l'appareil ne répond plus, Corral ne s'en sert plus jusqu'au redémarrage du service.");
        ReleaseCore("appareil bloqué", keepRecord: false);   // la seule tentative de restauration
        SetStatus(FanRegulatorState.Blocked, BlockedText);
    }

    void Fail(string detail)
    {
        ReleaseCore("erreur", keepRecord: false);
        Halt(FanRegulatorState.Error, "erreur : " + detail);
    }

    void Halt(FanRegulatorState state, string text)
    {
        _halt = new FanStatus(state, text);
        SetStatus(state, text);
        Report(text, text);
    }

    // Journalise et notifie une panne UNE fois : la même panne répétée ne recommence pas (remise à zéro au prochain tick réussi).
    void Report(string key, string text, bool alert = true)
    {
        lock (_reported)
            if (_reported.Count >= 32 || !_reported.Add(key)) return;   // déjà dit (ou trop de pannes différentes : on se tait)
        Log.Warn(text);
        if (!alert) return;
        try { _notify(Title, text); }
        catch (Exception ex) { Log.Warn("Notification des ventilateurs en échec : " + Describe(ex)); }
    }

    void Guarded(Action a)
    {
        try { a(); }
        catch (Exception ex) { Log.Warn("Ventilateurs : traitement d'une panne en échec : " + Describe(ex)); }
    }

    // ---------------------------------------------------------------- petits outils

    T Hw<T>(Func<T> f)
    {
        FanCall<T> r;
        lock (_hw) r = _io.Call(f, _limit);   // un seul appelant à la fois : un Release venu d'ailleurs attend (au plus _limit)
        return r.Status switch
        {
            FanCallStatus.Ok => r.Value!,
            FanCallStatus.Threw => throw new HardwareFault(r.Error),
            _ => throw new HardwareStuck(),   // TimedOut ou Refused : l'appareil est bloqué
        };
    }

    void SetStatus(FanRegulatorState state, string text) => _status = new FanStatus(state, text);

    static bool Safe(Func<bool> f, bool onError)
    {
        try { return f(); }
        catch { return onError; }
    }

    static IReadOnlyList<TempReading> Readings(FanSample? s)
    {
        // Une seule carte pour l'instant : seuil GPU. Plusieurs lectures viendront avec la carte mère.
        if (s == null || s.TempsC.Count == 0) return new[] { new TempReading(null, FanCurves.GpuOverheatC) };
        return s.TempsC.Select(t => new TempReading(t, FanCurves.GpuOverheatC)).ToArray();
    }

    static FanPreset ToPreset(FanChoice c) => c switch
    {
        FanChoice.Quiet => FanPreset.Quiet,
        FanChoice.Balanced => FanPreset.Balanced,
        FanChoice.Performance => FanPreset.Performance,
        FanChoice.FullSpeed => FanPreset.FullSpeed,
        _ => throw new ArgumentOutOfRangeException(nameof(c)),
    };

    // Type et message coupé : jamais l'exception entière (une trace de pile n'a rien à faire dans un journal ni une notification).
    static string Describe(Exception? ex) => ex == null ? "erreur inconnue" : ex.GetType().Name + " : " + Cut(ex.Message);

    static string Cut(string s) => s.Length <= 200 ? s : s[..200];
}
