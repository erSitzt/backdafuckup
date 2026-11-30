using System.Net.Http.Json;
using Backdafuckup.Contracts;
using Backdafuckup.Core.Operations;
using Backdafuckup.Server.Data;
using Backdafuckup.Server.Engine;
using Backdafuckup.Tape.Format;
using Microsoft.EntityFrameworkCore;

namespace Backdafuckup.Demo;

/// <summary>
/// The tape library on the backup server: LTO-9 cartridges, an encrypted weekly media pool and a tape job that copies
/// the newest restore point of every VM and namespace on Saturdays. The library, key, pool and job are set up through
/// the API; the two Saturdays of the fortnight (sessions, sets, the tapes written, the copies) are written into the
/// catalog.
/// </summary>
internal static class DemoTape
{
    private const long Lto9 = 18_000_000_000_000;

    public const string JobName = "Weekly to tape";

    private static readonly string[] Barcodes = [.. Enumerable.Range(1, 14).Select(i => $"CRP{i:D3}L9")];

    public static async Task SetUpAsync(DemoInstance demo, HttpClient api, IReadOnlyList<Guid> jobIds, CancellationToken ct)
    {
        for (var i = 0; i < Barcodes.Length; i++)
        {
            demo.TapeLibrary.AddCartridge(Barcodes[i], Lto9);
        }

        demo.TapeLibrary.AddCartridge("CLN001CU", 0, cleaning: true);
        var library = await DemoSetup.Read<TapeLibraryDto>(api.PostAsJsonAsync("api/tape/libraries",
            new CreateTapeLibraryDto("Tape library", "local", "LIB0001", [new("DRV0001", 256, "Drive 1"), new("DRV0002", 257, "Drive 2")]), ct));
        await DemoSetup.Ok(api.PostAsync($"api/tape/libraries/{library.Id}/inventory", null, ct));
        var key = await DemoSetup.Read<TapeKeyDto>(api.PostAsJsonAsync("api/tape/keys", new CreateTapeKeyDto("Tape key 2026", DemoCompany.Password), ct));
        var pool = await DemoSetup.Read<MediaPoolDto>(api.PostAsJsonAsync("api/tape/pools",
            new MediaPoolRequestDto("Weekly", library.Id, "Weekly", DemoCompany.TimeZone, RetentionDays: 91, Encryption: "Software", KeyId: key.Id), ct));
        await DemoSetup.Ok(api.PostAsJsonAsync("api/tape/jobs", new TapeJobRequestDto(
            JobName, pool.Id, jobIds, Schedule: new ScheduleDto("Weekly", "10:00", [DayOfWeek.Saturday], DemoCompany.TimeZone)), ct));
    }

    /// <summary>The last two Saturdays: each wrote the newest restore points into a new set on one tape.</summary>
    public static async Task WriteAsync(DemoInstance demo, CancellationToken ct)
    {
        await using var db = await demo.CatalogAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(DemoCompany.TimeZone);
        var job = await db.TapeJobs.SingleAsync(j => j.Name == JobName, ct);
        var pool = await db.MediaPools.SingleAsync(p => p.Id == job.PoolId, ct);
        var media = await db.TapeMedia.Where(m => m.Kind == TapeMediumKind.Data).OrderBy(m => m.Barcode).ToListAsync(ct);
        var primary = await db.Repositories.SingleAsync(r => r.Name == "Primary", ct);
        var points = await db.RestorePoints.Where(p => p.RepositoryId == primary.Id).ToListAsync(ct);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var saturdays = Enumerable.Range(0, 14).Select(d => today.AddDays(-d)).Where(d => d.DayOfWeek == DayOfWeek.Saturday)
            .Select(d => new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(d.ToDateTime(new TimeOnly(10, 0)), zone), TimeSpan.Zero))
            .Where(t => t < now).OrderBy(t => t).ToList();
        for (var run = 0; run < saturdays.Count; run++)
        {
            var start = saturdays[run];
            var newest = points.Where(p => p.CreatedUtc < start).GroupBy(p => p.VmNativeId).Select(g => g.OrderBy(p => p.CreatedUtc).Last()).OrderBy(p => p.JobName).ThenBy(p => p.VmName).ToList();
            var tape = media[run];
            var bytes = newest.Sum(p => p.LogicalBytes / 3);
            var end = start.AddSeconds(bytes / 285e6);
            var set = new MediaSetEntity
            {
                PoolId = pool.Id,
                State = run == saturdays.Count - 1 ? MediaSetState.Open : MediaSetState.Closed,
                CreatedUtc = start,
                ClosedUtc = run == saturdays.Count - 1 ? null : saturdays[run + 1],
                ExpiresUtc = end.AddDays(91),
                Media = 1,
                Bytes = bytes,
            };
            db.MediaSets.Add(set);
            tape.State = TapeMediumState.Appendable;
            tape.PoolId = pool.Id;
            tape.SetId = set.Id;
            tape.Sequence = 1;
            tape.FileCount = newest.Count + 2;
            tape.BytesWritten = bytes;
            tape.RemainingBytes = Lto9 - bytes;
            tape.LabelName = $"{pool.Name} {start.ToOffset(zone.GetUtcOffset(start)):yyyy-MM-dd}";
            tape.LabelEncryption = "software";
            tape.LabelledUtc = start.AddMinutes(1);
            tape.LastWrittenUtc = end;

            var summary = $"{newest.Count} restore point(s) copied to {tape.Barcode}: {VmBackupTask.Format(bytes)} new, 0 chunk(s) the set had already.";
            var session = new SessionEntity
            {
                Id = Guid.CreateVersion7(start),
                Kind = SessionKind.TapeBackup,
                Name = JobName,
                TriggeredBy = "Schedule",
                CreatedUtc = start,
                StartedUtc = start,
                EndedUtc = end,
                State = SessionState.Succeeded,
                Progress = 100,
                TransferredBytes = bytes,
                Summary = summary,
            };
            db.Sessions.Add(session);
            db.SessionLog.Add(new SessionLogEntry { SessionId = session.Id, TimestampUtc = start, Severity = LogSeverity.Info, Message = $"Tape job {JobName}: {newest.Count} restore point(s) to copy into a new set of media pool {pool.Name}; {tape.Barcode} loaded into Drive 1." });
            db.SessionLog.Add(new SessionLogEntry { SessionId = session.Id, TimestampUtc = start.AddMinutes(1), Severity = LogSeverity.Info, Message = $"{tape.Barcode}: labelled for set {tape.LabelName}, encrypted with key Tape key 2026." });
            db.SessionLog.Add(new SessionLogEntry { SessionId = session.Id, TimestampUtc = end, Severity = LogSeverity.Info, Message = $"Session finished: Succeeded. {summary}" });

            var file = 2;
            foreach (var point in newest)
            {
                db.TapeCopies.Add(new TapeCopyEntity
                {
                    SetId = set.Id,
                    PoolId = pool.Id,
                    Kind = TapeFileTypes.RestorePoint,
                    OriginalId = point.Id,
                    RepositoryId = point.RepositoryId,
                    JobName = point.JobName,
                    VmId = point.VmNativeId,
                    VmName = point.VmName,
                    ObjectKind = point.ObjectKind,
                    CreatedUtc = point.CreatedUtc,
                    CopiedUtc = end,
                    SessionId = session.Id,
                    Sequence = 1,
                    FileNumber = file++,
                    NeededSequences = [1],
                    StoredBytes = point.LogicalBytes / 3,
                    Manifest = "{}",
                });
            }

            job.LastRunUtc = start;
            job.LastResult = SessionResult.Success;
        }

        await db.SaveChangesAsync(ct);
    }
}
