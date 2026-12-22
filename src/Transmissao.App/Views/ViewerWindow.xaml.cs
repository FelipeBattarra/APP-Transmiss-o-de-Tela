using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Transmissao.App.Services;
using Transmissao.App.Streaming;
using Transmissao.Core.Net;

namespace Transmissao.App.Views;

public partial class ViewerWindow : Window
{
    private readonly ViewerSession _session;
    private readonly AppHost _host;
    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _hideToolbar = new() { Interval = TimeSpan.FromSeconds(3) };
    private WriteableBitmap? _bitmap;
    private long _shownVersion = -1;
    private bool _fullscreen, _ended;
    private WindowState _prevState;
    private WindowStyle _prevStyle;

    public ViewerWindow(AppHost host, ViewerSession session)
    {
        InitializeComponent();
        WindowHelpers.FitToScreen(this);
        _host = host;
        _session = session;
        Title = $"{session.RemoteName} · Transmissão de Tela";
        TitleText.Text = session.RemoteName;
        VolumeSlider.Value = host.Settings.Current.ViewerVolume;
        StatusText.Text = "Conectando…";

        session.StatusChanged += s => Dispatcher.InvokeAsync(() => ShowStatus(s));
        session.Ended += end => Dispatcher.InvokeAsync(() => OnEnded(end));

        CompositionTarget.Rendering += OnRendering;
        _statsTimer.Tick += (_, _) => UpdateStats();
        _statsTimer.Start();
        _hideToolbar.Tick += (_, _) =>
        {
            _hideToolbar.Stop();
            if (_fullscreen) Toolbar.Visibility = Visibility.Collapsed;
        };
        Closed += async (_, _) =>
        {
            CompositionTarget.Rendering -= OnRendering;
            _statsTimer.Stop();
            _host.Settings.Current.ViewerVolume = (float)VolumeSlider.Value;
            _host.Settings.Save();
            await _session.DisposeAsync();
        };
        session.Start();
    }

    private void ShowStatus(string? status)
    {
        if (_ended) return;
        StatusPanel.Visibility = status == null ? Visibility.Collapsed : Visibility.Visible;
        StatusText.Text = status ?? "";
    }

    private void OnEnded(StreamEnd end)
    {
        _ended = true;
        StatusPanel.Visibility = Visibility.Visible;
        StatusText.Text = end.Reason switch
        {
            EndReason.Kicked => $"Você foi removido da transmissão. {end.Message}",
            EndReason.Ended => $"A transmissão terminou. {end.Message}",
            _ => end.Message,
        };
        CloseButton.Visibility = Visibility.Visible;
        Toolbar.Visibility = Visibility.Visible;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        lock (_session.FrameLock)
        {
            var f = _session.Frame;
            if (f.Version == _shownVersion || f.Width == 0) return;
            _shownVersion = f.Version;
            if (_bitmap == null || _bitmap.PixelWidth != f.Width || _bitmap.PixelHeight != f.Height)
            {
                _bitmap = new WriteableBitmap(f.Width, f.Height, 96, 96, PixelFormats.Bgr32, null);
                Video.Source = _bitmap;
            }
            _bitmap.WritePixels(new Int32Rect(0, 0, f.Width, f.Height), f.Pixels, f.Stride, 0);
        }
        if (!_ended && StatusPanel.Visibility == Visibility.Visible && StatusText.Text == "Conectando…")
            StatusPanel.Visibility = Visibility.Collapsed;
    }

    private void UpdateStats()
    {
        var (bytes, frames) = _session.TakeStats();
        var info = _session.Info;
        var parts = new List<string>();
        if (info != null) parts.Add($"{info.Width}x{info.Height}");
        parts.Add($"{frames} fps");
        parts.Add($"{bytes * 8 / 1000} kbps");
        if (_session.RoundTrip is { } rtt) parts.Add($"ping {rtt.TotalMilliseconds:0} ms");
        StatsText.Text = string.Join(" · ", parts);
        if (_session.RemoteName != TitleText.Text) TitleText.Text = _session.RemoteName;
    }

    private void Volume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_session != null) _session.Volume = (float)VolumeSlider.Value;
    }

    private void ToggleFullscreen()
    {
        if (!_fullscreen)
        {
            _prevState = WindowState;
            _prevStyle = WindowStyle;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Normal; // necessário para cobrir a barra de tarefas
            WindowState = WindowState.Maximized;
            _fullscreen = true;
            _hideToolbar.Start();
        }
        else
        {
            WindowStyle = _prevStyle;
            WindowState = _prevState;
            _fullscreen = false;
            Toolbar.Visibility = Visibility.Visible;
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11) ToggleFullscreen();
        else if (e.Key == Key.Escape && _fullscreen) ToggleFullscreen();
    }

    private void Window_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_fullscreen) return;
        Toolbar.Visibility = Visibility.Visible;
        _hideToolbar.Stop();
        _hideToolbar.Start();
    }

    private void Video_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) ToggleFullscreen();
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
