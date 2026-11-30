using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Mira.Application.Common;

namespace Mira.Server.Errors;

/// <summary>Writes the single error shape used by every endpoint (SRS §9.1: consistent error responses).</summary>
public static class ProblemWriter
{
    public static int StatusFor(MiraErrorKind kind) => kind switch
    {
        MiraErrorKind.Validation => StatusCodes.Status400BadRequest,
        MiraErrorKind.Unauthorized => StatusCodes.Status401Unauthorized,
        MiraErrorKind.NotFound => StatusCodes.Status404NotFound,
        MiraErrorKind.Conflict => StatusCodes.Status409Conflict,
        MiraErrorKind.Gone => StatusCodes.Status410Gone,
        MiraErrorKind.Integrity => StatusCodes.Status422UnprocessableEntity,
        MiraErrorKind.TooMany => StatusCodes.Status429TooManyRequests,
        MiraErrorKind.InsufficientStorage => StatusCodes.Status507InsufficientStorage,
        MiraErrorKind.Unavailable => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status500InternalServerError,
    };

    public static ProblemDetails Create(HttpContext context, int status, string code, string detail, IReadOnlyDictionary<string, object?>? details = null)
    {
        var problem = new ProblemDetails
        {
            Status = status,
            Title = code,
            Detail = detail,
            Type = $"https://mira.local/errors/{code.ToLowerInvariant().Replace('_', '-')}",
            Instance = context.Request.Path,
        };
        problem.Extensions["code"] = code;
        problem.Extensions["correlationId"] = context.TraceIdentifier;
        if (details is not null)
        {
            foreach (var (key, value) in details)
            {
                problem.Extensions[key] = value;
            }
        }

        return problem;
    }

    public static async Task WriteAsync(HttpContext context, int status, string code, string detail, IReadOnlyDictionary<string, object?>? details = null)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(Create(context, status, code, detail, details), (System.Text.Json.JsonSerializerOptions?)null,
            "application/problem+json");
    }
}

internal sealed class MiraExceptionHandler(ILogger<MiraExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        switch (exception)
        {
            case MiraException mira:
                if (mira.Kind is MiraErrorKind.Unavailable or MiraErrorKind.InsufficientStorage or MiraErrorKind.Integrity)
                {
                    logger.LogWarning("{Method} {Path} failed with {Code}: {Message}", context.Request.Method, context.Request.Path, mira.Code, mira.Message);
                }

                await ProblemWriter.WriteAsync(context, ProblemWriter.StatusFor(mira.Kind), mira.Code, mira.Message, mira.Details);
                return true;

            case BadHttpRequestException bad:
                var code = bad.StatusCode == StatusCodes.Status413PayloadTooLarge ? ErrorCodes.InvalidFile : ErrorCodes.ValidationFailed;
                await ProblemWriter.WriteAsync(context, bad.StatusCode, code, bad.Message);
                return true;

            case OperationCanceledException when context.RequestAborted.IsCancellationRequested:
                return true; // Client went away; nothing to send.

            default:
                // Generic message to the client, full details in the log only (SRS §10 SERVER_INTERNAL_ERROR).
                logger.LogError(exception, "Unhandled error for {Method} {Path}", context.Request.Method, context.Request.Path);
                await ProblemWriter.WriteAsync(context, StatusCodes.Status500InternalServerError, ErrorCodes.ServerInternalError,
                    "An unexpected server error occurred. Details were recorded in the server log.");
                return true;
        }
    }
}
