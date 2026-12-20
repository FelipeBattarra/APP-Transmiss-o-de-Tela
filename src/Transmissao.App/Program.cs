using System.Windows;
using Transmissao.App.Services;
using Transmissao.App.Views;
using Transmissao.Core.Logging;
using Velopack;

namespace Transmissao.App;

public static class Program
{
    [STAThread]
    public static void Main()
    {
        // Precisa ser a primeira coisa: trata instalação/atualização/desinstalação pelo Velopack.
        VelopackApp.Build().Run();

        using var mutex = new Mutex(true, @"Local\TransmissaoDeTela.SingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("O Transmissão de Tela já está aberto.", "Transmissão de Tela", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
