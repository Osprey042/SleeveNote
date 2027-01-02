using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Web.WebView2.Core;

namespace AppleMusicCompanion.Services;

/// <summary>
/// Lightweight rolling file logger and runtime diagnostics helper.
/// Writes daily logs to %LocalAppData%\AppleMusicCompanion\logs\app-YYYYMMDD.log (7-day retention).
/// </summary>
public static class AppLogger
{
    private static readonly object WriteLock = new();
    private static readonly Queue<string> RecentErrors = new();
    private const int MaxRecentErrors = 12;
    private const int RetentionDays = 7;

    public static string LogDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AppleMusicCompanion",
        "logs");

    public static string CurrentLogPath => Path.Combine(LogDirectory, $"app-{DateTime.Now:yyyyMMdd}.log");

    public static string AppVersion { get; } = ReadAppVersion();
    public static string BuildTimestamp { get; } = ReadBuildTimestamp();
    public static string HttpUserAgent => $"SleeveNote/{AppVersion} (https://github.com/Osprey042/SleeveNote; Windows Desktop)";
    public static string? DetectedWebView2Version { get; private set; }

    public static void Initialize()
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);
            CleanupOldLogs();
        }
        catch { }

        DetectedWebView2Version = TryDetectWebView2Version();
        Info("Startup", $"Sleeve Note v{AppVersion} (build {BuildTimestamp}) starting | OS={RuntimeInformation.OSDescription} | .NET={Environment.Version} | WebView2={DetectedWebView2Version ?? "NOT_FOUND"} | Exe={Environment.ProcessPath ?? "unknown"}");
    }

    public static string? TryDetectWebView2Version()
    {
        try
        {
            var ver = CoreWebView2Environment.GetAvailableBrowserVersionString();
            DetectedWebView2Version = string.IsNullOrWhiteSpace(ver) ? null : ver;
            return DetectedWebView2Version;
        }
        catch
        {
            DetectedWebView2Version = null;
            return null;
        }
    }

    public static void Info(string category, string message) => Write("INFO", category, message, null);
    public static void Warn(string category, string message) => Write("WARN", category, message, null);
    public static void Error(string category, string message, Exception? ex = null) => Write("ERROR", category, message, ex);

    private static void Write(string level, string category, string message, Exception? ex)
    {
        var stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff");
        var line = ex == null
            ? $"[{stamp}] [{level}] [{category}] {message}"
            : $"[{stamp}] [{level}] [{category}] {message} | {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}";

        Debug.WriteLine(line);

        lock (WriteLock)
        {
            if (level == "ERROR" || level == "WARN")
            {
                var shortLine = ex == null
                    ? $"[{DateTime.Now:HH:mm:ss}] [{category}] {message}"
                    : $"[{DateTime.Now:HH:mm:ss}] [{category}] {message}: {ex.Message}";
                RecentErrors.Enqueue(shortLine);
                while (RecentErrors.Count > MaxRecentErrors)
                    RecentErrors.Dequeue();
            }

            try
            {
                Directory.CreateDirectory(LogDirectory);
                File.AppendAllText(CurrentLogPath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }
    }

    public static string BuildDiagnosticSummary()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Sleeve Note v{AppVersion} (build {BuildTimestamp})");
        sb.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($".NET: {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"WebView2 Runtime: {DetectedWebView2Version ?? TryDetectWebView2Version() ?? "未检测到"}");
        sb.AppendLine($"Log File: {CurrentLogPath}");
        lock (WriteLock)
        {
            if (RecentErrors.Count > 0)
            {
                sb.AppendLine("--- Recent Warnings / Errors ---");
                foreach (var err in RecentErrors)
                    sb.AppendLine(err);
            }
            else
            {
                sb.AppendLine("Recent Warnings / Errors: None");
            }
        }
        return sb.ToString().TrimEnd();
    }

    public static void OpenLogDirectory()
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);
            OpenFolderInExplorer(LogDirectory);
        }
        catch { }
    }

    public static void OpenFolderInExplorer(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return;
        try
        {
            Directory.CreateDirectory(folderPath);
            // Open the folder path directly via ShellExecuteEx (routes to existing Desktop Explorer via COM without spawning a child explorer.exe)
            Process.Start(new ProcessStartInfo
            {
                FileName = folderPath,
                Verb = "open",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Warn("Shell", $"Failed to open folder '{folderPath}': {ex.Message}");
        }
    }

    public static void SelectFileInExplorer(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            var fullPath = Path.GetFullPath(filePath);
            var dir = Path.GetDirectoryName(fullPath);

            // SHOpenFolderAndSelectItems requires an STA thread and talks directly to the existing Desktop Explorer via COM (never spawns explorer.exe)
            var sta = new Thread(() =>
            {
                IntPtr pidl = IntPtr.Zero;
                try
                {
                    pidl = ILCreateFromPathW(fullPath);
                    if (pidl != IntPtr.Zero)
                    {
                        int hr = SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0);
                        if (hr == 0) return;
                    }
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        OpenFolderInExplorer(dir);
                    }
                }
                catch (Exception ex)
                {
                    Warn("Shell", $"SHOpenFolderAndSelectItems failed for '{fullPath}': {ex.Message}");
                    if (!string.IsNullOrWhiteSpace(dir))
                    {
                        OpenFolderInExplorer(dir);
                    }
                }
                finally
                {
                    if (pidl != IntPtr.Zero) ILFree(pidl);
                }
            })
            {
                IsBackground = true
            };
            sta.SetApartmentState(ApartmentState.STA);
            sta.Start();
        }
        catch (Exception ex)
        {
            Warn("Shell", $"Failed to select file '{filePath}': {ex.Message}");
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ILCreateFromPathW(string pszPath);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    public static void OpenExternalUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                WorkingDirectory = winDir,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Warn("Shell", $"Failed to open URL '{url}': {ex.Message}");
        }
    }

    private static void CleanupOldLogs()
    {
        try
        {
            var cutoff = DateTime.Now.AddDays(-RetentionDays);
            foreach (var file in Directory.EnumerateFiles(LogDirectory, "app-*.log"))
            {
                if (File.GetLastWriteTime(file) < cutoff)
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch { }
    }

    private static string ReadAppVersion()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(AppLogger).Assembly;
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            var plusIdx = infoVer.IndexOf('+');
            return plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
        }
        var ver = asm.GetName().Version;
        return ver != null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "1.0.0";
    }

    private static string ReadBuildTimestamp()
    {
        var asm = Assembly.GetEntryAssembly() ?? typeof(AppLogger).Assembly;
        foreach (var attr in asm.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(attr.Key, "BuildTimestamp", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(attr.Value))
            {
                return attr.Value;
            }
        }

        try
        {
            var loc = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(loc) && File.Exists(loc))
            {
                return File.GetLastWriteTime(loc).ToString("yyyyMMdd-HHmm");
            }
        }
        catch { }

        return "dev";
    }
}
