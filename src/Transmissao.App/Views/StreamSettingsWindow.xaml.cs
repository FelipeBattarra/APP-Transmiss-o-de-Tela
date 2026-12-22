using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Transmissao.App.Audio;
using Transmissao.App.Capture;
using Transmissao.App.Services;
using Transmissao.App.Streaming;
using Transmissao.Core.Settings;
using Transmissao.Core.Streaming;

namespace Transmissao.App.Views;

public sealed class AudioAppItem(AudioApp app) : ObservableObject
{
    private bool _isSelected;
    private double _volume = 1;

    public AudioApp App { get; } = app;
    public string DisplayName => App.DisplayName;
    public ImageSource? Icon => App.Icon;
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
    public double Volume { get => _volume; set => Set(ref _volume, value); }
}

public enum SettingsOutcome { Cancel, Back, Start }

public partial class StreamSettingsWindow : Window
{
    private sealed record Choice<T>(string Label, T Value)
    {
        public override string ToString() => Label;
    }

    private readonly CaptureTarget _target;
    private readonly AppSettings _settings;
    private readonly ObservableCollection<AudioAppItem> _apps = [];
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool _loading = true;
    private int _bitrate, _limit;

    public SettingsOutcome Outcome { get; private set; } = SettingsOutcome.Cancel;
    public QualitySettings Quality { get; private set; } = new();
    public AudioSelection Audio { get; private set; } = AudioSelection.Off;
    public bool RequireApproval => ApprovalToggle.IsChecked == true;

    /// <param name="liveEdit">true quando já está ao vivo: o botão vira "Aplicar" e não há "Voltar".</param>
    public StreamSettingsWindow(CaptureTarget target, AppSettings settings, bool liveEdit)
    {
        InitializeComponent();
        WindowHelpers.FitToScreen(this);
        _target = target;
        _settings = settings;
        SourceName.Text = target.DisplayName;
        AppsList.ItemsSource = _apps;
        if (liveEdit)
        {
            StartButton.Content = "Aplicar";
            BackButton.Content = "Cancelar";
        }

        PresetBox.ItemsSource = new[]
        {
            new Choice<QualityPreset>("480", QualityPreset.P480),
            new Choice<QualityPreset>("720", QualityPreset.P720),
            new Choice<QualityPreset>("1080", QualityPreset.P1080),
            new Choice<QualityPreset>("1440", QualityPreset.P1440),
            new Choice<QualityPreset>("Fonte", QualityPreset.Source),
        };
        ResolutionBox.ItemsSource = new[]
        {
            new Choice<int?>("480", 480), new Choice<int?>("720", 720), new Choice<int?>("1080", 1080),
            new Choice<int?>("1440", 1440), new Choice<int?>("Fonte", null),
        };
        FpsBox.ItemsSource = QualitySettings.FpsOptions.Select(f => new Choice<int>(f.ToString(), f)).ToList();
        AudioBitrateBox.ItemsSource = QualitySettings.AudioBitrateOptions.Select(b => new Choice<int>(b.ToString(), b)).ToList();
        AudioModeBox.ItemsSource = new[]
        {
            new Choice<AudioMode>("Aplicativos selecionados", AudioMode.SelectedApps),
            new Choice<AudioMode>("Todo o sistema", AudioMode.AllSystem),
        };

        LoadFrom(settings);
        _loading = false;
        UpdateAudioPanel();

        Loaded += async (_, _) =>
        {
            await RefreshPreviewAsync();
            await LoadAppsAsync();
        };
        _previewTimer.Tick += async (_, _) => await RefreshPreviewAsync();
        _previewTimer.Start();
        Closed += (_, _) => _previewTimer.Stop();
    }

    private void LoadFrom(AppSettings s)
    {
        var q = s.Quality.Normalize();
        PresetBox.SelectedItem = PresetBox.Items.Cast<Choice<QualityPreset>>().First(c => c.Value == q.Preset);
        ApplyQualityToControls(q);
        AudioModeBox.SelectedItem = AudioModeBox.Items.Cast<Choice<AudioMode>>()
            .FirstOrDefault(c => c.Value == s.AudioMode) ?? AudioModeBox.Items[0];
        AudioToggle.IsChecked = s.AudioMode != AudioMode.Off;
        MasterSlider.Value = Math.Clamp(s.MasterVolume, 0, 1);
        MasterText.Text = $"{MasterSlider.Value:P0}";
        ApprovalToggle.IsChecked = s.RequireApproval;
    }

    private void ApplyQualityToControls(QualitySettings q)
    {
        var wasLoading = _loading;
        _loading = true;
        ResolutionBox.SelectedItem = ResolutionBox.Items.Cast<Choice<int?>>().FirstOrDefault(c => c.Value == q.Height)
                                     ?? ResolutionBox.Items.Cast<Choice<int?>>().First(c => c.Value == 720);
        FpsBox.SelectedItem = FpsBox.Items.Cast<Choice<int>>().First(c => c.Value == q.Fps);
        AudioBitrateBox.SelectedItem = AudioBitrateBox.Items.Cast<Choice<int>>().First(c => c.Value == q.AudioBitrateKbps);
        _bitrate = q.VideoBitrateKbps;
        BitrateBox.Text = _bitrate.ToString();
        _limit = q.ViewerLimit;
        LimitBox.Text = _limit.ToString();
        _loading = wasLoading;
    }

    private async Task RefreshPreviewAsync()
    {
        var target = _target;
        var image = await Task.Run(() => Thumbnails.Capture(target, 720));
        if (image != null) Preview.Source = image;
    }

    private async Task LoadAppsAsync()
    {
        RefreshAppsButton.IsEnabled = false;
        var apps = await Task.Run(AudioApps.Enumerate);
        var previouslySelected = _apps.Where(a => a.IsSelected).Select(a => a.App.ProcessName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var saved = _settings.SelectedAudioApps.ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool nothingSaved = saved.Count == 0 && previouslySelected.Count == 0;

        _apps.Clear();
        foreach (var app in apps)
        {
            var name = app.ProcessName;
            bool selected = previouslySelected.Contains(name) || saved.Contains(name)
                            // Primeira vez: marca o próprio app que está sendo transmitido.
                            || (nothingSaved && string.Equals(name, _target.ProcessName, StringComparison.OrdinalIgnoreCase));
            _apps.Add(new AudioAppItem(app)
            {
                IsSelected = selected,
                Volume = _settings.AppVolumes.TryGetValue(name, out var v) ? Math.Clamp(v, 0, 1) : 1,
            });
        }
        NoAppsText.Visibility = _apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshAppsButton.IsEnabled = true;
    }

    private async void RefreshApps_Click(object sender, RoutedEventArgs e) => await LoadAppsAsync();

    private void Preset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || PresetBox.SelectedItem is not Choice<QualityPreset> c) return;
        var q = QualitySettings.FromPreset(c.Value) with
        {
            AudioBitrateKbps = (AudioBitrateBox.SelectedItem as Choice<int>)?.Value ?? 128,
            ViewerLimit = _limit,
        };
        ApplyQualityToControls(q);
    }

    private void Advanced_Changed(object sender, SelectionChangedEventArgs e)
    {
        // Mexer nas opções avançadas não muda a predefinição mostrada (como na referência).
    }

    private void AudioMode_Changed(object sender, SelectionChangedEventArgs e) => UpdateAudioPanel();
    private void AudioToggle_Changed(object sender, RoutedEventArgs e) => UpdateAudioPanel();

    private void UpdateAudioPanel()
    {
        if (_loading) return;
        bool on = AudioToggle.IsChecked == true;
        bool selectedMode = (AudioModeBox.SelectedItem as Choice<AudioMode>)?.Value == AudioMode.SelectedApps;
        AudioPanel.IsEnabled = on;
        AudioPanel.Opacity = on ? 1 : 0.45;
        AudioModeBox.IsEnabled = on;
        AppsArea.Visibility = selectedMode ? Visibility.Visible : Visibility.Collapsed;
        RefreshAppsButton.Visibility = selectedMode ? Visibility.Visible : Visibility.Collapsed;
        AllSystemText.Visibility = selectedMode ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Master_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (MasterText != null) MasterText.Text = $"{MasterSlider.Value:P0}";
    }

    private void AdvancedToggle_Click(object sender, RoutedEventArgs e)
    {
        bool show = AdvancedPanel.Visibility != Visibility.Visible;
        AdvancedPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        Chevron.RenderTransform = show ? null : new RotateTransform(-90, 6, 3);
    }

    private void BitrateMinus_Click(object sender, RoutedEventArgs e) => SetBitrate(_bitrate - QualitySettings.BitrateStep);
    private void BitratePlus_Click(object sender, RoutedEventArgs e) => SetBitrate(_bitrate + QualitySettings.BitrateStep);

    private void BitrateBox_LostFocus(object sender, RoutedEventArgs e) =>
        SetBitrate(int.TryParse(BitrateBox.Text, out var v) ? v : _bitrate);

    private void SetBitrate(int value)
    {
        _bitrate = Math.Clamp(value, QualitySettings.MinVideoBitrate, QualitySettings.MaxVideoBitrate);
        BitrateBox.Text = _bitrate.ToString();
    }

    private void LimitMinus_Click(object sender, RoutedEventArgs e) => SetLimit(_limit - 1);
    private void LimitPlus_Click(object sender, RoutedEventArgs e) => SetLimit(_limit + 1);

    private void SetLimit(int value)
    {
        _limit = Math.Clamp(value, 0, QualitySettings.MaxViewerLimit);
        LimitBox.Text = _limit.ToString();
    }

    private void Start_Click(object sender, RoutedEventArgs e)
    {
        SetBitrate(int.TryParse(BitrateBox.Text, out var v) ? v : _bitrate);
        var preset = (PresetBox.SelectedItem as Choice<QualityPreset>)?.Value ?? QualityPreset.P720;
        Quality = new QualitySettings
        {
            Preset = preset,
            Height = (ResolutionBox.SelectedItem as Choice<int?>)?.Value,
            Fps = (FpsBox.SelectedItem as Choice<int>)?.Value ?? 30,
            VideoBitrateKbps = _bitrate,
            AudioBitrateKbps = (AudioBitrateBox.SelectedItem as Choice<int>)?.Value ?? 128,
            ViewerLimit = _limit,
        }.Normalize();

        var mode = AudioToggle.IsChecked == true
            ? (AudioModeBox.SelectedItem as Choice<AudioMode>)?.Value ?? AudioMode.SelectedApps
            : AudioMode.Off;
        var apps = _apps.Where(a => a.IsSelected)
            .Select(a => new AudioAppSelection(a.App.ProcessName, a.App.ProcessIds, (float)a.Volume))
            .ToList();
        Audio = new AudioSelection(mode, mode == AudioMode.SelectedApps ? apps : [], (float)MasterSlider.Value);

        // Lembra as escolhas para a próxima vez.
        _settings.Quality = Quality;
        _settings.AudioMode = mode == AudioMode.Off ? AudioMode.Off : mode;
        _settings.MasterVolume = (float)MasterSlider.Value;
        _settings.RequireApproval = RequireApproval;
        if (_apps.Count > 0)
            _settings.SelectedAudioApps = _apps.Where(a => a.IsSelected).Select(a => a.App.ProcessName).ToList();
        foreach (var a in _apps) _settings.AppVolumes[a.App.ProcessName] = (float)a.Volume;

        Outcome = SettingsOutcome.Start;
        DialogResult = true;
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        Outcome = SettingsOutcome.Back;
        DialogResult = false;
    }
}
