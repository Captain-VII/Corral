using System.Text.Json;

namespace Corral.Core;

/// <summary>État de pilotage rangé dans fan.json : le choix en cours et la fiche d'origine de chaque ventilateur.</summary>
internal sealed record FanState(FanChoice Choice, IReadOnlyList<FanOrigin> Origins);

/// <summary>Absent = pas de fichier. Ok = fiche valide. Corrupt = fichier présent mais illisible ou invalide (jamais une valeur par défaut silencieuse).</summary>
internal enum FanStateStatus { Absent, Ok, Corrupt }

internal readonly record struct FanStateLoad(FanStateStatus Status, FanState? State);

/// <summary>
/// Magasin de fan.json (C9, C15), hors Settings. Écrit AVANT toute écriture matérielle, lisible après un plantage.
/// Le fichier relu du disque n'est pas fiable : chaque champ est validé, et un fichier invalide est « Corrupt ».
/// Le format ne contient que des nombres (aucune chaîne, aucune adresse). Aucune exception ne sort de Load, Save, Clear.
/// Confiance : fan.json n'est fiable que si les droits du dossier ont été posés avec succès (ServiceHost.Secure) ;
/// le service refuse de démarrer la fonction sinon. Le propriétaire du dossier doit être SYSTEM ou les administrateurs.
/// Une fiche valide mais falsifiée ne se détecte pas : la validation borne les valeurs, elle ne prouve pas l'auteur.
/// </summary>
internal sealed class FanStateStore
{
    /// <summary>Taille maximale acceptée à la lecture : une fiche normale tient en moins de 1 Ko.</summary>
    internal const int MaxBytes = 4096;
    internal const int MaxOrigins = 32;
    internal const int MaxIndex = 15;
    const int Version = 1;

    static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };

    readonly string _path;
    readonly string _tmp;
    readonly Action<string>? _trace;

    /// <param name="path">Chemin complet de fan.json ; le dossier est créé s'il manque.</param>
    /// <param name="trace">Réservé aux tests : reçoit « flushed » après la vidange sur disque, « replaced » après le remplacement. Une exception levée ici simule une coupure.</param>
    public FanStateStore(string path, Action<string>? trace = null)
    {
        // Un chemin relatif irait dans le dossier courant du service (System32 ou autre) : refusé.
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Chemin complet requis pour fan.json.", nameof(path));
        _path = path;
        _tmp = path + ".tmp";
        _trace = trace;
    }

    sealed class OriginDto { public int Device { get; set; } public int Index { get; set; } public int Mode { get; set; } public int Value { get; set; } }
    sealed class StateDto { public int Version { get; set; } public int Choice { get; set; } public List<OriginDto>? Origins { get; set; } }

    public FanStateLoad Load()
    {
        try
        {
            if (!File.Exists(_path)) return new(FanStateStatus.Absent, null);
            var bytes = ReadBounded(_path);
            if (bytes == null) return Corrupt("taille hors bornes (vide ou trop gros)");
            var dto = JsonSerializer.Deserialize<StateDto>(bytes, Json);
            return Validate(dto, out var state) ? new(FanStateStatus.Ok, state) : Corrupt("valeurs invalides");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // JSON tronqué, mauvais type, fichier verrouillé ou illisible : « illisible », l'appelant prend l'état le plus sûr.
            return Corrupt("exception " + ex.GetType().Name);
        }
    }

    // On journalise la cause (jamais le contenu du fichier, qui n'est pas fiable) : un Corrupt doit s'expliquer.
    static FanStateLoad Corrupt(string cause)
    {
        Log.Warn("Fiche des ventilateurs illisible (statut Corrupt) : " + cause);
        return new(FanStateStatus.Corrupt, null);
    }

    /// <summary>Écrit l'état de façon atomique (fichier voisin, vidange sur disque, remplacement). Faux, sans lever, si l'état est invalide ou si le disque refuse.</summary>
    public bool Save(FanState state)
    {
        try
        {
            var dto = new StateDto
            {
                Version = Version,
                Choice = (int)state.Choice,
                Origins = state.Origins.Select(o => new OriginDto { Device = (int)o.Device, Index = o.Index, Mode = (int)o.Mode, Value = o.Value }).ToList(),
            };
            // On refuse d'écrire ce que Load refuserait : une fiche vide ou hors bornes ne doit jamais servir de « filet ».
            if (!Validate(dto, out _)) return false;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(dto, Json);

            var dir = Path.GetDirectoryName(Path.GetFullPath(_path))!;
            Directory.CreateDirectory(dir);
            // Delete retire un éventuel lien posé là (sans toucher à sa cible), CreateNew ne suit jamais un lien existant.
            File.Delete(_tmp);
            using (var fs = new FileStream(_tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(true); // sur le disque AVANT de remplacer, et donc avant toute écriture matérielle de l'appelant
            }
            _trace?.Invoke("flushed");
            if (File.Exists(_path)) File.Replace(_tmp, _path, null);
            else File.Move(_tmp, _path);
            _trace?.Invoke("replaced");
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error("Écriture de l'état des ventilateurs", ex);
            // Le voisin n'est supprimé que si fan.json existe encore : si le remplacement a échoué à moitié, il peut être la seule copie.
            try { if (File.Exists(_path)) File.Delete(_tmp); } catch { }
            return false;
        }
    }

    /// <summary>Efface la fiche. Idempotent. Renvoie vrai si le fichier n'existe plus.</summary>
    public bool Clear()
    {
        try
        {
            File.Delete(_path); // ne lève pas si le fichier manque
            return !File.Exists(_path);
        }
        catch (DirectoryNotFoundException)
        {
            return true; // le dossier n'existe pas : il n'y a rien à effacer
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Error("Effacement de l'état des ventilateurs", ex);
            return false;
        }
    }

    /// <summary>Efface la fiche seulement si la restauration est confirmée ; sinon elle reste pour une nouvelle tentative. Vrai si le fichier a disparu.</summary>
    public bool ClearIfRestored(bool restoreConfirmed) => restoreConfirmed ? Clear() : !File.Exists(_path);

    // Lecture bornée : on ne lit jamais plus de MaxBytes + 1 octets, quelle que soit la taille du fichier.
    static byte[]? ReadBounded(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buf = new byte[MaxBytes + 1];
        var n = 0;
        int r;
        while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
        return n is 0 or > MaxBytes ? null : buf.AsSpan(0, n).ToArray();
    }

    static bool Validate(StateDto? dto, out FanState state)
    {
        state = null!;
        if (dto is not { Origins: { Count: > 0 and <= MaxOrigins } list } || dto.Version != Version) return false;
        if (!Enum.IsDefined(typeof(FanChoice), dto.Choice)) return false;
        var origins = new List<FanOrigin>(list.Count);
        foreach (var o in list)
        {
            if (o is null
                || !Enum.IsDefined(typeof(FanDeviceKind), o.Device)
                || !Enum.IsDefined(typeof(FanOriginMode), o.Mode)
                || o.Index is < 0 or > MaxIndex
                || o.Value is < 0 or > 100) return false;
            var origin = new FanOrigin((FanDeviceKind)o.Device, (byte)o.Index, (FanOriginMode)o.Mode, (byte)o.Value);
            if (origins.Any(x => x.Device == origin.Device && x.Index == origin.Index)) return false; // un ventilateur, une seule fiche
            origins.Add(origin);
        }
        state = new FanState((FanChoice)dto.Choice, origins);
        return true;
    }
}
