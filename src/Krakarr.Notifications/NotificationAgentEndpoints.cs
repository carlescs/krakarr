using Krakarr.Core.Configuration;
using Krakarr.Core.Domain;
using Krakarr.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Krakarr.Notifications;

/// <summary>An agent as the settings page reads and writes it; the token is masked (<see cref="Secrets"/>).</summary>
public sealed record NotificationAgentDto(int Id, string Name, NotificationAgentType Type, bool Enabled, IReadOnlyList<NotificationEvents>? Events,
    NotificationAgentSettings? Settings);

public sealed record NotificationTestResult(bool Success, string Message);

/// <summary>Admins' agents (Discord, Telegram, webhooks…). The bell's notifications live under <c>/api/v1/notifications</c>.</summary>
public static class NotificationAgentEndpoints
{
    /// <summary>Every event is sent to each of them, so their number is bounded.</summary>
    public const int MaxAgents = 50;

    public static IEndpointRouteBuilder MapNotificationAgentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/notification-agents").WithTags("Notification agents");
        group.MapGet("/", ListAsync);
        group.MapPost("/", CreateAsync);
        group.MapPut("/{id:int}", UpdateAsync);
        group.MapDelete("/{id:int}", DeleteAsync);

        // Sends a test message with the values in the form, saved or not.
        group.MapPost("/test", TestAsync);
        return app;
    }

    private static async Task<IReadOnlyList<NotificationAgentDto>> ListAsync(KrakarrDbContext db, CancellationToken ct) =>
        (await db.NotificationAgents.AsNoTracking().OrderBy(a => a.Name).ThenBy(a => a.Id).ToListAsync(ct)).ConvertAll(Dto);

    private static async Task<IResult> CreateAsync(NotificationAgentDto input, KrakarrDbContext db, CancellationToken ct)
    {
        var settings = Settings(input, null);
        if (Validate(input, settings) is { } problem) return BadRequest(problem);
        if (await db.NotificationAgents.CountAsync(ct) >= MaxAgents) return BadRequest($"There can be at most {MaxAgents} notification agents");
        var agent = new NotificationAgent { Name = input.Name.Trim() };
        Apply(agent, input, settings);
        db.NotificationAgents.Add(agent);
        await db.SaveChangesAsync(ct);
        return Results.Created($"/api/v1/notification-agents/{agent.Id}", Dto(agent));
    }

    private static async Task<IResult> UpdateAsync(int id, NotificationAgentDto input, KrakarrDbContext db, CancellationToken ct)
    {
        var agent = await db.NotificationAgents.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (agent is null) return Results.NotFound();
        var settings = Settings(input, agent);
        if (Validate(input, settings) is { } problem) return BadRequest(problem);
        Apply(agent, input, settings);
        await db.SaveChangesAsync(ct);
        return Results.Ok(Dto(agent));
    }

    private static async Task<IResult> DeleteAsync(int id, KrakarrDbContext db, CancellationToken ct) =>
        await db.NotificationAgents.Where(a => a.Id == id).ExecuteDeleteAsync(ct) > 0 ? Results.NoContent() : Results.NotFound();

    private static async Task<IResult> TestAsync(NotificationAgentDto input, KrakarrDbContext db, NotificationSender sender, CancellationToken ct)
    {
        var stored = input.Id > 0 ? await db.NotificationAgents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == input.Id, ct) : null;
        var settings = Settings(input, stored);
        if (SettingsProblem(input.Type, settings) is { } problem) return BadRequest(problem);
        var result = await sender.SendAsync(input.Type, settings, NotificationMessage.Sample(), ct);
        return Results.Ok(result.Delivered
            ? new NotificationTestResult(true, "Test notification sent")
            : new NotificationTestResult(false, $"The test failed: {result.Problem}"));
    }

    private static IResult BadRequest(string problem) => Results.Problem(problem, statusCode: StatusCodes.Status400BadRequest);

    /// <summary>The settings to use, with a masked token filled in from <paramref name="stored"/> when it would go to the same place.</summary>
    private static NotificationAgentSettings Settings(NotificationAgentDto input, NotificationAgent? stored)
    {
        var settings = NotificationRequests.Normalize(input.Type, input.Settings);
        return stored?.Type == input.Type
            ? settings with { Token = Secrets.Restore(settings.Token, stored.Settings.Token, settings.Url, stored.Settings.Url) }
            : settings;
    }

    private static string? Validate(NotificationAgentDto input, NotificationAgentSettings settings)
    {
        if (string.IsNullOrWhiteSpace(input.Name)) return "Enter a name";
        if (input.Name.Trim().Length > NotificationAgent.MaxNameLength) return $"The name can have at most {NotificationAgent.MaxNameLength} characters";
        return SettingsProblem(input.Type, settings);
    }

    private static string? SettingsProblem(NotificationAgentType type, NotificationAgentSettings settings) =>
        Secrets.Problem("address", "token", settings.Token) ?? NotificationRequests.Problem(type, settings);

    private static void Apply(NotificationAgent agent, NotificationAgentDto input, NotificationAgentSettings settings)
    {
        agent.Name = input.Name.Trim();
        agent.Type = input.Type;
        agent.Enabled = input.Enabled;
        agent.Events = (input.Events ?? []).Aggregate(NotificationEvents.None, (all, e) => all | e) & NotificationEvents.All;
        agent.Settings = settings;
    }

    private static NotificationAgentDto Dto(NotificationAgent a) => new(a.Id, a.Name, a.Type, a.Enabled,
        Enum.GetValues<NotificationEvents>().Where(e => e is not NotificationEvents.None and not NotificationEvents.All && a.Events.HasFlag(e)).ToList(),
        a.Settings with { Token = Secrets.Hide(a.Settings.Token) });
}
