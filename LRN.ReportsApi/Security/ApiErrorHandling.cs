using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace LRN.ReportsApi.Security;

/// <summary>
/// HIPAA checklist API-09: what a caller sees when the API fails - a ProblemDetails body with a
/// correlation id, never a stack trace or SQL text. The full error goes to the server log, with row
/// values scrubbed by <see cref="PhiRedactor"/>.
/// </summary>
public static class ApiErrorHandling
{
    public const string Title = "An unexpected error occurred. Contact LRN support with the correlation id.";

    public static async Task WriteProblemAsync(HttpContext context, ILogger logger)
    {
        var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        var correlationId = context.TraceIdentifier;

        logger.LogError(PhiRedactor.Wrap(error),
            "Unhandled API error {CorrelationId} on {Method} {Path}.",
            correlationId, context.Request.Method, context.Request.Path.Value);

        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.Headers["X-Correlation-ID"] = correlationId;
        await context.Response.WriteAsJsonAsync(Problem(correlationId), options: null, contentType: "application/problem+json");
    }

    public static ProblemDetails Problem(string correlationId) => new()
    {
        Status = StatusCodes.Status500InternalServerError,
        Title = Title,
        Extensions = { ["correlationId"] = correlationId }
    };
}
