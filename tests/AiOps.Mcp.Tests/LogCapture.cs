using Microsoft.Extensions.Logging;

namespace AiOps.Mcp.Tests;

/// <summary>Keeps the text of the log entries. For an ILogger&lt;T&gt; call CreateLogger&lt;T&gt;().</summary>
internal sealed class LogCapture : ILoggerFactory, ILogger
{
    public List<string> Lines { get; } = [];
    public ILogger CreateLogger(string categoryName) => this;
    public void AddProvider(ILoggerProvider provider) { }
    public void Dispose() { }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        => Lines.Add(formatter(state, exception));
}
