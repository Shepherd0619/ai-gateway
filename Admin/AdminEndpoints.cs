using System.Diagnostics;
using AiGateway.Configuration;
using AiGateway.Proxy;
using Microsoft.Extensions.Options;

namespace AiGateway.Admin;

internal static class AdminEndpoints
{
    internal static void MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var adminOptions = app.ServiceProvider.GetRequiredService<IOptions<AdminOptions>>().Value;

        // When no API key is configured, admin API is disabled.
        // Return 404 for all /admin/* to avoid leaking the endpoint's existence.
        if (string.IsNullOrEmpty(adminOptions.ApiKey))
        {
            app.Map("/admin/{**catchAll}", () => Results.NotFound());
            return;
        }

        var apiKey = adminOptions.ApiKey;

        var group = app.MapGroup("/admin")
            .AddEndpointFilter(async (ctx, next) =>
            {
                var key = ctx.HttpContext.Request.Headers["x-admin-key"].FirstOrDefault();
                if (key != apiKey)
                {
                    return Results.Json(
                        new { error = "Missing or invalid x-admin-key header" },
                        statusCode: 401);
                }
                return await next(ctx);
            });

        group.MapCredentialEndpoints();
        group.MapUsageEndpoints();

        // GET /admin/backends — list configured backend names
        group.MapGet("/backends", (IOptions<BackendOptions> options) =>
            Results.Json(new { backends = options.Value.Keys }));

        // GET /admin/backend-translations — list each backend's effective translation settings.
        group.MapGet("/backend-translations", (RuntimeBackendTranslationStore store) =>
            Results.Json(new { backends = store.All }));

        // PUT /admin/backend-translations/{name} — persist a runtime translation override.
        group.MapPut("/backend-translations/{name}", (
            RuntimeBackendTranslationStore store,
            string name,
            BackendTranslationUpdate? update) =>
        {
            if (update is null)
                return Results.Json(new { error = "Request body is required" }, statusCode: 400);

            try
            {
                return Results.Json(store.Save(name, update));
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 400);
            }
        });

        // DELETE /admin/backend-translations/{name} — remove the named runtime override.
        group.MapDelete("/backend-translations/{name}", (RuntimeBackendTranslationStore store, string name) =>
        {
            try
            {
                store.Delete(name);
                return Results.NoContent();
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 400);
            }
        });

        // Query-name fallback supports backend names that are not safe as route segments.
        group.MapPut("/backend-translations", (
            RuntimeBackendTranslationStore store,
            HttpRequest request,
            BackendTranslationUpdate? update) =>
        {
            var name = request.Query["name"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(name))
                return Results.Json(new { error = "Backend name query parameter is required" }, statusCode: 400);
            if (update is null)
                return Results.Json(new { error = "Request body is required" }, statusCode: 400);

            try
            {
                return Results.Json(store.Save(name, update));
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 400);
            }
        });
        group.MapDelete("/backend-translations", (RuntimeBackendTranslationStore store, HttpRequest request) =>
        {
            var name = request.Query["name"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(name))
                return Results.Json(new { error = "Backend name query parameter is required" }, statusCode: 400);

            try
            {
                store.Delete(name);
                return Results.NoContent();
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 400);
            }
        });

        // GET /admin/mappings — list all effective rules (merged view)
        group.MapGet("/mappings", (RuntimeMappingStore store) =>
            Results.Json(store.Rules));

        // GET /admin/mappings/{prefix} — get a single rule
        group.MapGet("/mappings/{prefix}", (RuntimeMappingStore store, string prefix) =>
        {
            prefix = Uri.UnescapeDataString(prefix);
            var rule = store.Rules.FirstOrDefault(r =>
                r.Prefix.Equals(prefix, StringComparison.OrdinalIgnoreCase));
            return rule is not null
                ? Results.Json(rule)
                : Results.NotFound();
        });

        // PUT /admin/mappings — replace all runtime rules
        group.MapPut("/mappings", (RuntimeMappingStore store, List<MappingRule> rules) =>
        {
            if (rules is null)
                return Results.Json(new { error = "Request body is required" }, statusCode: 400);

            try
            {
                store.Save(rules);
                return Results.Json(store.Rules);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 400);
            }
        });

        // PATCH /admin/mappings/{prefix} — upsert a single rule
        group.MapPatch("/mappings/{prefix}", (RuntimeMappingStore store, string prefix, MappingRule? body) =>
        {
            prefix = Uri.UnescapeDataString(prefix);
            if (body is null)
                return Results.Json(new { error = "Request body is required" }, statusCode: 400);

            // Prefix from URL path takes precedence over body
            var rule = body with { Prefix = prefix };

            try
            {
                store.Upsert(rule);
                var updated = store.Rules.First(r =>
                    r.Prefix.Equals(prefix, StringComparison.OrdinalIgnoreCase));
                return Results.Json(updated);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 400);
            }
        });

        // DELETE /admin/mappings/{prefix} — remove a runtime override
        group.MapDelete("/mappings/{prefix}", (RuntimeMappingStore store, string prefix) =>
        {
            prefix = Uri.UnescapeDataString(prefix);
            store.Delete(prefix);
            return Results.NoContent();
        });

        // GET /admin/classifier — return the effective classifier route.
        group.MapGet("/classifier", (RuntimeClassifierStore classifier) =>
            Results.Json(BuildClassifierView(classifier.Snapshot)));

        // PUT /admin/classifier — save a runtime classifier override. Empty target disables it.
        group.MapPut("/classifier", (RuntimeClassifierStore classifier, ClassifierOptions? request) =>
        {
            if (request is null)
                return Results.Json(new { error = "Request body is required" }, statusCode: 400);

            try
            {
                var snapshot = classifier.Save(request);
                return Results.Json(BuildClassifierView(snapshot));
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 400);
            }
        });

        // DELETE /admin/classifier — remove the runtime override and restore base.
        group.MapDelete("/classifier", (RuntimeClassifierStore classifier) =>
        {
            classifier.Delete();
            return Results.NoContent();
        });

        // GET /admin/model-discovery — get the effective model catalog.
        group.MapGet("/model-discovery", (RuntimeModelDiscoveryStore discovery) =>
            Results.Json(BuildModelDiscoveryView(discovery.Snapshot)));

        // PUT /admin/model-discovery — replace runtime discovery settings.
        group.MapPut("/model-discovery", (RuntimeModelDiscoveryStore discovery, ModelDiscoveryOptions? request) =>
        {
            if (request is null)
                return Results.Json(new { error = "Request body is required" }, statusCode: 400);

            try
            {
                return Results.Json(BuildModelDiscoveryView(discovery.Save(request)));
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: 400);
            }
        });

        // DELETE /admin/model-discovery — restore appsettings/environment configuration.
        group.MapDelete("/model-discovery", (RuntimeModelDiscoveryStore discovery) =>
        {
            discovery.Delete();
            return Results.NoContent();
        });

        // GET /admin/proxy-health — probe every configured ProxyServer for reachability
        group.MapGet("/proxy-health", async (
            IHttpClientFactory hcf,
            IOptions<ProxyServerOptions> proxyOptions,
            IOptions<BackendOptions> backendOptions,
            CancellationToken ct) =>
        {
            var upstreamBaseUrl = backendOptions.Value[BackendOptions.DefaultBackendName].GetDefaultBaseUrl();

            var probes = proxyOptions.Value.Keys.Select(async name =>
            {
                var sw = Stopwatch.StartNew();
                string status;
                string? error = null;
                try
                {
                    var client = hcf.CreateClient($"backend-{BackendOptions.DefaultBackendName}-proxy-{name}");
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(5));
                    using var request = new HttpRequestMessage(HttpMethod.Head, upstreamBaseUrl);
                    using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    status = "healthy";
                }
                catch (Exception ex) when (ex is TaskCanceledException or OperationCanceledException)
                {
                    status = "unhealthy";
                    error = "Upstream request timed out after 5s";
                }
                catch (Exception)
                {
                    status = "unhealthy";
                    error = "Connection failed";
                }
                sw.Stop();

                return new { name, status, latency_ms = sw.ElapsedMilliseconds, error };
            });

            return Results.Json(await Task.WhenAll(probes));
        });
    }

    private static object BuildClassifierView(ClassifierSnapshot snapshot) => new
    {
        target = snapshot.Enabled ? snapshot.Target : null,
        backend = snapshot.Enabled ? snapshot.Backend : null,
        proxyServers = snapshot.ProxyServers,
        source = snapshot.Source,
    };

    private static object BuildModelDiscoveryView(ModelDiscoverySnapshot snapshot) => new
    {
        enabled = snapshot.Enabled,
        models = snapshot.Models,
    };

}
