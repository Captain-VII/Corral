using System.Text.Json;
using System.Text.Json.Serialization;
using Corral.Models;

namespace Corral.Core;

public sealed class RuleStore : ISettingsStore
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public RuleStore(string filePath) => FilePath = filePath;

    public string FilePath { get; }
    public string ConfigDirectory => Path.GetDirectoryName(FilePath)!;

    const int ReadAttempts = 5;
    const int ReadDelayMs = 200;
    string BackupPath => FilePath + ".bak";
    bool writeBlocked;
    bool copyFailed;
    bool ignoreLogged;

    /// <summary>Le fichier existait mais n'a pas pu être lu (même après plusieurs essais).</summary>
    public bool Unreadable { get; private set; }
    /// <summary>Les règles viennent de la sauvegarde .bak parce que le fichier principal était illisible.</summary>
    public bool FromBackup { get; private set; }
    /// <summary>Copie horodatée du fichier illisible (nulle si la copie a échoué ou si le fichier se lit).</summary>
    public string? CopyPath { get; private set; }

    /// <summary>
    /// Charge la config. Fichier absent → défaut (normal). Fichier illisible ou verrouillé → nouveaux essais,
    /// puis sauvegarde .bak, puis défaut SANS écriture par-dessus l'original tant que l'utilisateur n'a rien modifié.
    /// </summary>
    public Settings Load()
    {
        Unreadable = FromBackup = writeBlocked = copyFailed = ignoreLogged = false;
        CopyPath = null;
        if (!File.Exists(FilePath))
            return new Settings();
        if (TryRead(FilePath, retry: true) is { } s)
            return s;

        Unreadable = true;
        copyFailed = !TryCopyUnreadable();

        if (File.Exists(BackupPath) && TryRead(BackupPath, retry: false) is { } fromBak)
        {
            FromBackup = true;
            Log.Error($"Configuration illisible, règles reprises de {BackupPath} (copie : {CopyPath})");
            return fromBak;
        }
        writeBlocked = true;
        Log.Error($"Configuration illisible, configuration par défaut utilisée sans écraser le fichier (copie : {CopyPath})");
        return new Settings();
    }

    /// <summary>Garde une copie datée du fichier illisible (ou réutilise une copie identique déjà gardée). Faux si la copie échoue.</summary>
    bool TryCopyUnreadable()
    {
        try
        {
            var bytes = File.ReadAllBytes(FilePath);
            var same = Directory.GetFiles(ConfigDirectory, Path.GetFileName(FilePath) + ".*.bak")
                .FirstOrDefault(f => new FileInfo(f).Length == bytes.Length && File.ReadAllBytes(f).AsSpan().SequenceEqual(bytes));
            if (same == null)
            {
                // Nom unique : deux contenus différents dans la même seconde ne s'écrasent pas
                var stamp = $"{FilePath}.{DateTime.Now:yyyyMMdd-HHmmss}";
                same = stamp + ".bak";
                for (var i = 1; File.Exists(same); i++)
                    same = $"{stamp}-{i}.bak";
                File.WriteAllBytes(same, bytes);
            }
            CopyPath = same;
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Copie du fichier illisible impossible", ex);
            return false;
        }
    }

    Settings? TryRead(string path, bool retry, bool log = true)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Options)
                        ?? throw new JsonException("fichier vide");
                s.Normalize();
                return s;
            }
            catch (IOException) when (retry && attempt < ReadAttempts)
            {
                Thread.Sleep(ReadDelayMs); // verrou passager (antivirus, indexeur)
            }
            catch (Exception ex)
            {
                if (log)
                    Log.Error($"Lecture de {path} impossible", ex);
                return null;
            }
        }
    }

    /// <summary>L'utilisateur a modifié ses réglages : on peut désormais remplacer le fichier illisible (sa copie est gardée).</summary>
    public void ConfirmUserEdit() => writeBlocked = ignoreLogged = false;

    /// <summary>Écriture atomique (fichier temporaire puis remplacement). Sans effet tant que le fichier illisible est protégé.</summary>
    public void Save(Settings settings)
    {
        if (writeBlocked)
        {
            if (!ignoreLogged) // une seule ligne tant que l'état ne change pas
                Log.Info("Enregistrement ignoré : le fichier de configuration illisible n'est pas écrasé");
            ignoreLogged = true;
            return;
        }
        // Verrou levé depuis : on réessaie la copie avant d'écrire
        if (copyFailed && (copyFailed = !TryCopyUnreadable()))
            throw new IOException(Tr("Le fichier des règles est illisible et n'a pas pu être copié : il n'est pas remplacé pour ne rien perdre. Fermez le programme qui le verrouille puis réessayez.",
                "The rules file is unreadable and could not be copied: it is not replaced so nothing is lost. Close the program locking it, then try again."));
        Directory.CreateDirectory(ConfigDirectory);
        // Dernière version lisible gardée en .bak, seulement si le fichier actuel se lit à l'instant (sinon il écraserait une bonne sauvegarde)
        if (File.Exists(FilePath) && TryRead(FilePath, retry: false, log: false) != null)
            try { File.Copy(FilePath, BackupPath, overwrite: true); } catch (Exception ex) { Log.Error("Sauvegarde .bak impossible", ex); }
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Options));
        File.Move(tmp, FilePath, overwrite: true);
        Unreadable = FromBackup = false; // le fichier vient d'être remplacé par une version saine
    }

    sealed class RulesFile
    {
        public string App { get; set; } = "Corral";
        public List<Rule>? Rules { get; set; } // nul si le fichier n'a pas de liste « Rules »
    }

    /// <summary>Export des seules règles (pour sauvegarder ou partager).</summary>
    public static void ExportRules(IEnumerable<Rule> rules, string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(new RulesFile { Rules = rules.ToList() }, Options));

    /// <summary>
    /// Lit un fichier exporté. Lève <see cref="InvalidDataException"/> si le fichier n'est pas un export de règles.
    /// Les règles sans nom sont écartées et les masques d'affinité invalides retirés.
    /// </summary>
    public static List<Rule> ImportRules(string path)
    {
        RulesFile? file;
        try
        {
            file = JsonSerializer.Deserialize<RulesFile>(File.ReadAllText(path), Options);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(Tr("Ce fichier n'est pas un export de règles Corral.", "This file is not a Corral rules export."), ex);
        }
        if (file?.Rules == null)
            throw new InvalidDataException(Tr("Ce fichier ne contient aucune règle.", "This file contains no rules."));
        return Sanitize(file.Rules);
    }

    /// <summary>Règles venues d'un fichier : sans nom écartées, valeurs hors bornes retirées.</summary>
    public static List<Rule> Sanitize(List<Rule> list)
    {
        var rules = list.Where(r => r != null && !string.IsNullOrWhiteSpace(r.Pattern)).ToList();
        foreach (var r in rules)
        {
            r.Pattern = r.Pattern.Trim();
            if (r.AffinityMask is { } m && !RuleMatcher.IsValidAffinity(m, Environment.ProcessorCount))
                r.AffinityMask = null;
            r.UseCpuSets &= r.AffinityMask != null;
            if (r.CpuLimitPercent is < 1 or > 99) r.CpuLimitPercent = null;
            if (r.MemoryLimitMB is < 1) r.MemoryLimitMB = null;
        }
        return rules;
    }

    public static Settings Clone(Settings settings)
    {
        var s = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(settings, Options), Options)!;
        s.Normalize();
        return s;
    }
}
