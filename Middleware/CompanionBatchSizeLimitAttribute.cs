using GamesDatabase.Api.Application.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace GamesDatabase.Api.Middleware;

// Reject a known oversized length before MVC reads or parses the body. The
// request-size feature additionally limits streamed bodies on the real server.
[AttributeUsage(AttributeTargets.Method)]
public sealed class CompanionBatchSizeLimitAttribute : Attribute, IAsyncResourceFilter, IOrderedFilter
{
    public int Order => int.MinValue;
    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        if (context.HttpContext.Request.ContentLength > CompanionSessionService.MaxRequestBytes)
        {
            context.Result = new StatusCodeResult(StatusCodes.Status413PayloadTooLarge);
            return;
        }
        await next();
    }
}
