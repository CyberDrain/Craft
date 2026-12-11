using System.Globalization;
using System.Threading.Channels;
using Craft.Configuration;

namespace Craft.Hosting;

/// <summary>
/// File-backed logger with size-based rotation. Logs are written to a configurable
/// directory with automatic rotation when files exceed the size limit.
///
/// File naming: {prefix}.log (current), {prefix}.1.log (previous), {prefix}.2.log, etc.
/// Older rotated files have higher numbers. Files beyond MaxFileCount are deleted.
///
/// Producer-side <see cref="WriteLine"/> is non-blocking: log entries are pushed onto
/// a bounded channel and a single background consumer task performs the actual
/// file writes. The consumer flushes once per drain burst, so a 1000-line burst
/// yields a single flush. A flood that outruns the disk past <see cref="QueueCapacity"/>
/// lines drops the newest lines rather than grow memory or block the caller; the count
/// dropped is written to the log once the consumer catches up.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _primaryDirectory;
    private readonly string _fallbackDirectory;
    private string _directory;
    private readonly string _filePrefix;
    private readonly long _maxFileBytes;
    private readonly int _maxFileCount;
    private readonly LogLevel _minLevel;
    private readonly string _timestampFormat;
    private readonly bool _includeCategory;

    private StreamWriter? _writer;
    private long _currentFileSize;
    private long _lastOpenFailure;

    /// <summary>How long to wait after the log file could not be opened or written before trying again.</summary>
    internal int ReopenIntervalMs { get; init; } = 60_000;

    internal const int QueueCapacity = 50_000;

    private readonly Channel<LogItem> _channel;
    private readonly Task _consumerTask;
    private long _dropped;

    private readonly record struct LogItem(string Line, string? ExLine, TaskCompletionSource? RotateSignal);

    public FileLoggerProvider(FileLoggingSettings settings, LogLevel minLevel = LogLevel.Information)
        : this(settings, minLevel, Path.Combine(Path.GetTempPath(), "craft-logs")) { }

    internal FileLoggerProvider(FileLoggingSettings settings, LogLevel minLevel, string fallbackDirectory)
    {
        _primaryDirectory = _directory = settings.ResolvedDirectory;
        _fallbackDirectory = fallbackDirectory;
        _filePrefix = settings.FilePrefix;
        _maxFileBytes = settings.MaxFileSizeMB * 1024L * 1024L;
        _maxFileCount = settings.MaxFileCount;
        _minLevel = minLevel;
        _timestampFormat = settings.TimestampFormat;
        _includeCategory = settings.IncludeCategory;

        TryOpenCurrentFile();

        _channel = Channel.CreateBounded<LogItem>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite,
        }, item =>
        {
            if (item.RotateSignal is { } rotate) rotate.TrySetResult();
            else Interlocked.Increment(ref _dropped);
        });
        _consumerTask = Task.Run(ConsumeLoopAsync);
    }

    /// <summary>Path to the currently active log file.</summary>
    public string CurrentFilePath => Path.Combine(_directory, $"{_filePrefix}.log");

    internal int QueueDepth => _channel.Reader.Count;

    /// <summary>Log directory path.</summary>
    public string LogDirectory => _directory;

    /// <summary>File name prefix used for log files.</summary>
    public string FilePrefix => _filePrefix;

    public ILogger CreateLogger(string categoryName) => new RotatingFileLogger(this, categoryName);

    public void Dispose()
    {
        try
        {
            _channel.Writer.TryComplete();
            _consumerTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch { /* swallow — shutdown must not throw */ }
        try { _writer?.Dispose(); } catch { }
        _writer = null;
    }

    /// <summary>
    /// Force an immediate log rotation regardless of file size. The request is
    /// dispatched to the consumer thread; this call blocks up to 5 seconds for it
    /// to complete so callers (admin endpoints) can rely on the rotation being done.
    /// </summary>
    internal void ForceRotate()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_channel.Writer.TryWrite(new LogItem(string.Empty, null, tcs)))
            return; // channel completed (shutdown) — nothing to do
        try { tcs.Task.Wait(TimeSpan.FromSeconds(5)); } catch { }
    }

    /// <summary>
    /// Producer-side enqueue. Non-blocking; safe to call from any thread under any
    /// lock. Silently no-ops if the channel has been completed (shutdown).
    /// </summary>
    internal void WriteLine(string line, string? exceptionLine)
    {
        _channel.Writer.TryWrite(new LogItem(line, exceptionLine, null));
    }

    /// <summary>
    /// Single-consumer drain loop. Flushes the writer once per drain burst so a
    /// large logging burst maps to one flush, while a slow trickle still gets
    /// per-message durability — without ever blocking the producers.
    /// </summary>
    private async Task ConsumeLoopAsync()
    {
        var reader = _channel.Reader;
        try
        {
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out var item))
                {
                    if (item.RotateSignal is not null)
                    {
                        try { Rotate(); }
                        finally { item.RotateSignal.TrySetResult(); }
                        continue;
                    }
                    WriteToFile(item.Line, item.ExLine);
                }
                if (Interlocked.Exchange(ref _dropped, 0) is var dropped and > 0)
                    WriteToFile($"{DateTime.UtcNow.ToString(_timestampFormat, CultureInfo.InvariantCulture)} [WRN] Dropped {dropped} log lines: the log queue was full", null);
                try { _writer?.Flush(); } catch (IOException) { FileUnavailable(); } catch { }
            }
        }
        catch { /* logging failures must never crash the host */ }
        finally { try { _writer?.Flush(); } catch { } }
    }

    private void WriteToFile(string line, string? exceptionLine)
    {
        try
        {
            if ((_writer == null || _directory != _primaryDirectory) && Environment.TickCount64 - _lastOpenFailure >= ReopenIntervalMs)
                TryOpenCurrentFile();
            if (_writer == null) return;
            line = LogRedactor.Redact(line);
            if (exceptionLine != null) exceptionLine = LogRedactor.Redact(exceptionLine);
            _writer.WriteLine(line);
            _currentFileSize += line.Length + Environment.NewLine.Length;

            if (exceptionLine != null)
            {
                _writer.WriteLine(exceptionLine);
                _currentFileSize += exceptionLine.Length + Environment.NewLine.Length;
            }

            if (_currentFileSize >= _maxFileBytes)
                Rotate();
        }
        catch (IOException) { FileUnavailable(); }
        catch { /* don't let logging failures crash the app */ }
    }

    // A read-only or missing log volume (App Service /home during storage failover) must not stop the host:
    // logs go to the fallback directory, the primary is retried every ReopenIntervalMs, and once it is
    // writable the fallback files are moved in as the newest of the rotated set.
    private void TryOpenCurrentFile()
    {
        try
        {
            Directory.CreateDirectory(_primaryDirectory);
            if (_directory != _primaryDirectory)
            {
                new FileStream(LogPath(_primaryDirectory, 0), FileMode.Append, FileAccess.Write, FileShare.Read).Dispose();
                try { _writer?.Dispose(); } catch { }
                _writer = null;
                MoveFallbackLogs();
                _directory = _primaryDirectory;
            }
            OpenCurrentFile();
        }
        catch (Exception ex)
        {
            _lastOpenFailure = Environment.TickCount64;
            if (_writer != null) return; // still writing to the fallback
            try { Console.Error.WriteLine($"[Craft] Cannot write logs to {_primaryDirectory}, using {_fallbackDirectory} until it is writable: {ex.Message}"); } catch { }
            try
            {
                _directory = _fallbackDirectory;
                Directory.CreateDirectory(_fallbackDirectory);
                OpenCurrentFile();
            }
            catch { _writer = null; }
        }
    }

    private void FileUnavailable()
    {
        try { _writer?.Dispose(); } catch { }
        _writer = null;
        if (Environment.TickCount64 - _lastOpenFailure >= ReopenIntervalMs) TryOpenCurrentFile();
    }

    // Fallback files are newer than everything in the primary, so shift the primary set up by their count.
    private void MoveFallbackLogs()
    {
        var count = 0;
        while (count <= _maxFileCount && File.Exists(LogPath(_fallbackDirectory, count))) count++;
        for (var i = _maxFileCount; i >= 0 && count > 0; i--)
        {
            var src = LogPath(_primaryDirectory, i);
            if (!File.Exists(src)) continue;
            if (i + count > _maxFileCount) File.Delete(src);
            else File.Move(src, LogPath(_primaryDirectory, i + count), overwrite: true);
        }
        for (var i = 0; i < count; i++)
            File.Move(LogPath(_fallbackDirectory, i), LogPath(_primaryDirectory, i), overwrite: true);
    }

    private string LogPath(string directory, int index) =>
        Path.Combine(directory, index == 0 ? $"{_filePrefix}.log" : $"{_filePrefix}.{index}.log");

    private void OpenCurrentFile()
    {
        var path = CurrentFilePath;
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        _currentFileSize = stream.Length;
        // AutoFlush removed: the consumer loop flushes once per drain burst.
        _writer = new StreamWriter(stream);
    }

    private void Rotate()
    {
        try { _writer?.Dispose(); } catch { }
        _writer = null;

        try
        {
            // Delete the oldest file beyond the retention limit
            var oldest = Path.Combine(_directory, $"{_filePrefix}.{_maxFileCount}.log");
            if (File.Exists(oldest)) File.Delete(oldest);

            // Shift numbered files up: N-1 → N, N-2 → N-1, ..., 1 → 2
            for (int i = _maxFileCount - 1; i >= 1; i--)
            {
                var src = Path.Combine(_directory, $"{_filePrefix}.{i}.log");
                var dst = Path.Combine(_directory, $"{_filePrefix}.{i + 1}.log");
                if (File.Exists(src))
                    File.Move(src, dst, overwrite: true);
            }

            // Current → .1
            var currentPath = CurrentFilePath;
            var firstRotated = Path.Combine(_directory, $"{_filePrefix}.1.log");
            if (File.Exists(currentPath))
                File.Move(currentPath, firstRotated, overwrite: true);
        }
        catch
        {
            // Rotation failed (file locked, etc.) — continue writing to current file
        }

        TryOpenCurrentFile();
    }

    // ── Inner logger class ────────────────────────────────────────────

    private sealed class RotatingFileLogger : ILogger
    {
        private readonly FileLoggerProvider _provider;
        private readonly string _category;

        private static readonly HashSet<string> s_suppressedPrefixes = new(StringComparer.OrdinalIgnoreCase)
        {
            "Microsoft.AspNetCore",
            "Microsoft.Hosting",
            "Microsoft.Extensions.Hosting"
        };

        public RotatingFileLogger(FileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel)
        {
            if (logLevel < _provider._minLevel) return false;
            // Suppress noisy framework categories unless at Debug or lower
            if (_provider._minLevel > LogLevel.Debug)
            {
                foreach (var prefix in s_suppressedPrefixes)
                    if (_category.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;

            var level = logLevel switch
            {
                LogLevel.Trace => "TRC",
                LogLevel.Debug => "DBG",
                LogLevel.Information => "INF",
                LogLevel.Warning => "WRN",
                LogLevel.Error => "ERR",
                LogLevel.Critical => "CRT",
                _ => "???"
            };

            var message = formatter(state, exception);
            var timestamp = DateTime.UtcNow.ToString(_provider._timestampFormat, CultureInfo.InvariantCulture);

            var line = _provider._includeCategory
                ? $"{timestamp} [{level}] [{_category}] {message}"
                : $"{timestamp} [{level}] {message}";

            var exLine = exception != null
                ? $"  {exception.GetType().Name}: {exception.Message}"
                : null;

            _provider.WriteLine(line, exLine);
        }
    }
}
