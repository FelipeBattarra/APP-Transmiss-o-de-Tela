using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Transmissao.App.Interop;

namespace Transmissao.App.Capture;

/// <summary>
/// Miniaturas por GDI (PrintWindow / BitBlt). Não usa a captura WGC para não acender
/// a borda amarela em todas as janelas no Windows 10.
/// </summary>
public static class Thumbnails
{
    public static BitmapSource? Capture(CaptureTarget target, int maxWidth)
    {
        try
        {
            return target.Kind == CaptureKind.Window ? CaptureWindow(target.Handle, maxWidth) : CaptureMonitor(target, maxWidth);
        }
        catch
        {
            return null;
        }
    }

    private static BitmapSource? CaptureWindow(IntPtr hwnd, int maxWidth)
    {
        if (!Native.IsWindow(hwnd) || Native.IsIconic(hwnd)) return null;
        if (!Native.GetWindowRect(hwnd, out var r) || r.Width <= 0 || r.Height <= 0) return null;
        return CaptureInto(r.Width, r.Height, maxWidth, hdc => Native.PrintWindow(hwnd, hdc, Native.PW_RENDERFULLCONTENT));
    }

    private static BitmapSource? CaptureMonitor(CaptureTarget target, int maxWidth)
    {
        if (target.MonitorBounds() is not { } r) return null;
        var screen = Native.GetDC(IntPtr.Zero);
        try
        {
            return CaptureInto(r.Width, r.Height, maxWidth,
                hdc => Native.BitBlt(hdc, 0, 0, r.Width, r.Height, screen, r.Left, r.Top, Native.SRCCOPY | Native.CAPTUREBLT));
        }
        finally
        {
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private static BitmapSource? CaptureInto(int width, int height, int maxWidth, Func<IntPtr, bool> draw)
    {
        var screen = Native.GetDC(IntPtr.Zero);
        var memDc = Native.CreateCompatibleDC(screen);
        Native.ReleaseDC(IntPtr.Zero, screen);
        var bmi = new Native.BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height, // de cima para baixo
            biPlanes = 1,
            biBitCount = 32,
        };
        var dib = Native.CreateDIBSection(memDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero)
        {
            Native.DeleteDC(memDc);
            return null;
        }
        var old = Native.SelectObject(memDc, dib);
        try
        {
            if (!draw(memDc)) return null;
            if (IsBlack(bits, width, height)) return null;
            var full = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, bits, width * height * 4, width * 4);
            double scale = Math.Min(1.0, (double)maxWidth / width);
            BitmapSource result = scale < 1 ? new TransformedBitmap(full, new ScaleTransform(scale, scale)) : full;
            var frozen = new WriteableBitmap(result); // materializa antes de liberar o DIB
            frozen.Freeze();
            return frozen;
        }
        finally
        {
            Native.SelectObject(memDc, old);
            Native.DeleteObject(dib);
            Native.DeleteDC(memDc);
        }
    }

    private static unsafe bool IsBlack(IntPtr bits, int w, int h)
    {
        var p = (uint*)bits;
        int step = Math.Max(1, w * h / 997);
        for (int i = 0; i < w * h; i += step)
            if ((p[i] & 0x00FFFFFF) != 0) return false;
        return true;
    }

    public static ImageSource? IconForProcess(uint pid)
    {
        var path = Native.ProcessImagePath(pid);
        return path == null ? null : IconForFile(path);
    }

    public static ImageSource? IconForFile(string path)
    {
        var info = new Native.SHFILEINFO();
        if (Native.SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<Native.SHFILEINFO>(), Native.SHGFI_ICON | Native.SHGFI_LARGEICON) == IntPtr.Zero
            || info.hIcon == IntPtr.Zero)
            return null;
        try
        {
            var src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(info.hIcon, System.Windows.Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        finally
        {
            Native.DestroyIcon(info.hIcon);
        }
    }
}
