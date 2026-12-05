namespace Corral.Core;

/// <summary>
/// NVML vu par la couche d'écriture : codes de retour bruts (0 = succès). Une implémentation lève DllNotFoundException
/// ou EntryPointNotFoundException si la bibliothèque ou une fonction manque. Les tests passent un faux.
/// </summary>
internal interface INvmlControl
{
    uint Init();
    uint Shutdown();
    uint GetCount(out uint count);
    uint GetHandle(uint index, out IntPtr device);
    uint GetTemperature(IntPtr device, out uint tempC);
    uint GetNumFans(IntPtr device, out uint fans);
    uint GetFanSpeed(IntPtr device, uint fan, out uint percent);
    /// <summary>Politique de régulation : 0 = automatique (la carte), 1 = manuelle.</summary>
    uint GetFanControlPolicy(IntPtr device, uint fan, out uint policy);
    uint GetMinMaxFanSpeed(IntPtr device, out uint min, out uint max);
    uint SetFanSpeed(IntPtr device, uint fan, uint percent);
    uint SetDefaultFanSpeed(IntPtr device, uint fan);
}

/// <summary>
/// Ventilateurs de la première carte NVIDIA, par NVML. Ne s'appelle qu'à travers FanIo (délai limite) et FanRegulator.
/// L'origine est constante (D4) : la politique par défaut de la carte ; Restore la rend toujours, quelle que soit la fiche.
/// </summary>
internal sealed class GpuFanDevice : IFanDevice
{
    internal const uint Success = 0, NotSupported = 3, NoPermission = 4;
    const uint PolicyManual = 1;

    readonly INvmlControl _nvml;
    readonly object _sync = new();
    bool _inited;
    IntPtr _device;
    uint _fans;
    int _floor = FanCurves.FloorPercent;

    public GpuFanDevice(INvmlControl nvml) => _nvml = nvml ?? throw new ArgumentNullException(nameof(nvml));

    /// <summary>Plancher appliqué par SetPercent : 20 %, ou plus si la carte annonce un minimum plus haut.</summary>
    public int Floor { get { lock (_sync) return _floor; } }

    public string? Open()
    {
        lock (_sync)
        {
            try
            {
                var why = Attach();
                if (why != null)
                    return why;
                for (uint i = 0; i < _fans; i++)
                {
                    try
                    {
                        // Un autre logiciel (Afterburner…) a déjà mis la carte en manuel : deux pilotes se battraient
                        if (_nvml.GetFanControlPolicy(_device, i, out var policy) == Success && policy == PolicyManual)
                            return "un autre logiciel règle déjà les ventilateurs de la carte";
                    }
                    catch (EntryPointNotFoundException)
                    {
                        Log.Warn("NVML : politique des ventilateurs illisible (pilote ancien), seule la liste des logiciels concurrents protège");
                        break;
                    }
                }
                try
                {
                    if (_nvml.GetMinMaxFanSpeed(_device, out var min, out var max) == Success && min <= 100 && max >= min)
                        _floor = Math.Clamp((int)min, FanCurves.FloorPercent, 100);
                }
                catch (EntryPointNotFoundException) { }
                return null;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return "NVML absent (pilote NVIDIA introuvable)";
            }
        }
    }

    // Initialise NVML et trouve la carte ; motif lisible si ce n'est pas possible. Sous _sync.
    string? Attach()
    {
        if (!_inited)
        {
            if (_nvml.Init() != Success)
                return "NVML ne répond pas";
            _inited = true;
        }
        if (_device != IntPtr.Zero)
            return null;
        if (_nvml.GetCount(out var count) != Success || count == 0)
            return "aucune carte NVIDIA";
        if (_nvml.GetHandle(0, out var device) != Success || device == IntPtr.Zero)
            return "carte NVIDIA illisible";
        if (_nvml.GetNumFans(device, out var fans) != Success || fans == 0)
            return "cette carte n'a pas de ventilateur pilotable";
        _device = device;
        _fans = Math.Min(fans, 16u); // un compte aberrant ne doit pas faire boucler
        return null;
    }

    public IReadOnlyList<FanOrigin>? ReadOrigins()
    {
        lock (_sync)
        {
            if (_device == IntPtr.Zero)
                return null;
            return Enumerable.Range(0, (int)_fans).Select(i => new FanOrigin(FanDeviceKind.Gpu, (byte)i, FanOriginMode.Automatic, 0)).ToArray();
        }
    }

    public FanSample? Sample()
    {
        lock (_sync)
        {
            if (_device == IntPtr.Zero)
                return null;
            double temp = _nvml.GetTemperature(_device, out var t) == Success ? t : double.NaN;
            var speeds = new List<int>();
            for (uint i = 0; i < _fans; i++)
                if (_nvml.GetFanSpeed(_device, i, out var s) == Success)
                    speeds.Add((int)Math.Min(s, 1000u));
            return new FanSample(new[] { temp }, speeds);
        }
    }

    public bool SetPercent(int percent)
    {
        if (percent is < 0 or > 100)
            return false;
        lock (_sync)
        {
            if (_device == IntPtr.Zero)
                return false;
            uint value = (uint)Math.Clamp(percent, _floor, 100); // plancher propre à la couche d'écriture : jamais à l'arrêt
            for (uint i = 0; i < _fans; i++)
            {
                if (_nvml.SetFanSpeed(_device, i, value) is var code and not Success)
                {
                    Log.Warn($"Ventilateurs de la carte : réglage refusé ({Explain(code)})");
                    RestoreAll(); // jamais un ventilateur manuel et l'autre automatique
                    return false;
                }
            }
            return true;
        }
    }

    public bool Restore(IReadOnlyList<FanOrigin>? origins)
    {
        lock (_sync)
        {
            try
            {
                if (Attach() != null)
                    return false;
                return RestoreAll();
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return false;
            }
        }
    }

    // Rend la main à la carte sur tous les ventilateurs (D4) ; vrai seulement si tous ont réussi. Sous _sync.
    bool RestoreAll()
    {
        bool ok = true;
        for (uint i = 0; i < _fans; i++)
            ok &= _nvml.SetDefaultFanSpeed(_device, i) == Success;
        return ok;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (!_inited)
                return;
            _inited = false;
            _device = IntPtr.Zero;
            try { _nvml.Shutdown(); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        }
    }

    /// <summary>Motif lisible d'un refus d'écriture NVML (journal, notification).</summary>
    internal static string Explain(uint code) => code switch
    {
        NoPermission => "droits administrateur manquants",
        NotSupported => "cette carte n'accepte pas le réglage manuel",
        _ => $"erreur NVML {code}",
    };
}
