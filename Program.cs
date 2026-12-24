using AiGateway.Admin;
using AiGateway.Authentication;
using AiGateway.Configuration;
using AiGateway.Discovery;
using AiGateway.Health;
using AiGateway.Proxy;
using AiGateway.Usage;

var builder = WebApplication.CreateSlimBuilder(args);

// ── Bind configuration ──
builder.Services.Configure<ModelMappingOptions>(builder.Configuration.GetSection("ModelMapping"));
builder.Services.Configure<ClassifierOptions>(builder.Configuration.GetSection("Classifier"));
builder.Services.Configure<CorsOptions>(builder.Configuration.GetSection("Cors"));
builder.Services.Configure<AdminOptions>(builder.Configuration.GetSection("Admin"));
builder.Services.Configure<ModelDiscoveryOptions>(builder.Configuration.GetSection("ModelDiscovery"));
builder.Services.AddGatewayKeys(builder.Configuration);
builder.Services.AddSingleton<ClientAuthentication>();
builder.Services.AddSingleton<BackendCredentialStore>();

// ── CORS ──
var corsOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options =>
{
    options.AddPolicy("browser", policy =>
        policy.WithOrigins(corsOrigins).AllowAnyHeader().AllowAnyMethod());
});

// ── Backend configuration and HTTP clients ──
var configuredBackends = builder.Configuration.GetSection("Backends").Get<BackendOptions>() ?? new BackendOptions();
var legacyBaseUrl = builder.Configuration.GetValue<string>("Upstream:BaseUrl") ?? "https://openrouter.ai/api";
var backends = BackendConfiguration.Normalize(configuredBackends, legacyBaseUrl);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<BackendOptions>>(
    Microsoft.Extensions.Options.Options.Create(backends));

builder.Services.Configure<ProxyServerOptions>(builder.Configuration.GetSection("ProxyServers"));
var proxyServers = builder.Configuration.GetSection("ProxyServers").Get<ProxyServerOptions>() ?? new ProxyServerOptions();
var mappingRules = (builder.Configuration.GetSection("ModelMapping:Rules").Get<List<MappingRule>>() ?? [])
    .Select(rule => rule.NormalizeProxyServers()).ToList();
BackendConfiguration.ValidateRules(mappingRules, backends);

foreach (var (backendName, backendConfig) in backends)
{
    builder.Services.AddHttpClient($"backend-{backendName}", client =>
    {
        client.BaseAddress = new Uri(backendConfig.GetDefaultBaseUrl());
        client.Timeout = TimeSpan.FromMinutes(10);
    }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        EnableMultipleHttp2Connections = true
    });

    foreach (var (proxyName, proxyConfig) in proxyServers)
    {
        builder.Services.AddHttpClient($"backend-{backendName}-proxy-{proxyName}", client =>
        {
            client.BaseAddress = new Uri(backendConfig.GetDefaultBaseUrl());
            client.Timeout = TimeSpan.FromMinutes(10);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            ConnectCallback = new Socks5ConnectCallback(proxyConfig.Address).Connect,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            EnableMultipleHttp2Connections = true
        });
    }
}

var safeguards = builder.Configuration.GetSection("Safeguards").Get<SafeguardsOptions>() ?? new();
safeguards.Validate(backends, proxyServers);
builder.Services.AddSingleton(safeguards);
if (safeguards.Enabled && backends.Values.Any(backend => backend.SafeguardsMode == SafeguardsMode.Gateway))
{
    builder.Services.AddSingleton<SafeguardClassifier>();
    builder.Services.AddHttpClient(SafeguardClassifier.HttpClientName)
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
            ConnectCallback = safeguards.ProxyServer is { } proxy
                ? new Socks5ConnectCallback(proxyServers[proxy].Address).Connect
                : null
        });
}

// ── Validate mapping proxy references ──
foreach (var rule in mappingRules)
{
    foreach (var proxyServer in rule.ProxyServers ?? [])
    {
        if (string.IsNullOrWhiteSpace(proxyServer) || !proxyServers.ContainsKey(proxyServer))
        {
            var criticalMsg = $"Configuration error: MappingRule '{rule.Prefix}' references ProxyServer '{proxyServer}' which is not defined in ProxyServers section.";
            Console.Error.WriteLine(criticalMsg);
            throw new InvalidOperationException(criticalMsg);
        }
    }
}
var upstreamBaseUrl = backends[BackendOptions.DefaultBackendName].GetDefaultBaseUrl();

// ── Application services ──

// ── Application services ──
builder.Services.AddSingleton<RuntimeMappingStore>();
builder.Services.AddSingleton<RuntimeClassifierStore>();
builder.Services.AddSingleton<RuntimeModelDiscoveryStore>();
builder.Services.AddSingleton<RuntimeBackendTranslationStore>();
builder.Services.AddSingleton<ModelMapper>();
builder.Services.AddTransient<ProxyHandler>();
if (builder.Configuration.GetValue<bool>("UsageAnalytics:Enabled"))
{
    builder.Services.AddSingleton<UsageRecorder>();
    builder.Services.AddSingleton<IUsageSink>(services => services.GetRequiredService<UsageRecorder>());
    builder.Services.AddHostedService(services => services.GetRequiredService<UsageRecorder>());
}

var app = builder.Build();

app.UseTrustedForwarding(builder.Configuration);
_ = app.Services.GetRequiredService<BackendCredentialStore>();
await GatewayKeyDatabase.InitializeAsync(app.Services);
app.UseCors("browser");

// ── Startup diagnostic ──
var startupLogger = app.Services.GetRequiredService<ILogger<Program>>();
var mapping = app.Services.GetRequiredService<RuntimeMappingStore>();
var corsOpts = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<CorsOptions>>().Value;
startupLogger.LogInformation("Startup: upstream={Url}, origins=[{Origins}], rules=[{Rules}]",
    upstreamBaseUrl, string.Join(", ", corsOpts.AllowedOrigins),
    string.Join(", ", mapping.Rules.Select(r =>
        r.ProxyServers is not { Count: > 0 }
            ? $"{r.Prefix}→{r.Target}"
            : $"{r.Prefix}→[proxies:{string.Join(" > ", r.ProxyServers)}]")));
// ── Endpoints ──
app.MapHealthEndpoints();
app.MapAdminEndpoints();
app.MapModelDiscoveryEndpoints();
app.Map("/v1/{**catchAll}", app.Services.GetRequiredService<ProxyHandler>().Invoke);

app.Run();
