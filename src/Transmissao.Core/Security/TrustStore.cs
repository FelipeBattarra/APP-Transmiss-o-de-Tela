using System.Text.Json;

namespace Transmissao.Core.Security;

public sealed record TrustedDevice(string Fingerprint, string Name, DateTimeOffset PairedAt);

/// <summary>Lista de dispositivos pareados (certificados fixados).</summary>
public sealed class TrustStore
{
    private readonly string? _path;
    private readonly object _gate = new();
    private readonly Dictionary<string, TrustedDevice> _devices = new(StringComparer.OrdinalIgnoreCase);

    public event Action? Changed;

    public TrustStore(string? path)
    {
        _path = path;
        if (path != null && File.Exists(path))
        {
            try
            {
                var list = JsonSerializer.Deserialize<List<TrustedDevice>>(File.ReadAllText(path)) ?? [];
                foreach (var d in list.Where(d => Fingerprints.IsValid(d.Fingerprint)))
                    _devices[d.Fingerprint] = d;
            }
            catch (Exception e)
            {
                Logging.Log.Error("Não foi possível ler a lista de dispositivos confiáveis.", e);
            }
        }
    }

    public bool IsTrusted(string fingerprint)
    {
        lock (_gate) return _devices.ContainsKey(fingerprint);
    }

    public TrustedDevice? Get(string fingerprint)
    {
        lock (_gate) return _devices.GetValueOrDefault(fingerprint);
    }

    public IReadOnlyList<TrustedDevice> All
    {
        get { lock (_gate) return _devices.Values.OrderBy(d => d.Name).ToList(); }
    }

    public void Add(string fingerprint, string name)
    {
        if (!Fingerprints.IsValid(fingerprint)) throw new ArgumentException("Impressão digital inválida.");
        lock (_gate)
        {
            _devices[fingerprint] = new TrustedDevice(fingerprint, name, DateTimeOffset.Now);
            Save();
        }
        Changed?.Invoke();
    }

    public void Rename(string fingerprint, string name)
    {
        lock (_gate)
        {
            if (!_devices.TryGetValue(fingerprint, out var d) || d.Name == name) return;
            _devices[fingerprint] = d with { Name = name };
            Save();
        }
        Changed?.Invoke();
    }

    public void Remove(string fingerprint)
    {
        lock (_gate)
        {
            if (!_devices.Remove(fingerprint)) return;
            Save();
        }
        Changed?.Invoke();
    }

    private void Save()
    {
        if (_path == null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_devices.Values.ToList(), new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, _path, overwrite: true);
    }
}
