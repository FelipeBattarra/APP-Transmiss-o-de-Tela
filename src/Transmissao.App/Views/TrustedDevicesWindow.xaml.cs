using System.Windows;
using System.Windows.Controls;
using Transmissao.Core.Security;

namespace Transmissao.App.Views;

public partial class TrustedDevicesWindow : Window
{
    private readonly TrustStore _trust;

    public TrustedDevicesWindow(TrustStore trust)
    {
        InitializeComponent();
        WindowHelpers.FitToScreen(this);
        _trust = trust;
        Refresh();
    }

    private void Refresh()
    {
        var items = _trust.All.Select(d => new
        {
            d.Name,
            d.Fingerprint,
            Details = $"ID {Fingerprints.Short(d.Fingerprint)} · pareado em {d.PairedAt.LocalDateTime:dd/MM/yyyy HH:mm}",
        }).ToList();
        List.ItemsSource = items;
        EmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string fp })
        {
            _trust.Remove(fp);
            Refresh();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
