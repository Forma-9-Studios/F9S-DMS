using F9SDMS.Data;
using Microsoft.EntityFrameworkCore;

namespace F9SDMS.Services
{
    /// <summary>
    /// Fills the status history for days before it existed, from what was already saved: clock-in
    /// and clock-out times, logged project hours (Project work, Checking, Assist) and the 3:00 to
    /// 4:00 PM lunch. Other statuses (Break, Meeting, Email...) weren't saved back then, so that
    /// time becomes "Not recorded". Rebuilt rows are marked <see cref="StatusEntry.IsRebuilt"/>.
    /// Runs once at startup; it only fills sessions that ended before real status history began and
    /// have no history yet, so running it again changes nothing.
    /// </summary>
    public static class StatusBackfill
    {
        public const string NotRecorded = "Not recorded";

        public static async Task<int> RunAsync(ApplicationDbContext db, DateTime now, CancellationToken ct = default)
        {
            // Real status history starts at its first recorded (not rebuilt) entry, or now.
            var liveFrom = await db.StatusEntries.Where(e => !e.IsRebuilt)
                .OrderBy(e => e.StartedAt).Select(e => (DateTime?)e.StartedAt).FirstOrDefaultAsync(ct) ?? now;

            var covered = await db.StatusEntries.Select(e => e.AttendanceSessionId).Distinct().ToListAsync(ct);
            var coveredSet = covered.ToHashSet();

            var sessions = (await db.AttendanceSessions.AsNoTracking()
                    .Where(s => s.ClockOutTime != null && s.ClockInTime < liveFrom)
                    .ToListAsync(ct))
                .Where(s => !coveredSet.Contains(s.Id))
                .ToList();
            if (sessions.Count == 0) return 0;

            var added = 0;
            foreach (var byEmployee in sessions.GroupBy(s => s.EmployeeId))
            {
                var employeeId = byEmployee.Key;
                var first = byEmployee.Min(s => s.ClockInTime);
                var last = byEmployee.Max(s => s.ClockOutTime!.Value);

                var work = await db.ProjectTimeEntries.AsNoTracking()
                    .Where(t => t.EmployeeId == employeeId && t.StartTime < last && (t.EndTime == null || t.EndTime > first))
                    .OrderBy(t => t.StartTime)
                    .Select(t => new
                    {
                        t.StartTime,
                        t.EndTime,
                        t.WorkType,
                        t.ProjectId,
                        t.TaskId,
                        Project = t.Project != null ? t.Project.Sample : null,
                        Sub = t.Subcategory != null ? t.Subcategory.Name : null,
                        Task = t.Task != null ? t.Task.Name : null
                    })
                    .ToListAsync(ct);

                foreach (var session in byEmployee)
                {
                    var start = session.ClockInTime;
                    var end = session.ClockOutTime!.Value;
                    if (end <= start) continue;

                    var cursor = start;
                    void Gap(DateTime from, DateTime to)
                    {
                        // Inside the gap, 3:00 to 4:00 PM was the automatic lunch break.
                        foreach (var (a, b, lunch) in SplitByLunch(from, to))
                        {
                            Add(a, b, StatusEntry.KindStatus, lunch ? LunchBreakService.LunchStatus : NotRecorded, null, null, null, lunch);
                        }
                    }

                    void Add(DateTime from, DateTime to, string kind, string status, string? detail, int? projectId, int? taskId, bool automatic)
                    {
                        if (to <= from) return;
                        db.StatusEntries.Add(new StatusEntry
                        {
                            EmployeeId = employeeId,
                            AttendanceSessionId = session.Id,
                            Kind = kind,
                            Status = status,
                            Detail = detail is { Length: > 300 } ? detail[..300] : detail,
                            ProjectId = projectId,
                            TaskId = taskId,
                            StartedAt = from,
                            EndedAt = to,
                            IsAutomatic = automatic,
                            IsOvertime = session.IsOvertime,
                            IsRebuilt = true
                        });
                        added++;
                    }

                    foreach (var w in work)
                    {
                        var from = w.StartTime < cursor ? cursor : w.StartTime;
                        var to = (w.EndTime ?? end) > end ? end : (w.EndTime ?? end);
                        if (to <= from) continue;
                        if (from > cursor) Gap(cursor, from);

                        var (kind, status) = w.WorkType switch
                        {
                            ProjectOptions.WorkChecking => (StatusEntry.KindCheck, "Checking"),
                            ProjectOptions.WorkAssist => (StatusEntry.KindAssist, "Assist"),
                            _ => (StatusEntry.KindWork, "Project work")
                        };
                        var detail = string.Join(" › ", new[] { w.Project, w.Sub, w.Task }.Where(x => !string.IsNullOrEmpty(x)));
                        Add(from, to, kind, status, detail.Length == 0 ? null : detail, w.ProjectId, w.TaskId, false);
                        cursor = to;
                    }
                    if (cursor < end) Gap(cursor, end);
                }

                await db.SaveChangesAsync(ct);
            }
            return added;
        }

        /// <summary>Splits [from, to) into pieces, flagging the parts that fall in a 3:00–4:00 PM lunch.</summary>
        private static IEnumerable<(DateTime From, DateTime To, bool Lunch)> SplitByLunch(DateTime from, DateTime to)
        {
            var cursor = from;
            while (cursor < to)
            {
                var lunchStart = cursor.Date + AttendanceRules.LunchStart;
                var lunchEnd = cursor.Date + AttendanceRules.LunchEnd;
                if (cursor >= lunchEnd)
                {
                    // Past today's lunch: run to tomorrow's, or the end.
                    var next = cursor.Date.AddDays(1) + AttendanceRules.LunchStart;
                    var stop = next < to ? next : to;
                    yield return (cursor, stop, false);
                    cursor = stop;
                }
                else if (cursor < lunchStart)
                {
                    var stop = lunchStart < to ? lunchStart : to;
                    yield return (cursor, stop, false);
                    cursor = stop;
                }
                else
                {
                    var stop = lunchEnd < to ? lunchEnd : to;
                    yield return (cursor, stop, true);
                    cursor = stop;
                }
            }
        }
    }
}
