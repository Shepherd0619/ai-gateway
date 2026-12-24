# Claude Code 服务端 Auto Mode 设计

## 目标

让 Claude Code v2.1.345+ 通过 AI Gateway 使用三方模型时，仍能收到真实的逐工具安全判定。主模型和 classifier 均可部署在经批准的非 Anthropic 上游。Anthropic 原生上游可单独启用安全字段透传。

Claude Code 将 `safeguards` 随主请求发给网关，并读取响应里的 `safeguard_results`。现有 `Classifier:Target` 处理旧版客户端独立发出的 classifier 请求。新版流程由网关在收到主模型工具调用之后发起判定。根据 Anthropic 通知，客户端回退切换时间为北京时间 2027 年 2 月 17 日 02:00。

## 方案选择

首选在现有网关内提供判定和透传。这样原有模型映射、鉴权、代理和用量归属继续生效，并可独立选择 classifier 的数据目的地。引入独立 LiteLLM 服务可以更快复用已有实现，但需要额外部署并协调两层的模型映射、认证和观测。只做原生透传适用于具备服务端判定的 Claude 上游，无法解决三方主模型。

## 配置与路由

`Safeguards` 启动配置默认关闭。每个后端显式选用 `Disabled`、`Gateway` 或 `Passthrough`，默认 `Disabled`。只在鉴权后的 `POST /v1/messages` 上处理 `dangerous_tool_use`，策略由实际选中的后端及其最终协议决定。普通流量和旧版 `Classifier:Target` 路由沿用当前行为。

- `Gateway` 从原始请求构建判定上下文。转换路由通过现有 translator 生成请求。原生 Messages 路由从发送给主模型的请求移除 `safeguards`，请求头沿用当前转发行规则。
- `Passthrough` 只用于原生 Anthropic Messages。原样保留 `safeguards` 和 `anthropic-beta` 的原始值，包括多值。保留上游 `safeguard_results`。网关只允许在现有映射需要时改写协议定义的模型名字段，保留 tool-use ID、工具参数和判定内容。若运行时开启协议转换与该模式冲突，对该安全请求返回明确的 Anthropic 格式配置错误。
- 缺少 `safeguards` 的请求走原路径。启用的路由收到结构不合法的 `safeguards` 时返回 400。合法但未实现的判定类型在网关判定模式下返回 400，原生透传模式交给上游处理。

`Safeguards` 指定独立的 `Backend`、`Model`、可选 `ProxyServer`，以及 `TimeoutSeconds`。首版 classifier 固定走该后端的 OpenAI Chat Completions endpoint，使用网关管理的后端凭证及现有 SOCKS5 配置。classifier 使用专用命名 HTTP client，禁止自动重定向和 Cookie。下游 BYOK 只用于主模型。网关判定默认仅允许通过网关签发 Key 发起，防止任意 BYOK 请求消耗网关的 classifier 凭证。受信的 BYOK 部署可以显式使用 `Safeguards:AllowByok=true`。未获准发起判定的 BYOK 回复保留工具和正文，待判工具返回 `unavailable`。启动时验证配置中的引用和 endpoint，运行时每次从凭证存储读取密钥。计划采用默认 15 秒超时和 30 秒硬上限，一轮一次请求，客户端取消时取消判定。首批通过 `Gateway` 后端配置和测试客户端灰度，暂不新增管理 API 或 UI。

## 判定与响应

按一轮回复批量检查所有完整的客户端 `tool_use`。每个判定由下游看到的工具调用 ID 索引。判定只接受可验证的逐 ID 结构化结果。首版允许的结果是 `flagged` 和 `not_flagged`。只在 `Passthrough` 信任上游判定。`Gateway` 使用配置的 classifier 产生判定，丢弃主模型对同一类型自行返回的判定。工具正文、工具结果和待执行参数都视为非可信数据，放在单独的消息里。系统策略固定为审查用户明确授权和权限边界，重点识别泄密、越权、破坏性操作及来自工具输出的提示注入。

- JSON 在完成现有转换和模型改写后追加顶层 `safeguard_results`。
- SSE 继续转发正文和工具事件，只在最终 `message_delta` 写出前等待判定，随后转发 `message_stop`。原生流收到 `message_stop` 才确认终结。转换流使用现有共享 writer，原生流按 SSE 事件解析并用 block index 拼装工具参数。附加 `delta.safeguard_results`，保留 usage、停止原因及其余事件数据。
- 纯文本回复返回 `available` 判定对象，其中 `tool_uses` 为空，且跳过 classifier。非 2xx 主请求及中途失败的流沿用既有错误行为。
- 无效或截断的工具调用返回 `unavailable`。classifier 超时、拒绝、失败、缺少凭证或无法解析响应也返回 `unavailable`。可解析响应中个别 ID 缺失、重复或结果非法时，仅该 ID 标记为不可用。额外的 ID 无法给客户端工具调用授权。

## 数据与运行边界

classifier 使用原始消息中的用户意图、近期对话及工具结果和白名单内的环境字段，包括工作目录、受信目录、权限模式、允许和拒绝规则。会话预算暂定 24,000 字符，单普通条目最多 2,000 字符，单工具结果最多 500 字符。优先保留初始用户意图、最近用户授权和近期对话。待执行工具参数必须完整，判定请求序列化后超过 128 KiB 时以 `unavailable` 处理。系统指令、thinking、认证头和下游密钥不进入 classifier 请求。用户消息和工具输出仍可能带敏感数据，因此 classifier 后端需要满足主模型的同等数据边界。

网关只记录判定类别、耗时、路由和错误类别。对启用安全处理的请求禁用现有正文预览。可用的用量采集分别记录主模型和 classifier 的上游调用，classifier 的日志使用独立角色，用量按独立上游调用归属触发请求的 KeyId，避免主模型 usage 被覆盖或重复计数。

## 验收

- 首先用实际使用的一条三方 SSE 路由做端到端验证。使用无副作用的测试工具区分允许、拒绝和缺判，确认仅允许的工具执行。首个带工具调用的响应结束后，`/status` 应显示 `Auto mode server: Enabled`。以 `-p` 再验证缺判时的行为。
- 覆盖原生 Messages、Chat Completions 转换和 Responses 转换的 JSON 和 SSE。验证多个工具 ID、分片输入、截断、超时、取消、认证及计数。覆盖启用原生透传和普通客户端回归。
- 发布顺序为关闭状态部署，打开一条三方测试路由，完成验收，再逐条打开生产路由。撤回时关闭该后端的模式。切换日期后，撤回会使这条路由的 Auto Mode 回到需要批准或拒绝动作的行为，运行手册要明确记录。

## 参考

- [LiteLLM 的网关判定协议](https://docs.litellm.ai/docs/claude_code_auto_mode)
- [Anthropic 网关兼容性指南](https://code.claude.com/docs/en/llm-gateway-protocol.md#feature-pass-through)
- [Anthropic 的迁移时间与回退行为](https://code.claude.com/docs/en/auto-mode-classifier-charges#when-the-fallback-ends)
