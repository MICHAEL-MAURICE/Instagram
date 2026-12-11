using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Serilog.Context;

namespace Instagram.BuildingBlocks.Hosting;

/// <summary>
/// Ensures every request has an X-Correlation-Id that is echoed back, pushed into the log context
/// and attached to the current trace as baggage so it is carried into published events.
/// </summary>
public sealed class CorrelationIdMiddleware(RequestDelegate next)
{
    public const string Header = "X-Correlation-Id";

    public async Task InvokeAsync(HttpContext context)
    {
        var id = context.Request.Headers[Header].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(id) || id.Length > 128)
            id = Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");

        context.Items[Header] = id;
        context.Response.Headers[Header] = id;
        Activity.Current?.SetTag("correlation_id", id);
        Activity.Current?.AddBaggage("correlation_id", id);
        using (LogContext.PushProperty("CorrelationId", id))
            await next(context);
    }
}

public static class CorrelationContext
{
    /// <summary>Correlation id from the current activity baggage (HTTP request or consumed message).</summary>
    public static string Current =>
        Activity.Current?.GetBaggageItem("correlation_id")
        ?? Activity.Current?.TraceId.ToString()
        ?? Guid.NewGuid().ToString("N");
}
