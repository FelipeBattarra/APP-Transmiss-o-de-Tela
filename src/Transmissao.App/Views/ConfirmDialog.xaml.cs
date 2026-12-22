using System.Windows;

namespace Transmissao.App.Views;

public partial class ConfirmDialog : Window, IResultWindow
{
    public bool Result { get; private set; }

    public ConfirmDialog(string title, string message, string yes, string? no)
    {
        InitializeComponent();
        WindowHelpers.FitToScreen(this);
        Title = title;
        MessageText.Text = message;
        YesButton.Content = yes;
        if (no == null) NoButton.Visibility = Visibility.Collapsed;
        else NoButton.Content = no;
    }

    private void Yes_Click(object sender, RoutedEventArgs e)
    {
        Result = true;
        Close();
    }

    private void No_Click(object sender, RoutedEventArgs e) => Close();
}
