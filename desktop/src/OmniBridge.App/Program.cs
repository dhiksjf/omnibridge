using System.Security.Cryptography;
using System.Text;
using OmniBridge.App.Headless;
using OmniBridge.App.Ui;
using OmniBridge.Core.Agent;

namespace OmniBridge.App;

internal sealed class LaunchOptions
{
    public bool Headless { get; set; }
    public bool StartMinimized { get; set; }
    public bool ShowHelp { get; set; }
    public bool ShowVersion { get; set; }
    public string? ConfigDir { get; set; }
    public string? Relay { get; set; }
    public string? Workspace { get; set; }
    public string? Name { get; set; }
    public string? Error { get; set; }

    public const string HelpText = """
        OmniBridge 1.0.0 - secure AI <-> Windows PC bridge (desktop agent)

        Usage:
          OmniBridge.exe [--minimized] [--config-dir <dir>]
          OmniBridge.exe --headless --config-dir <dir> --relay <url> --workspace <dir> [--name <name>]

        GUI options:
          --minimized            Start hidden in the notification area
          --config-dir <dir>     Config/identity directory (default: %LOCALAPPDATA%\OmniBridge)

        Headless options (automation / CI):
          --headless             Run without UI. Emits "@@OMNI@@ {json}" lines on stdout and accepts
                                 commands on stdin: status, new-pairing-code, approve-pairing <claim_id>,
                                 reject-pairing <claim_id>, approve-task <task_id>, reject-task <task_id>,
                                 sessions, revoke-sessions [session_id], rotate [keep], revoke-credential,
                                 disconnect [keep], reconnect, quit

        Other:
          --version              Print the version and exit
          --help                 Show this help
        """;

    public static LaunchOptions Parse(string[] args)
    {
        var o = new LaunchOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;
            switch (a.ToLowerInvariant())
            {
                case "--headless":
                    o.Headless = true;
                    break;
                case "--minimized":
                case "--tray":
                case "--background":
                    o.StartMinimized = true;
                    break;
                case "--version":
                case "-v":
                    o.ShowVersion = true;
                    break;
                case "--help":
                case "-h":
                case "-?":
                    o.ShowHelp = true;
                    break;
                case "--config-dir":
                {
                    var v = Next();
                    if (string.IsNullOrWhiteSpace(v)) o.Error = "--config-dir requires a directory path";
                    else o.ConfigDir = v;
                    break;
                }
                case "--relay":
                {
                    var v = Next();
                    if (string.IsNullOrWhiteSpace(v)) o.Error = "--relay requires a URL";
                    else o.Relay = v;
                    break;
                }
                case "--workspace":
                {
                    var v = Next();
                    if (string.IsNullOrWhiteSpace(v)) o.Error = "--workspace requires a directory path";
                    else o.Workspace = v;
                    break;
                }
                case "--name":
                {
                    var v = Next();
                    if (string.IsNullOrWhiteSpace(v)) o.Error = "--name requires a value";
                    else o.Name = v;
                    break;
                }
                default:
                    o.Error ??= $"Unknown argument: {a}";
                    break;
            }
        }
        return o;
    }
}

internal static class Program
{
    public const string AppName = "OmniBridge";
    public const string AppVersion = OmniBridgeAgent.AgentVersion;

    /// <summary>Public relay used as the default suggestion in the setup wizard.</summary>
    public const string DefaultRelayUrl = "https://omnibridge-relay-v1-e8cfab1d.cloud.mistral.run";

    public static string DefaultConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OmniBridge");

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(uint dwProcessId);

    /// <summary>Lets a WinExe print to the console it was started from (when stdout is not redirected).</summary>
    private static void TryAttachParentConsole()
    {
        try { AttachConsole(0xFFFFFFFF); } catch { /* no parent console */ }
    }

    [STAThread]
    private static int Main(string[] args)
    {
        var options = LaunchOptions.Parse(args);
        if (options.ShowHelp)
        {
            TryAttachParentConsole();
            WriteLine(LaunchOptions.HelpText);
            return 0;
        }
        if (options.ShowVersion)
        {
            TryAttachParentConsole();
            WriteLine(AppVersion);
            return 0;
        }

        if (options.Headless)
        {
            TryAttachParentConsole();
            if (!string.IsNullOrEmpty(options.Error))
            {
                try { Console.Error.WriteLine(options.Error); } catch { /* no console */ }
                return 2;
            }
            return HeadlessRunner.Run(options.ConfigDir ?? DefaultConfigDirectory, options).GetAwaiter().GetResult();
        }

        if (!string.IsNullOrEmpty(options.Error))
        {
            MessageBox.Show(options.Error + "\n\n" + LaunchOptions.HelpText, AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 2;
        }

        var configDir = options.ConfigDir ?? DefaultConfigDirectory;
        using var mutex = new Mutex(true, MutexName(configDir), out var isFirst);
        if (!isFirst)
        {
            MessageBox.Show("OmniBridge is already running.\nOpen it from the notification area (system tray).", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetDefaultFont(Theme.Base(9.5f));
        try
        {
            using var form = new MainForm(configDir, options);
            Application.Run(form);
        }
        catch (Exception ex)
        {
            MessageBox.Show("OmniBridge failed to start: " + ex.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        return 0;
    }

    private static string MutexName(string configDir)
    {
        string full;
        try { full = Path.GetFullPath(configDir).TrimEnd('\\', '/').ToLowerInvariant(); }
        catch { full = configDir.ToLowerInvariant(); }
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..16];
        return "Local\\OmniBridge-" + hash;
    }

    private static void WriteLine(string text)
    {
        try { Console.WriteLine(text); } catch { /* no console attached */ }
    }
}
