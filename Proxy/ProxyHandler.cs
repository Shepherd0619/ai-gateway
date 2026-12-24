using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AiGateway.Configuration;
using AiGateway.Authentication;
using AiGateway.Http;
using AiGateway.Usage;
using Microsoft.Extensions.Options;

namespace AiGateway.Proxy;

internal sealed class ProxyHandler
{
    private readonly IHttpClientFactory _hcf;
    private readonly ILogger<ProxyHandler> _logger;
    private readonly ModelMapper _mapper;
    private readonly BackendOptions _backends;
    private readonly RuntimeClassifierStore _classifier;
    private readonly RuntimeBackendTranslationStore? _translationStore;
    private readonly ClientAuthentication _authentication;
    private readonly BackendCredentialStore _credentials;
    private readonly IUsageSink? _usageSink;
    private readonly TimeProvider _timeProvider;
    private readonly SafeguardsOptions? _safeguards;
    private readonly SafeguardClassifier? _safeguardClassifier;

    public ProxyHandler(
        IHttpClientFactory hcf,
        ILogger<ProxyHandler> logger,
        ModelMapper mapper,
        RuntimeClassifierStore classifier,
        IOptions<BackendOptions> backendOptions,
        RuntimeBackendTranslationStore? translationStore = null,
        ClientAuthentication? authentication = null,
        BackendCredentialStore? credentials = null,
        IUsageSink? usageSink = null,
        TimeProvider? timeProvider = null,
        SafeguardsOptions? safeguards = null,
        SafeguardClassifier? safeguardClassifier = null)
    {
        _hcf = hcf;
        _logger = logger;
        _mapper = mapper;
        _classifier = classifier;
        _backends = backendOptions.Value;
        _translationStore = translationStore;
        _authentication = authentication ?? new ClientAuthentication(
            Options.Create(new GatewayKeyOptions()), Microsoft.Extensions.Logging.Abstractions.NullLogger<ClientAuthentication>.Instance);
        _credentials = credentials ?? new BackendCredentialStore(backendOptions);
        _usageSink = usageSink;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _safeguards = safeguards;
        _safeguardClassifier = safeguardClassifier;
    }

    internal Task<ClientCredential?> AuthenticateAsync(HttpContext ctx, bool allowAnonymous = false) =>
        _authentication.AuthenticateAsync(ctx, allowAnonymous);

    internal static void ForwardClientIdentityHeaders(HttpRequest clientRequest, HttpRequestMessage upstreamRequest)
    {
        // Forward only headers that identify the downstream application/client.
        // Gateway-controlled authentication and protocol headers stay authoritative.
        string[] identityHeaders =
        [
            "User-Agent",
            "X-Title",
            "X-OpenRouter-Title",
            "HTTP-Referer",
            "Referer",
            "X-Client-Name",
            "OpenAI-Organization",
            "OpenAI-Project"
        ];

        foreach (var headerName in identityHeaders)
        {
            if (!clientRequest.Headers.TryGetValue(headerName, out var values) ||
                upstreamRequest.Headers.Contains(headerName))
                continue;

            upstreamRequest.Headers.TryAddWithoutValidation(headerName, values.ToArray());
        }
    }

    internal async Task Invoke(HttpContext ctx)
    {
        var capture = new UsageCapture();
        try
        {
            await InvokeCore(ctx, capture);
        }
        finally
        {
            if (_usageSink is not null && capture.ToEvent(ctx.RequestAborted.IsCancellationRequested) is { } usage)
            {
                try
                {
                    _usageSink.TryRecord(usage);
                }
                catch (Exception)
                {
                    _logger.LogWarning("Usage analytics enqueue failed; inference response remains unaffected.");
                }
            }
        }
    }

    private async Task InvokeCore(HttpContext ctx, UsageCapture capture)
    {
        var path = ctx.Request.Path.Value ?? "/";
        var upstreamPath = path + ctx.Request.QueryString;

        var credential = await AuthenticateAsync(ctx);
        if (credential is null) return;

        // 2. Read request body as raw UTF-8 bytes — a single buffered copy, no
        //    intermediate string.  (Previous approach read a UTF-16 string, parsed
        //    a JsonNode DOM, and re-serialized to another string, holding ~5-6 full
        //    copies in memory and OOM-ing under a tight container memory limit.)
        using var bodyStream = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(bodyStream, ctx.RequestAborted);
        var bodyBytes = bodyStream.ToArray();

        // 3. Rewrite model + detect streaming preference in a single zero-copy parse.
        string? clientModel = null;
        string? originalModel = null;
        string? upstreamModel = null;
        string? role = null;
        string? selectedBackend = null;
        IReadOnlyList<string> selectedProxyServers = [];
        byte[] bodyToSend = bodyBytes;
        var contentType = ctx.Request.ContentType ?? "application/json";
        bool clientWantsStream = false;
        bool stripToolChoice = false;
        bool hasSafeguards = false;

        if (bodyBytes.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(bodyBytes);
                var root = doc.RootElement;

                if (root.ValueKind == JsonValueKind.Object)
                {
                    clientModel = GetModel(root);
                    hasSafeguards = _safeguards?.Enabled == true && root.TryGetProperty("safeguards", out _);

                    // Detect client streaming preference from the top-level "stream" field.
                    // We no longer force stream:false — upstream defaults to non-streaming.
                    if (root.TryGetProperty("stream", out var streamEl) && streamEl.ValueKind == JsonValueKind.True)
                        clientWantsStream = true;

                    // ── Classifier detection ──
                    // Auto-mode security classifier requests are short safety checks.
                    // Route them to a faster model (e.g. deepseek-v4-flash) so they
                    // stay responsive even when the main model is slow or unavailable.
                    var classifierSnapshot = _classifier.Snapshot;
                    var isClassifier = classifierSnapshot.Enabled && ClassifierDetector.IsClassifierRequest(root);

                    string? newModel = null;
                    if (isClassifier)
                    {
                        role = "classifier";
                        originalModel = clientModel ?? "claude-sonnet-4-20250514";
                        upstreamModel = classifierSnapshot.Target!;
                        selectedBackend = classifierSnapshot.Backend;
                        selectedProxyServers = classifierSnapshot.ProxyServers;
                        newModel = upstreamModel;
                        LogClassifierDiagnostics(root, isClassifier);
                    }
                    else if (clientModel is { } model)
                    {
                        originalModel = model;
                        var mapResult = _mapper.Map(model);
                        upstreamModel = mapResult.TargetModel;
                        selectedBackend = mapResult.Backend;
                        selectedProxyServers = mapResult.ProxyServers;
                        if (upstreamModel != model)
                            newModel = upstreamModel;
                    }

                    stripToolChoice = HasWebSearchTool(root) && root.TryGetProperty("tool_choice", out _);

                    // Re-serialize only when we actually changed something (model rewrite,
                    // classifier system-strip, or the OpenRouter web-search workaround).
                    if (newModel is not null || stripToolChoice)
                    {
                        using var outStream = new MemoryStream();
                        using (var writer = new Utf8JsonWriter(outStream))
                        {
                            WriteTransformed(writer, root, newModel, isClassifier, stripToolChoice);
                        }
                        bodyToSend = outStream.ToArray();
                    }
                }
            }
            catch (JsonException)
            {
                // Body isn't valid JSON — forward raw bytes as-is
            }
        }

        var backendName = selectedBackend ?? BackendOptions.DefaultBackendName;
        var upstreamKey = credential.IsGateway ? _credentials.GetKey(backendName) : credential.ByokKey;
        if (string.IsNullOrEmpty(upstreamKey))
        {
            await ApiErrorResponse.WriteAsync(ctx, 503, "provider_key_not_configured", "The selected backend has no provider key configured.", noStore: true);
            return;
        }
        var configuredBackend = _backends[backendName];
        var translation = _translationStore?.Get(backendName);
        var translateEnabled = translation?.TranslateAnthropicToOpenAI
            ?? configuredBackend.TranslateAnthropicToOpenAI;
        var protocol = translation is null
            ? configuredBackend.OpenAIProtocol
            : Enum.Parse<OpenAIProtocol>(translation.OpenAIProtocol);
        var reasoningFormat = translation is null
            ? configuredBackend.ReasoningFormat
            : Enum.Parse<ReasoningFormat>(translation.ReasoningFormat);

        var translate = translateEnabled
            && HttpMethods.IsPost(ctx.Request.Method) && path == "/v1/messages";
        var responses = translate && protocol == OpenAIProtocol.Responses;
        SafeguardResponse? safeguards = null;
        var mode = configuredBackend.SafeguardsMode;
        if (hasSafeguards && path == "/v1/messages" && HttpMethods.IsPost(ctx.Request.Method)
            && role is null && mode != SafeguardsMode.Disabled)
        {
            if (mode == SafeguardsMode.Passthrough && translate)
            {
                await ApiErrorResponse.WriteAnthropicAsync(ctx, 503, "Safeguards passthrough requires an Anthropic Messages upstream.");
                return;
            }

            try
            {
                using var original = JsonDocument.Parse(bodyBytes);
                var reviewRequest = SafeguardRequest.Parse(original.RootElement, mode);
                if (mode == SafeguardsMode.Gateway)
                {
                    if (_safeguardClassifier is not { } classifier || reviewRequest is null)
                    {
                        await ApiErrorResponse.WriteAnthropicAsync(ctx, 503, "The gateway safeguards classifier is unavailable.");
                        return;
                    }
                    safeguards = new(mode, (tools, token) => classifier.EvaluateAsync(reviewRequest, tools, credential.KeyId, token));
                    if (!translate)
                    {
                        using var mapped = JsonDocument.Parse(bodyToSend);
                        using var output = new MemoryStream();
                        using (var writer = new Utf8JsonWriter(output))
                            WriteTransformed(writer, mapped.RootElement, null, stripBillingHeader: false, stripSafeguards: true);
                        bodyToSend = output.ToArray();
                    }
                }
                else
                    safeguards = new(mode, null);
            }
            catch (JsonException ex)
            {
                await ApiErrorResponse.WriteAnthropicAsync(ctx, 400, ex.Message);
                return;
            }
        }

        string[] responseStops = [];
        if (translateEnabled
            && path.StartsWith("/v1/messages/", StringComparison.Ordinal))
        {
            await ApiErrorResponse.WriteAnthropicAsync(ctx, 501, "This Anthropic endpoint is not supported by the translation backend.");
            return;
        }
        var upstreamApi = UpstreamApiResolver.Resolve(
            path,
            translate,
            ctx.Request.Headers.ContainsKey("anthropic-version"));
        if (configuredBackend.GetBaseUrl(upstreamApi) is null)
        {
            var message = $"The selected backend has no {upstreamApi} endpoint configured.";
            if (path.Equals("/v1/messages", StringComparison.Ordinal)
                || path.StartsWith("/v1/messages/", StringComparison.Ordinal))
                await ApiErrorResponse.WriteAnthropicAsync(ctx, 503, message);
            else
                await ApiErrorResponse.WriteAsync(ctx, 503, "backend_endpoint_not_configured", message, noStore: true);
            return;
        }
        if (translate)
        {
            ctx.Response.Headers["request-id"] = ctx.TraceIdentifier;
            try
            {
                bodyToSend = AnthropicServerToolFallback.RemoveWebSearch(bodyToSend, out var webSearchRemoved);
                if (webSearchRemoved)
                    _logger.LogWarning(
                        "Anthropic web_search server tool removed before translation; Firecrawl/context fallback guidance added. backend={Backend} trace={TraceId}",
                        backendName, ctx.TraceIdentifier);

                bodyToSend = responses ? AnthropicResponsesTranslator.TranslateRequest(bodyToSend, out responseStops)
                    : AnthropicTranslator.TranslateRequest(bodyToSend, reasoningFormat);
                upstreamPath = (responses ? "/v1/responses" : "/v1/chat/completions") + ctx.Request.QueryString;
                contentType = "application/json";
            }
            catch (Exception ex) when (ex is JsonException or TranslationException or InvalidOperationException)
            {
                _logger.LogWarning("DIAG translation ERROR trace={TraceId} backend={Backend} role={Role} message={Message}",
                    ctx.TraceIdentifier, backendName, role ?? "chat", ex is TranslationException ? ex.Message : "Invalid Anthropic Messages request.");
                await ApiErrorResponse.WriteAnthropicAsync(ctx, 400, ex is TranslationException ? ex.Message : "Invalid Anthropic Messages request.");
                return;
            }
        }

        // 4. Build and send upstream request. Each retry gets a fresh request message,
        //    while preserving the body, credentials, and all request headers.
        var mappedRoute = new MapResult(
            upstreamModel ?? originalModel ?? "",
            selectedBackend ?? BackendOptions.DefaultBackendName,
            selectedProxyServers.FirstOrDefault())
        {
            ProxyServers = selectedProxyServers
        };
        string?[] proxyAttempts = selectedProxyServers.Count == 0
            ? [null]
            : selectedProxyServers.Select(proxy => (string?)proxy).ToArray();
        var sw = new Stopwatch();
        HttpResponseMessage upstreamResp;
        var responseReadTimeout = Timeout.InfiniteTimeSpan;
        try
        {
            const HttpCompletionOption completionOption = HttpCompletionOption.ResponseHeadersRead;
            upstreamResp = null!;
            for (var attempt = 0; attempt < proxyAttempts.Length; attempt++)
            {
                var route = BackendRoute.Create(mappedRoute, _backends, upstreamPath, upstreamApi, proxyAttempts[attempt]);
                var fullUrl = route.Url;
                var client = _hcf.CreateClient(route.HttpClientName);
                using var upstreamReq = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), fullUrl)
                {
                    Content = new ByteArrayContent(bodyToSend)
                };
                upstreamReq.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                upstreamReq.Headers.TryAddWithoutValidation("Authorization", $"Bearer {upstreamKey}");

                if (!translate)
                {
                    var anthropicVersion = ctx.Request.Headers["anthropic-version"].FirstOrDefault() ?? "2023-06-01";
                    upstreamReq.Headers.TryAddWithoutValidation("anthropic-version", anthropicVersion);
                    if (safeguards?.Mode == SafeguardsMode.Passthrough
                        && ctx.Request.Headers.TryGetValue("anthropic-beta", out var beta))
                        upstreamReq.Headers.TryAddWithoutValidation("anthropic-beta", beta.ToArray());
                }
                ForwardClientIdentityHeaders(ctx.Request, upstreamReq);

                if (safeguards is null && _logger.IsEnabled(LogLevel.Debug))
                {
                    var preview = bodyToSend.Length > 500 ? Encoding.UTF8.GetString(bodyToSend, 0, 500) : Encoding.UTF8.GetString(bodyToSend);
                    _logger.LogDebug("DIAG upstream req {Method} {FullUrl} originalModel={Orig} upstreamModel={Up} bodyLen={BodyLen} body={Body}",
                        ctx.Request.Method, fullUrl, originalModel, upstreamModel, bodyToSend.Length, preview);
                }

                try
                {
                    if (!sw.IsRunning)
                    {
                        sw.Start();
                        if (_usageSink is not null && IsUsageRequest(ctx.Request.Method, path))
                        {
                            var wireProtocol = translate
                                ? responses ? UpstreamUsageProtocol.Responses : UpstreamUsageProtocol.ChatCompletions
                                : upstreamPath.StartsWith("/v1/messages", StringComparison.Ordinal)
                                    ? UpstreamUsageProtocol.AnthropicMessages
                                    : upstreamPath.StartsWith("/v1/responses", StringComparison.Ordinal)
                                        ? UpstreamUsageProtocol.Responses
                                        : UpstreamUsageProtocol.ChatCompletions;
                            capture.Start(
                                _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(),
                                credential.IsGateway ? credential.KeyId : null,
                                backendName,
                                clientModel,
                                upstreamModel ?? originalModel,
                                wireProtocol);
                        }
                    }
                    var attemptTimer = Stopwatch.StartNew();
                    upstreamResp = await client.SendAsync(upstreamReq, completionOption, ctx.RequestAborted);
                    if (client.Timeout != Timeout.InfiniteTimeSpan)
                    {
                        var remainingTimeout = client.Timeout - attemptTimer.Elapsed;
                        responseReadTimeout = remainingTimeout > TimeSpan.Zero ? remainingTimeout : TimeSpan.Zero;
                    }
                    break;
                }
                catch (TaskCanceledException) when (!ctx.RequestAborted.IsCancellationRequested && attempt + 1 < proxyAttempts.Length)
                {
                    _logger.LogWarning(
                        "Proxy attempt timed out; trying next configured proxy. backend={Backend} proxy={ProxyServer} nextProxy={NextProxyServer} trace={TraceId}",
                        mappedRoute.Backend, proxyAttempts[attempt], proxyAttempts[attempt + 1], ctx.TraceIdentifier);
                }
                catch (HttpRequestException ex) when (
                    !ctx.RequestAborted.IsCancellationRequested && attempt + 1 < proxyAttempts.Length)
                {
                    _logger.LogWarning(ex,
                        "Proxy connection failed; trying next configured proxy. backend={Backend} proxy={ProxyServer} nextProxy={NextProxyServer} trace={TraceId}",
                        mappedRoute.Backend, proxyAttempts[attempt], proxyAttempts[attempt + 1], ctx.TraceIdentifier);
                }
            }
        }
        catch (TaskCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            capture.SetOutcome("timeout");
            if (translate)
            {
                await ApiErrorResponse.WriteAnthropicAsync(ctx, 504, "Upstream request timed out.");
                return;
            }
            await ApiErrorResponse.WriteAsync(ctx, 504, "timeout", "Upstream request timed out");
            return;
        }
        catch (HttpRequestException)
        {
            capture.SetOutcome("transport_error");
            if (translate)
            {
                await ApiErrorResponse.WriteAnthropicAsync(ctx, 502, "Unable to connect to the upstream backend.");
                return;
            }
            throw;
        }
        sw.Stop();
        capture.SetUpstreamStatus((int)upstreamResp.StatusCode);

        // 5. Handle response — streaming or non-streaming.
        //    HttpResponseMessage must be disposed to return the underlying
        //    HTTP connection to the pool.  Without this, each client
        //    disconnect leaks a connection and causes socket exhaustion
        //    → thread pool starvation (Kestrel heartbeat warnings).
        using (upstreamResp)
        {
            if (clientWantsStream && upstreamResp.IsSuccessStatusCode)
            {
                if (await StreamSseResponse(ctx, upstreamResp, originalModel, upstreamModel, path, sw, role, translate, responses, responseStops, capture.Observer, safeguards))
                    capture.SetOutcome("completed");
            }
            else
            {
                try
                {
                    await HandleNonStreaming(ctx, upstreamResp, originalModel, upstreamModel, path, sw, responseReadTimeout, role, translate, responses, responseStops, capture.Observer, safeguards);
                    if (upstreamResp.IsSuccessStatusCode && ctx.Response.StatusCode is >= 200 and < 300)
                        capture.SetOutcome("completed");
                }
                catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
                {
                    _logger.LogInformation("Proxy client disconnected {Method} {Path} {Original}->{Upstream} {DurationMs}ms{Role}",
                        ctx.Request.Method, path, originalModel ?? "-", upstreamModel ?? "-",
                        sw.ElapsedMilliseconds, role is not null ? $" [{role}]" : "");
                }
                catch (OperationCanceledException)
                {
                    capture.SetOutcome("timeout");
                    if (translate)
                        await ApiErrorResponse.WriteAnthropicAsync(ctx, 504, "Upstream request timed out.");
                    else
                        await ApiErrorResponse.WriteAsync(ctx, 504, "timeout", "Upstream request timed out");
                }
                catch (HttpRequestException)
                {
                    capture.SetOutcome("transport_error");
                    if (translate)
                        await ApiErrorResponse.WriteAnthropicAsync(ctx, 502, "Unable to connect to the upstream backend.");
                    else
                        throw;
                }
            }
        }
    }

    private static bool IsUsageRequest(string method, string path) =>
        HttpMethods.IsPost(method) && path is "/v1/chat/completions" or "/v1/responses" or "/v1/messages";

    private static string? GetModel(JsonElement root) =>
        root.TryGetProperty("model", out var model) && model.ValueKind == JsonValueKind.String
            ? model.GetString()
            : null;

    private void LogClassifierDiagnostics(JsonElement root, bool isClassifier)
    {
        if (!root.TryGetProperty("system", out var system) || system.ValueKind != JsonValueKind.Array)
            return;

        var previews = new List<string>();
        foreach (var block in system.EnumerateArray())
        {
            if (block.ValueKind == JsonValueKind.Object
                && block.TryGetProperty("text", out var text)
                && text.ValueKind == JsonValueKind.String
                && text.GetString() is { } value)
            {
                previews.Add(value.Length > 80 ? value[..80] + "…" : value);
            }
        }
        _logger.LogDebug("DIAG classifier system array[{Count}]: texts={Previews} isClassifier={IsClassifier}",
            previews.Count, string.Join(" | ", previews), isClassifier);
    }

    // Re-serializes the request body with the model rewritten and (for classifier
    // requests) the x-anthropic-billing-header system block stripped.  Every other
    // property is copied verbatim via JsonElement.WriteTo, so only the mutated spots
    // are touched.  Root is guaranteed to be a JSON object by the caller.
    internal static void WriteTransformed(Utf8JsonWriter writer, JsonElement root, string? newModel, bool stripBillingHeader, bool stripToolChoice = false, bool stripSafeguards = false)
    {
        writer.WriteStartObject();
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.NameEquals("model") && newModel is not null)
            {
                writer.WriteString("model", newModel);
            }
            else if ((stripToolChoice && prop.NameEquals("tool_choice"))
                || (stripSafeguards && prop.NameEquals("safeguards")))
            {
                continue;
            }
            else if (stripBillingHeader && prop.NameEquals("system") && prop.Value.ValueKind == JsonValueKind.Array)
            {
                writer.WritePropertyName("system");
                writer.WriteStartArray();
                foreach (var block in prop.Value.EnumerateArray())
                {
                    if (!IsBillingHeaderBlock(block))
                        block.WriteTo(writer);
                }
                writer.WriteEndArray();
            }
            else
            {
                writer.WritePropertyName(prop.Name);
                prop.Value.WriteTo(writer);
            }
        }
        writer.WriteEndObject();
    }

    internal static bool HasWebSearchTool(JsonElement root)
    {
        if (!root.TryGetProperty("tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var tool in tools.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object)
                continue;
            if (!tool.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
                continue;

            var toolType = type.GetString();
            if (toolType is not null && toolType.StartsWith("web_search_", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool IsBillingHeaderBlock(JsonElement block)
    {
        if (block.ValueKind != JsonValueKind.Object) return false;
        if (!block.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String) return false;
        var value = text.GetString();
        return value is not null && value.StartsWith("x-anthropic-billing-header:", StringComparison.Ordinal);
    }

    private async Task HandleNonStreaming(
        HttpContext ctx,
        HttpResponseMessage upstreamResp,
        string? originalModel,
        string? upstreamModel,
        string path,
        Stopwatch sw,
        TimeSpan responseReadTimeout,
        string? role, bool translate = false, bool responses = false, IReadOnlyList<string>? responseStops = null,
        UpstreamUsage? rawUsage = null, SafeguardResponse? safeguards = null)
    {
        // Read upstream response as raw bytes (non-streaming or error).
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        if (responseReadTimeout != Timeout.InfiniteTimeSpan)
            readCts.CancelAfter(responseReadTimeout);
        var respBytes = await upstreamResp.Content.ReadAsByteArrayAsync(readCts.Token);
        if (upstreamResp.IsSuccessStatusCode)
            rawUsage?.ObserveJson(respBytes);
        var respToSend = ErrorResponseNormalizer.Normalize(respBytes, !upstreamResp.IsSuccessStatusCode);
        var statusCode = (int)upstreamResp.StatusCode;
        if (translate)
        {
            if (upstreamResp.IsSuccessStatusCode)
            {
                try { respToSend = responses ? AnthropicResponsesTranslator.TranslateResponse(respBytes, originalModel!, responseStops) : AnthropicTranslator.TranslateResponse(respBytes, originalModel!); }
                catch (Exception ex) when (ex is JsonException or TranslationException or InvalidOperationException)
                {
                    statusCode = 502;
                    respToSend = ApiErrorResponse.CreateAnthropic(statusCode, "Upstream returned an invalid translated response.");
                }
            }
            else
            {
                var message = "Upstream request failed.";
                try { using var errorDoc = JsonDocument.Parse(respToSend); message = AnthropicTranslator.ErrorMessage(errorDoc.RootElement, message); }
                catch (JsonException) { }
                respToSend = ApiErrorResponse.CreateAnthropic(statusCode, message);
            }
        }
        var needsRewrite = !translate && originalModel is not null && upstreamModel is not null && upstreamModel != originalModel;

        // ── Diagnostic logging ──
        if (safeguards is null && upstreamResp.IsSuccessStatusCode)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                var preview = respBytes.Length > 500 ? Encoding.UTF8.GetString(respBytes, 0, 500) : Encoding.UTF8.GetString(respBytes);
                _logger.LogDebug("DIAG upstream status={Status} content-type={ContentType} bodyLen={BodyLen} body={Body}",
                    (int)upstreamResp.StatusCode, upstreamResp.Content.Headers.ContentType, respBytes.Length, preview);
            }
        }
        else if (safeguards is null)
        {
            _logger.LogInformation("DIAG upstream ERROR trace={TraceId} status={Status} body={Body}",
                ctx.TraceIdentifier, (int)upstreamResp.StatusCode, respBytes.Length > 1000 ? Encoding.UTF8.GetString(respBytes, 0, 1000) : Encoding.UTF8.GetString(respBytes));
        }

        // Rewrite response model back (e.g. DeepSeek → original Claude name).
        if (needsRewrite && respBytes.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(respBytes);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("model", out _))
                {
                    using var outStream = new MemoryStream();
                    using (var writer = new Utf8JsonWriter(outStream))
                    {
                        WriteTransformed(writer, root, originalModel!, stripBillingHeader: false);
                    }
                    respToSend = outStream.ToArray();
                }
            }
            catch (JsonException)
            {
                // Response not valid JSON — forward as-is
            }
        }

        if (statusCode is >= 200 and < 300 && safeguards is { Mode: SafeguardsMode.Gateway })
        {
            try
            {
                respToSend = await safeguards.AddToJsonAsync(respToSend, ctx.RequestAborted);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
            {
                await ApiErrorResponse.WriteAnthropicAsync(ctx, 502, "Upstream returned an invalid message for safeguards review.");
                return;
            }
        }

        // Return proxied response
        ctx.Response.StatusCode = statusCode;

        foreach (var h in upstreamResp.Headers)
            ctx.Response.Headers[h.Key] = h.Value.ToArray();
        foreach (var h in upstreamResp.Content.Headers)
            ctx.Response.Headers.TryAdd(h.Key, h.Value.ToArray());

        // Remove transfer-encoding and content-length — body length changes after model rewrite
        ctx.Response.Headers.Remove("transfer-encoding");
        ctx.Response.Headers.Remove("content-length");

        ctx.Response.ContentType = translate ? "application/json" : upstreamResp.Content.Headers.ContentType?.ToString() ?? "application/json";

        _logger.LogDebug("DIAG response content-type={ContentType} bodyLen={BodyLen}",
            ctx.Response.ContentType, respToSend.Length);

        await ctx.Response.Body.WriteAsync(respToSend, 0, respToSend.Length, ctx.RequestAborted);

        _logger.LogInformation("Proxy {Method} {Path} {Original}->{Upstream} {StatusCode} {DurationMs}ms{Role}",
            ctx.Request.Method, path, originalModel ?? "-", upstreamModel ?? "-",
            statusCode, sw.ElapsedMilliseconds,
            role is not null ? $" [{role}]" : "");
    }

    private async Task<bool> StreamSseResponse(
        HttpContext ctx,
        HttpResponseMessage upstreamResp,
        string? originalModel,
        string? upstreamModel,
        string path,
        Stopwatch sw,
        string? role, bool translate = false, bool responses = false, IReadOnlyList<string>? responseStops = null,
        UpstreamUsage? rawUsage = null, SafeguardResponse? safeguards = null)
    {
        ctx.Response.StatusCode = (int)upstreamResp.StatusCode;
        ctx.Response.ContentType = "text/event-stream";
        ctx.Response.Headers["Cache-Control"] = "no-cache, no-store";
        ctx.Response.Headers["Connection"] = "keep-alive";

        using var upstreamStream = await upstreamResp.Content.ReadAsStreamAsync(ctx.RequestAborted);
        var doRewrite = originalModel is not null && upstreamModel is not null && upstreamModel != originalModel;

        bool succeeded;
        try
        {
            Action<string>? observeRawLine = rawUsage is null ? null : rawUsage.ObserveSseLine;
            if (responses)
                succeeded = await new AnthropicResponsesSseTranslator(ctx.Response, originalModel!, ctx.RequestAborted, responseStops, safeguards?.Evaluate).RunAsync(upstreamStream, observeRawLine);
            else if (translate)
                succeeded = await new AnthropicSseTranslator(ctx.Response, originalModel!, ctx.RequestAborted, safeguards?.Evaluate).RunAsync(upstreamStream, observeRawLine);
            else if (safeguards is not null)
                succeeded = await new AnthropicSafeguardSse(ctx.Response, safeguards, doRewrite ? originalModel : null,
                    ctx.RequestAborted).RunAsync(upstreamStream, observeRawLine);
            else
            {
                using var reader = new StreamReader(upstreamStream, Encoding.UTF8);
                while (await reader.ReadLineAsync(ctx.RequestAborted) is { } line)
                {
                    rawUsage?.ObserveSseLine(line);

                    // Rewrite model name in data: lines
                    if (doRewrite && line.StartsWith("data:") && line.Contains(upstreamModel!))
                        line = line.Replace(upstreamModel!, originalModel!);

                    await ctx.Response.WriteAsync(line + "\n", ctx.RequestAborted);

                    // Flush after blank lines (SSE event boundaries) for low-latency delivery
                    if (line.Length == 0)
                        await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                }
                succeeded = rawUsage?.StreamSucceeded == true;
            }
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            _logger.LogInformation("Proxy SSE client disconnected {Method} {Path} {Original}->{Upstream} {DurationMs}ms{Role}",
                ctx.Request.Method, path, originalModel ?? "-", upstreamModel ?? "-",
                sw.ElapsedMilliseconds, role is not null ? $" [{role}]" : "");
            return false;
        }

        _logger.LogInformation("Proxy SSE {Method} {Path} {Original}->{Upstream} {StatusCode} {DurationMs}ms{Role}",
            ctx.Request.Method, path, originalModel ?? "-", upstreamModel ?? "-",
            (int)upstreamResp.StatusCode, sw.ElapsedMilliseconds,
            role is not null ? $" [{role}]" : "");
        return succeeded;
    }

    private sealed class UsageCapture
    {
        private long? _startedAtMs;
        private Guid? _keyId;
        private string _provider = "";
        private string? _alias;
        private string? _model;
        private int? _upstreamStatus;
        private string _outcome = "upstream_error";

        internal UpstreamUsage? Observer { get; private set; }

        internal void Start(long startedAtMs, Guid? keyId, string provider, string? alias, string? model, UpstreamUsageProtocol protocol)
        {
            if (_startedAtMs.HasValue) return;
            _startedAtMs = startedAtMs;
            _keyId = keyId;
            _provider = provider;
            _alias = alias;
            _model = model;
            Observer = new UpstreamUsage(protocol);
        }

        internal void SetUpstreamStatus(int status) => _upstreamStatus = status;

        internal void SetOutcome(string outcome) => _outcome = outcome;

        internal UsageEvent? ToEvent(bool clientCancelled)
        {
            if (_startedAtMs is not { } startedAtMs)
                return null;
            var snapshot = Observer?.Snapshot() ?? new UsageSnapshot(null, null);
            return new UsageEvent
            {
                StartedAtMs = startedAtMs,
                KeyId = _keyId,
                Provider = _provider,
                Alias = _alias,
                Model = _model,
                UpstreamStatus = _upstreamStatus,
                Outcome = clientCancelled ? "client_canceled" : _outcome,
                InputTokens = snapshot.InputTokens,
                OutputTokens = snapshot.OutputTokens
            };
        }
    }
}
