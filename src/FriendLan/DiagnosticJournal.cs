using System.Text;
using System.Text.RegularExpressions;

namespace FriendLan;

// No SDP, credentials or packet payloads should reach this journal.
public sealed class DiagnosticJournal : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<string> _recent = new();
    private StreamWriter? _writer;
    private int _characters;
    public string? FilePath { get; private set; }
    public string? WriteError { get; private set; }
    public Guid RunId { get; } = Guid.NewGuid();
    public DateTimeOffset Started { get; } = DateTimeOffset.UtcNow;

    public DiagnosticJournal(string? directory = null)
    {
        foreach (string folder in directory != null ? new[] { directory } : new[]
        {
            Path.Combine(AppContext.BaseDirectory, "logs"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FriendLan", "logs")
        })
        {
            try
            {
                Directory.CreateDirectory(folder);
                FilePath = Path.Combine(folder, $"FriendLan-{Started:yyyyMMdd-HHmmss}-{RunId.ToString("N")[..8]}.log");
                _writer = Open(FilePath); WriteError = null; break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { FilePath = null; WriteError = ex.Message; }
        }
        Write("APP", $"FriendLan {typeof(DiagnosticJournal).Assembly.GetName().Version}; run={RunId}; started={Started:O}");
    }

    private static StreamWriter Open(string path) => new(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };

    public static string Sanitize(string value)
    {
        value = Regex.Replace(value, @"FL1\.[A-Za-z0-9+/=]+", "[INVITE REDACTED]");
        value = Regex.Replace(value, @"(?im)^.*(?:a=ice-pwd:|a=ice-ufrag:|a=fingerprint:|a=crypto:).*$", "[SDP SECRET REDACTED]");
        value = Regex.Replace(value, @"(?i)\b(?:password|ice-pwd|ice-ufrag|usernameFragment)\s*[:=]\s*[^\s,;]+", "[SECRET REDACTED]");
        return value;
    }

    public void Write(string category, string text)
    {
        if (text.Length > 32_000) text = text[..32_000] + " [TRUNCATED]";
        string line = $"[{DateTimeOffset.UtcNow:O}] [{category}] {Sanitize(text)}";
        lock (_gate)
        {
            _recent.Enqueue(line); _characters += line.Length;
            while (_characters > 2_000_000 && _recent.Count > 1) _characters -= _recent.Dequeue().Length;
            try
            {
                if (_writer != null && _writer.BaseStream.Length > 4_000_000)
                {
                    _writer.Dispose(); _writer = null;
                    File.Move(FilePath!, FilePath! + ".previous", true);
                    _writer = Open(FilePath!);
                }
                _writer?.WriteLine(line);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
            { WriteError = ex.Message; CloseWriter(); }
        }
    }

    public string Snapshot() { lock (_gate) return string.Join(Environment.NewLine, _recent); }
    private void CloseWriter()
    {
        var writer = _writer; _writer = null;
        try { writer?.Dispose(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException) { WriteError = ex.Message; }
    }
    public void Dispose() { lock (_gate) CloseWriter(); }
}
