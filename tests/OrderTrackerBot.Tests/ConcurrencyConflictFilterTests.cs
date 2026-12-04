using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using OrderTrackerBot.Api;
using Xunit;

namespace OrderTrackerBot.Tests;

public class ConcurrencyConflictFilterTests
{
    private static ExceptionContext Run(Exception exception)
    {
        var action = new ActionContext(new DefaultHttpContext(), new RouteData(), new ActionDescriptor());
        var context = new ExceptionContext(action, new List<IFilterMetadata>()) { Exception = exception };
        new ConcurrencyConflictFilter().OnException(context);
        return context;
    }

    [Fact]
    public void A_lost_race_is_answered_409()
    {
        var context = Run(new DbUpdateConcurrencyException("lost"));

        Assert.True(context.ExceptionHandled);
        Assert.IsType<ConflictObjectResult>(context.Result);
    }

    [Fact]
    public void Other_failures_are_left_alone()
    {
        var context = Run(new InvalidOperationException("boom"));

        Assert.False(context.ExceptionHandled);
        Assert.Null(context.Result);
    }
}
