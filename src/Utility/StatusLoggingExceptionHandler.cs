using JsonApiDotNetCore.Configuration;
using JsonApiDotNetCore.Errors;
using JsonApiDotNetCore.Middleware;

namespace SIL.Transcriber.Utility;

//JsonApiDotNetCore logs every JsonApiException as Information, which hides failed requests from
//log level filters. Use the response status instead: 5xx is our error, 4xx is a rejected request.
public class StatusLoggingExceptionHandler(ILoggerFactory loggerFactory, IJsonApiOptions options)
    : ExceptionHandler(loggerFactory, options)
{
    protected override LogLevel GetLogLevel(Exception exception)
    {
        LogLevel level = base.GetLogLevel(exception);
        return level == LogLevel.Information && exception is JsonApiException jsonApiException
            ? jsonApiException.Errors.Any(e => (int)e.StatusCode >= 500) ? LogLevel.Error : LogLevel.Warning
            : level;
    }
}
