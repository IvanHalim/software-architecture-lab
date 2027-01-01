using System.Text.Json.Serialization;
using Fund.Domain;
using Fund.Payouts;
using Fund.Storage;

namespace Lab;

internal static class Server
{
    internal static async Task Run(string folder, bool providerOnly, int port, IProvider? remote, RetryPolicy? policy)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = "wwwroot"
        });
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
            o.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
        });

        await using var app = builder.Build();
        app.MapGet("/health", () => Results.Ok(new { role = providerOnly ? "provider" : "lab" }));
        if (providerOnly)
            MapProvider(app, folder);
        else
            MapWorkbench(app, folder, remote, policy);
        await app.RunAsync();
    }

    private static void MapProvider(WebApplication app, string folder)
    {
        var provider = new LocalProvider(new Database(Path.Combine(folder, "provider.db")));
        app.MapGet("/receipts/count", () => Results.Ok(new { count = provider.Count }));
        app.MapGet("/receipts/{key}", (string key) =>
            provider.Find(key) is { } receipt ? Results.Ok(receipt) : Results.NotFound());
        app.MapPost("/receipts", (PaymentRequest request, CancellationToken token) =>
        {
            if (request.Transfer is not { } t || !Guid.TryParseExact(t.Key, "N", out _))
                return Results.BadRequest();
            try
            {
                Policy.CheckProposal(new Propose(t.GrantId, t.Member, t.Amount), false);
                if (request.SimulateUnavailable) return Results.StatusCode(503);
                var receipt = provider.Record(request, token);
                return Results.Ok(request.Reply(receipt));
            }
            catch (RuleViolation) { return Results.BadRequest(); }
            catch (InvalidDataException) { return Results.Conflict(); }
        });
    }

    private static void MapWorkbench(WebApplication app, string folder, IProvider? remote, RetryPolicy? policy)
    {
        app.UseDefaultFiles();
        app.UseStaticFiles();
        var gate = new SemaphoreSlim(1);
        var labs = new Dictionary<string, Experiment>();

        app.MapPost("/api/{design}", async (string design, Step step, CancellationToken token) =>
        {
            if (!Experiment.Designs.Contains(design)) return Results.NotFound();
            // Serialize steps only in this single-user teaching UI. The race tests bypass this gate.
            await gate.WaitAsync(token);
            try
            {
                if (!labs.TryGetValue(design, out var lab) || step.Op == "reset")
                {
                    var mode = design == "modular" ? policy : null;
                    int amount = 50;
                    if (step.Op == "reset" && (step.Policy != null || step.Amount != null))
                    {
                        if (design != "modular" || step.Amount is not (null or 40 or 50))
                            throw new ArgumentException("Use modular with an opening amount of 40 or 50");
                        if (step.Policy != null) mode = Experiment.ParsePolicy(step.Policy);
                        amount = step.Amount ?? 50;
                    }
                    var path = Path.Combine(folder, design);
                    if (Directory.Exists(path)) Directory.Delete(path, true);
                    lab = new Experiment(design, path, remote, mode);
                    lab.Seed(amount);
                    labs[design] = lab;
                }
                var result = await lab.Run(step.Op == "reset" ? new("read") : step, token);
                return result.Error == null ? Results.Ok(result) : Results.Conflict(result);
            }
            catch (ArgumentException error) { return Results.BadRequest(new { error = error.Message }); }
            finally { gate.Release(); }
        });
    }
}
