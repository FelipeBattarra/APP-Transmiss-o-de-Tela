using System.Windows;
using System.Windows.Threading;
using Transmissao.App.Services;
using Transmissao.App.Views;
using Transmissao.Core.Logging;

namespace Transmissao.App;

public partial class App : Application
{
    private AppHost? _host;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUiException;
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("Exceção não observada em tarefa.", args.Exception);
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error("Erro fatal.", args.ExceptionObject as Exception);

        try
        {
            _host = AppHost.Initialize();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao iniciar.", ex);
            MessageBox.Show($"Não foi possível iniciar o app:\n\n{ex.Message}", "Transmissão de Tela", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        MainWindow = new MainWindow(_host);
        MainWindow.Show();
    }

    private void OnUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Erro na interface.", e.Exception);
        WindowHelpers.ShowError(MainWindow, $"Ocorreu um erro inesperado: {e.Exception.Message}\n\nOs detalhes foram salvos no log.");
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_host != null)
        {
            // Encerra com um tempo máximo para não travar o fechamento.
            Task.Run(async () => await _host.DisposeAsync()).Wait(TimeSpan.FromSeconds(4));
        }
        base.OnExit(e);
    }
}
