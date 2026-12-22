using FriendLan;

internal static class DiagnosticTests
{
    public static async Task<int> RunAsync()
    {
        int checks = 0;
        void Check(bool condition, string label)
        { if (!condition) throw new Exception("FAIL: " + label); checks++; Console.WriteLine("PASS: " + label); }
        string folder = Path.Combine(Path.GetTempPath(), "FriendLan-diagnostics-" + Guid.NewGuid().ToString("N"));
        try
        {
            string file;
            using (var journal = new DiagnosticJournal(folder))
            {
                file = journal.FilePath ?? throw new Exception("Journal file was not created");
                journal.Write("TEST", "a=ice-pwd:DO_NOT_SHARE\na=ice-ufrag:PRIVATE_USER\nFL1.ABCD1234=\nordinary diagnostic line");
                using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                string persisted = await reader.ReadToEndAsync();
                reader.Dispose();
                Check(persisted.Contains("ordinary diagnostic line") && !persisted.Contains("DO_NOT_SHARE") && !persisted.Contains("PRIVATE_USER") && !persisted.Contains("FL1.ABCD"),
                    "automatic log persists events while redacting signaling secrets");
                Parallel.For(0, 100, i => journal.Write("PARALLEL", "event-" + i));
                Check(journal.Snapshot().Split('\n').Count(line => line.Contains("[PARALLEL]")) == 100,
                    "concurrent networking events are not lost in the journal");
                for (int i = 0; i < 180; i++) journal.Write("SIZE", new string('x', 24_000));
                Check(File.Exists(file + ".previous") && new FileInfo(file).Length < 4_100_000,
                    "automatic log rotates after four megabytes");
                Check(journal.Snapshot().Length < 2_100_000, "in-memory event history stays bounded");
                journal.Write("TEST", "FINAL_DIAGNOSTIC_EVENT");
                string report = await DiagnosticReport.CreateAsync(journal,
                    "failed-attempt-retained\na=ice-pwd:REPORT_SECRET\n" + new string('s', 40_000),
                    "test settings", new[] { "127.0.0.1", "invalid;argument" });
                Check(report.Contains("=== WINDOWS NETWORK SNAPSHOT") && report.Contains("=== EVENT TIMELINE") && report.Contains("FINAL_DIAGNOSTIC_EVENT") && report.Contains("failed-attempt-retained"),
                    "saved report retains session, system data and full timeline beyond 32K");
                Check(report.Contains("--- Adapters ---") && report.Contains("--- Best route to 127.0.0.1 ---") && report.Contains("--- FriendLan UDP sockets ---") && !report.Contains("Collection failed:") && !report.Contains("Collection timed out"),
                    "read-only Windows collector supplies adapter, route and socket sections");
                Check(!report.Contains("REPORT_SECRET") && !report.Contains("DO_NOT_SHARE") && !report.Contains("invalid;argument"),
                    "exported report excludes passwords and rejects non-IP route inputs");
            }
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(true, "automatic log is flushed and closed on disposal");
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
        return checks;
    }
}
