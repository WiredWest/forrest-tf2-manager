using System.Text;
using Microsoft.Extensions.Hosting;

namespace ForrestTF2Manager.Service.Managers;

public sealed class ConsoleLogTailer : BackgroundService
{
    private readonly SettingsStore _settings;
    private readonly LogHub _log;

    private string _activePath = string.Empty;
    private long _position;
    private string _partialLine = string.Empty;
    private bool _initialized;

    public ConsoleLogTailer(SettingsStore settings, LogHub log)
    {
        _settings = settings;
        _log = log;
    }

    protected override async Task ExecuteAsync(
        CancellationToken stoppingToken)
    {
        await _log.WriteAsync(
            "Console",
            "SRCDS console.log tailer started.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollAsync(stoppingToken);
            }
            catch (OperationCanceledException)
                when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                await _log.WriteAsync(
                    "Console",
                    $"Could not read console.log: {ex.Message}",
                    "Warning");
            }

            await Task.Delay(500, stoppingToken);
        }
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        var path = Path.Combine(
            _settings.Current.ServerPath,
            "tf",
            "console.log");

        if (!string.Equals(
                path,
                _activePath,
                StringComparison.OrdinalIgnoreCase))
        {
            _activePath = path;
            _position = 0;
            _partialLine = string.Empty;
            _initialized = false;
        }

        if (!File.Exists(path))
            return;

        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (!_initialized)
        {
            _position = stream.Length;
            _initialized = true;
            return;
        }

        if (stream.Length < _position)
        {
            _position = 0;
            _partialLine = string.Empty;
        }

        if (stream.Length == _position)
            return;

        stream.Seek(_position, SeekOrigin.Begin);
        using var reader = new StreamReader(
            stream,
            new UTF8Encoding(false, false),
            detectEncodingFromByteOrderMarks: true,
            bufferSize: 64 * 1024,
            leaveOpen: true);

        var added = await reader.ReadToEndAsync(cancellationToken);
        _position = stream.Length;

        if (added.Length == 0)
            return;

        var combined = _partialLine + added;
        var normalized = combined
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        var lines = normalized.Split('\n');
        var endsWithNewLine = normalized.EndsWith('\n');
        var completeCount = endsWithNewLine
            ? lines.Length
            : Math.Max(0, lines.Length - 1);

        _partialLine = endsWithNewLine || lines.Length == 0
            ? string.Empty
            : lines[^1];

        for (var index = 0; index < completeCount; index++)
        {
            var line = lines[index].TrimEnd();
            if (line.Length == 0)
                continue;

            await _log.WriteAsync(
                "SRCDS",
                line,
                Classify(line));
        }
    }

    private static string Classify(string line)
    {
        if (line.Contains("FATAL ERROR", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Segmentation fault", StringComparison.OrdinalIgnoreCase))
        {
            return "Error";
        }

        if (line.Contains("Exception reported", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("Unable to load plugin", StringComparison.OrdinalIgnoreCase) ||
            line.Contains("error", StringComparison.OrdinalIgnoreCase))
        {
            return "Warning";
        }

        return "Info";
    }
}
