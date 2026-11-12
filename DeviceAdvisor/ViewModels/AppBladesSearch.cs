using System.IO;
using System.Text;
using System.Windows.Media.Imaging;
using DeviceAdvisor.Models;
using DeviceAdvisor.Services;
using DeviceAdvisor.Services.Apps;
using DeviceAdvisor.ViewModels.Apps;

namespace DeviceAdvisor.ViewModels;

/// <summary>Blades for Quick Search and the Duplicate Finder: a result row, a duplicate, the query syntax, the keep rules.</summary>
public static partial class BladeFactory
{
    // ================================================================== Quick Search: one result
    public static BladeViewModel SearchHitBlade(MainViewModel owner, QuickSearchPageViewModel page, SearchHit hit)
    {
        // Nothing here touches the file on the UI thread: it may sit on a slow share or a sleeping disk, on a drive that
        // has stopped answering, or be an online-only cloud file. Whether it is still there, and its preview, are found
        // out in the background and filled in when known (AttachFileState). A drive known not to respond is not asked.
        var unreachable = VolumeHealth.IsDead(hit.Path) ? "The drive this is on is not responding." : null;
        var b = new BladeViewModel(owner, "", hit.Name)
        {
            TypeKey = "searchhit",
            Subtitle = (hit.IsFolder ? "Folder" : hit.TypeBucket + (hit.Extension.Length > 0 ? " · ." + hit.Extension : ""))
                       + (hit.IsFolder ? "" : " · " + Fmt.Bytes(hit.Size)),
            Status = unreachable is null ? RowStatus.None : RowStatus.Warning,
            StatusText = unreachable is null ? null : "Drive not responding"
        };
        AttachFileState(b, hit.Path, hit.IsFolder, hit.Size);

        b.Group("Details", "", expanded: true);
        b.AddSection()
            .AddAlways("Name", hit.Name)
            .AddAlways("Folder", hit.Folder)
            .AddAlways("Full path", hit.Path)
            .AddAlways("Type", hit.IsFolder ? "Folder" : hit.TypeBucket + (hit.Extension.Length > 0 ? " (." + hit.Extension + ")" : ""))
            .Add("Size", hit.IsFolder ? null : Fmt.Bytes(hit.Size) + " (" + hit.Size.ToString("N0") + " bytes)")
            .Add("Modified", hit.Modified == DateTime.MinValue ? null : Fmt.DateTime(hit.Modified))
            .AddAlways("Volume", hit.Volume);

        var index = FileIndexService.Find(hit.Volume + "\\");
        if (index is not null)
            b.AddSection("How it was found")
                .AddAlways("Index", index.ModeText)
                .AddAlways("Entries", index.Count.ToString("N0"))
                .AddAlways("Built", Fmt.DateTime(index.BuiltAt))
                .AddAlways("Last change applied", Fmt.DateTime(index.CaughtUpAt));

        b.Group("Actions", "", expanded: true);
        b.Add(new BladeAction("Open", "", () =>
        {
            ManagementService.Open(hit.Path);
            return Task.CompletedTask;
        }, isPrimary: true, disabledReason: unreachable));
        b.Add(BladeFactory.OpenFolder("Open folder", "", hit.Path));
        b.Add(new BladeAction("Copy path", "", () => page.CopyText(hit.Path)));
        b.Add(new BladeAction("Copy name", "", () => page.CopyText(hit.Name)));
        b.Add(new BladeAction("Properties", "", () =>
        {
            ShellProperties.Show(hit.Path);
            return Task.CompletedTask;
        }, disabledReason: unreachable));
        b.Add(new BladeAction("Delete", "", () => page.DeleteOne(hit, b), isDestructive: true,
            confirm: "Send " + hit.Path + " to the Recycle Bin?", disabledReason: unreachable));
        b.EndGroup();
        return b;
    }

    // ================================================================== Quick Search: the query language
    public static BladeViewModel SearchSyntax(MainViewModel owner, QuickSearchPageViewModel page)
    {
        var b = new BladeViewModel(owner, "", "Query syntax")
        {
            TypeKey = "searchsyntax",
            Glyph = page.Glyph,
            Breadcrumb = "Apps  ›  " + page.Title,
            Subtitle = "Everything the search box understands"
        };
        b.AddSection("How it reads a query").Text =
            "A space means and, a vertical bar means or, and an exclamation mark in front of a term means not. " +
            "Anything in quotes is taken literally, and a term with a backslash in it is matched against the whole path rather than the name.";
        b.AddSection("Syntax").Text = SearchQuery.SyntaxHelp;

        var current = SearchQuery.Parse(page.SearchBoxText);
        b.AddSection("The query in the box now")
            .AddAlways("Text", page.SearchBoxText.Length == 0 ? "(empty)" : page.SearchBoxText)
            .AddAlways("Reads as", current.Error is not null ? "could not be read" : current.Describe(), current.Error is not null ? RowStatus.Warning : RowStatus.None)
            .Add("Problem", current.Error, RowStatus.Warning)
            .AddAlways("Needs full paths", current.NeedsPath ? "Yes — paths are built while scanning" : "No — names only, which is the fast path");

        b.AddSection("Where the results come from").Text =
            "Each NTFS volume is bulk-read from its master file table with FSCTL_ENUM_USN_DATA — file reference number, parent, " +
            "attributes and name for every file on the volume — and kept current from the USN change journal. Paths are never stored: " +
            "they are walked from a file's parent chain when something needs one. Volumes that cannot be read that way, and folders you add, " +
            "are walked with FindFirstFileEx and watched with a FileSystemWatcher instead.";

        foreach (var index in FileIndexService.All)
            b.AddSection(index.Label)
                .AddAlways("Mode", index.ModeText)
                .AddAlways("Entries", index.Count.ToString("N0"))
                .AddAlways("File system", index.FileSystem.Length > 0 ? index.FileSystem : "unknown")
                .AddAlways("Built in", Fmt.Duration(index.BuildTime))
                .AddAlways("Changes applied since", index.JournalUpdates.ToString("N0"))
                .Add("Saved index", File.Exists(IndexStore.FileFor(index)) ? IndexStore.FileFor(index) : null);

        b.Add(new BladeAction("Rebuild the index", "", () => page.IndexAsync(rebuild: true), isPrimary: true));
        return b;
    }

    // ================================================================== Duplicate Finder: one copy
    public static BladeViewModel DupFileBlade(MainViewModel owner, DuplicateFinderPageViewModel page, DupFile file)
    {
        var group = page.Outcome?.Groups.FirstOrDefault(g => g.Key == file.GroupKey);
        var b = new BladeViewModel(owner, "", file.Name)
        {
            TypeKey = "dupfile",
            Subtitle = Fmt.Bytes(file.SizeBytes) + (group is null ? "" : " · " + group.DistinctCount + " copies · " + Fmt.Bytes(group.ReclaimableBytes) + " reclaimable"),
            Status = file.IsSameFile ? RowStatus.Info : RowStatus.None,
            StatusText = file.IsSameFile ? "Hard link" : null
        };
        AttachFileState(b, file.Path, false, file.SizeBytes);

        b.Group("This copy", "", expanded: true);
        DuplicateFinderService.FillCreationTimes(new[] { file });
        b.AddSection()
            .AddAlways("Name", file.Name)
            .AddAlways("Folder", file.Folder)
            .AddAlways("Size", Fmt.Bytes(file.SizeBytes) + " (" + file.SizeBytes.ToString("N0") + " bytes)")
            .Add("Created", file.Created == DateTime.MinValue ? null : Fmt.DateTime(file.Created))
            .Add("Modified", file.Modified == DateTime.MinValue ? null : Fmt.DateTime(file.Modified))
            .Add("File identity", file.Identity)
            .Add("Same file as another row", file.IsSameFile
                ? "Yes — this path and one above it are the same file on disk (a hard link or a reflink). Deleting it frees nothing, so it is never selected."
                : null, RowStatus.Info);

        if (group is not null)
        {
            var groupSection = b.Group("The other copies", "", expanded: true);
            groupSection.Summary = group.Summary;
            var section = b.AddSection();
            foreach (var other in group.Files.Where(f => !ReferenceEquals(f, file)).Take(25))
                section.AddAlways(other.Path, (other.IsSameFile ? "hard link · " : "") +
                                              (other.Modified == DateTime.MinValue ? "" : Fmt.DateTime(other.Modified)));
            if (group.Files.Count > 26) section.AddAlways("…", $"and {group.Files.Count - 26} more");
            b.AddSection("How they were matched").Text = DuplicateFinderService.ModeText(page.Mode);
        }

        b.Group("Actions", "", expanded: true);
        b.Add(new BladeAction("Open", "", () =>
        {
            ManagementService.Open(file.Path);
            return Task.CompletedTask;
        }, isPrimary: true, disabledReason: File.Exists(file.Path) ? null : "The file is no longer there."));
        b.Add(BladeFactory.OpenFolder("Open folder", "", file.Path));
        b.Add(new BladeAction("Properties", "", () =>
        {
            ShellProperties.Show(file.Path);
            return Task.CompletedTask;
        }, disabledReason: File.Exists(file.Path) ? null : "The file is no longer there."));
        b.Add(new BladeAction("Delete this copy", "", () => page.DeleteOne(file, b), isDestructive: true,
            confirm: "Remove " + file.Path + "?\n\n" + page.ModeText(),
            disabledReason: file.IsSameFile
                ? "This is a second name for a file already in the group; removing it would free nothing."
                : group is { DistinctCount: <= 1 }
                    ? "This is the only copy left in its group."
                    : File.Exists(file.Path) ? null : "The file is no longer there."));
        b.EndGroup();
        return b;
    }

    // ================================================================== Duplicate Finder: an empty folder
    public static BladeViewModel EmptyFolderBlade(MainViewModel owner, EmptyFolderItem folder)
    {
        var exists = Directory.Exists(folder.Path);
        var b = new BladeViewModel(owner, "", folder.Name.Length > 0 ? folder.Name : folder.Path)
        {
            TypeKey = "emptyfolder",
            Subtitle = folder.Path,
            Status = exists ? RowStatus.Info : RowStatus.Warning,
            StatusText = exists ? "Empty" : "Gone"
        };
        b.Group("Details", "", expanded: true);
        b.AddSection()
            .AddAlways("Path", folder.Path)
            .AddAlways("Modified", Fmt.DateTime(folder.Modified))
            .AddAlways("Contents", exists
                ? Directory.EnumerateFileSystemEntries(folder.Path).Any() ? "Something has been put in it since the scan" : "Nothing at all"
                : "The folder is no longer there");
        b.AddSection("Before you remove it").Text =
            "An empty folder holds nothing, so nothing can be lost — but plenty of applications create theirs at startup and will simply make it again.";
        b.Group("Actions", "", expanded: true);
        b.Add(BladeFactory.OpenFolder("Open folder", "", folder.Path, isPrimary: true, disabledReason: exists ? null : "The folder is no longer there."));
        b.EndGroup();
        return b;
    }

    // ================================================================== Duplicate Finder: keep rules
    public static BladeViewModel KeepRules(MainViewModel owner, DuplicateFinderPageViewModel page)
    {
        var b = new BladeViewModel(owner, "", "Keep one copy of each")
        {
            TypeKey = "keeprules",
            Glyph = page.Glyph,
            Breadcrumb = "Apps  ›  " + page.Title,
            Subtitle = page.Outcome is null ? "Nothing scanned yet" : page.Outcome.Groups.Count + " group(s)"
        };
        b.AddSection("What this does").Text =
            "Ticks every copy in every group except the one the rule chooses, so a single Delete leaves exactly one of each file. " +
            "Nothing is removed until you press Delete, and a file that is only a second name for a copy already in the group is never ticked.";

        foreach (var (rule, label, description) in new (KeepRule, string, string)[]
                 {
                     (KeepRule.NewestModified, "Keep the newest modified", "The copy written most recently survives."),
                     (KeepRule.OldestModified, "Keep the oldest modified", "The copy that has not been touched since it was made survives."),
                     (KeepRule.NewestCreated, "Keep the newest created", "The copy made most recently survives."),
                     (KeepRule.OldestCreated, "Keep the oldest created", "The original survives; later copies go."),
                     (KeepRule.ShortestPath, "Keep the shortest path", "The copy nearest the top of the tree survives — usually the filed one rather than a stray.")
                 })
        {
            var captured = rule;
            b.AddSection().AddAlways(label, description);
            b.Add(new BladeAction(label, "", () => page.ApplyKeepRule(captured, ""),
                isPrimary: rule == KeepRule.NewestModified,
                disabledReason: page.Outcome is null ? "Scan first." : null));
        }

        var folders = page.FolderChoices;
        if (folders.Count > 0)
        {
            b.AddSection("Prefer one folder").Text =
                "Keeps whichever copy is inside the folder you choose, whatever its dates. Anything outside it is ticked for removal.";
            b.Add(new BladeChoice("Keep copies in", folders, page.PreferredFolder.Length > 0 && folders.Contains(page.PreferredFolder) ? page.PreferredFolder : folders[0],
                folder => page.ApplyKeepRule(KeepRule.PreferFolder, folder), "Apply"));
        }
        return b;
    }

    // ================================================================== file state and preview
    private enum FileState
    {
        Present,
        Missing,
        Placeholder,
        Unknown
    }

    /// <summary>
    /// Finds out, off the UI thread, whether the file is still there and whether it is an online-only placeholder, and
    /// loads a preview only for a file that is really on the disk; the answers are marshalled back to the blade with
    /// BeginInvoke. A drive known not to respond is not asked at all, and a placeholder is never opened (reading it
    /// would download it): the blade says so instead.
    /// </summary>
    private static void AttachFileState(BladeViewModel blade, string path, bool isFolder, long size)
    {
        if (VolumeHealth.IsDead(path))
        {
            blade.SetPreview(null, "Nothing was read: the drive this is on is not responding.", "Preview not loaded");
            return;
        }
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        _ = Task.Run(() =>
        {
            var state = Probe(path);
            System.Windows.Media.ImageSource? image = null;
            string text = "", caption = "";
            if (state == FileState.Placeholder)
            {
                text = "Online-only file: its contents are not on this device, and previewing it would download it.";
                caption = "Preview not loaded";
            }
            else if (state == FileState.Present && !isFolder)
                (image, text, caption) = LoadPreview(path, size);

            void Show()
            {
                if (state == FileState.Missing) blade.SetStatus(RowStatus.Warning, "No longer there");
                else if (state == FileState.Placeholder) blade.SetStatus(RowStatus.Info, "Online-only file");
                if (image is not null || text.Length > 0) blade.SetPreview(image, text, caption);
            }

            if (dispatcher is null || dispatcher.CheckAccess()) Show();
            else dispatcher.BeginInvoke(Show);
        });
    }

    /// <summary>What the file is now, from its attributes alone: GetFileAttributesEx never opens or downloads it.</summary>
    private static FileState Probe(string path)
    {
        try
        {
            var attributes = (uint)File.GetAttributes(path);
            return (attributes & IndexNative.DoNotHydrate) != 0 ? FileState.Placeholder : FileState.Present;
        }
        catch (FileNotFoundException)
        {
            return FileState.Missing;
        }
        catch (DirectoryNotFoundException)
        {
            return FileState.Missing;
        }
        catch
        {
            return FileState.Unknown;
        }
    }

    /// <summary>
    /// A thumbnail for a picture, the first few lines for a text file, and nothing otherwise. Decoding is capped so a
    /// 200 MP image or a gigabyte log file cannot stall it; it runs off the UI thread, and the image is frozen so the
    /// UI thread can show it.
    /// </summary>
    private static (System.Windows.Media.ImageSource? image, string text, string caption) LoadPreview(string path, long size)
    {
        var extension = Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        var bucket = FileTypes.BucketFor(extension);
        try
        {
            if (bucket == "Pictures" && extension is not ("svg" or "psd" or "ai" or "xcf") && size is > 0 and < 64 * 1024 * 1024)
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.UriSource = new Uri(path);
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                image.DecodePixelWidth = 360;
                image.EndInit();
                image.Freeze();
                return (image, "", $"{image.PixelWidth} × {image.PixelHeight} preview · {Fmt.Bytes(size)}");
            }
        }
        catch
        {
            // A picture that will not decode is simply not previewed.
        }

        try
        {
            if (bucket == "Documents" && extension is "txt" or "md" or "log" or "csv" or "json" or "xml" or "ini" or "yaml" or "yml")
            {
                using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete),
                    Encoding.UTF8, true);
                var sb = new StringBuilder();
                for (var i = 0; i < 14; i++)
                {
                    var line = reader.ReadLine();
                    if (line is null) break;
                    sb.AppendLine(line.Length > 200 ? line[..200] + "…" : line);
                }
                return (null, sb.ToString().TrimEnd(), "First lines · " + Fmt.Bytes(size));
            }
        }
        catch
        {
        }
        return (null, "", "");
    }
}

/// <summary>Opens Explorer's own properties sheet for a path (<c>SHObjectProperties</c>).</summary>
public static class ShellProperties
{
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SHObjectProperties(IntPtr hwnd, uint shopObjectType, string pszObjectName, string? pszPropertyPage);

    private const uint SHOP_FILEPATH = 0x00000002;

    public static bool Show(string path)
    {
        try
        {
            return FileOps.RunSta(() => SHObjectProperties(IntPtr.Zero, SHOP_FILEPATH, path, null));
        }
        catch
        {
            return false;
        }
    }
}
