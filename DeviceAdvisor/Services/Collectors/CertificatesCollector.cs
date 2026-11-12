using DeviceAdvisor.Models;

namespace DeviceAdvisor.Services.Collectors;

internal static class CertificatesCollector
{
    public const string AttentionCardTitle = "Needs attention";

    public static ReportSection Collect(SystemProfile p)
    {
        var s = new ReportSection("certs", "Certificates", "", "Machine and user certificate stores: expiring and self-signed certificates, and root CAs that were added outside the Microsoft Trusted Root Program");

        var certs = CertificateService.ReadAll(out var program);
        var personal = certs.Where(c => c.Store == "My").ToList();
        var roots = certs.Where(c => c.IsRoot).ToList();
        // Expired roots are kept by Windows on purpose (legacy timestamp chains); they stay flagged in the roots table but are not "attention" items.
        var flagged = certs.Where(c => c.Flag.Length > 0 && c.Flag != "Expired root").ToList();
        var extraRoots = roots.Where(c => c.Flag.StartsWith("Not in") || c.Flag.StartsWith("Root CA with") || c.Flag.StartsWith("Known")).ToList();

        var summary = s.AddCard("Summary");
        summary.Add("Personal (machine)", personal.Count(c => c.StoreLocation.StartsWith("Local")).ToString())
            .Add("Personal (current user)", personal.Count(c => !c.StoreLocation.StartsWith("Local")).ToString())
            .Add("Trusted root CAs", roots.Count.ToString())
            .Add("Microsoft Trusted Root Program list", program is null ? "Not available (could not read the AuthRoot CTL); roots are checked against known-bad names only" : program.Count + " roots", program is null ? RowStatus.Info : RowStatus.None)
            .Add("Roots outside the program", extraRoots.Count == 0 ? "None" : extraRoots.Count.ToString(), extraRoots.Count == 0 ? RowStatus.Good : extraRoots.Any(c => c.HasPrivateKey || c.Flag.StartsWith("Known")) ? RowStatus.Critical : RowStatus.Warning)
            .Add("Expired (personal)", personal.Count(c => c.IsExpired).ToString(), personal.Any(c => c.IsExpired) ? RowStatus.Warning : RowStatus.Good)
            .Add($"Expiring within {CertificateService.ExpiringDays} days", personal.Count(c => !c.IsExpired && c.DaysToExpiry <= CertificateService.ExpiringDays).ToString(), personal.Any(c => !c.IsExpired && c.DaysToExpiry <= CertificateService.ExpiringDays) ? RowStatus.Warning : RowStatus.Good)
            .Add("Self-signed (personal)", personal.Count(c => c.IsSelfSigned).ToString());
        summary.Note = "Double-click a certificate for its details, to export it, or to remove it from the store. Roots outside Microsoft's program are typical of security products, corporate proxies, development tools and, occasionally, adware; remove only what you can attribute.";

        if (flagged.Count > 0)
        {
            var t = Table();
            foreach (var c in flagged.OrderBy(Rank).ThenBy(c => c.Subject)) AddRow(t, c);
            s.AddCard(AttentionCardTitle, $"{flagged.Count} certificate(s) flagged").Table = t;
        }

        if (personal.Count > 0)
        {
            var t = Table();
            foreach (var c in personal.OrderBy(c => c.NotAfter)) AddRow(t, c, plain: true);
            s.AddCard("Personal certificates", $"{personal.Count} certificate(s) with or without private keys").Table = t;
        }

        var rt = Table();
        foreach (var c in roots.OrderBy(c => c.Flag.Length == 0).ThenBy(c => c.Subject)) AddRow(rt, c, plain: true);
        s.AddCard("Trusted root certification authorities", $"{roots.Count} root(s) across Root and AuthRoot stores").Table = rt;

        var others = certs.Where(c => !c.IsRoot && c.Store != "My").ToList();
        if (others.Count > 0)
        {
            var t = Table();
            foreach (var c in others.OrderBy(c => c.Store).ThenBy(c => c.Subject)) AddRow(t, c, plain: true);
            s.AddCard("Intermediate CAs and trusted publishers", $"{others.Count} certificate(s)").Table = t;
        }

        s.Summary = flagged.Count == 0 ? $"{certs.Count} certificates · nothing flagged" : $"{certs.Count} certificates · {flagged.Count} flagged";
        return s;
    }

    private static int Rank(CertificateItem c) => c.Flag switch
    {
        var f when f.StartsWith("Root CA with") => 0,
        var f when f.StartsWith("Known") => 0,
        var f when f.StartsWith("Not in") => 1,
        "Expired" => 2,
        var f when f.StartsWith("Expires") => 3,
        _ => 4
    };

    private static InfoTable Table() => new("Subject", "Issuer", "Store", "Expires", "Flag") { ColumnWeights = new[] { 2.4, 2.2, 1.6, 0.9, 1.8 } };

    private static void AddRow(InfoTable t, CertificateItem c, bool plain = false)
    {
        var status = Status(c);
        if (plain && status == RowStatus.Warning) status = RowStatus.Info; // the "Needs attention" card carries the finding; other cards only hint
        if (plain && status == RowStatus.Critical) status = RowStatus.Info;
        t.Add(c, status, c.Subject, c.IsSelfSigned ? "(self-signed)" : c.Issuer, c.StoreLocation + " › " + CertificateService.StoreLabel(c.Store), Fmt.Date(c.NotAfter), c.Flag);
    }

    public static RowStatus Status(CertificateItem c) => c.Flag switch
    {
        "" => RowStatus.None,
        var f when f.StartsWith("Root CA with") || f.StartsWith("Known") => RowStatus.Critical,
        var f when f.StartsWith("Not in") || f == "Expired" || f.StartsWith("Expires") || f.StartsWith("Weak") => RowStatus.Warning,
        _ => RowStatus.Info
    };
}
