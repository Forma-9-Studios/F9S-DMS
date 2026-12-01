using F9SDMS.Data;
using Microsoft.EntityFrameworkCore;

namespace F9SDMS.Services
{
    /// <summary>Reads the status history for the team drawer and the Status history page.</summary>
    public static class StatusHistory
    {
        /// <summary>A stretch of one status, cut to the period asked for. <see cref="Ongoing"/>: still going now.</summary>
        public sealed record Segment(string EmployeeId, string Key, string Label, string? Detail,
            DateTime Start, DateTime End, bool Ongoing, bool IsAutomatic, bool IsOvertime, bool IsRebuilt = false)
        {
            public TimeSpan Length => End - Start;
        }

        /// <summary>Someone whose history the viewer may see.</summary>
        public sealed record Person(string Id, string Name, string Initials, string? PhotoUrl, string? ManagerId, bool IsManager, bool IsActive);

        /// <summary>Colour group of a status (the CSS class is sh-{key}), in legend order.</summary>
        public static readonly string[] KeyOrder = { "work", "check", "assist", "meet", "email", "timesheet", "it", "avail", "break", "idle", "lunch", "other", "none" };

        public static string KeyFor(string kind, string status) => kind switch
        {
            StatusEntry.KindWork => "work",
            StatusEntry.KindCheck => "check",
            StatusEntry.KindAssist => "assist",
            _ => status switch
            {
                "Meeting" => "meet",
                "Break" => "break",
                LunchBreakService.LunchStatus => "lunch",
                "Email" => "email",
                "Timesheet" => "timesheet",
                "IT Maintenance" => "it",
                "Idle" => "idle",
                "Available" => "avail",
                StatusBackfill.NotRecorded => "none",
                _ => "other"
            }
        };

        /// <summary>Everyone's statuses between <paramref name="from"/> and <paramref name="to"/>, oldest first.</summary>
        public static async Task<List<Segment>> GetAsync(ApplicationDbContext db, IReadOnlyCollection<string> employeeIds,
            DateTime from, DateTime to, DateTime now)
        {
            if (employeeIds.Count == 0) return new();
            var rows = await db.StatusEntries.AsNoTracking()
                .Where(e => employeeIds.Contains(e.EmployeeId) && e.StartedAt < to && (e.EndedAt == null || e.EndedAt > from))
                .OrderBy(e => e.StartedAt)
                .ToListAsync();

            var result = new List<Segment>();
            foreach (var e in rows)
            {
                var start = e.StartedAt < from ? from : e.StartedAt;
                var end = e.EndedAt ?? now;
                if (end > to) end = to;
                if (end <= start) continue;
                result.Add(new Segment(e.EmployeeId, KeyFor(e.Kind, e.Status), e.Status, e.Detail, start, end,
                    e.EndedAt is null && end >= now.AddSeconds(-1), e.IsAutomatic, e.IsOvertime, e.IsRebuilt));
            }
            return result;
        }

        /// <summary>Time per status (custom statuses each get their own line), biggest groups first in legend order.</summary>
        public static List<(string Key, string Label, TimeSpan Total)> Totals(IEnumerable<Segment> segments) =>
            segments.GroupBy(s => (s.Key, s.Label))
                .Select(g => (g.Key.Key, g.Key.Label, Total: g.Aggregate(TimeSpan.Zero, (sum, s) => sum + s.Length)))
                .OrderBy(t => Array.IndexOf(KeyOrder, t.Key))
                .ThenByDescending(t => t.Total)
                .ToList();

        /// <summary>
        /// Whose history the viewer can open: admins and managers everyone, employees only
        /// themselves. Former employees are included for admins (marked inactive).
        /// </summary>
        public static async Task<List<Person>> VisiblePeopleAsync(ApplicationDbContext db, string viewerId, bool isAdmin, bool isManager)
        {
            var roleIds = await db.Roles.Where(r => r.Name == "Admin" || r.Name == "Manager")
                .ToDictionaryAsync(r => r.Name!, r => r.Id);
            var adminIds = roleIds.TryGetValue("Admin", out var a)
                ? await db.UserRoles.Where(ur => ur.RoleId == a).Select(ur => ur.UserId).ToListAsync()
                : new List<string>();
            var managerIds = (roleIds.TryGetValue("Manager", out var m)
                ? await db.UserRoles.Where(ur => ur.RoleId == m).Select(ur => ur.UserId).ToListAsync()
                : new List<string>()).ToHashSet();

            var query = db.Users.AsNoTracking().Where(u => !adminIds.Contains(u.Id));
            if (isAdmin)
            {
                // everyone (not other admins)
            }
            else if (isManager)
            {
                // Everyone currently employed (their own team is picked out with "My team").
                query = query.Where(u => u.Id == viewerId || u.DeactivatedAt == null);
            }
            else
            {
                query = query.Where(u => u.Id == viewerId);
            }

            var users = await query.Select(u => new { u.Id, u.FirstName, u.LastName, u.Email, u.PhotoUpdatedAt, u.TeamManagerId, u.DeactivatedAt }).ToListAsync();
            return users.Select(u =>
            {
                var first = string.IsNullOrWhiteSpace(u.FirstName) ? (u.Email ?? "?") : u.FirstName;
                var initials = (first[..1] + (string.IsNullOrWhiteSpace(u.LastName) ? "" : u.LastName[..1])).ToUpper();
                return new Person(u.Id, $"{first} {u.LastName}".Trim(), initials, ProfilePhotos.Url(u.Id, u.PhotoUpdatedAt),
                    u.TeamManagerId, managerIds.Contains(u.Id), u.DeactivatedAt is null);
            })
            .OrderByDescending(p => p.Id == viewerId)
            .ThenByDescending(p => p.IsActive)
            .ThenBy(p => p.Name)
            .ToList();
        }

        /// <summary>"2 h 05 m" / "40 m".</summary>
        public static string Format(TimeSpan span)
        {
            var minutes = Math.Max(0, (int)Math.Round(span.TotalMinutes));
            return minutes >= 60 ? $"{minutes / 60} h {minutes % 60:D2} m" : $"{minutes} m";
        }

        /// <summary>The hours a day's bar shows: 11 AM to 8 PM, stretched to fit earlier or later statuses.</summary>
        public static (DateTime Start, DateTime End) DayWindow(DateTime day, IEnumerable<Segment> segments)
        {
            var start = day.Date + AttendanceRules.WorkStart;
            var end = day.Date.AddHours(20);
            foreach (var s in segments)
            {
                if (s.Start < start) start = s.Start.Date.AddHours(s.Start.Hour);
                if (s.End > end) end = s.End.Minute == 0 && s.End.Second == 0 ? s.End : s.End.Date.AddHours(s.End.Hour + 1);
            }
            if (start < day.Date) start = day.Date;
            if (end > day.Date.AddDays(1)) end = day.Date.AddDays(1);
            return (start, end);
        }
    }
}
