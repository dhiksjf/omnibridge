using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace OmniBridge.Core.Operations;

public sealed class VisibleWindow
{
    public IntPtr Handle { get; init; }
    public int Pid { get; init; }
    public string Name { get; init; } = "";
    public string Title { get; init; } = "";
}

/// <summary>Win32 helpers for listing, focusing and launching desktop windows.</summary>
public static class AppAutomation
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private const int SwRestore = 9;
    private const int SwShow = 5;
    private const int DwmwaCloaked = 14;

    private static bool IsCloaked(IntPtr hWnd)
    {
        try
        {
            var hr = DwmGetWindowAttribute(hWnd, DwmwaCloaked, out var cloaked, sizeof(int));
            return hr == 0 && cloaked != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Visible top-level windows with a non-empty title.</summary>
    public static List<VisibleWindow> ListVisible()
    {
        var handles = new List<IntPtr>();
        EnumWindows((hWnd, _) =>
        {
            try
            {
                if (!IsWindowVisible(hWnd)) return true;
                if (IsCloaked(hWnd)) return true;
                if (GetWindowTextLength(hWnd) <= 0) return true;
                if (!GetWindowRect(hWnd, out var rect)) return true;
                if (rect.Right - rect.Left <= 0 || rect.Bottom - rect.Top <= 0) return true;
                handles.Add(hWnd);
            }
            catch
            {
                // skip problematic window handles
            }
            return true;
        }, IntPtr.Zero);

        var result = new List<VisibleWindow>();
        foreach (var hWnd in handles)
        {
            var title = WindowTitle(hWnd);
            if (string.IsNullOrWhiteSpace(title)) continue;
            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == 0) continue;
            result.Add(new VisibleWindow
            {
                Handle = hWnd,
                Pid = (int)pid,
                Name = ProcessName((int)pid),
                Title = title,
            });
        }
        return result.OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).ThenBy(w => w.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string WindowTitle(IntPtr hWnd)
    {
        var len = GetWindowTextLength(hWnd);
        if (len <= 0) return "";
        var sb = new StringBuilder(len + 2);
        GetWindowText(hWnd, sb, sb.Capacity);
        return sb.ToString().Trim();
    }

    private static string ProcessName(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch
        {
            return "unknown";
        }
    }

    /// <summary>Find the best matching visible window by pid and/or case-insensitive title substring.</summary>
    public static VisibleWindow? Find(int? pid, string? title)
    {
        var windows = ListVisible();
        if (pid.HasValue) windows = windows.Where(w => w.Pid == pid.Value).ToList();
        if (!string.IsNullOrWhiteSpace(title))
        {
            windows = windows.Where(w => w.Title.Contains(title.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        }
        return windows.FirstOrDefault();
    }

    /// <summary>Bring a window to the foreground. Returns true if it became the foreground window.</summary>
    public static bool Focus(IntPtr hWnd)
    {
        if (!IsWindow(hWnd)) return false;
        if (IsIconic(hWnd)) ShowWindow(hWnd, SwRestore);
        ShowWindow(hWnd, SwShow);

        var foreground = GetForegroundWindow();
        if (foreground == hWnd) return true;

        var currentThread = GetCurrentThreadId();
        var foregroundThread = foreground != IntPtr.Zero ? GetWindowThreadProcessId(foreground, out _) : 0;
        var targetThread = GetWindowThreadProcessId(hWnd, out _);
        var attachedForeground = false;
        var attachedTarget = false;
        try
        {
            if (foregroundThread != 0 && foregroundThread != currentThread)
            {
                attachedForeground = AttachThreadInput(currentThread, foregroundThread, true);
            }
            if (targetThread != 0 && targetThread != currentThread && targetThread != foregroundThread)
            {
                attachedTarget = AttachThreadInput(currentThread, targetThread, true);
            }
            BringWindowToTop(hWnd);
            SetForegroundWindow(hWnd);
        }
        finally
        {
            if (attachedTarget)
            {
                var t = GetWindowThreadProcessId(hWnd, out _);
                if (t != 0) AttachThreadInput(currentThread, t, false);
            }
            if (attachedForeground && foregroundThread != 0)
            {
                AttachThreadInput(currentThread, foregroundThread, false);
            }
        }
        Thread.Sleep(60);
        return GetForegroundWindow() == hWnd;
    }

    /// <summary>Resolve the executable of an allowlisted desktop application.</summary>
    public static string? ResolveExecutable(string application, string workspaceRoot)
    {
        switch (application)
        {
            case "notepad":
                return ResolveOnPath("notepad.exe") ?? Path.Combine(Environment.SystemDirectory, "notepad.exe");
            case "calc":
                return ResolveOnPath("calc.exe") ?? Path.Combine(Environment.SystemDirectory, "calc.exe");
            case "explorer":
                return ResolveOnPath("explorer.exe") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            case "code":
            {
                var candidates = new List<string>();
                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
                if (!string.IsNullOrEmpty(localAppData))
                {
                    candidates.Add(Path.Combine(localAppData, "Programs", "Microsoft VS Code", "Code.exe"));
                }
                if (!string.IsNullOrEmpty(programFiles))
                {
                    candidates.Add(Path.Combine(programFiles, "Microsoft VS Code", "Code.exe"));
                }
                if (!string.IsNullOrEmpty(programFilesX86))
                {
                    candidates.Add(Path.Combine(programFilesX86, "Microsoft VS Code", "Code.exe"));
                }
                var direct = ResolveOnPath("code.exe");
                if (direct != null) candidates.Insert(0, direct);
                foreach (var dir in PathDirectories())
                {
                    foreach (var shim in new[] { "code.cmd", "code.bat", "code" })
                    {
                        if (!File.Exists(Path.Combine(dir, shim))) continue;
                        var parent = Path.GetDirectoryName(dir);
                        if (!string.IsNullOrEmpty(parent))
                        {
                            candidates.Add(Path.Combine(parent, "Code.exe"));
                            candidates.Add(Path.Combine(parent, "code.exe"));
                        }
                        candidates.Add(Path.Combine(dir, "Code.exe"));
                    }
                }
                foreach (var candidate in candidates)
                {
                    try
                    {
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch
                    {
                        // invalid path characters
                    }
                }
                return null;
            }
            default:
                return null;
        }
    }

    private static IEnumerable<string> PathDirectories()
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var entry in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = entry.Trim().Trim('"');
            if (dir.Length > 0) yield return dir;
        }
    }

    private static string? ResolveOnPath(string fileName)
    {
        var direct = Path.Combine(Environment.SystemDirectory, fileName);
        try
        {
            if (File.Exists(direct)) return direct;
        }
        catch
        {
            // ignore
        }
        foreach (var dir in PathDirectories())
        {
            try
            {
                var candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // ignore malformed PATH entries
            }
        }
        return null;
    }
}
