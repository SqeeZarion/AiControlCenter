using System.Diagnostics;

namespace AiControlCenter.Gateway;

public sealed partial class SafeGatewayRequestLoggingMiddleware(RequestDelegate next,
    ILogger<SafeGatewayRequestLoggingMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var started = Stopwatch.GetTimestamp();
        try { await next(context); }
        finally
        {
            // Never include query string, headers, request/response bodies or exception text.
            if (logger.IsEnabled(LogLevel.Information))
            {
                var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                LogRequest(logger, context.Request.Method, context.Request.Path.Value,
                    context.Response.StatusCode, elapsedMs);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "HTTP {Method} {Path} returned {StatusCode} in {ElapsedMs}ms")]
    private static partial void LogRequest(ILogger logger, string method, string? path,
        int statusCode, double elapsedMs);
}
