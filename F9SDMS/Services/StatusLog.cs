using F9SDMS.Data;
using Microsoft.EntityFrameworkCore;

namespace F9SDMS.Services
{
    /// <summary>
    /// Keeps the status history (<see cref="StatusEntry"/>) in step with what people are doing.
    /// Compares each clocked-in person's current status with their open entry: when it changed, the
    /// open entry is closed and a new one started. When a session ends, its open entry is closed at
    /// the time the session ended. Called right after a status change (exact times) and every
    /// 20 seconds by <see cref="StatusLogService"/> (catches everything else, e.g. automatic logouts).
    /// </summary>
    public static class StatusLog
    {
        // One sync at a time, so two at once can't both start an entry for the same change.
        private static readonly SemaphoreSlim Gate = new(1, 1);

        private sealed record Wanted(string Kind, string Status, string? Detail, int? ProjectId, int? TaskId, int? CheckId, string? AssistedUserId);

        /// <summary>Records a change for one person (call after changing their status, clocking in, etc.).</summary>
        public static Task SyncAsync(ApplicationDbContext db, string employeeId, DateTime now, bool automatic = false) =>
            SyncCoreAsync(db, employeeId, now, automatic);

        /// <summary>Records changes for everyone.</summary>
        public static Task SyncAllAsync(ApplicationDbContext db, DateTime now, bool automatic = false) =>
            SyncCoreAsync(db, null, now, automatic);

        private static async Task SyncCoreAsync(ApplicationDbContext db, string? employeeId, DateTime now, bool automatic)
        {
            await Gate.WaitAsync();
            try
            {
                var sessionQuery = db.AttendanceSessions.AsNoTracking().Where(s => s.ClockOutTime == null);
                var entryQuery = db.StatusEntries.Where(e => e.EndedAt == null);
                if (employeeId is not null)
                {
                    sessionQuery = sessionQuery.Where(s => s.EmployeeId == employeeId);
                    entryQuery = entryQuery.Where(e => e.EmployeeId == employeeId);
                }

                var openSessions = await sessionQuery.ToListAsync();
                var openEntries = await entryQuery.ToListAsync();

                // Each person's running session (if they're clocked in).
                var active = openSessions
                    .Where(s => AttendanceRules.GetAutoClockOutTime(s, now) is null)
                    .GroupBy(s => s.EmployeeId)
                    .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.ClockInTime).First());

                var people = active.Keys.Union(openEntries.Select(e => e.EmployeeId)).ToList();
                if (people.Count == 0) return;

                var users = await db.Users.AsNoTracking().Where(u => people.Contains(u.Id)).ToDictionaryAsync(u => u.Id);

                // Sessions of the open entries, to close each entry when its session ended.
                var entrySessionIds = openEntries.Select(e => e.AttendanceSessionId).Distinct().ToList();
                var entrySessions = await db.AttendanceSessions.AsNoTracking()
                    .Where(s => entrySessionIds.Contains(s.Id))
                    .ToDictionaryAsync(s => s.Id);

                // Sessions that already have an entry (a new session's first entry starts at the clock-in).
                var activeIds = active.Values.Select(s => s.Id).ToList();
                var sessionsWithEntries = (await db.StatusEntries.AsNoTracking()
                    .Where(e => activeIds.Contains(e.AttendanceSessionId))
                    .Select(e => e.AttendanceSessionId)
                    .Distinct()
                    .ToListAsync()).ToHashSet();

                // Labels for Assist: who's being helped and on which task.
                var helpedIds = users.Values.Where(u => u.CurrentStatus == Assisting.Status && u.AssistingUserId != null)
                    .Select(u => u.AssistingUserId!).Distinct().ToList();
                var helpedNames = await db.Users.AsNoTracking().Where(u => helpedIds.Contains(u.Id))
                    .Select(u => new { u.Id, u.FirstName, u.LastName })
                    .ToDictionaryAsync(u => u.Id, u => $"{u.FirstName} {u.LastName}".Trim());
                var assistTaskIds = users.Values.Where(u => u.CurrentStatus == Assisting.Status && u.CurrentTaskId != null)
                    .Select(u => u.CurrentTaskId!.Value).Distinct().ToList();
                var taskLabels = await db.ProjectTasks.AsNoTracking().Where(t => assistTaskIds.Contains(t.Id))
                    .Select(t => new { t.Id, t.Name, Sub = t.Subcategory!.Name, Project = t.Project!.Sample })
                    .ToDictionaryAsync(t => t.Id, t => $"{t.Project} › {t.Sub} › {t.Name}");
                var assistProjectIds = users.Values.Where(u => u.CurrentStatus == Assisting.Status && u.CurrentTaskId == null && u.CurrentProjectId != null)
                    .Select(u => u.CurrentProjectId!.Value).Distinct().ToList();
                var projectLabels = await db.Projects.AsNoTracking().Where(p => assistProjectIds.Contains(p.Id))
                    .ToDictionaryAsync(p => p.Id, p => p.Sample);

                foreach (var person in people)
                {
                    active.TryGetValue(person, out var session);
                    users.TryGetValue(person, out var user);
                    var wanted = session is not null && user is not null
                        ? Describe(user, helpedNames, taskLabels, projectLabels)
                        : null;

                    StatusEntry? keep = null;
                    foreach (var entry in openEntries.Where(e => e.EmployeeId == person).OrderByDescending(e => e.StartedAt))
                    {
                        if (keep is null && wanted is not null && entry.AttendanceSessionId == session!.Id && Same(entry, wanted))
                        {
                            keep = entry;
                            continue;
                        }

                        DateTime end;
                        if (session is not null && entry.AttendanceSessionId == session.Id)
                        {
                            end = now;
                        }
                        else if (entrySessions.TryGetValue(entry.AttendanceSessionId, out var ended))
                        {
                            end = ended.ClockOutTime ?? AttendanceRules.GetAutoClockOutTime(ended, now) ?? now;
                        }
                        else
                        {
                            end = now;
                        }
                        entry.EndedAt = end < entry.StartedAt ? entry.StartedAt : end;
                    }

                    if (wanted is not null && keep is null)
                    {
                        var start = sessionsWithEntries.Contains(session!.Id) ? now : session.ClockInTime;
                        db.StatusEntries.Add(new StatusEntry
                        {
                            EmployeeId = person,
                            AttendanceSessionId = session.Id,
                            Kind = wanted.Kind,
                            Status = Trim(wanted.Status, 100)!,
                            Detail = Trim(wanted.Detail, 300),
                            ProjectId = wanted.ProjectId,
                            TaskId = wanted.TaskId,
                            CheckId = wanted.CheckId,
                            AssistedUserId = wanted.AssistedUserId,
                            StartedAt = start,
                            IsAutomatic = automatic,
                            IsOvertime = session.IsOvertime
                        });
                    }
                }

                await db.SaveChangesAsync();
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>What someone is doing right now, as a history entry.</summary>
        private static Wanted Describe(ApplicationUser user, Dictionary<string, string> helpedNames,
            Dictionary<int, string> taskLabels, Dictionary<int, string> projectLabels)
        {
            var status = string.IsNullOrWhiteSpace(user.CurrentStatus) ? "Available" : user.CurrentStatus.Trim();

            if (user.CurrentCheckId is int checkId)
            {
                const string prefix = "Checking · ";
                var detail = status.StartsWith(prefix, StringComparison.Ordinal) ? status[prefix.Length..] : status;
                return new Wanted(StatusEntry.KindCheck, "Checking", detail, user.CurrentProjectId, user.CurrentTaskId, checkId, null);
            }

            if (status == Assisting.Status && user.CurrentProjectId is int assistProject)
            {
                var who = user.AssistingUserId is string id && helpedNames.TryGetValue(id, out var n) ? n : "a colleague";
                var what = user.CurrentTaskId is int t && taskLabels.TryGetValue(t, out var label) ? label
                    : projectLabels.TryGetValue(assistProject, out var p) ? p : null;
                return new Wanted(StatusEntry.KindAssist, "Assist", what is null ? $"Helping {who}" : $"Helping {who} · {what}",
                    assistProject, user.CurrentTaskId, null, user.AssistingUserId);
            }

            if (user.CurrentProjectId is int projectId)
            {
                return new Wanted(StatusEntry.KindWork, "Project work", status, projectId, user.CurrentTaskId, null, null);
            }

            return new Wanted(StatusEntry.KindStatus, status, null, null, null, null, null);
        }

        private static bool Same(StatusEntry e, Wanted w) =>
            e.Kind == w.Kind && e.Status == Trim(w.Status, 100) && e.ProjectId == w.ProjectId && e.TaskId == w.TaskId
            && e.CheckId == w.CheckId && e.AssistedUserId == w.AssistedUserId;

        private static string? Trim(string? text, int max) =>
            text is null ? null : text.Length <= max ? text : text[..max];
    }

    /// <summary>Brings the status history up to date every 20 seconds (automatic logouts, changes made elsewhere).</summary>
    public class StatusLogService : BackgroundService
    {
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<StatusLogService> _logger;

        public StatusLogService(IServiceScopeFactory scopeFactory, ILogger<StatusLogService> logger)
        {
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            // Once at startup: rebuild history for days before status history existed.
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var clock = scope.ServiceProvider.GetRequiredService<IAppClock>();
                var added = await StatusBackfill.RunAsync(db, clock.Now, stoppingToken);
                if (added > 0) _logger.LogInformation("Rebuilt {Count} past status history entries.", added);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Rebuilding past status history failed.");
            }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    var clock = scope.ServiceProvider.GetRequiredService<IAppClock>();
                    await StatusLog.SyncAllAsync(db, clock.Now);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Updating the status history failed.");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
    }
}
