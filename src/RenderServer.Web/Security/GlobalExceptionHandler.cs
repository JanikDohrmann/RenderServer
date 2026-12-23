using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using RenderServer.Domain.Exceptions;

namespace RenderServer.Web.Security;

public sealed class GlobalExceptionHandler(ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var (statusCode, title, detail, errors) = exception switch
        {
            DomainNotFoundException nf => (StatusCodes.Status404NotFound, "Nicht gefunden", nf.Message, (IReadOnlyList<string>?)null),
            DomainConflictException cf => (StatusCodes.Status409Conflict, "Zustandskonflikt", cf.Message, (IReadOnlyList<string>?)null),
            PayloadTooLargeException pl => (StatusCodes.Status413PayloadTooLarge, "Limit überschritten", pl.Message, (IReadOnlyList<string>?)null),
            DomainValidationException val => (StatusCodes.Status422UnprocessableEntity, "Validierungsfehler", val.Message, val.Details),
            BadHttpRequestException bad => (bad.StatusCode, "Ungültige Anfrage", bad.Message, (IReadOnlyList<string>?)null),
            _ => (StatusCodes.Status500InternalServerError, "Interner Serverfehler", "Ein unerwarteter Fehler ist aufgetreten.", (IReadOnlyList<string>?)null)
        };

        if (statusCode >= 500)
        {
            logger.LogError(exception, "Unbehandelter Fehler bei {Method} {Path}.", httpContext.Request.Method, httpContext.Request.Path);
        }

        var problem = new ProblemDetails
        {
            Status = statusCode,
            Title = title,
            Detail = detail,
            Instance = httpContext.Request.Path
        };

        if (errors is { Count: > 0 })
        {
            problem.Extensions["details"] = errors;
        }

        httpContext.Response.StatusCode = statusCode;
        await httpContext.Response.WriteAsJsonAsync(problem, cancellationToken);
        return true;
    }
}
