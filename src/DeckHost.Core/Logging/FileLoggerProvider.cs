using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Logging;

/// <summary>
/// Daily-rolling text log in %LOCALAPPDATA%\DeckHost\logs (7 files kept).
/// Callers must never pass tokens, PINs or snippet text (SPEC §2); Microsoft.* is capped at Warning
/// so request lines (which could carry a stray query string) are not written.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _directory;
    private readonly BlockingCollection<string> _queue = new(4096);
    private readonly Thread _writer;

    public FileLoggerProvider(string directory)
    {
        _directory = directory;
        Directory.CreateDirectory(directory);
        Prune();
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "DeckHost log writer" };
        _writer.Start();
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    internal void Enqueue(string line) => _queue.TryAdd(line);

    private void WriteLoop()
    {
        foreach (var line in _queue.GetConsumingEnumerable())
        {
            try
            {
                File.AppendAllText(Path.Combine(_directory, $"deckhost-{DateTime.Now:yyyyMMdd}.log"), line, Encoding.UTF8);
            }
            catch (IOException) { }
        }
    }

    private void Prune()
    {
        foreach (var old in new DirectoryInfo(_directory).GetFiles("deckhost-*.log")
                     .OrderByDescending(f => f.Name).Skip(7))
        {
            try { old.Delete(); } catch (IOException) { }
        }
    }

    public void Dispose()
    {
        _queue.CompleteAdding();
        _writer.Join(TimeSpan.FromSeconds(2));
    }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel level) =>
            level != LogLevel.None &&
            (level >= LogLevel.Warning || !category.StartsWith("Microsoft.", StringComparison.Ordinal));

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            var line = $"{DateTime.Now:HH:mm:ss.fff} {level,-11} {category}: {formatter(state, exception)}";
            if (exception is not null) line += $" | {exception.GetType().Name}: {exception.Message}";
            owner.Enqueue(line + Environment.NewLine);
        }
    }
}
