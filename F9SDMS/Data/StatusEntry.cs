using System.ComponentModel.DataAnnotations;

namespace F9SDMS.Data
{
    /// <summary>
    /// One stretch of time in a status while clocked in: from when someone changed to it until they
    /// changed to something else or clocked out (EndedAt is null while it's still going). Recorded
    /// for every status (Available, Email, Meeting, Break, Lunch Break, project work, Checking,
    /// Assist...) and kept for good, for the Status history page.
    /// </summary>
    public class StatusEntry
    {
        public const string KindWork = "work";
        public const string KindCheck = "check";
        public const string KindAssist = "assist";
        public const string KindStatus = "status";

        [Key]
        public int Id { get; set; }

        [Required]
        public string EmployeeId { get; set; } = string.Empty;

        /// <summary>The attendance session it happened in.</summary>
        public int AttendanceSessionId { get; set; }

        /// <summary><see cref="KindWork"/>, <see cref="KindCheck"/>, <see cref="KindAssist"/> or <see cref="KindStatus"/> (any other status).</summary>
        [Required, MaxLength(20)]
        public string Kind { get; set; } = KindStatus;

        /// <summary>"Project work", "Checking", "Assist", or the status itself ("Meeting", "Break"...).</summary>
        [Required, MaxLength(100)]
        public string Status { get; set; } = string.Empty;

        /// <summary>What it was about, as it read at the time: the project and task, or who was helped.</summary>
        [MaxLength(300)]
        public string? Detail { get; set; }

        public int? ProjectId { get; set; }
        public int? TaskId { get; set; }
        public int? CheckId { get; set; }
        public string? AssistedUserId { get; set; }

        public DateTime StartedAt { get; set; }
        public DateTime? EndedAt { get; set; }

        /// <summary>Set by the app rather than the person (lunch break at 3:00 PM, back to Available at 4:00 PM).</summary>
        public bool IsAutomatic { get; set; }

        /// <summary>Happened during an overtime session.</summary>
        public bool IsOvertime { get; set; }

        /// <summary>
        /// Rebuilt afterwards for a day before status history existed (from clock-in times and
        /// project hours), so other statuses show as "Not recorded".
        /// </summary>
        public bool IsRebuilt { get; set; }
    }
}
