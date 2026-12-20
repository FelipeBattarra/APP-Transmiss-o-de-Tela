using System.Diagnostics;
using System.Text;
using Transmissao.App.Interop;

namespace Transmissao.App.Capture;

public enum CaptureKind { Window, Monitor }

/// <summary>Algo que pode ser transmitido: uma janela de aplicativo ou uma tela inteira.</summary>
public sealed record CaptureTarget(CaptureKind Kind, IntPtr Handle, string Title, uint ProcessId, string? ProcessName, bool IsPrimary)
{
    public string DisplayName => Kind == CaptureKind.Window ? Title : Title;

    public bool StillExists => Kind == CaptureKind.Monitor || Native.IsWindow(Handle);

    public static List<CaptureTarget> EnumerateWindows()
    {
        var list = new List<CaptureTarget>();
        var shell = Native.GetShellWindow();
        uint self = (uint)Environment.ProcessId;
        Native.EnumWindows((hwnd, _) =>
        {
            if (hwnd == shell || !Native.IsWindowVisible(hwnd)) return true;
            if (Native.GetAncestor(hwnd, Native.GA_ROOTOWNER) != hwnd) return true;
            long style = Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE).ToInt64();
            long ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
            if ((style & Native.WS_CHILD) != 0 || (ex & Native.WS_EX_TOOLWINDOW) != 0) return true;
            if (Native.DwmGetWindowAttribute(hwnd, Native.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;

            int len = Native.GetWindowTextLength(hwnd);
            if (len == 0) return true;
            var sb = new StringBuilder(len + 1);
            Native.GetWindowText(hwnd, sb, sb.Capacity);
            var title = sb.ToString();
            if (string.IsNullOrWhiteSpace(title) || title == "Program Manager") return true;

            Native.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == self) return true;
            string? name = null;
            try { name = Process.GetProcessById((int)pid).ProcessName; } catch { /* processo sumiu */ }
            list.Add(new CaptureTarget(CaptureKind.Window, hwnd, title, pid, name, false));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    public static List<CaptureTarget> EnumerateMonitors()
    {
        var list = new List<CaptureTarget>();
        int index = 0;
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hmon, IntPtr _, ref Native.RECT r, IntPtr _) =>
        {
            index++;
            var info = new Native.MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFOEX>() };
            bool primary = Native.GetMonitorInfo(hmon, ref info) && (info.dwFlags & Native.MONITORINFOF_PRIMARY) != 0;
            var title = $"Tela {index}{(primary ? " (principal)" : "")} · {r.Width}x{r.Height}";
            list.Add(new CaptureTarget(CaptureKind.Monitor, hmon, title, 0, null, primary));
            return true;
        }, IntPtr.Zero);
        return list.OrderByDescending(m => m.IsPrimary).ToList();
    }

    public Native.RECT? MonitorBounds()
    {
        if (Kind != CaptureKind.Monitor) return null;
        var info = new Native.MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFOEX>() };
        return Native.GetMonitorInfo(Handle, ref info) ? info.rcMonitor : null;
    }
}
