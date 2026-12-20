using System.Text.Json;
using System.Text.Json.Serialization;
using Transmissao.Core.Streaming;

namespace Transmissao.Core.Settings;

public sealed class AppSettings
{
    public string DeviceName { get; set; } = Environment.MachineName;
    public int Port { get; set; } = Net.StreamServer.DefaultPort;
    public bool RequireApproval { get; set; }
    public QualitySettings Quality { get; set; } = QualitySettings.FromPreset(QualityPreset.P720);
    public AudioMode AudioMode { get; set; } = AudioMode.SelectedApps;
    /// <summary>Apps de áudio selecionados, pelo nome do processo (ex.: "GenshinImpact").</summary>
    public List<string> SelectedAudioApps { get; set; } = [];
    public Dictionary<string, float> AppVolumes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public float MasterVolume { get; set; } = 1f;
    public float ViewerVolume { get; set; } = 1f;
    /// <summary>Endereços digitados manualmente (IP:porta).</summary>
    public List<string> ManualAddresses { get; set; } = [];
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly object _gate = new();

    public AppSettings Current { get; private set; }

    public SettingsStore(string path)
    {
        _path = path;
        Current = Load();
    }

    private AppSettings Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path), Options);
                if (s != null)
                {
                    s.Quality = (s.Quality ?? QualitySettings.FromPreset(QualityPreset.P720)).Normalize();
                    s.MasterVolume = Math.Clamp(s.MasterVolume, 0f, 2f);
                    s.ViewerVolume = Math.Clamp(s.ViewerVolume, 0f, 1f);
                    s.SelectedAudioApps ??= [];
                    s.AppVolumes = new Dictionary<string, float>(s.AppVolumes ?? [], StringComparer.OrdinalIgnoreCase);
                    s.ManualAddresses ??= [];
                    s.DeviceName = Net.Handshake.Sanitize(s.DeviceName);
                    return s;
                }
            }
        }
        catch (Exception e)
        {
            Logging.Log.Error("Configurações inválidas; usando o padrão.", e);
        }
        return new AppSettings();
    }

    public void Save()
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var tmp = _path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Current, Options));
                File.Move(tmp, _path, overwrite: true);
            }
            catch (Exception e)
            {
                Logging.Log.Error("Não foi possível salvar as configurações.", e);
            }
        }
    }
}
