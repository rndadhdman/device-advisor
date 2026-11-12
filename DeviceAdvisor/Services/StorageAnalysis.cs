using System.Diagnostics;
using System.IO;
using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services;

/// <summary>Cleanup candidates (time-boxed sizing) and an on-demand largest-folders analysis.</summary>
public static class StorageAnalysis
{
    public static List<CleanupItem> CleanupCandidates(bool elevated)
    {
        var windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var systemDrive = Path.GetPathRoot(windir) ?? "C:\\";
        var items = new List<CleanupItem>
        {
            Size(new CleanupItem { Key = "usertemp", Name = "User temporary files", Path = Path.GetTempPath(), Description = "Scratch files left by applications for the signed-in user.", CanClean = true, CleanHint = "Files in use are skipped." }),
            Size(new CleanupItem { Key = "wintemp", Name = "Windows temporary files", Path = Path.Combine(windir, "Temp"), Description = "System-wide scratch files.", CanClean = true, NeedsAdmin = true, CleanHint = "Files in use are skipped." }),
            Size(new CleanupItem { Key = "wuCache", Name = "Windows Update download cache", Path = Path.Combine(windir, "SoftwareDistribution", "Download"), Description = "Downloaded update packages that Windows has already installed.", CanClean = true, NeedsAdmin = true, CleanHint = "The Windows Update service is stopped and restarted around the clean." }),
            Size(new CleanupItem { Key = "prefetch", Name = "Prefetch data", Path = Path.Combine(windir, "Prefetch"), Description = "Launch-acceleration data; safe to delete but Windows rebuilds it and start-up is briefly slower.", CanClean = false, CleanHint = "Left alone: small and useful." }),
            Size(new CleanupItem { Key = "windowsold", Name = "Previous Windows installation (Windows.old)", Path = Path.Combine(systemDrive, "Windows.old"), Description = "Kept for 10 days after a feature update so you can roll back.", CanClean = false, NeedsAdmin = true, CleanHint = "Use Disk Cleanup > Previous Windows installation(s)." }),
            Size(new CleanupItem { Key = "downloads", Name = "Downloads folder", Path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"), Description = "Everything you have downloaded; review before deleting.", CanClean = false, CleanHint = "Never cleaned automatically." }),
            Size(new CleanupItem { Key = "crashdumps", Name = "Crash dumps", Path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CrashDumps"), Description = "Memory dumps written when applications crash.", CanClean = true }),
            Size(new CleanupItem { Key = "thumbcache", Name = "Thumbnail cache", Path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Explorer"), Description = "Explorer thumbnail and icon caches (thumbcache_*.db).", CanClean = true, CleanHint = "Only thumbcache files are removed; Explorer rebuilds them." }),
            Size(new CleanupItem { Key = "deliveryopt", Name = "Delivery Optimization cache", Path = Path.Combine(windir, "ServiceProfiles", "NetworkService", "AppData", "Local", "Microsoft", "Windows", "DeliveryOptimization", "Cache"), Description = "Peer-to-peer update cache.", CanClean = false, NeedsAdmin = true, CleanHint = "Use Storage settings > Temporary files." })
        };

        var rb = RecycleBinService.Summary(null);
        var rbItem = new CleanupItem { Key = "recycle", Name = "Recycle Bin", Path = "Recycle Bin (all drives)", Description = "Deleted files waiting to be permanently removed.", CanClean = true };
        if (rb.Ok)
        {
            rbItem.SizeBytes = rb.Bytes;
            rbItem.Files = (int)Math.Min(int.MaxValue, rb.Items);
        }
        items.Insert(0, rbItem);
        return items;
    }

    private static CleanupItem Size(CleanupItem item)
    {
        if (!Directory.Exists(item.Path)) { item.Complete = true; return item; }
        var (bytes, files, complete) = FolderSize(item.Path, TimeSpan.FromSeconds(4), CancellationToken.None, item.Key == "thumbcache" ? "thumbcache_*.db" : "*");
        item.SizeBytes = bytes;
        item.Files = files;
        item.Complete = complete;
        return item;
    }

    /// <summary>Recursive size with a time budget; returns complete=false when the budget ran out.</summary>
    public static (long bytes, int files, bool complete) FolderSize(string root, TimeSpan budget, CancellationToken ct, string pattern = "*")
    {
        long bytes = 0;
        var files = 0;
        var sw = Stopwatch.StartNew();
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            if (sw.Elapsed > budget || ct.IsCancellationRequested) return (bytes, files, false);
            var dir = stack.Pop();
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, pattern))
                {
                    try { bytes += new FileInfo(f).Length; files++; } catch { }
                }
                foreach (var d in Directory.EnumerateDirectories(dir))
                {
                    try
                    {
                        var attr = File.GetAttributes(d);
                        if ((attr & FileAttributes.ReparsePoint) != 0) continue;
                    }
                    catch { continue; }
                    stack.Push(d);
                }
            }
            catch
            {
            }
        }
        return (bytes, files, true);
    }

    /// <summary>Sizes every second-level folder of the drive (e.g. C:\Users\alex, C:\Program Files\App) and returns the largest.</summary>
    public static List<FolderSizeItem> LargestFolders(string root, int top, IProgress<string> progress, CancellationToken ct)
    {
        var results = new List<FolderSizeItem>();
        var candidates = new List<string>();
        try
        {
            foreach (var d in Directory.EnumerateDirectories(root))
            {
                candidates.Add(d);
                try
                {
                    foreach (var sub in Directory.EnumerateDirectories(d)) candidates.Add(sub);
                }
                catch { }
            }
        }
        catch { }

        var done = 0;
        foreach (var dir in candidates)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            progress.Report($"Measuring {done} of {candidates.Count}: {dir}");
            var (bytes, files, complete) = FolderSize(dir, TimeSpan.FromMinutes(5), ct);
            results.Add(new FolderSizeItem { Path = dir, SizeBytes = bytes, Files = files, Complete = complete });
        }
        // Parent folders include their children; keep the deeper entries only when they are meaningful on their own.
        return results.OrderByDescending(r => r.SizeBytes).Take(top).ToList();
    }
}
