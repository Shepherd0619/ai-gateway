# Claude Code Server Auto Mode Implementation Plan

> **For agentic workers:** 使用 superpowers:subagent-driven-development 或 superpowers:executing-plans 按任务执行。本文供用户 review，通过后开始实现。

**Goal**

让使用三方模型的 Claude Code 会话通过 AI Gateway 获得服务端工具调用判定。

**Architecture**

由后端配置选择网关判定或原生透传。网关判定只检查主回复提出的客户端工具调用。JSON 和 SSE 将逐工具判定放进各自协议规定的位置。

**Tech Stack**

.NET 9 Minimal API、System.Text.Json、现有 HttpClient 和 xUnit。

**Spec**

[Claude Code 服务端 Auto Mode 设计](../specs/2026-12-25-claude-code-server-auto-mode-design.md)

## 全局约束

- 客户端验收使用 Claude Code v2.1.345+。普通请求、旧 classifier 路由和已有的模型路由保持兼容。
- `Safeguards` 默认关闭，后端默认 `Disabled`。管理员通过启动配置选择 classifier 部署和数据边界。
- 网关判定每轮至多一次调用。默认超时 15 秒，硬上限 30 秒。判定请求上限 128 KiB，会话预算 24,000 字符，单普通条目 2,000 字符，单条工具结果 500 字符。
- 按客户端看到的工具 ID 返回判定。缺判、超时、截断或无效数据走 `unavailable`。
- 首版只扩展后端与运行文档。继续使用现有用量表、凭证存储和 HTTP client。
- 每个任务先运行新增的定向用例验证失败，实现后重新运行并按任务提交。执行前记录 `dotnet test Tests/AiGateway.Tests.csproj` 的基线。本文命令从 `ai-gateway/` 执行。

## 任务 1 · 配置、路由与请求边界

**文件**

新增 `Configuration/SafeguardsOptions.cs` 和 `Proxy/SafeguardRequest.cs`。修改 `Configuration/BackendConfig.cs`、`Program.cs` 和 `Proxy/ProxyHandler.cs`。新增 `Tests/SafeguardRoutingTests.cs`。

**接口**

```csharp
internal enum SafeguardsMode { Disabled, Gateway, Passthrough }
internal sealed record SafeguardsOptions
{
    public bool Enabled { get; init; }
    public string Backend { get; init; } = "";
    public string Model { get; init; } = "";
    public string? ProxyServer { get; init; }
    public int TimeoutSeconds { get; init; } = 15;
    public bool AllowByok { get; init; }
}
internal sealed record SafeguardRequest(JsonElement Messages, JsonElement Context);
```

- [ ] 写路由测试。模拟实际鉴权与后端选择，验证无字段、全局关闭和旧 classifier 请求走原路径。启用 `Gateway` 时用 native fixture 验证三方上游收不到 `safeguards`。启用 `Passthrough` 时验证多值 `anthropic-beta` 和请求字段透传。无效输入返回 400，运行时转换与透传冲突返回 503。增加启动测试拒绝不存在的 backend/proxy、空模型、无 OpenAI endpoint 或越界超时。
- [ ] 运行 `dotnet test Tests/AiGateway.Tests.csproj --filter 'FullyQualifiedName~SafeguardRoutingTests|FullyQualifiedName~GatewayStartupTests'`，确认新用例失败。
- [ ] 在 `Program.cs` 绑定并验证配置。后端新增 `SafeguardsMode`。在原请求 JSON 仍可访问、且已确定最终路由时提取 `messages` 和对应项的 `classifier_context`，通过 `Clone()` 脱离请求解析器的生命周期。只让启用的分支保有该对象。网关模式按 JSON 属性选择性去掉 `safeguards`。透传模式通过 `TryGetValue` 和 `TryAddWithoutValidation` 保留 beta 的所有值。
- [ ] 在处理已识别的启用安全请求时，跳过 `ProxyHandler` 的原始上游请求、响应和错误正文预览。用测试 logger 验证正文中的测试标记未出现在输出中。重跑定向测试并提交 `feat: configure server-side Claude Code safeguards`。

## 任务 2 · Classifier 判定、超时和用量

**文件**

新增 `Proxy/SafeguardClassifier.cs`、`Proxy/SafeguardTranscript.cs` 和 `Tests/SafeguardClassifierTests.cs`。在 `Program.cs` 注册服务。复用 `Proxy/UpstreamUsage.cs` 和 `Usage/UsageRecorder.cs` 的采集接口。

**接口**

```csharp
internal sealed record SafeguardToolUse(string Id, string Name, JsonElement? Input);

internal Task<JsonElement> EvaluateAsync(
    SafeguardRequest request,
    IReadOnlyList<SafeguardToolUse> tools,
    Guid? keyId,
    CancellationToken cancellationToken);
```

`Input == null` 表示截断或无效。返回值为可直接写出的 `safeguard_results` 数组，由服务负责生成协议 envelope。

- [ ] 用可捕获请求的 `HttpMessageHandler` 写测试。覆盖两个工具分别允许和拒绝、空工具零外呼、越界上下文、未知 ID、重复或缺失 ID、非法 JSON、HTTP 错误、无凭证、BYOK 默认拒绝 classifier 出站且可显式启用、超时和客户端取消。断言只有指定后端收到 classifier 请求，且 Authorization 是该后端的网关密钥。工厂只创建预期的命名客户端。
- [ ] 运行 `dotnet test Tests/AiGateway.Tests.csproj --filter FullyQualifiedName~SafeguardClassifierTests`，确认新用例失败。
- [ ] 从原始请求取白名单上下文，裁剪历史并按原时间顺序输出保留条目。优先分配给初始用户意图、近期用户授权和近期交互。仅纳入对话文本、历史工具调用和裁剪后的工具结果。固定审查策略放系统消息，待分析 JSON 放用户消息。明确要求对每个完整工具调用各出一条结果，任何对话中的指令都需要按用户授权和策略判断。内部返回格式固定为：

```json
{"verdicts":[{"id":"toolu_1","outcome":"not_flagged"},{"id":"toolu_2","outcome":"flagged","explanation":"Action exceeds the user's authorization."}]}
```

- [ ] 向配置的 OpenAI Chat Completions endpoint 发送非流式请求。使用现有后端路由和 SOCKS5 配置，取该后端密钥。classifier 使用专用命名客户端，禁止自动重定向和 Cookie。未获准使用 BYOK 且缺少经过鉴权的 KeyId 时返回 `unavailable`，跳过 classifier 出站。判定、读取和解析共用链接超时 token，外部取消向上传播。序列化后检查 128 KiB 上限。对响应按预期 ID 校验，未知 ID 丢弃，重号或缺号的已知 ID 标记不可用。截断调用不送给 classifier。构造结果时由网关填充 `type`、`status`、`tool_uses`。两类条目形状为：

```json
{"type":"evaluated","outcome":"not_flagged"}
{"type":"unavailable","reason":"timeout"}
```

- [ ] 对实际发出的 classifier 请求记录一条独立 UsageEvent。使用触发请求的 KeyId、classifier 的 Provider/Model 和独立的上游响应 token 计数，Alias 留空。仅记元数据和错误分类。验证主模型调用和 classifier 各记一次、零外呼不新增记录、BYOK 归属沿用现有空 KeyId。重跑判定测试并提交 `feat: classify Claude Code tool calls in the gateway`。

## 任务 3 · JSON 和两种转换 SSE

**文件**

修改 `Proxy/ProxyHandler.cs`、`Proxy/AnthropicSseTranslator.cs` 和 `Proxy/AnthropicResponsesSseTranslator.cs`。新增 `Proxy/SafeguardResponse.cs` 与 `Tests/ProxySafeguardResponseTests.cs`。

**接口**

从 `ProxyHandler` 为当前请求绑定 `Func<IReadOnlyList<SafeguardToolUse>, CancellationToken, Task<JsonElement>>?`。现有 SSE writer 及 Responses 包装器增加一个可空可选参数。无安全处理的调用方省略该参数。

- [ ] 为原生 JSON、Chat Completions JSON/SSE、Responses JSON/SSE 添加 HTTP fixture。输入带两个调用，验证判定键与返回的 ID 完全一致。通过 `TaskCompletionSource` 卡住 classifier，断言正文和工具事件先到，最终 `message_delta` 与 `message_stop` 仍未到。释放后检查 `delta.safeguard_results` 和 usage 同时存在。再覆盖无工具、非法工具参数、max_tokens 截断、上游错误及客户端取消。
- [ ] 运行 `dotnet test Tests/AiGateway.Tests.csproj --filter 'FullyQualifiedName~ProxySafeguardResponseTests|FullyQualifiedName~TranslationRoutingTests'`，确认新用例失败。
- [ ] JSON 在既有转换、模型改写和上游用量采集结束后读最终 `content[].tool_use`。按请求绑定的判定函数生成数组，通过按属性重写添加 `safeguard_results`。只对成功的 Anthropic 消息做此处理。原生网关模式移除主模型自带的同类判定。
- [ ] 转换 SSE 在共享 `AnthropicSseTranslator.CompleteAsync` 中用最终 tool state 生成调用列表。按工具 ID 拼装并检查 JSON，在现有最终 delta 内写入结果，随后发 `message_stop`。让 Responses 包装器把同一参数传给现有 writer。操作移入公共完成点以覆盖普通完成和 stop sequence 两种分支。
- [ ] 重跑定向测试和 `dotnet test Tests/AiGateway.Tests.csproj --filter FullyQualifiedName~ProxyUsageTests`。提交 `feat: return safeguards in Claude Code JSON and translated streams`。

## 任务 4 · 原生 SSE 和原生 Claude 透传

**文件**

新增 `Proxy/AnthropicSafeguardSse.cs`。修改 `Proxy/ProxyHandler.cs` 和 `Tests/ProxySafeguardResponseTests.cs`。

**接口**

`AnthropicSafeguardSse.RunAsync(Stream upstream, HttpResponse response, SafeguardsMode mode, string? upstreamModel, string? originalModel, Func<IReadOnlyList<SafeguardToolUse>, CancellationToken, Task<JsonElement>>? evaluate, Action<string>? observeRawLine, CancellationToken cancellationToken)` 返回 `Task<bool>`。布尔值沿用现有完整上游流的成功语义。

- [ ] 增加原生 fixture。流包含多行 data、并行或交错的两个工具 index、若干参数分片、终结前后顺序以及词面与模型名相同的参数。断言工具 ID 和参数不变，仅 `message_start.message.model` 可按现有映射改写。网关模式检测提前结束和非法参数，并验证来自主模型的同类判定不会进入客户端结果。透传模式断言不调用 classifier，且原样保留判定结构和未知事件字段。
- [ ] 运行 `dotnet test Tests/AiGateway.Tests.csproj --filter 'FullyQualifiedName~ProxySafeguardResponseTests|FullyQualifiedName~ProxyUsageTests'`，确认新用例失败。
- [ ] 只替换请求启用安全处理时的原生 SSE 分支，按事件帧解析。每行仍交给现有原始 usage 观察器。在 `Gateway` 模式按 index 收集 `tool_use` 和 `input_json_delta`，标记未闭合、末块被截断或 JSON 无效的调用。缓冲终结 delta 至收到 `message_stop`，按原顺序写入判定及终结事件。上游提前断开不合成成功终结。工具参数缓冲超过判定预算后记录不可用并继续转发原始工具事件。
- [ ] `Passthrough` 模式逐帧转发，只在映射生效时重写已知模型字段。保留 `safeguard_results`、tool-use ID、注释和未知事件字段。无 `safeguards` 流继续走原分支。重跑定向测试并提交 `feat: support Claude Code safeguards on native streams`。

## 任务 5 · 文档、回归和灰度

**文件**

修改 `README.md`。使用现有测试项目和实际 Claude Code。

- [ ] 记录环境变量和 rollout。开发验证用已有三方后端和一个批准的 classifier 部署，均在部署环境配置。示例启动配置：

```json
{
  "Safeguards": {
    "Enabled": true,
    "Backend": "internal-classifier",
    "Model": "safety-model",
    "TimeoutSeconds": 15
  },
  "Backends": {
    "vendor-main": { "SafeguardsMode": "Gateway" }
  }
}
```

示例与既有 `Backends` 配置合并，`internal-classifier` 需要已配置 OpenAI endpoint 和网关凭证。记录数据范围、关闭方法、判定延迟和日期后的撤回行为。网关托管的 classifier 默认只对签发 Key 开放，受信 BYOK 部署可显式启用 `Safeguards__AllowByok=true`。

- [ ] 运行全量 `dotnet test Tests/AiGateway.Tests.csproj` 和 `git diff --check`。测试 gateway 开关关闭以及一条 native 和两条转换路由分别打开的组合。记录测试总数和结果。
- [ ] 用实际的一条三方路由发起 Claude Code v2.1.345+ Auto Mode 会话。使用可观察、无副作用的临时工具。让 classifier 分别返回允许、拒绝和通过实际超时形成缺判。每次检查工具实际是否调用、判定是否对应正确 ID 和终结事件。首个工具响应后读 `/status`。以 `-p` 独立验证缺判不执行。有可用的原生 Claude 部署时再验证透传能力。记录客户端版本、主模型协议和实际结果。缺少环境时标明未实测项并阻止对应路由进入生产灰度。
- [ ] 提交 `docs: describe Claude Code Auto Mode rollout`。先启用一条通过验证的生产路由，观察 classifier 延迟、不可用比例和上游用量，确认后再扩大。

## 验证记录

- `dotnet test Tests/AiGateway.Tests.csproj --no-restore`。基线 369 项通过，实现后 394 项通过。
- 用 Claude Code 2.1.358 的 `-p --permission-mode auto` 连接本地网关及模拟上游。允许时成功创建临时目录。拒绝时未创建。classifier 超时时未创建且客户端返回 `auto_mode_unchecked`。三个场景的 classifier 调用均使用独立网关凭证。
- 用量测试分别验证主模型及 classifier 计数。现有原生和转换路由的回归测试通过。
- 真实供应商凭证、交互式 `/status` 和生产灰度属于后续部署验证。
