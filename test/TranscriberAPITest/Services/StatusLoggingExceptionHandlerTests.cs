using JsonApiDotNetCore.Errors;
using JsonApiDotNetCore.Middleware;
using JsonApiDotNetCore.Serialization.Objects;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SIL.Transcriber;
using System;
using System.Collections.Generic;
using System.Net;
using Xunit;

namespace TranscriberAPI.Tests.Services;

public class StatusLoggingExceptionHandlerTests
{
    public static TheoryData<Exception, LogLevel> Cases => new()
    {
        { new JsonApiException(new ErrorObject(HttpStatusCode.Forbidden)), LogLevel.Warning },
        { new JsonApiException(new ErrorObject(HttpStatusCode.NotFound)), LogLevel.Warning },
        { new JsonApiException(new ErrorObject(HttpStatusCode.NotImplemented)), LogLevel.Error },
        { new InvalidOperationException("boom"), LogLevel.Error },
    };

    [Theory]
    [MemberData(nameof(Cases), DisableDiscoveryEnumeration = true)]
    public void Logs_at_the_level_the_status_calls_for(Exception exception, LogLevel expected)
    {
        CapturingProvider logs = new();
        ServiceCollection services = new();
        services.AddLogging(b => b.ClearProviders().AddProvider(logs));
        services.AddApiServices(); // the app's own registration
        using ServiceProvider provider = services.BuildServiceProvider();

        provider.GetRequiredService<IExceptionHandler>().HandleException(exception);

        Assert.Equal([expected], logs.Levels);
    }

    private sealed class CapturingProvider : ILoggerProvider, ILogger
    {
        public List<LogLevel> Levels { get; } = [];
        public ILogger CreateLogger(string categoryName) =>
            categoryName.EndsWith("ExceptionHandler") ? this : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Levels.Add(logLevel);
        public void Dispose() { }
    }
}
