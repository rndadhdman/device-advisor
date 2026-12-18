using System.IO;
using System.Text;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// Append-only record of every destructive action any app takes, one line per action, at
/// <c>%LocalAppData%\DeviceAdvisor\actions.log</c>. Never rewritten, never truncated by the app.
/// </summary>
public static class ActionLog
{
    private static readonly object Gate = new();

    /// <summary>Another file to append to instead (the auto-update run as SYSTEM writes into the machine AutoUpdate folder).</summary>
    public static string? FileOverride { get; set; }

    /// <summary>One line: timestamp · app · verb · path · bytes · result.</summary>
    public static void Write(string app, string verb, string path, long bytes, string result)
    {
        var entry = string.Join(" | ",
            Environment.UserName,
            app,
            verb,
            Clean(path),
            bytes >= 0 ? bytes.ToString() : "",
            Clean(result));
        var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " | " + entry;
        // The diagnostic log carries the same line (it has its own timestamp), so a failure can be read in context.
        Log.Info("action", entry);
        try
        {
            lock (Gate)
            {
                if (FileOverride is { Length: > 0 } other)
                {
                    File.AppendAllText(other, line + Environment.NewLine, Encoding.UTF8);
                    return;
                }
                AppPaths.EnsureRoot();
                File.AppendAllText(AppPaths.ActionLogFile, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // The log must never be the reason an action fails.
        }
    }

    /// <summary>The last <paramref name="count"/> lines, newest first (Restore Center / self-test).</summary>
    public static List<string> Tail(int count)
    {
        try
        {
            if (!File.Exists(AppPaths.ActionLogFile)) return new List<string>();
            lock (Gate)
            {
                return File.ReadLines(AppPaths.ActionLogFile).Reverse().Take(count).ToList();
            }
        }
        catch
        {
            return new List<string>();
        }
    }

    public static long Size
    {
        get
        {
            try
            {
                return File.Exists(AppPaths.ActionLogFile) ? new FileInfo(AppPaths.ActionLogFile).Length : 0;
            }
            catch
            {
                return 0;
            }
        }
    }

    private static string Clean(string s) => s.Replace('\r', ' ').Replace('\n', ' ').Replace('|', '/');
}
