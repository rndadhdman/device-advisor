using System.IO;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// The <see cref="IFileEnumerator"/> the Disk Cleaner's advanced sweep and the Duplicate Finder use when the MFT
/// index is available: the file list comes out of memory instead of a directory walk. When the index is not
/// available for a root — a standard user, a non-NTFS volume, a network drive — it hands the work straight back to
/// the crawl, so callers never have to choose.
/// </summary>
public sealed class IndexFileEnumerator : IFileEnumerator
{
    private readonly CrawlFileEnumerator _crawl = new();

    /// <summary>
    /// Whether the last <see cref="Enumerate"/> call actually used the index rather than the crawl. Static so the
    /// caller that installed the enumerator — and the self-test — can tell which source produced a result.
    /// </summary>
    public static bool UsedIndex { get; private set; }

    /// <summary>The root the last enumeration ran over, and how it read it.</summary>
    public static string LastSource { get; private set; } = "";

    public string Name => "MFT index (USN), falling back to the directory crawl";

    public bool CanEnumerate(string root, out string? reason)
    {
        // A drive that stopped answering (or whose index is found stalled now) is not walked either: a directory crawl
        // would only stall on it again.
        FileIndexService.UsableIndex(root, out var dead);
        if (dead is not null)
        {
            reason = dead;
            return false;
        }
        return _crawl.CanEnumerate(root, out reason);
    }

    /// <summary>Reports a drive that has stopped answering and gives the sweep nothing to walk on it.</summary>
    private static IEnumerable<FoundFile> NotResponding(string root, string why, IProgress<string>? progress)
    {
        UsedIndex = false;
        LastSource = root + ": not responding";
        progress?.Report(why);
        return Enumerable.Empty<FoundFile>();
    }

    public IEnumerable<FoundFile> Enumerate(string root, IEnumerable<string> excludedFolders, IProgress<string>? progress, CancellationToken ct)
    {
        var excluded = excludedFolders.ToList();
        // Every look-up goes through UsableIndex: a stalled index is marked dead there, and a dead drive is never touched.
        var index = FileIndexService.UsableIndex(root, out var dead);
        if (dead is not null) return NotResponding(root, dead, progress);
        if (index is null)
        {
            var probe = new VolumeIndex(root, true);
            try
            {
                if (probe.CanUseMft(out _))
                {
                    progress?.Report("Building the NTFS index for " + root + "…");
                    // Only this root: the indexes Quick Search holds for other drives are left exactly as they are.
                    FileIndexService.Ensure(new[] { root }, FileIndexService.Options, progress, ct, dropOthers: false);
                    index = FileIndexService.UsableIndex(root, out dead);
                    if (dead is not null) return NotResponding(root, dead, progress);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                index = null;
            }
            finally
            {
                probe.Dispose();
            }
        }

        if (index is { IsReady: true, Mode: IndexMode.Mft })
        {
            UsedIndex = true;
            LastSource = root + ": NTFS index";
            if (!index.MetadataComplete)
            {
                try
                {
                    index.FillMetadata(progress, ct);
                }
                catch (VolumeIoTimeoutException ex)
                {
                    // The volume stopped answering part-way: it is now marked as such; sweep nothing more on it.
                    return NotResponding(root, root + ": " + ex.Message, progress);
                }
            }
            if (VolumeHealth.IsDead(root, out var gone)) return NotResponding(root, VolumeHealth.Describe(root, gone), progress);
            progress?.Report($"Sweeping {root} from the NTFS index ({index.Count:N0} entries)…");
            return index.Files(excluded, ct);
        }
        FileIndexService.UsableIndex(root, out dead);
        if (dead is not null) return NotResponding(root, dead, progress);

        UsedIndex = false;
        LastSource = root + ": directory crawl";
        progress?.Report($"Sweeping {root} with a directory crawl…");
        return _crawl.Enumerate(root, excluded, progress, ct);
    }

    /// <summary>
    /// Installs the index-backed enumerator as the Disk Cleaner's sweep source. Behaviour is unchanged: the same
    /// files come out in the same shape, only faster when the index is there.
    /// </summary>
    public static void Install()
    {
        if (DiskCleanerService.Enumerator is IndexFileEnumerator) return;
        DiskCleanerService.Enumerator = new IndexFileEnumerator();
    }
}
