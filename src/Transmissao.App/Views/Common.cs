using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Transmissao.App.Interop;

namespace Transmissao.App.Views;

/// <summary>Janela de pergunta com resposta sim/não.</summary>
public interface IResultWindow
{
    bool Result { get; }
}

public static class WindowHelpers
{
    /// <summary>Pisca o ícone na barra de tarefas para chamar a atenção.</summary>
    public static void Flash(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        var info = new Native.FLASHWINFO
        {
            cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Native.FLASHWINFO>(),
            hwnd = hwnd,
            dwFlags = 3 | 12, // FLASHW_ALL | FLASHW_TIMERNOFG
            uCount = 5,
        };
        Native.FlashWindowEx(ref info);
    }

    public static void ShowError(Window? owner, string message) =>
        new ConfirmDialog("Algo deu errado", message, "OK", null) { Owner = owner is { IsVisible: true } ? owner : null }.ShowDialog();

    public static void ShowInfo(Window? owner, string title, string message) =>
        new ConfirmDialog(title, message, "OK", null) { Owner = owner is { IsVisible: true } ? owner : null }.ShowDialog();
}

/// <summary>O "?" com explicação ao passar o mouse.</summary>
public sealed class HelpIcon : Border
{
    public HelpIcon()
    {
        Style = (Style)Application.Current.FindResource("HelpBadge");
        Child = new TextBlock
        {
            Text = "?",
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)Application.Current.FindResource("Muted"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetInitialShowDelay(this, 100);
        VerticalAlignment = VerticalAlignment.Center;
    }
}
