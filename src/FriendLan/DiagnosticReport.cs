using System.Diagnostics;
using System.Text;

namespace FriendLan;

public static class DiagnosticReport
{
    public static async Task<string> CreateAsync(DiagnosticJournal journal, string sessionDetails, string settings, IEnumerable<string> destinations, string? stun = null)
    {
        journal.Write("REPORT", "Начат сбор отчёта; системные сетевые настройки только читаются.");
        var dns = await ResolveStunAsync(stun);
        string system = await CollectWindowsAsync(dns.Addresses.Concat(destinations));
        journal.Write("REPORT", "Снимок Windows собран.");
        return DiagnosticJournal.Sanitize($"""
            FriendLan diagnostic report v1
            App version: {typeof(DiagnosticReport).Assembly.GetName().Version}
            Report UTC: {DateTimeOffset.UtcNow:O}
            Local time: {DateTimeOffset.Now:O}
            Run ID: {journal.RunId}
            OS: {Environment.OSVersion}; runtime: {Environment.Version}; x64: {Environment.Is64BitProcess}
            Contains local/public network addresses and adapter names; no invite codes, ICE passwords or game payloads.

            === SETTINGS ===
            {settings}

            === SESSION / ICE CANDIDATES / CONNECTIVITY CHECKS ===
            {sessionDetails}

            === WINDOWS NETWORK SNAPSHOT (READ ONLY) ===
            STUN DNS resolution:
            {dns.Text}
            {system}

            === EVENT TIMELINE (UTC) ===
            {journal.Snapshot()}

            === AUTO LOG ===
            File: {journal.FilePath ?? "unavailable"}
            Write error: {journal.WriteError ?? "none"}
            """);
    }

    private static async Task<(string Text, string[] Addresses)> ResolveStunAsync(string? stun)
    {
        string[] servers;
        try { servers = StunServers.Parse(stun); }
        catch (FormatException ex) { return (ex.Message, []); }
        var results = await Task.WhenAll(servers.Select(async server =>
        {
            try
            {
                var uri = new Uri("udp://" + server[5..]);
                var addresses = await System.Net.Dns.GetHostAddressesAsync(uri.DnsSafeHost).WaitAsync(TimeSpan.FromSeconds(5));
                return (Text: server + " => " + string.Join(", ", addresses.Select(a => a.ToString())), Addresses: addresses.Select(a => a.ToString()).ToArray());
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or TimeoutException or UriFormatException or ArgumentException)
            { return (Text: server + " => DNS ERROR: " + ex.Message, Addresses: Array.Empty<string>()); }
        }));
        return (string.Join("\n", results.Select(r => r.Text)), results.SelectMany(r => r.Addresses).Distinct().ToArray());
    }

    private static async Task<string> CollectWindowsAsync(IEnumerable<string> destinations)
    {
        string script = Path.Combine(AppContext.BaseDirectory, "network", "Collect-Diagnostics.ps1");
        if (!File.Exists(script)) return "Collection script missing: " + script;
        var addresses = destinations.Where(s => System.Net.IPAddress.TryParse(s, out _)).Distinct().Take(40);
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-FriendLanProcessId", Environment.ProcessId.ToString(), "-Destinations", string.Join(';', addresses) }) info.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(info) ?? throw new IOException("PowerShell did not start");
            var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); } catch (InvalidOperationException) { }
                return "Collection timed out after 30 seconds. Partial output:\n" + await output + "\n" + await errors;
            }
            return $"Exit code: {process.ExitCode}\n" + await output + "\n" + await errors;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        { return "Collection failed: " + ex.Message; }
    }
}
