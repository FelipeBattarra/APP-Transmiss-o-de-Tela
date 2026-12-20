using System.IO;
using System.Net;
using Transmissao.App.Streaming;
using Transmissao.Core.Logging;
using Transmissao.Core.Net;
using Transmissao.Core.Security;
using Transmissao.Core.Settings;
using Transmissao.Media;

namespace Transmissao.App.Services;

/// <summary>Serviços do app: identidade, confiança, configurações, servidor e descoberta.</summary>
public sealed class AppHost : IAsyncDisposable
{
    public static AppHost Current { get; private set; } = null!;

    public string DataDirectory { get; }
    public string LogDirectory => Path.Combine(DataDirectory, "logs");
    public SettingsStore Settings { get; }
    public DeviceIdentity Identity { get; }
    public TrustStore Trust { get; }
    public UiPrompts Prompts { get; } = new();
    public StreamServer Server { get; }
    public Discovery Discovery { get; }
    public StreamerSession? Streamer { get; set; }

    private AppHost()
    {
        DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TransmissaoDeTela");
        Directory.CreateDirectory(DataDirectory);
        Log.Initialize(LogDirectory);
        Log.Info($"Iniciando versão {typeof(AppHost).Assembly.GetName().Version} em {Environment.OSVersion}.");

        Settings = new SettingsStore(Path.Combine(DataDirectory, "settings.json"));
        Identity = DeviceIdentity.LoadOrCreate(Path.Combine(DataDirectory, "identity.bin"), new DpapiProtector());
        Trust = new TrustStore(Path.Combine(DataDirectory, "trusted-devices.json"));
        FFmpegLoader.Initialize();

        Server = new StreamServer(Identity, Trust, () => Settings.Current.DeviceName, Prompts, Prompts)
        {
            RequireApproval = Settings.Current.RequireApproval,
        };
        Server.Start(Settings.Current.Port);
        Discovery = new Discovery(Identity.Fingerprint, () => (Settings.Current.DeviceName, Server.Port, Server.IsLive));
        Discovery.Start();
    }

    public static AppHost Initialize() => Current = new AppHost();

    public string LocalName => Settings.Current.DeviceName;

    /// <summary>Procura o endereço atual de um PC pela descoberta (o IP pode mudar).</summary>
    public IPEndPoint ResolveEndpoint(string? fingerprint, IPEndPoint fallback)
    {
        if (fingerprint == null) return fallback;
        var found = Discovery.Devices.FirstOrDefault(d => string.Equals(d.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase));
        return found?.EndPoint ?? fallback;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (Streamer != null) await Streamer.StopAsync("Quem transmitia fechou o app.");
            await Discovery.DisposeAsync();
            await Server.DisposeAsync();
        }
        catch (Exception e)
        {
            Log.Warn("Erro ao encerrar.", e);
        }
        Identity.Dispose();
    }
}
