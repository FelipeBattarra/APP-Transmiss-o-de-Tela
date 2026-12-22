using System.Windows;

namespace Transmissao.App.Views;

public partial class InputDialog : Window
{
    private readonly Func<string, string?> _validate;

    public string Value => Input.Text.Trim();

    /// <param name="validate">Retorna uma mensagem de erro, ou null se o valor é válido.</param>
    public InputDialog(string title, string prompt, string hint, string initial, Func<string, string?> validate)
    {
        InitializeComponent();
        WindowHelpers.FitToScreen(this);
        Title = title;
        PromptText.Text = prompt;
        HintText.Text = hint;
        Input.Text = initial;
        _validate = validate;
        Loaded += (_, _) =>
        {
            Input.Focus();
            Input.SelectAll();
        };
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var error = _validate(Value);
        if (error != null)
        {
            ErrorText.Text = error;
            return;
        }
        DialogResult = true;
    }
}
