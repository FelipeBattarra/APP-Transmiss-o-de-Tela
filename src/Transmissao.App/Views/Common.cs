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
    /// <summary>
    /// Faz a janela caber na área útil do monitor (sem ficar atrás da barra de tarefas)
    /// e a centraliza nele. Importante em notebooks com tela pequena ou escala de 125%/150%.
    /// </summary>
    public static void FitToScreen(Window window, double maxFraction = 0.9)
    {
        window.SourceInitialized += (_, _) =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                var source = HwndSource.FromHwnd(hwnd);
                if (source?.CompositionTarget == null) return;

                IntPtr monitor;
                var owner = window.Owner is { IsVisible: true } o ? new WindowInteropHelper(o).Handle : IntPtr.Zero;
                if (owner != IntPtr.Zero)
                    monitor = Native.MonitorFromWindow(owner, Native.MONITOR_DEFAULTTONEAREST);
                else if (Native.GetCursorPos(out var pt))
                    monitor = Native.MonitorFromPoint(pt, Native.MONITOR_DEFAULTTONEAREST);
                else
                    monitor = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);

                var info = new Native.MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFOEX>() };
                if (!Native.GetMonitorInfo(monitor, ref info)) return;

                // Pixels → unidades do WPF, com a escala do monitor.
                var m = source.CompositionTarget.TransformFromDevice;
                var topLeft = m.Transform(new Point(info.rcWork.Left, info.rcWork.Top));
                var bottomRight = m.Transform(new Point(info.rcWork.Right, info.rcWork.Bottom));
                var work = new Rect(topLeft, bottomRight);

                double maxW = Math.Floor(work.Width * maxFraction);
                double maxH = Math.Floor(work.Height * maxFraction);
                window.MinWidth = Math.Min(window.MinWidth, maxW);
                window.MinHeight = Math.Min(window.MinHeight, maxH);

                bool autoW = window.SizeToContent is SizeToContent.Width or SizeToContent.WidthAndHeight;
                bool autoH = window.SizeToContent is SizeToContent.Height or SizeToContent.WidthAndHeight;
                if (autoW) window.MaxWidth = Math.Min(window.MaxWidth, maxW);
                else if (window.Width > maxW) window.Width = maxW;
                if (autoH) window.MaxHeight = Math.Min(window.MaxHeight, maxH);
                else if (window.Height > maxH) window.Height = maxH;

                if (window.WindowState != WindowState.Normal || autoW || autoH) return;
                window.WindowStartupLocation = WindowStartupLocation.Manual;
                window.Left = work.Left + (work.Width - window.Width) / 2;
                window.Top = work.Top + (work.Height - window.Height) / 2;
            }
            catch
            {
                // Se algo falhar aqui, a janela só abre no tamanho padrão.
            }
        };
    }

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
