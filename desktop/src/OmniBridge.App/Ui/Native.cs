using System.Runtime.InteropServices;

namespace OmniBridge.App.Ui;

internal static class Native
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Ask DWM for a dark title bar on Windows 10 1809+ / Windows 11 (best effort).</summary>
    public static void UseDarkTitleBar(Form form)
    {
        try
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;
            var on = 1;
            var hr = DwmSetWindowAttribute(form.Handle, 20, ref on, sizeof(int));
            if (hr != 0) DwmSetWindowAttribute(form.Handle, 19, ref on, sizeof(int));
        }
        catch
        {
            // purely cosmetic
        }
    }

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);
}
