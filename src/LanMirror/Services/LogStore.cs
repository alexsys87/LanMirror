using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows.Threading;
using LanMirror.Core.Services;

namespace LanMirror.Services;

public sealed class LogItem
{
    public LogItem(LogEntry e)
    {
        Entry = e;
        TimeText = e.Time.ToString("HH:mm:ss");
    }

    public LogEntry Entry { get; }
    public string TimeText { get; }
    public string Source => Entry.Source;
    public string Client => Entry.Client ?? "";
    public string Message => Entry.Message;
    public bool IsWarning => Entry.Level == LogLevel.Warning;
    public bool IsError => Entry.Level == LogLevel.Error;

    public override string ToString() =>
        $"{Entry.Time:yyyy-MM-dd HH:mm:ss}\t{Entry.Source}\t{Entry.Level}\t{Entry.Client}\t{Entry.Message}";
}

/// <summary>
/// Collects log entries from any thread and publishes them to the UI in batches
/// (so heavy traffic cannot flood the dispatcher). Optionally mirrors them to a daily log file.
/// </summary>
public sealed class LogStore
{
    private readonly ConcurrentQueue<LogEntry> _pending = new();
    private readonly DispatcherTimer _timer;
    private readonly ConfigStore _config;

    public LogStore(ConfigStore config)
    {
        _config = config;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(300) };
        _timer.Tick += (_, _) => Flush();
        _timer.Start();
    }

    public ObservableCollection<LogItem> Items { get; } = [];

    /// <summary>Raised on the UI thread after new items were appended.</summary>
    public event EventHandler? ItemsAdded;

    public void Add(LogEntry entry) => _pending.Enqueue(entry);

    public void Add(LogLevel level, string message) => Add(new LogEntry(DateTime.Now, "App", level, null, message));

    public void Clear() => Items.Clear();

    private void Flush()
    {
        if (_pending.IsEmpty) return;

        var batch = new List<LogEntry>();
        while (batch.Count < 5000 && _pending.TryDequeue(out var e)) batch.Add(e);

        int max = Math.Clamp(_config.Config.App.MaxLogEntries, 100, 100_000);
        foreach (var e in batch.Count > max ? batch.Skip(batch.Count - max) : batch) Items.Add(new LogItem(e));
        while (Items.Count > max) Items.RemoveAt(0);

        ItemsAdded?.Invoke(this, EventArgs.Empty);

        if (_config.Config.App.LogToFile)
        {
            string dir = _config.LogDirectory;
            _ = Task.Run(() => WriteToFile(dir, batch));
        }
    }

    private static readonly object FileLock = new();

    private static void WriteToFile(string dir, List<LogEntry> batch)
    {
        try
        {
            lock (FileLock)
            {
                Directory.CreateDirectory(dir);
                var sb = new StringBuilder();
                foreach (var e in batch)
                    sb.Append(e.Time.ToString("yyyy-MM-dd HH:mm:ss")).Append('\t').Append(e.Source).Append('\t').Append(e.Level)
                      .Append('\t').Append(e.Client).Append('\t').Append(e.Message).AppendLine();
                File.AppendAllText(Path.Combine(dir, $"lanmirror-{DateTime.Now:yyyy-MM-dd}.log"), sb.ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            // Logging must never break the app.
        }
    }
}
