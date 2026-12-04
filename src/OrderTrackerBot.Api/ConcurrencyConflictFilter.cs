using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace OrderTrackerBot.Api;

/// <summary>A save that lost a race (stock or order changed elsewhere meanwhile) changed nothing: answer 409 so the caller reloads and retries.</summary>
public sealed class ConcurrencyConflictFilter : IExceptionFilter
{
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is not DbUpdateConcurrencyException) return;
        context.Result = new ConflictObjectResult(new { error = "This record was changed meanwhile. Reload and try again." });
        context.ExceptionHandled = true;
    }
}
