using ClosedXML.Excel;

namespace F9SDMS.Services
{
    /// <summary>Status history as an Excel file: one row per status change, plus totals per person.</summary>
    public static class StatusExcelExport
    {
        public static byte[] Build(IReadOnlyList<StatusHistory.Segment> segments, IReadOnlyDictionary<string, string> names, string periodLabel)
        {
            using var wb = new XLWorkbook();

            var log = wb.Worksheets.Add("Statuses");
            string[] headers = { "Name", "Date", "Start", "End", "Minutes", "Status", "Details", "Set automatically", "Overtime", "Rebuilt" };
            for (var i = 0; i < headers.Length; i++) log.Cell(1, i + 1).Value = headers[i];
            log.Row(1).Style.Font.Bold = true;

            var row = 2;
            foreach (var s in segments.OrderBy(s => Name(names, s.EmployeeId)).ThenBy(s => s.Start))
            {
                log.Cell(row, 1).Value = Name(names, s.EmployeeId);
                log.Cell(row, 2).Value = s.Start.Date;
                log.Cell(row, 2).Style.NumberFormat.Format = "ddd, mmm d, yyyy";
                log.Cell(row, 3).Value = s.Start;
                log.Cell(row, 3).Style.NumberFormat.Format = "h:mm AM/PM";
                log.Cell(row, 4).Value = s.End;
                log.Cell(row, 4).Style.NumberFormat.Format = "h:mm AM/PM";
                log.Cell(row, 5).Value = Math.Round(s.Length.TotalMinutes, 1);
                log.Cell(row, 6).Value = s.Label;
                log.Cell(row, 7).Value = s.Detail ?? "";
                log.Cell(row, 8).Value = s.IsAutomatic ? "Yes" : "";
                log.Cell(row, 9).Value = s.IsOvertime ? "Yes" : "";
                log.Cell(row, 10).Value = s.IsRebuilt ? "Yes" : "";
                row++;
            }
            if (row > 2) log.Range(1, 1, row - 1, headers.Length).SetAutoFilter();
            log.SheetView.FreezeRows(1);
            log.Columns().AdjustToContents();

            var totals = wb.Worksheets.Add("Totals");
            totals.Cell(1, 1).Value = $"Status totals · {periodLabel}";
            totals.Cell(1, 1).Style.Font.Bold = true;
            totals.Cell(3, 1).Value = "Name";
            totals.Cell(3, 2).Value = "Status";
            totals.Cell(3, 3).Value = "Hours";
            totals.Row(3).Style.Font.Bold = true;
            row = 4;
            foreach (var person in segments.GroupBy(s => s.EmployeeId).OrderBy(g => Name(names, g.Key)))
            {
                foreach (var t in StatusHistory.Totals(person))
                {
                    totals.Cell(row, 1).Value = Name(names, person.Key);
                    totals.Cell(row, 2).Value = t.Label;
                    totals.Cell(row, 3).Value = Math.Round(t.Total.TotalHours, 2);
                    totals.Cell(row, 3).Style.NumberFormat.Format = "0.00";
                    row++;
                }
            }
            totals.Columns().AdjustToContents();

            using var stream = new MemoryStream();
            wb.SaveAs(stream);
            return stream.ToArray();
        }

        private static string Name(IReadOnlyDictionary<string, string> names, string id) =>
            names.TryGetValue(id, out var n) ? n : "Unknown";
    }
}
