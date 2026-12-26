using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenRemote.Core.Logging;

public enum LogLevel
{
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warn = 3,
    Error = 4
}

public sealed record LogEntry(
    DateTimeOffset Timestamp,
    LogLevel Level,
    string Source,
    string Message)
{
    public string FormattedLine =>
        $"{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level.ToString().ToUpperInvariant()}] ({Source}) {Message}";
}

/// <summary>
/// Thread-safe persistent logger with daily rolling files, history reload on startup,
/// and time-range filtering/export (12h, 1d, 15d, 30d, All).
/// </summary>
public sealed class LogRingBuffer
{
    private static readonly Regex LineRegex = new(
        @"^(?<ts>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}(?:\.\d{1,3})?)\s+\[(?<lvl>[A-Z]+)\]\s+\((?<src>[^)]*)\)\s*(?<msg>.*)$",
        RegexOptions.Compiled);

    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly LinkedList<LogEntry> _entries = new();
    private string? _logDirectory;
    private int _retentionDays = 90;

    public event Action<LogEntry>? EntryAdded;

    public LogRingBuffer(int capacity = 5000)
    {
        if (capacity < 10) throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
    }

    public string? LogDirectory
    {
        get { lock (_gate) return _logDirectory; }
    }

    public void EnableFileLogging(string logDirectory, int retentionDays = 90)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(logDirectory);
                _logDirectory = logDirectory;
                _retentionDays = Math.Max(30, retentionDays);
                PruneOldFilesUnsafe();
                LoadRecentHistoryUnsafe();
            }
            catch
            {
                _logDirectory = null;
            }
        }
    }

    public void Write(LogLevel level, string source, string message)
    {
        var entry = new LogEntry(DateTimeOffset.Now, level, source, message);
        lock (_gate)
        {
            _entries.AddLast(entry);
            while (_entries.Count > _capacity)
            {
                _entries.RemoveFirst();
            }
            AppendToFileUnsafe(entry);
        }
        EntryAdded?.Invoke(entry);
    }

    private string GetDailyFilePathUnsafe(DateTimeOffset timestamp) =>
        Path.Combine(_logDirectory!, $"openremote-{timestamp:yyyy-MM-dd}.log");

    private void AppendToFileUnsafe(LogEntry entry)
    {
        if (string.IsNullOrEmpty(_logDirectory)) return;
        try
        {
            var path = GetDailyFilePathUnsafe(entry.Timestamp);
            File.AppendAllText(path, entry.FormattedLine + Environment.NewLine, Encoding.UTF8);
        }
        catch
        {
            // Never throw from logging path
        }
    }

    private void PruneOldFilesUnsafe()
    {
        if (string.IsNullOrEmpty(_logDirectory)) return;
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-_retentionDays);
            foreach (var file in Directory.GetFiles(_logDirectory, "openremote-*.log"))
            {
                var fi = new FileInfo(file);
                if (fi.LastWriteTimeUtc < cutoff)
                {
                    try { fi.Delete(); } catch { }
                }
            }
        }
        catch { }
    }

    private void LoadRecentHistoryUnsafe()
    {
        if (string.IsNullOrEmpty(_logDirectory)) return;
        try
        {
            var loaded = ReadAllEntriesFromDiskUnsafe(since: null);
            var tail = loaded.TakeLast(_capacity);
            foreach (var e in tail)
            {
                _entries.AddLast(e);
            }
            while (_entries.Count > _capacity)
            {
                _entries.RemoveFirst();
            }
        }
        catch { }
    }

    private List<LogEntry> ReadAllEntriesFromDiskUnsafe(DateTimeOffset? since)
    {
        var results = new List<LogEntry>();
        if (string.IsNullOrEmpty(_logDirectory) || !Directory.Exists(_logDirectory))
            return results;

        var files = Directory.GetFiles(_logDirectory, "openremote*.log*")
            .Where(f => f.EndsWith(".log", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".log.1", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => File.GetLastWriteTimeUtc(f))
            .ToList();

        foreach (var file in files)
        {
            try
            {
                if (since.HasValue && File.GetLastWriteTimeUtc(file) < since.Value.UtcDateTime.AddHours(-1))
                    continue;

                foreach (var line in File.ReadLines(file, Encoding.UTF8))
                {
                    var parsed = ParseLine(line);
                    if (parsed == null) continue;
                    if (since.HasValue && parsed.Timestamp < since.Value) continue;
                    results.Add(parsed);
                }
            }
            catch { }
        }
        results.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        return results;
    }

    private static LogEntry? ParseLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var m = LineRegex.Match(line);
        if (!m.Success) return null;

        if (!DateTime.TryParseExact(
                m.Groups["ts"].Value,
                new[] { "yyyy-MM-dd HH:mm:ss.fff", "yyyy-MM-dd HH:mm:ss.ff", "yyyy-MM-dd HH:mm:ss.f", "yyyy-MM-dd HH:mm:ss" },
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out var dt))
        {
            return null;
        }

        if (!Enum.TryParse<LogLevel>(m.Groups["lvl"].Value, ignoreCase: true, out var lvl))
            lvl = LogLevel.Info;

        return new LogEntry(new DateTimeOffset(dt), lvl, m.Groups["src"].Value, m.Groups["msg"].Value);
    }

    public void Info(string source, string message) => Write(LogLevel.Info, source, message);
    public void Warn(string source, string message) => Write(LogLevel.Warn, source, message);
    public void Error(string source, string message) => Write(LogLevel.Error, source, message);
    public void Debug(string source, string message) => Write(LogLevel.Debug, source, message);

    public IReadOnlyList<LogEntry> Query(
        int limit = 200,
        LogLevel minLevel = LogLevel.Info,
        string? filter = null,
        TimeSpan? maxAge = null)
    {
        DateTimeOffset? since = maxAge.HasValue ? DateTimeOffset.Now - maxAge.Value : null;
        lock (_gate)
        {
            IEnumerable<LogEntry> source = (since.HasValue && !string.IsNullOrEmpty(_logDirectory) && maxAge > TimeSpan.FromDays(1))
                ? ReadAllEntriesFromDiskUnsafe(since)
                : (!since.HasValue && !string.IsNullOrEmpty(_logDirectory))
                    ? ReadAllEntriesFromDiskUnsafe(null)
                    : _entries;

            IEnumerable<LogEntry> q = source.Where(e => e.Level >= minLevel);
            if (since.HasValue)
                q = q.Where(e => e.Timestamp >= since.Value);

            if (!string.IsNullOrWhiteSpace(filter))
            {
                var term = filter.Trim();
                q = q.Where(e =>
                    e.Message.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    e.Source.Contains(term, StringComparison.OrdinalIgnoreCase));
            }
            return q.TakeLast(Math.Clamp(limit, 1, _capacity)).Reverse().ToList();
        }
    }

    public string ExportText(LogLevel minLevel = LogLevel.Trace, string? filter = null, TimeSpan? maxAge = null)
    {
        DateTimeOffset? since = maxAge.HasValue ? DateTimeOffset.Now - maxAge.Value : null;
        lock (_gate)
        {
            IEnumerable<LogEntry> source = !string.IsNullOrEmpty(_logDirectory)
                ? ReadAllEntriesFromDiskUnsafe(since)
                : _entries;

            IEnumerable<LogEntry> q = source.Where(e => e.Level >= minLevel);
            if (since.HasValue)
                q = q.Where(e => e.Timestamp >= since.Value);

            if (!string.IsNullOrWhiteSpace(filter))
            {
                var term = filter.Trim();
                q = q.Where(e =>
                    e.Message.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    e.Source.Contains(term, StringComparison.OrdinalIgnoreCase));
            }

            var sb = new StringBuilder();
            foreach (var entry in q)
            {
                sb.AppendLine(entry.FormattedLine);
            }
            return sb.ToString();
        }
    }
}
