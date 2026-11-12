using System.Globalization;
using System.Text.RegularExpressions;

namespace DeviceAdvisor.Services.Crashes;

/// <summary>
/// The records Windows keeps of a crash besides the dump, parsed for when the dump cannot be read (a standard user, or
/// the dump was deleted): event 1001 from WER-SystemErrorReporting ("BugCheck") in the System log, which carries the
/// code, the four parameters and the dump's path; Kernel-Power event 41, which carries the code when the restart
/// followed a bugcheck; and the Windows Error Reporting kernel reports under ProgramData\Microsoft\Windows\WER, whose
/// folder names start with the report kind and the code ("Kernel_d1_…") and whose Report.wer has the rest.
/// </summary>
public static partial class CrashFallback
{
    public sealed record BugCheckEvent(uint Code, ulong[] Parameters, string DumpPath, string ReportId);

    public sealed record WerFolder(string Kind, uint Code, string Module, bool IsLive, bool NeedsConfirmation);

    public sealed record WerReport(string EventType, uint? Code, ulong[]? Parameters, string Module, DateTime? EventTimeUtc);

    /// <summary>
    /// Parses the text of event 1001 (its param1 field, or the whole message):
    /// "The computer has rebooted from a bugcheck.  The bugcheck was: 0x000000d1 (0x…, 0x…, 0x…, 0x…). A dump was saved in: C:\WINDOWS\Minidump\….dmp. Report Id: …".
    /// </summary>
    public static BugCheckEvent? Parse1001(string? text, string? dumpField = null, string? reportField = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = BugcheckText().Match(text);
        if (!m.Success) return null;
        if (!TryHex(m.Groups[1].Value, out var code)) return null;
        var p = new ulong[4];
        for (var i = 0; i < 4; i++)
            if (!ulong.TryParse(m.Groups[i + 2].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out p[i])) return null;
        var dump = dumpField is { Length: > 0 } && dumpField.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase) ? dumpField.Trim() : DumpPath().Match(text) is { Success: true } d ? d.Value : "";
        var report = reportField is { Length: > 0 } && Guid.TryParse(reportField.Trim(), out _) ? reportField.Trim() : ReportIdText().Match(text) is { Success: true } r ? r.Groups[1].Value : "";
        return new BugCheckEvent((uint)code, p, dump.TrimEnd('.'), report);
    }

    /// <summary>Kernel-Power 41: BugcheckCode is decimal, the parameters are "0x…". Null when the restart was not a bugcheck.</summary>
    public static BugCheckEvent? ParseKernelPower41(IReadOnlyDictionary<string, string> fields)
    {
        if (!fields.TryGetValue("BugcheckCode", out var c) || !ulong.TryParse(c.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code) || code == 0 || code > uint.MaxValue)
            return null;
        var p = new ulong[4];
        for (var i = 0; i < 4; i++)
        {
            var v = fields.TryGetValue("BugcheckParameter" + (i + 1), out var s) ? s.Trim() : "";
            if (v.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) v = v[2..];
            ulong.TryParse(v, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out p[i]);
        }
        return new BugCheckEvent((uint)code, p, "", "");
    }

    /// <summary>
    /// Parses a WER report folder name: "Kernel_d1_5e22ce…_00000000_cab_…", "BlueScreen_124_…", "LiveKernelEvent_141_…",
    /// or with the module next ("Kernel_116_nvlddmkm.sys_…"). Null for anything that is not a kernel report.
    /// </summary>
    public static WerFolder? ParseWerFolderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var m = WerFolderName().Match(name);
        if (!m.Success || !TryHex(m.Groups[2].Value, out var code) || code == 0) return null;
        var kind = m.Groups[1].Value;
        var module = "";
        var rest = m.Groups[3].Value;
        var named = FindModule(rest);
        if (named.Length > 0) module = named;
        else
        {
            var first = rest.Split('_', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            // A hash or a run of zeros is not a module; a word with letters past F is.
            if (first.Length is > 1 and < 64 && !HexOnly().IsMatch(first) && first.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '.'))
                module = first;
        }
        var live = kind.Equals("LiveKernelEvent", StringComparison.OrdinalIgnoreCase) || BugCheckTable.LiveDumpOnly.Contains((uint)code);
        // A BlueScreen report is a crash by name; a Kernel report of a code that can also be a live dump needs another record.
        var confirm = !live && !kind.Equals("BlueScreen", StringComparison.OrdinalIgnoreCase) && BugCheckTable.LiveOrCrash.Contains((uint)code);
        return new WerFolder(kind, (uint)code, module, live, confirm);
    }

    /// <summary>
    /// The first driver file named in a text: "nvlddmkm.sys" out of "nvlddmkm.sys_8d2c…", or out of a bucket such as
    /// "0x116_IMAGE_nvlddmkm.sys". Empty when there is none.
    /// </summary>
    public static string FindModule(string text)
    {
        var m = ModuleName().Match(text);
        if (!m.Success) return "";
        var name = m.Value;
        var image = name.LastIndexOf("IMAGE_", StringComparison.OrdinalIgnoreCase);
        if (image >= 0) return name[(image + 6)..];
        var bucket = BucketPrefix().Match(name);
        return bucket.Success ? name[bucket.Length..] : name;
    }

    /// <summary>Parses a Report.wer (key=value lines): the event type, the code and parameters from the signature, a .sys named anywhere in it.</summary>
    public static WerReport ParseReportWer(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            values[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        var sig = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 32; i++)
            if (values.TryGetValue($"Sig[{i}].Name", out var n) && values.TryGetValue($"Sig[{i}].Value", out var v)) sig[n] = v;
        uint? code = null;
        foreach (var key in new[] { "BCCode", "Code", "BugcheckCode", "Bugcheck Code" })
            if (sig.TryGetValue(key, out var v) && TryHex(v, out var c) && c <= uint.MaxValue) { code = (uint)c; break; }
        ulong[]? parameters = null;
        for (var i = 1; i <= 4; i++)
        {
            string? v = null;
            foreach (var key in new[] { "BCP" + i, "Parameter " + i, "BCParam" + i })
                if (sig.TryGetValue(key, out var x)) { v = x; break; }
            if (v is null) continue;
            parameters ??= new ulong[4];
            TryHex(v, out parameters[i - 1]);
        }
        DateTime? time = null;
        if (values.TryGetValue("EventTime", out var et) && long.TryParse(et, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ft) && ft > 0)
        {
            try { time = DateTime.FromFileTimeUtc(ft); } catch { }
        }
        var module = FindModule(text);
        return new WerReport(values.GetValueOrDefault("EventType", ""), code, parameters, module, time);
    }

    private static bool TryHex(string s, out ulong value)
    {
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    [GeneratedRegex(@"0x([0-9a-fA-F]{1,16})\s*\(\s*0x([0-9a-fA-F]{1,16})\s*,\s*0x([0-9a-fA-F]{1,16})\s*,\s*0x([0-9a-fA-F]{1,16})\s*,\s*0x([0-9a-fA-F]{1,16})\s*\)")]
    private static partial Regex BugcheckText();

    [GeneratedRegex(@"[A-Za-z]:\\[^\r\n""<>|?*]*?\.dmp", RegexOptions.IgnoreCase)]
    private static partial Regex DumpPath();

    [GeneratedRegex(@"\b([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\b")]
    private static partial Regex ReportIdText();

    [GeneratedRegex(@"^(Kernel|BlueScreen|LiveKernelEvent)_([0-9a-fA-F]{1,8})_(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex WerFolderName();

    [GeneratedRegex(@"(?i)(?<![a-z0-9_\-])[a-z0-9_\-]{1,96}\.sys(?![a-z0-9])")]
    private static partial Regex ModuleName();

    [GeneratedRegex(@"^(0x[0-9a-fA-F]+_|AV_)+")]
    private static partial Regex BucketPrefix();

    [GeneratedRegex(@"^[0-9a-fA-F]+$")]
    private static partial Regex HexOnly();
}
