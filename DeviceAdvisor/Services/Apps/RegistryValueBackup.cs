using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DeviceAdvisor.Services.Apps;

/// <summary>
/// The third kind of registry backup (<see cref="RegistryExportKind.Values"/>): named values only, not their key. A
/// .reg export of a whole key would, on restore, also bring back every other value in it that was removed later for a
/// good reason (a startup entry taken out on the Startup page, a SharedDLLs count an installer lowered). Instead each
/// touched value is kept with its exact type and raw bytes as read by <c>RegQueryValueEx</c> (so REG_EXPAND_SZ stays
/// unexpanded and REG_NONE or an unknown type survives), together with what the fix left: absent, or the new data. A
/// restore puts a value back only while it is still what the fix left; one that changed since is left alone unless
/// "replace" is chosen. A readable .reg of the old values is written beside each backup for people; it is never imported.
/// </summary>
public static class RegistryValueBackup
{
    public const string Extension = ".values.json";

    public static bool IsValueBackup(string file) => file.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>One value's state: absent, or a type and raw bytes.</summary>
    public sealed class ValueState
    {
        [JsonPropertyName("present")] public bool Present { get; set; }
        [JsonPropertyName("kind")] public uint Kind { get; set; }
        [JsonPropertyName("data")] public string Data { get; set; } = "";

        public static readonly ValueState Absent = new() { Present = false };

        public bool SameAs(ValueState other) =>
            Present == other.Present && (!Present || (Kind == other.Kind && Data == other.Data));

        public override string ToString() => Present ? $"type {Kind}, {Convert.FromBase64String(Data).Length} byte(s)" : "absent";
    }

    public sealed class ValueEntry
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("before")] public ValueState Before { get; set; } = ValueState.Absent;

        /// <summary>What the fix left; null when it was never recorded (treated as absent).</summary>
        [JsonPropertyName("after")] public ValueState? After { get; set; }
    }

    public sealed class Backup
    {
        [JsonPropertyName("hive")] public string Hive { get; set; } = "HKCU";
        [JsonPropertyName("key")] public string Key { get; set; } = "";
        [JsonPropertyName("created")] public DateTime Created { get; set; } = DateTime.Now;
        [JsonPropertyName("values")] public List<ValueEntry> Values { get; set; } = new();
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    // ------------------------------------------------------------------ writing a backup
    /// <summary>
    /// Records the named values of one key before they change, into the run's <c>registry\values</c> folder, plus a
    /// readable .reg of them. Its result gates the change, like a .reg export.
    /// </summary>
    /// <param name="hive">HKCU or HKLM.</param>
    public static (ActionResult Result, string File) Save(string app, string hive, string keyPath, IEnumerable<string> names, FileOps.Run run)
    {
        var file = "";
        try
        {
            var root = HiveOf(hive);
            var backup = new Backup { Hive = hive.ToUpperInvariant(), Key = keyPath };
            foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
                backup.Values.Add(new ValueEntry { Name = name, Before = Read(root, keyPath, name) });
            if (backup.Values.All(v => !v.Before.Present)) return (ActionResult.Failure("none of the values to back up is there"), "");

            var folder = FileOps.RegistryExportFolder(run.Folder, RegistryExportKind.Values);
            Directory.CreateDirectory(folder);
            var stem = Stem(hive, keyPath);
            file = Path.Combine(folder, stem + Extension);
            for (var n = 2; File.Exists(file); n++) file = Path.Combine(folder, stem + "-" + n + Extension);
            File.WriteAllText(file, JsonSerializer.Serialize(backup, Json));
            try
            {
                File.WriteAllText(Path.ChangeExtension(Path.ChangeExtension(file, null), ".reg"), ToReg(backup), Encoding.Unicode);
            }
            catch
            {
                // The readable copy is a courtesy; the JSON is the backup.
            }
            ActionLog.Write(app, "registry-export:values", file, 0, $"ok: {backup.Values.Count} value(s)");
            return (ActionResult.Success("backed up"), file);
        }
        catch (Exception ex)
        {
            ActionLog.Write(app, "registry-export:values", hive + "\\" + keyPath, 0, "failed: " + ex.Message);
            return (ActionResult.FromException(ex), file);
        }
    }

    /// <summary>Records what the fix left behind for each value, read now, so a restore can tell "untouched since" from "changed since".</summary>
    public static void RecordAfter(string file)
    {
        try
        {
            var backup = Load(file);
            if (backup is null) return;
            var root = HiveOf(backup.Hive);
            foreach (var v in backup.Values) v.After = Read(root, backup.Key, v.Name);
            File.WriteAllText(file, JsonSerializer.Serialize(backup, Json));
        }
        catch
        {
            // Without an "after", a restore puts a value back only where it is absent: still safe.
        }
    }

    public static Backup? Load(string file)
    {
        try
        {
            return JsonSerializer.Deserialize<Backup>(File.ReadAllText(file));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>"HKEY_CURRENT_USER\…" for a value backup, as <see cref="FileOps.RegistryExportKey"/> gives for a .reg.</summary>
    public static string? KeyOf(string file)
    {
        var b = Load(file);
        return b is null ? null : (b.Hive == "HKLM" ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER") + "\\" + b.Key;
    }

    // ------------------------------------------------------------------ restoring
    public sealed record RestoreResult(int Restored, int Already, int Changed, int Failed);

    /// <summary>
    /// Puts each value back where it is still what the fix left (or absent, when that was not recorded). A value
    /// already holding its old data is left as it is. One that changed since the fix is left alone, with a note in
    /// <paramref name="notes"/>, unless <paramref name="overwrite"/>.
    /// </summary>
    public static RestoreResult Restore(string file, bool overwrite, string app, List<string> notes)
    {
        var backup = Load(file);
        if (backup is null)
        {
            notes.Add(Path.GetFileName(file) + ": the value backup could not be read");
            return new RestoreResult(0, 0, 0, 1);
        }
        var shortKey = backup.Hive + "\\" + backup.Key;
        int restored = 0, already = 0, changed = 0, failed = 0;
        RegistryHive root;
        try
        {
            root = HiveOf(backup.Hive);
        }
        catch (Exception ex)
        {
            notes.Add(shortKey + ": " + ex.Message);
            return new RestoreResult(0, 0, 0, 1);
        }
        foreach (var v in backup.Values.Where(v => v.Before.Present))
        {
            var label = shortKey + " › " + (v.Name.Length == 0 ? "(Default)" : v.Name);
            var current = Read(root, backup.Key, v.Name);
            if (current.SameAs(v.Before))
            {
                already++;
                continue;
            }
            var left = v.After ?? ValueState.Absent;
            if (!current.SameAs(left) && !overwrite)
            {
                changed++;
                notes.Add(label + ": left alone, it changed after the fix (now " + current + ")");
                ActionLog.Write(app, "registry-import:values", label, 0, "left alone: changed after the fix");
                continue;
            }
            var r = Write(root, backup.Key, v.Name, v.Before);
            ActionLog.Write(app, "registry-import:values", label, 0, r.Ok ? (current.SameAs(left) ? "ok" : "ok (replaced a newer value)") : "failed: " + r.Message);
            if (r.Ok) restored++;
            else
            {
                failed++;
                notes.Add(label + ": " + r.Message);
            }
        }
        return new RestoreResult(restored, already, changed, failed);
    }

    // ------------------------------------------------------------------ raw value access
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(SafeRegistryHandle hKey, string lpValueName, IntPtr lpReserved, out uint lpType, byte[]? lpData, ref uint lpcbData);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegSetValueExW(SafeRegistryHandle hKey, string lpValueName, int reserved, uint dwType, byte[] lpData, uint cbData);

    private static RegistryHive HiveOf(string hive) => hive.ToUpperInvariant() switch
    {
        "HKCU" or "HKEY_CURRENT_USER" => RegistryHive.CurrentUser,
        "HKLM" or "HKEY_LOCAL_MACHINE" => RegistryHive.LocalMachine,
        _ => throw new ArgumentException("Unknown hive " + hive)
    };

    /// <summary>A value's exact type and bytes through the 64-bit view, unexpanded; Absent when it (or its key) is not there.</summary>
    public static ValueState Read(RegistryHive hive, string keyPath, string name)
    {
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(keyPath);
        if (key is null) return ValueState.Absent;
        uint size = 0;
        var rc = RegQueryValueExW(key.Handle, name, IntPtr.Zero, out _, null, ref size);
        if (rc == 2) return ValueState.Absent;
        if (rc != 0 && rc != 234) throw new IOException($"RegQueryValueEx failed with {rc} for {name}");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var data = new byte[size];
            rc = RegQueryValueExW(key.Handle, name, IntPtr.Zero, out var type, data, ref size);
            if (rc == 0)
                return new ValueState { Present = true, Kind = type, Data = Convert.ToBase64String(data, 0, (int)size) };
            if (rc != 234) break; // ERROR_MORE_DATA: it grew in between; try again with the new size
        }
        throw new IOException($"RegQueryValueEx failed with {rc} for {name}");
    }

    /// <summary>Writes a value back with its exact type and bytes, creating its key if it has gone.</summary>
    public static ActionResult Write(RegistryHive hive, string keyPath, string name, ValueState state)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = root.CreateSubKey(keyPath, true);
            var data = Convert.FromBase64String(state.Data);
            var rc = RegSetValueExW(key.Handle, name, 0, state.Kind, data, (uint)data.Length);
            return rc == 0 ? ActionResult.Success("written") : ActionResult.Failure(rc == 5 ? "access denied (machine-wide values need administrator rights)" : "RegSetValueEx failed with " + rc);
        }
        catch (Exception ex)
        {
            return ActionResult.FromException(ex);
        }
    }

    // ------------------------------------------------------------------ the readable copy
    private static string Stem(string hive, string keyPath)
    {
        var readable = string.Concat((hive + "_" + keyPath).Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ' ' ? '_' : c));
        if (readable.Length > 60) readable = readable[..60];
        return readable + "-" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes((hive + "\\" + keyPath).ToUpperInvariant())))[..8];
    }

    /// <summary>The old values as a .reg file, every value as hex(type) so nothing is reinterpreted.</summary>
    private static string ToReg(Backup b)
    {
        var sb = new StringBuilder();
        sb.Append("Windows Registry Editor Version 5.00\r\n\r\n");
        sb.Append('[').Append(b.Hive == "HKLM" ? "HKEY_LOCAL_MACHINE" : "HKEY_CURRENT_USER").Append('\\').Append(b.Key).Append("]\r\n");
        foreach (var v in b.Values.Where(v => v.Before.Present))
        {
            var name = v.Name.Length == 0 ? "@" : "\"" + v.Name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            sb.Append(name).Append("=hex(").Append(v.Before.Kind.ToString("x")).Append("):")
                .Append(string.Join(",", Convert.FromBase64String(v.Before.Data).Select(x => x.ToString("x2")))).Append("\r\n");
        }
        sb.Append("\r\n");
        return sb.ToString();
    }
}
