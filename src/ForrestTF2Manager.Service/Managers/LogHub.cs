using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ForrestTF2Manager.Shared;

namespace ForrestTF2Manager.Service.Managers;

public sealed class LogHub
{
    private const int MaxEntries = 4000;
    private readonly ConcurrentQueue<LogEntry> _entries = new();
    private readonly ConcurrentDictionary<Guid, Channel<LogEntry>> _subscribers = new();
    private readonly SemaphoreSlim _fileGate = new(1, 1);
    private readonly string _logDirectory;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    public LogHub(SettingsStore settingsStore)
    {
        _logDirectory = Path.Combine(settingsStore.DataDirectory, "Logs");
        Directory.CreateDirectory(_logDirectory);
    }

    public IReadOnlyList<LogEntry> Snapshot(int take = 500)
    {
        take = Math.Clamp(take, 1, MaxEntries);
        return _entries.Reverse().Take(take).Reverse().ToArray();
    }

    public async Task WriteAsync(string source, string message, string level = "Info")
    {
        if (string.IsNullOrWhiteSpace(message)) return;

        var entry = new LogEntry
        {
            Timestamp = DateTimeOffset.Now,
            Source = source,
            Level = level,
            Message = message.TrimEnd()
        };

        _entries.Enqueue(entry);
        while (_entries.Count > MaxEntries && _entries.TryDequeue(out _)) { }

        foreach (var subscriber in _subscribers.Values)
        {
            subscriber.Writer.TryWrite(entry);
        }

        await AppendToFileAsync(entry);
    }

    private async Task AppendToFileAsync(LogEntry entry)
    {
        await _fileGate.WaitAsync();
        try
        {
            var path = Path.Combine(_logDirectory, $"manager-{entry.Timestamp:yyyy-MM-dd}.log");
            var line = $"{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{entry.Source}] [{entry.Level}] {entry.Message}{Environment.NewLine}";
            await File.AppendAllTextAsync(path, line, Encoding.UTF8);
        }
        finally
        {
            _fileGate.Release();
        }
    }

    public (Guid Id, ChannelReader<LogEntry> Reader) Subscribe()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(500)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });
        _subscribers[id] = channel;
        return (id, channel.Reader);
    }

    public void Unsubscribe(Guid id)
    {
        if (_subscribers.TryRemove(id, out var channel))
        {
            channel.Writer.TryComplete();
        }
    }

    public string Serialize(LogEntry entry) => JsonSerializer.Serialize(entry, _jsonOptions);
}
