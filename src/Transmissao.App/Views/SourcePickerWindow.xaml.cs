using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Transmissao.App.Capture;
using Transmissao.App.Services;

namespace Transmissao.App.Views;

public sealed class SourceItem(CaptureTarget target) : ObservableObject
{
    private ImageSource? _thumbnail;
    private bool _isSelected;

    public CaptureTarget Target { get; } = target;
    public string Title => Target.DisplayName;
    public ImageSource? Icon { get; set; }

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (Set(ref _thumbnail, value)) OnPropertyChanged(nameof(IconVisibility));
        }
    }

    public Visibility IconVisibility => Thumbnail == null ? Visibility.Visible : Visibility.Collapsed;

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }
}

public partial class SourcePickerWindow : Window
{
    private const int ThumbWidth = 360;
    private readonly ObservableCollection<SourceItem> _windows = [];
    private readonly ObservableCollection<SourceItem> _monitors = [];
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(2) };
    private SourceItem? _selected;
    private bool _refreshing;

    public CaptureTarget? Selected => _selected?.Target;

    public SourcePickerWindow()
    {
        InitializeComponent();
        WindowHelpers.FitToScreen(this);
        WindowsList.ItemsSource = _windows;
        MonitorsList.ItemsSource = _monitors;
        Loaded += async (_, _) => await RefreshAsync(reloadList: true);
        _refresh.Tick += async (_, _) => await RefreshAsync(reloadList: true);
        _refresh.Start();
        Closed += (_, _) => _refresh.Stop();
    }

    private async Task RefreshAsync(bool reloadList)
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var windowsTab = Tabs.SelectedIndex == 0;
            var list = windowsTab ? _windows : _monitors;
            if (reloadList)
            {
                var targets = await Task.Run(() => windowsTab ? CaptureTarget.EnumerateWindows() : CaptureTarget.EnumerateMonitors());
                Sync(list, targets);
                if (windowsTab) NoWindowsText.Visibility = _windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }

            foreach (var item in list.ToList())
            {
                var target = item.Target;
                var (thumb, icon) = await Task.Run(() => (
                    Thumbnails.Capture(target, ThumbWidth),
                    item.Icon == null && target.Kind == CaptureKind.Window ? Thumbnails.IconForProcess(target.ProcessId) : null));
                item.Thumbnail = thumb;
                if (icon != null) item.Icon = icon;
                if (ReferenceEquals(item, _selected)) PreviewImage.Source = thumb ?? item.Icon;
            }
        }
        finally
        {
            _refreshing = false;
        }
    }

    private void Sync(ObservableCollection<SourceItem> list, List<CaptureTarget> targets)
    {
        var keys = targets.Select(t => t.Handle).ToHashSet();
        foreach (var gone in list.Where(i => !keys.Contains(i.Target.Handle)).ToList())
        {
            list.Remove(gone);
            if (ReferenceEquals(gone, _selected)) Select(null);
        }
        foreach (var t in targets)
        {
            var existing = list.FirstOrDefault(i => i.Target.Handle == t.Handle);
            if (existing == null) list.Add(new SourceItem(t));
        }
    }

    private void Select(SourceItem? item)
    {
        if (_selected != null) _selected.IsSelected = false;
        _selected = item;
        if (item != null) item.IsSelected = true;
        PreviewImage.Source = item?.Thumbnail ?? item?.Icon;
        PreviewHint.Visibility = item == null ? Visibility.Visible : Visibility.Collapsed;
        NextButton.IsEnabled = item != null;
    }

    private void Card_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: SourceItem item })
        {
            Select(item);
            if (e.ClickCount == 2) Next_Click(sender, e);
        }
    }

    private async void Tabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (e.OriginalSource == Tabs && IsLoaded) await RefreshAsync(reloadList: true);
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        if (!_selected.Target.StillExists)
        {
            WindowHelpers.ShowError(this, "Essa janela foi fechada. Escolha outra fonte.");
            return;
        }
        DialogResult = true;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;
}
