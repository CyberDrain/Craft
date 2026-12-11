using Microsoft.Extensions.Logging.Console;

namespace Craft.Hosting;

/// <summary>
/// Puts the console sink behind <see cref="LogRedactor"/>, leaving its output format unchanged.
/// </summary>
/// <param name="minLevel">
/// The console's own floor. It lives here rather than in a provider-specific filter rule: such a rule outranks every
/// category rule, so <c>Microsoft.AspNetCore</c> and the app's own <c>Logging:LogLevel</c> settings would not apply.
/// </param>
[ProviderAlias("Console")]
public sealed class RedactingConsoleLoggerProvider(ConsoleLoggerProvider inner, LogLevel minLevel = LogLevel.Trace) : ILoggerProvider, ISupportExternalScope
{
    public ILogger CreateLogger(string categoryName) => new RedactingLogger(inner.CreateLogger(categoryName), minLevel);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => inner.SetScopeProvider(scopeProvider);

    // The container owns and disposes the inner provider.
    public void Dispose() { }

    private sealed class RedactingLogger(ILogger inner, LogLevel minLevel) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minLevel && inner.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            inner.Log(logLevel, eventId, LogRedactor.Redact(formatter(state, exception)),
                exception is null ? null : new RedactedException(exception), static (message, _) => message);
        }
    }

    private sealed class RedactedException(Exception original) : Exception(LogRedactor.Redact(original.Message))
    {
        public override string ToString() => LogRedactor.Redact(original.ToString());
    }
}
