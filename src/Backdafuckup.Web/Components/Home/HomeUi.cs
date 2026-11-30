using System.Globalization;
using Backdafuckup.Contracts;
using Backdafuckup.Web.Services;

namespace Backdafuckup.Web.Components.Home;

/// <summary>What the home screen's cards share: their widths per layout, times, positions on a time line, one-line summaries.</summary>
public static class HomeUi
{
    /// <summary>The columns (of 12) a card spans in a layout style.</summary>
    public static int Span(string card, string style) => style == HomeStyles.Timeline
        ? card is HomeCards.Timeline or HomeCards.Kpis ? 12 : 6
        : card switch
        {
            HomeCards.Kpis or HomeCards.Timeline => 12,
            HomeCards.Attention => 7,
            HomeCards.Running or HomeCards.Upcoming => 5,
            HomeCards.Repositories or HomeCards.Actions => 4,
            HomeCards.Infrastructure => 3,
            HomeCards.Sessions => 8,
            _ => 6,
        };

    public static string Clock(DateTimeOffset utc) => utc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>"23:30", "tomorrow 01:00", "Mon 22:00" relative to now (local time).</summary>
    public static string When(DateTimeOffset utc, DateTimeOffset nowUtc)
    {
        var local = utc.ToLocalTime();
        var today = nowUtc.ToLocalTime().Date;
        return local.Date == today ? Clock(utc)
            : local.Date == today.AddDays(1) ? $"tomorrow {Clock(utc)}"
            : $"{local.ToString("ddd", CultureInfo.InvariantCulture)} {Clock(utc)}";
    }

    /// <summary>When something starts, after a name: "at 22:00", "tomorrow at 00:30", "on Tue at 01:00".</summary>
    public static string At(DateTimeOffset utc, DateTimeOffset nowUtc)
    {
        var local = utc.ToLocalTime();
        var today = nowUtc.ToLocalTime().Date;
        return local.Date == today ? $"at {Clock(utc)}"
            : local.Date == today.AddDays(1) ? $"tomorrow at {Clock(utc)}"
            : $"on {local.ToString("ddd", CultureInfo.InvariantCulture)} at {Clock(utc)}";
    }

    /// <summary>"35 s", "12 min", "1 h 10 min", "2 days".</summary>
    public static string Length(TimeSpan span) =>
        span < TimeSpan.FromMinutes(1) ? $"{Math.Max(0, (int)span.TotalSeconds)} s"
        : span < TimeSpan.FromHours(1) ? $"{(int)span.TotalMinutes} min"
        : span < TimeSpan.FromHours(48) ? (span.Minutes == 0 ? $"{(int)span.TotalHours} h" : $"{(int)span.TotalHours} h {span.Minutes} min")
        : $"{(int)span.TotalDays} days";

    public static string Bytes(long bytes) => Fmt.Bytes(bytes);

    public static string Percent(double share) => share.ToString("0 %", CultureInfo.InvariantCulture).Replace("%", " %", StringComparison.Ordinal).Replace("  ", " ", StringComparison.Ordinal);

    public static string Css(this HomeSpanDto span) => $"span-bar span-{span.State}";

    /// <summary>Where a span lies on an axis from <paramref name="from"/> to <paramref name="to"/>, in percent (null: outside).</summary>
    public static (double Left, double Width)? Place(DateTimeOffset start, DateTimeOffset? end, DateTimeOffset from, DateTimeOffset to, DateTimeOffset now)
    {
        var stop = end ?? (start < now ? now : start + TimeSpan.FromMinutes(10));
        if (stop <= from || start >= to)
        {
            return null;
        }

        var total = (to - from).TotalMinutes;
        var left = Math.Max(0, (start - from).TotalMinutes) / total * 100;
        var right = Math.Min(total, (stop - from).TotalMinutes) / total * 100;
        return (left, Math.Max(0.4, right - left));
    }

    public static string Pct(double value) => value.ToString("0.##", CultureInfo.InvariantCulture) + "%";

    public static string SeverityIcon(string severity) => severity switch
    {
        HomeSeverities.Error => MudBlazor.Icons.Material.Outlined.Cancel,
        HomeSeverities.Warning => MudBlazor.Icons.Material.Outlined.WarningAmber,
        _ => MudBlazor.Icons.Material.Outlined.Info,
    };

    public static string SeverityLabel(string severity) => severity switch
    {
        HomeSeverities.Error => "Error",
        HomeSeverities.Warning => "Warning",
        _ => "Information",
    };

    /// <summary>The one line a card shows in the compact list.</summary>
    public static string Summary(string card, HomeDto data) => card switch
    {
        HomeCards.Kpis when data.Kpis is { } k => $"{k.VmsOk + k.VmsWarning} of {k.VmsOk + k.VmsWarning + k.VmsFailed + k.VmsRunning} VMs in 24 h, {k.VmsFailed} failed · {k.ProtectedVms} of {k.ProtectedVms + k.UnprotectedVms} protected · {k.InfrastructureOnline} of {k.InfrastructureTotal} online",
        HomeCards.Attention when data.Attention is { } a => a.Count == 0 ? "Nothing needs attention." : $"{a.Count(i => i.Severity == HomeSeverities.Error)} errors, {a.Count(i => i.Severity == HomeSeverities.Warning)} warnings · {a[0].Title}",
        HomeCards.Running when data.Running is { } r => r.Sessions.Count == 0 && r.InstantRecoveries.Count == 0 ? "Nothing is running." : string.Join(" · ", r.Sessions.Take(2).Select(s => $"{s.Session.Name} {s.Session.Progress:0} %")) + (r.InstantRecoveries.Count > 0 ? $" · {r.InstantRecoveries.Count} instant recovery" : string.Empty),
        HomeCards.Timeline when data.Timeline is { } t => $"{t.Lanes.Count} lanes · {t.Lanes.SelectMany(l => l.Spans).Count(s => s.State == HomeSpanStates.Planned)} planned runs in the next 24 h",
        HomeCards.Upcoming when data.Upcoming is { } u => u.Count == 0 ? "Nothing planned in the next 24 hours." : $"Next: {u[0].Name}" + (u[0].StartUtc is { } at ? $" {At(at, data.NowUtc)}" : u[0].After is { } after ? $" after {after}" : string.Empty) + $" · {u.Count} in 24 h",
        HomeCards.Repositories when data.Repositories is { } rs => string.Join(" · ", rs.Take(3).Select(r => $"{r.Name} {Used(r):0} %" + (r.DaysLeft is { } d ? $", ~{d:0} days left" : string.Empty))),
        HomeCards.Infrastructure when data.Infrastructure is { } i => i.FirstOrDefault(r => r.State != "ok") is { } bad ? $"{bad.Name}: {bad.Problem}" : $"All {i.Sum(r => r.Total)} online",
        HomeCards.Sessions when data.Sessions is { } s => s.Count == 0 ? "No sessions yet." : $"Last: {s[0].Name} · {s[0].State}",
        HomeCards.RestorePointAge when data.RestorePointAge is { } p => $"{p.Under24Hours} under 24 h · {p.OneToThreeDays + p.ThreeToSevenDays + p.Older} older · {p.NoPoint} without",
        HomeCards.InstantRecoveries when data.InstantRecoveries is { } ir => ir.Count == 0 ? "None running." : $"{ir.Count} running",
        HomeCards.StorageSnapshots when data.StorageSnapshots is { } st => st.Count == 0 ? "No storage system." : string.Join(" · ", st.Select(x => $"{x.Name} {x.Status}")),
        HomeCards.Tape when data.Tape is { } tp => $"{tp.Libraries.Count} libraries · {tp.Pools.Sum(x => x.Usable)} usable tapes" + (tp.PendingRequests > 0 ? $" · {tp.PendingRequests} requests" : string.Empty),
        HomeCards.Sql when data.Sql is { } q => q.Count == 0 ? "No SQL Server backups." : $"{q.Count} servers" + (q.Count(x => x.LogLate) is > 0 and var late ? $" · {late} late" : string.Empty),
        HomeCards.Actions => "Restore a VM, files, instant recovery, SQL database, run a job",
        _ => string.Empty,
    };

    public static double Used(HomeRepositoryDto repository) => repository.TotalBytes > 0 ? 100.0 * (repository.TotalBytes - repository.FreeBytes) / repository.TotalBytes : 0;
}
