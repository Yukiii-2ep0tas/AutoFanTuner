using System.Collections.Concurrent;
using System.Text;

namespace AutoFanTuner.Core.Logging;

public sealed class LogEntry
{
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string Level { get; set; } = "INFO";
    public string Category { get; set; } = "App";
    public string Message { get; set; } = string.Empty;

    public string Formatted => $"[{Timestamp:HH:mm:ss.fff}] [{Level,-5}] [{Category}] {Message}";
}

/// <summary>
/// Thread-safe rotating daily file logger + in-memory ring buffer for live UI log viewer.
/// </summary>
public sealed class AppLogger
{
    public static AppLogger Shared { get; } = new();

    private readonly ConcurrentQueue<LogEntry> _recent = new();
    private readonly object _fileLock = new();
    private const int MaxRecent = 600;

    public string LogDirectory { get; }
    public string CurrentLogFile => Path.Combine(LogDirectory, $"autofan_{DateTime.Now:yyyyMMdd}.log");

    public event Action<LogEntry>? EntryLogged;

    public AppLogger(string? directory = null)
    {
        LogDirectory = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AutoFanTuner", "logs");
        try { Directory.CreateDirectory(LogDirectory); } catch { }
    }

    public void Info(string category, string message) => Write("INFO", category, message);
    public void Warn(string category, string message) => Write("WARN", category, message);
    public void Error(string category, string message, Exception? ex = null)
    {
        var full = ex == null ? message : $"{message} | {ex.GetType().Name}: {ex.Message}";
        Write("ERROR", category, full);
        if (ex?.StackTrace != null)
        {
            Write("ERROR", category, $"Stack: {ex.StackTrace.Split('\n').FirstOrDefault()?.Trim()}");
        }
    }

    public void Write(string level, string category, string message)
    {
        var entry = new LogEntry
        {
            Timestamp = DateTime.Now,
            Level = level,
            Category = category,
            Message = message
        };

        _recent.Enqueue(entry);
        while (_recent.Count > MaxRecent) _recent.TryDequeue(out _);

        lock (_fileLock)
        {
            try
            {
                File.AppendAllText(CurrentLogFile, entry.Formatted + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        try { EntryLogged?.Invoke(entry); } catch { }
    }

    public List<LogEntry> GetRecentEntries() => _recent.ToList();

    public void ClearRecent()
    {
        while (_recent.TryDequeue(out _)) { }
    }
}
