using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Cent.Module;

internal static class CentQuestionDelivery
{
    private sealed record Policy(bool HeartbeatOnly);

    internal static RouteHandlerBuilder ProtectQuestions(this RouteHandlerBuilder route, bool heartbeatOnly = false) =>
        route.WithMetadata(new Policy(heartbeatOnly));

    internal static async ValueTask<object?> Invoke(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (http.GetEndpoint()?.Metadata.GetMetadata<Policy>() is not { } marker ||
            marker.HeartbeatOnly && !context.Arguments.OfType<Exams.ExamPresence>().Any(input => input.Action == "heartbeat"))
            return await next(context);
        var attempt = Guid.TryParse(http.Request.RouteValues["id"]?.ToString(), out var id) ? id : Guid.Empty;
        // Keep budget writes independent of the assessment's transaction and change tracker.
        await using var scope = http.RequestServices.CreateAsyncScope();
        await using var permit = await scope.ServiceProvider.GetRequiredService<CentReaderProtection>()
            .Enter(http.User.UserId(), http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                attempt, false, http.RequestAborted, questions: true);
        return await next(context);
    }
}
