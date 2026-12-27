using FlakeId.Core;
using Microsoft.AspNetCore.Diagnostics;

namespace FlakeId.Service;

/// <summary>Turns a refusal into a 503 with the reason, so clients can try again or ask another server.</summary>
public sealed class RefusalHandler(IProblemDetailsService problems) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception exception, CancellationToken cancel)
    {
        if (exception is not FlakeRefusedException refused)
        {
            return false;
        }

        http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        http.Response.Headers.RetryAfter = "1";
        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = http,
            ProblemDetails =
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "No ID can be issued right now",
                Detail = refused.Message,
                Extensions = { ["reason"] = refused.Reason.ToString() },
            },
        });
    }
}
