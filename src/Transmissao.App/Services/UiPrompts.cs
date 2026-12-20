using System.Windows;
using Transmissao.App.Views;
using Transmissao.Core.Net;

namespace Transmissao.App.Services;

/// <summary>Perguntas para a pessoa vindas da rede: confirmar código de pareamento e aprovar espectador.</summary>
public sealed class UiPrompts : IPairingPrompt, IJoinApprover
{
    public Task<bool> ConfirmAsync(PairingRequest request, CancellationToken ct) =>
        ShowAsync(() => new PairingDialog(request), ct);

    public Task<bool> ApproveAsync(string viewerName, string fingerprint, CancellationToken ct) =>
        ShowAsync(() => new ConfirmDialog(
            "Novo espectador",
            $"{viewerName} quer assistir à sua transmissão.",
            "Permitir", "Recusar"), ct);

    private static Task<bool> ShowAsync(Func<IResultWindow> create, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Application.Current.Dispatcher.InvokeAsync(() =>
        {
            var window = create();
            var w = (Window)window;
            var owner = Application.Current.MainWindow;
            if (owner is { IsVisible: true } && !ReferenceEquals(owner, w)) w.Owner = owner;
            var reg = ct.Register(() => w.Dispatcher.InvokeAsync(() => { if (w.IsVisible) w.Close(); }));
            w.Closed += (_, _) =>
            {
                reg.Dispose();
                tcs.TrySetResult(window.Result);
            };
            w.Show();
            w.Activate();
            WindowHelpers.Flash(w);
        });
        return tcs.Task;
    }
}
