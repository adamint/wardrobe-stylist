namespace Cloakroom.Api;

public static class AiUsageEndpoints
{
    // This month's AI usage for the household admin's Settings.
    public static void MapAiUsageEndpoints(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/admin/ai-usage", async (AiBudget budget, CancellationToken ct) => await budget.ThisMonthAsync(ct))
            .RequireAuthorization(Auth.AdminPolicy);
}
