using System.Diagnostics;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Transmissao.App.Capture;
using Transmissao.App.Services;
using Transmissao.App.Streaming;
using Transmissao.Core.Logging;
using Transmissao.Core.Net;
using Transmissao.Core.Security;

namespace Transmissao.App.Views;

public sealed record DeviceItem(string Name, string Fingerprint, IPEndPoint EndPoint, bool IsLive, bool IsTrusted)
{
    public Visibility LiveVisibility => IsLive ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PairVisibility => IsTrusted ? Visibility.Collapsed : Visibility.Visible;
    public string Details => $"{EndPoint.Address} · {(IsTrusted ? "pareado" : "não pareado")} · ID {Fingerprints.Short(Fingerprint)}";
}

public sealed record ViewerItem(Guid Id, string Name, string Details);

public partial class MainWindow : Window
{
    private readonly AppHost _host;
    private readonly DispatcherTimer _networkCheck = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DispatcherTimer _liveRefresh = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Dictionary<string, ViewerWindow> _viewerWindows = new(StringComparer.OrdinalIgnoreCase);
    private bool _closingConfirmed;

    public MainWindow(AppHost host)
    {
        InitializeComponent();
        WindowHelpers.FitToScreen(this);
        _host = host;
        LocalNameText.Text = host.LocalName;
        LocalIdText.Text = $"ID {Fingerprints.Short(host.Identity.Fingerprint)}";
        VersionText.Text = $"v{typeof(MainWindow).Assembly.GetName().Version?.ToString(3)} · porta {host.Server.Port}";

        host.Discovery.DevicesChanged += () => Dispatcher.InvokeAsync(RefreshDevices);
        host.Trust.Changed += () => Dispatcher.InvokeAsync(RefreshDevices);
        host.Server.ViewersChanged += () => Dispatcher.InvokeAsync(RefreshLive);

        _networkCheck.Tick += (_, _) => CheckNetwork();
        _networkCheck.Start();
        _liveRefresh.Tick += (_, _) => { if (_host.Streamer != null) RefreshLive(); };
        _liveRefresh.Start();
        Loaded += (_, _) =>
        {
            RefreshDevices();
            RefreshLive();
            CheckNetwork();
        };
        Closing += OnClosing;
    }

    // ---------- PCs na rede ----------

    private void RefreshDevices()
    {
        var items = _host.Discovery.Devices
            .Select(d => new DeviceItem(d.Name, d.Fingerprint, d.EndPoint, d.IsLive, _host.Trust.IsTrusted(d.Fingerprint)))
            .OrderByDescending(d => d.IsLive).ThenBy(d => d.Name)
            .ToList();
        DevicesList.ItemsSource = items;
        NoDevicesText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CheckNetwork()
    {
        var publicNets = NetworkInfo.PublicNetworks();
        PublicNetworkBanner.Visibility = publicNets.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (publicNets.Count > 0)
            PublicNetworkText.Text =
                $"A rede \"{string.Join("\", \"", publicNets)}\" está marcada como Pública no Windows. O firewall pode bloquear o app e não é recomendado transmitir em redes públicas. " +
                "Se for a sua rede de casa, mude para Privada em Configurações > Rede e Internet.";
    }

    private async void Watch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DeviceItem d }) return;
        await WatchAsync(d.Name, d.Fingerprint, d.EndPoint);
    }

    private async Task WatchAsync(string name, string? fingerprint, IPEndPoint endpoint)
    {
        // A mesma transmissão só abre uma vez: se já está aberta, traz a janela para a frente.
        var key = fingerprint ?? endpoint.ToString();
        if (_viewerWindows.TryGetValue(key, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var session = new ViewerSession(_host.Identity, _host.Trust, _host.Prompts, _host.LocalName, name, fingerprint,
            () => _host.ResolveEndpoint(fingerprint, endpoint), _host.Settings.Current.ViewerVolume);
        var window = new ViewerWindow(_host, session);
        _viewerWindows[key] = window;
        window.Closed += (_, _) => _viewerWindows.Remove(key);
        window.Show();
        await Task.CompletedTask;
    }

    private async void Pair_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: DeviceItem d } element) return;
        element.IsEnabled = false;
        try
        {
            var hs = await StreamClient.PairAsync(d.EndPoint, d.Fingerprint, _host.LocalName, _host.Identity, _host.Trust, _host.Prompts, CancellationToken.None);
            WindowHelpers.ShowInfo(this, "Pareado", $"Pronto! Este PC e {hs.RemoteName} agora confiam um no outro.");
        }
        catch (PairingRejectedException ex)
        {
            WindowHelpers.ShowError(this, ex.Message);
        }
        catch (Exception ex)
        {
            Log.Warn("Falha ao parear.", ex);
            WindowHelpers.ShowError(this, $"Não foi possível conectar a {d.Name}: {ex.Message}");
        }
        finally
        {
            element.IsEnabled = true;
            RefreshDevices();
        }
    }

    private async void ConnectIp_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new InputDialog("Conectar por IP", "Endereço do outro PC",
            $"Ex.: 192.168.0.15 (porta padrão {StreamServer.DefaultPort}) ou 192.168.0.15:47801. O endereço e a porta aparecem no rodapé do app do outro PC.",
            "", v => TryParseEndpoint(v, out _) ? null : "Endereço inválido.") { Owner = this };
        if (dialog.ShowDialog() != true || !TryParseEndpoint(dialog.Value, out var ep)) return;
        await WatchAsync(ep.Address.ToString(), null, ep);
    }

    private static bool TryParseEndpoint(string text, out IPEndPoint endpoint)
    {
        endpoint = null!;
        if (IPEndPoint.TryParse(text, out var ep) && ep.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            endpoint = ep.Port == 0 ? new IPEndPoint(ep.Address, StreamServer.DefaultPort) : ep;
            return true;
        }
        return false;
    }

    // ---------- Sua transmissão ----------

    private void StartStream_Click(object sender, RoutedEventArgs e)
    {
        while (true)
        {
            var picker = new SourcePickerWindow { Owner = this };
            if (picker.ShowDialog() != true || picker.Selected is not { } target) return;

            var settings = new StreamSettingsWindow(target, _host.Settings.Current, liveEdit: false) { Owner = this };
            settings.ShowDialog();
            if (settings.Outcome == SettingsOutcome.Back) continue;
            if (settings.Outcome != SettingsOutcome.Start) return;

            _host.Settings.Save();
            StartSession(target, settings);
            return;
        }
    }

    private void StartSession(CaptureTarget target, StreamSettingsWindow settings)
    {
        var session = new StreamerSession(_host.Server, target, settings.Quality);
        _host.Server.RequireApproval = settings.RequireApproval;
        session.Faulted += reason => Dispatcher.InvokeAsync(() =>
        {
            if (!ReferenceEquals(_host.Streamer, session)) return;
            _host.Streamer = null;
            _host.Discovery.AnnounceNow();
            RefreshLive();
            WindowHelpers.ShowInfo(this, "Transmissão encerrada", reason);
        });
        try
        {
            session.Start(settings.Audio);
        }
        catch (Exception ex)
        {
            Log.Error("Não foi possível iniciar a transmissão.", ex);
            _ = session.StopAsync();
            WindowHelpers.ShowError(this, $"Não foi possível iniciar a transmissão: {ex.Message}");
            return;
        }
        _host.Streamer = session;
        _host.Discovery.AnnounceNow();
        RefreshLive();
    }

    private void ChangeQuality_Click(object sender, RoutedEventArgs e)
    {
        if (_host.Streamer is not { } session) return;
        var settings = new StreamSettingsWindow(session.Target, _host.Settings.Current, liveEdit: true) { Owner = this };
        if (settings.ShowDialog() != true || settings.Outcome != SettingsOutcome.Start) return;
        _host.Settings.Save();
        _host.Server.RequireApproval = settings.RequireApproval;
        try
        {
            session.ApplyQuality(settings.Quality, settings.Audio);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao alterar a qualidade.", ex);
            WindowHelpers.ShowError(this, $"Não foi possível aplicar: {ex.Message}");
        }
        RefreshLive();
    }

    private async void StopStream_Click(object sender, RoutedEventArgs e) => await StopStreamAsync();

    private async Task StopStreamAsync()
    {
        if (_host.Streamer is not { } session) return;
        _host.Streamer = null;
        await session.StopAsync("Quem estava transmitindo encerrou a transmissão.");
        _host.Discovery.AnnounceNow();
        RefreshLive();
    }

    private void RefreshLive()
    {
        var session = _host.Streamer;
        IdlePanel.Visibility = session == null ? Visibility.Visible : Visibility.Collapsed;
        LivePanel.Visibility = session == null ? Visibility.Collapsed : Visibility.Visible;
        if (session == null) return;

        LiveSourceText.Text = session.Target.DisplayName;
        var q = session.Quality;
        LiveDetailsText.Text = string.Join(" · ", new[]
        {
            session.OutputDescription ?? $"{q.Fps} fps · {q.VideoBitrateKbps} kbps",
            session.EncoderName is { } enc ? $"codificador {enc}" : null,
            session.IsAdapting ? $"rede apertada: usando {session.CurrentBitrateKbps} kbps e {session.CurrentFps} fps agora" : null,
            q.ViewerLimit > 0 ? $"limite {q.ViewerLimit} espectadores" : "sem limite de espectadores",
        }.Where(s => s != null));

        var viewers = _host.Server.Viewers
            .Select(v => new ViewerItem(v.Id, v.Name, $"{v.EndPoint.Address} · desde {v.JoinedAt:HH:mm}"))
            .ToList();
        ViewersList.ItemsSource = viewers;
        ViewersTitle.Text = viewers.Count == 0 ? "Espectadores" : $"Espectadores ({viewers.Count})";
        NoViewersText.Visibility = viewers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

    }

    private void Kick_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ViewerItem v })
            _host.Server.Kick(v.Id, "Quem está transmitindo removeu você.");
    }

    // ---------- Outros ----------

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new InputDialog("Nome deste PC", "Como este PC aparece para os outros", "Até 48 caracteres.",
            _host.LocalName, v => string.IsNullOrWhiteSpace(v) ? "Digite um nome." : null) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        _host.Settings.Current.DeviceName = Handshake.Sanitize(dialog.Value);
        _host.Settings.Save();
        LocalNameText.Text = _host.LocalName;
        _host.Discovery.AnnounceNow();
    }

    private void Trusted_Click(object sender, RoutedEventArgs e) =>
        new TrustedDevicesWindow(_host.Trust) { Owner = this }.ShowDialog();

    private void Logs_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_host.LogDirectory}\"") { UseShellExecute = true });

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_closingConfirmed || _host.Streamer == null) return;
        e.Cancel = true;
        var confirm = new ConfirmDialog("Sair", "Você está ao vivo. Encerrar a transmissão e fechar o app?", "Encerrar e sair", "Continuar") { Owner = this };
        confirm.ShowDialog();
        if (!confirm.Result) return;
        await StopStreamAsync();
        _closingConfirmed = true;
        Close();
    }
}
