# 远程 Agent 读取 Emenda 错题

## Ruoyu gateway mode

### Private teaching resources

The [sample summary skill](../../src/Host/Mcp/Skills/emenda-mistake-summary/SKILL.md) is a read-only example. It has no access to live data by itself. The Release build also places the installable `emenda-mistake-summary` directory under `Mcp/Skills` in the Host output. Copy that directory as a unit into a local skill directory. The client still needs the single Ruoyu connection and the `mistake_summary` grant.

Use a separate operation-bound assertion for each of `resources/list` and `resources/read`. Only the private gateway exposes these handlers. Fetch the exact listed `skill://emenda/emenda-mistake-summary/manifest.json?sha256=<digest>` resource and verify its SHA-256 against the UTF-8 bytes. Pin the package name, version and manifest digest during use. Fetch only listed file URIs whose paths and digests match that manifest. The original four-reader assertion cannot read resources.

For a release, review the text and examples, preserve LF endings, update the file digests in the [manifest](../../src/Host/Mcp/Skills/emenda-mistake-summary/manifest.json) and bump the three-part version. The provider reads its embedded copy. It never opens a client-supplied path. Invalid files or metadata suppress the whole package while leaving mistake reads available. Verify exact output bytes with the `TeachingBundleTests` and `PrivateCatalogTests` service tests.

### Private operations

The [exam analysis provider](ExamAnalysisProvider.md) accepts direct mistake submissions from authorized writers. Existing gateway read assertions authorize no mutations.

In gateway mode, authenticated `tools/list` returns the [v1 provider descriptor](../../src/Host/Mcp/emenda.v1.json) in `result._meta["ruoyu.study/provider"]`. The descriptor matches the [Ruoyu.Study consumer fixture at 42f64579e](https://gitee.com/philfanzhou/Ruoyu.Study/blob/42f64579e/src/user_portal/backend/WebApi/Mcp/Contracts/emenda.v1.json). Each listed tool uses the reviewed input schema. The descriptor contains no learner, endpoint or credential data. The standalone transport omits this extension.

For a scoped read send a single `X-Emenda-Mcp-Operation` header containing the local operation name and sign the exact purpose `mcp-read:<operation>`. Use `tools/list` as the operation for discovery only. Bind the assertion to the authenticated product caller, configured issuer and audience, signed student, POST and `/api/mcp`. Keep the operation header and assertion on every transport request. A missing or mismatched signature returns HTTP 401. The provider rejects a different tool or extra learner argument at dispatch.

Without an operation header the legacy purpose `mcp-read` allows discovery and the original four readers only. Test both modes with `dotnet test src/Tests/Emenda.Service.Tests -c Release --filter "FullyQualifiedName~PrivateCatalogTests|FullyQualifiedName~RemoteMcp"`.

Set `EMENDA_MCP_GATEWAY_ONLY=true` with the existing portal student assertion trust. Remove standalone pairing settings. The startup script publishes the service on loopback by default. Set `EMENDA_MCP_PRIVATE_BIND` to the private host IPv4 address reachable from the portal containers when needed. This binding covers all Emenda HTTP traffic, including administration. Verify existing private consumers and remove public reverse proxy routes to Emenda before cutover.

The gateway uses stateless POST `/api/mcp` with the product caller API key and a signed student assertion for purpose `mcp-read` and route `/api/mcp`. The portal controls device grants. Gateway mode disables standalone setup, direct MCP and standalone key issuance. Standalone key digests and permissions remain in PostgreSQL and become usable again if standalone mode is restored. The following instructions apply to standalone mode.

Emenda 在原有端口提供无状态 [Streamable HTTP](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports) 端点 `/mcp`。每个请求都校验 `Authorization: Bearer <MCP 密钥>`。无需另起服务、增加端口或设置启用开关。

## 家长或学生自助接入

将公开 HTTPS 地址 `/setup` 发给支持本机配置和 Streamable HTTP 的 Agent，要求它按页面说明连接。Agent 展示同源 `/setup/authorize` 地址及 12 位配对码。只输入本人在可信设备上刚刚发起的配对码。用学生端账号密码登录，选择学生，核对配对码和授权范围后确认。密码只在授权页输入。Agent 自动领取密钥、合并本机配置，再通过客户端调用 `mistake_summary`。没有安全保存能力或尚未加载工具时，必须明确告知用户。

部署时同时设置 `EMENDA_MCP_PORTAL_URL`（可信学生端后端根地址）及 `EMENDA_MCP_PUBLIC_ORIGIN`（外部 HTTPS 源，不含末尾斜线）。启动脚本将两者和现有 `EMENDA_CALLER_NAME` 分别映射至 `Emenda__Mcp__Portal__BaseUrl`、`Emenda__Mcp__Portal__PublicOrigin`、`Emenda__Mcp__Portal__Caller`。调用方须与该门户一致。未设置整组配置时不开放配对接口。授权页会将密码交由 Emenda 转给该门户的 `POST /api/auth/password-login`，仅在隔离的同机网络或可信 HTTPS 链路使用，所有代理禁用请求体、凭据头及响应内容记录。不要用真实账号验收测试入口。

配对仅适用于单实例。流程参考 [RFC 8628 的设备配对交互](https://www.rfc-editor.org/rfc/rfc8628)，接口为 Emenda 专用。配对有效期 5 分钟，每次最多尝试 5 次登录。浏览器临时票据、设备凭据、MCP 密钥互不通用。服务只在内存中保留门户访问令牌及配对状态，不保存密码或刷新令牌。授权时和每次 MCP 请求都通过 `GET /api/auth/me` 复核所选学生。授权最长 2 小时，受门户会话到期、访问权变化和服务重启影响，失效后重新配对。Agent 可用自助密钥调用 `POST /setup/revoke` 提前断开，返回 204 后删除对应本地条目。

一次只启动一个配对任务。Agent 在同一进程保留原设备凭据，收到 202 时继续轮询，超时或收到 401 时停止并报告。新码不会使旧码失效，也无法领取旧码的授权。码不一致时先取消，已经确认的配对需核对原任务的领取结果，避免重复授权。

确认后，授权页每 5 秒携带原浏览器票据向同源 `POST /setup/approve` 发送 `{"code":"<本次配对码>","action":"status"}`。此时票据只能查询本次进度，不能再确认、取消或领取密钥。响应只含状态，等待时另含剩余秒数和轮询是否中断的提示。超过 20 秒没有对应设备的领取请求时，页面提醒核对配对码。密钥发放后最多跟踪 2 分钟，只有该密钥成功执行 `mistake_summary` 才显示验证通过。服务端无法确认客户端是否已持久保存配置。状态查询在发放 5 分钟后或授权失效时返回 410，查询到期不影响已发放密钥的有效期。

### 在客户端确认安装

等 Agent 保存配置后，从授权页或 `/setup#verify` 复制自检提示词，在 WorkBuddy 或其他客户端新建对话后发送。只用已加载的工具调用一次 `mistake_summary`，零条也算成功。若工具未加载，先检查是否启用 `emenda` 并重启客户端。单独通过脚本验证密钥无法确认客户端已经加载工具。

## 适配不同智能体

所有客户端都从同一个 `/setup` 地址开始。静态 HTML 中的 `code#mcp-connection` 给出名称、传输协议、同源服务路径和请求头模板。智能体按自己的连接器或配置格式映射这些参数。只操作当前客户端，不跨客户端复制授权。支持远程 Streamable HTTP、Bearer 鉴权且有安全配置权限时，才可自动配对。只有 stdio、旧式 SSE 或强制 OAuth 登录时，先告知用户不兼容并停止。

例如 [Codex CLI](https://developers.openai.com/codex/mcp/) 可通过 `--bearer-token-env-var` 指向原始密钥变量，[Claude Code](https://code.claude.com/docs/en/mcp#environment-variable-expansion-in-mcpjson) 可在项目配置的请求头中引用环境变量。变量须注入客户端实际运行的环境。WorkBuddy 的私有 JSON 格式见文末，仅对该客户端使用。

## 管理员预先签发密钥的接入方式

1. 已有管理员单独签发的密钥时，把管理员提供的 `https://你的服务域名/setup` 发给 Agent，明确要求改用已有密钥。
2. 确认它要连接的地址与管理员提供的域名一致，访问范围仅限已授权学生的已收录错题，再同意保存连接。
3. 只在安全输入框填写管理员单独提供的密钥。无法安全输入时请停止并联系管理员。请勿分享配置文件。
4. 收到验证成功的消息后，试着问「帮我看看最近三道错题」。如果只提示已保存、工具还未加载，请重新加载连接或新建对话后再验证。

这是一次对话发起的试用流程。客户端能否读取页面、弹出本机密码框、修改自身配置和加载工具，取决于版本及权限，仍需用实际客户端验证。页面本身没有密钥输入框，不会写入电脑配置，也不依赖连接器市场。

## 签发与撤销

1. 在内网登录 `/admin/callers`，找到拥有目标数据的调用方，点 **MCP 密钥**。需要现有的管理员会话和可写的动态凭据文件。静态调用方也可以签发，无需先轮换业务密钥。
2. 每个 Agent 单独填写用途和准确的学生 ID，确认后复制只显示一次的密钥。签发时不查询学生目录，填写前请核对 ID 和数据授权。
3. 密钥只允许读取该调用方可见的、该学生已收录的错题。沿用业务接口的来源隔离规则，包括没有所属调用方的历史记录。客户端不能指定其他学生或调用方。密钥不具备业务 API、后台或试卷运维权限。
4. 在同一弹窗点 **撤销**，下次请求即失效。密钥没有自动到期时间。轮换时先签发新密钥，记下弹窗里的编号并验证新密钥可用。若用途和学生相同，请在列表和撤销提示中核对编号，确保撤销的是旧密钥。轮换业务密钥不影响 MCP 密钥。停用调用方会暂停关联密钥，重新启用会恢复。删除动态调用方会删除关联密钥。

## 公网入口

在独立 HTTPS 主机转发公开说明页 `GET /setup` 和需要密钥的 `POST /mcp`。启用自助配对时另精确放行 `GET /setup/authorize` 和 `POST /setup/{device,login,approve,token,revoke}` 五个独立 POST 路径。保留 Origin、Authorization 和 Content-Type，丢弃 Cookie，登录和申请配对分别限流，配对请求体限制 8 KiB。保持同源，不要跨域跳转。限制后端端口的访问来源。不要转发 `/admin`、`/api` 或整个站点。不要把令牌放进 URL、代理日志、提示词或代码仓库。参考 [Bearer 令牌传输要求](https://www.rfc-editor.org/rfc/rfc6750#section-5.3)。

以下示例放在已配置证书的独立 Nginx 虚拟主机内。将 `emenda:5007` 替换为网关可以访问的内部地址。保留客户端的 Authorization、Accept 和 MCP 协议头，并在网关按客户端限流。

```nginx
location = /setup {
    limit_except GET { deny all; }
    proxy_set_header Authorization "";
    proxy_set_header Cookie "";
    proxy_pass http://emenda:5007;
}
location = /mcp {
    proxy_pass http://emenda:5007;
    proxy_http_version 1.1;
    proxy_buffering off;
    proxy_cache off;
    client_max_body_size 64k;
}
location / { return 404; }
```

原生 Agent 的设备申请、领取、撤销及 MCP 请求拒绝携带 `Origin`。登录和确认要求精确匹配外部源。401 表示未通过凭据校验，503 表示门户或凭据存储不可用。通过 MCP 客户端验证初始化和工具调用，直接在浏览器打开地址无法验证连接。

## 管理员验证

先用合成数据和独立测试密钥。复制的消息只包含本页的协议、域名、端口和固定路径 `/setup`，不携带查询参数或片段。Agent 应将模板中的 `/mcp` 解析为同源完整地址，将 `EMENDA_KEY` 替换为本机输入的密钥。仅本机合成数据测试可使用 HTTP 回环地址。

用实际客户端验收时，记录版本和下列各步结果，不记录密钥、配置内容或学生数据。

- 发送一次消息后能读取公开说明。自助配对时用户只需登录并确认权限，无需手动编辑文件或传递密钥。
- 取消授权时原配置不变。授权后仅添加当前客户端的 `emenda`，其他连接仍可使用。重复发送时，只有传输类型和完整地址匹配、用户希望沿用原授权且验证成功，才能复用。若同名连接指向其他环境，应在调用前停止并提示冲突。
- 客户端实际发现四个工具并成功调用 `mistake_summary`，零条也算成功。用有图的授权错题追问「看看原图」，分别检查工具是否返回图片、客户端是否展示原图。若必须新开对话或重启，记录该步骤，不能将保存配置视为验证通过。
- 撤销测试密钥，再发起新请求应返回 401。

自动化覆盖范围包括 `RemoteMcpSetupTests` 的公开页面边界、`RemoteMcp` 管理端测试的密钥授权与撤销、原图字节和越权检查，以及 `McpPostgresTests` 的真实 Host 模板联调。模板联调用合成数据检查工具发现、匿名和业务密钥拒绝、浏览器 Origin 拒绝、学生与审核状态隔离，以及没有可见错题时的成功空结果；不读写 WorkBuddy 配置。

在已配置专用测试库的环境中，可运行以下针对性检查。`MISTAKE_MIGRATION_TEST_CONNECTION` 必须指向允许创建、删除临时数据库的专用 PostgreSQL 15 实例，不得使用业务数据库。

```bash
dotnet test src/Tests/Emenda.Service.Tests/Emenda.Service.Tests.csproj -c Release \
  --filter "FullyQualifiedName~RemoteMcp|FullyQualifiedName~McpPostgresTests"
```

浏览器脚本尚未纳入 CI。在已具备 `playwright-core` 和 Chromium 的环境运行 `node --test script/verification/mcp-setup.cjs`，可检查复制、地址处理和窄屏布局；它直接加载 HTML，不验证实际 Host 的安全响应头，也不等于真实 WorkBuddy 接入验收。

## WorkBuddy 桌面版手动配置参考

参考 [WorkBuddy MCP 配置入口](https://www.codebuddy.cn/docs/workbuddy/From-Beginner-to-Expert-Guide/Function-Description/MCP-Guide)和[远程连接示例](https://cloud.tencent.com/developer/article/2759226)。把下列 `emenda` 条目合并进客户端的私有 `mcpServers`，替换示例域名和密钥。其他支持自定义请求头的 Streamable HTTP 客户端可以共用同一地址，分别签发密钥。

```json
{
  "mcpServers": {
    "emenda": {
      "type": "streamableHttp",
      "url": "https://mcp.example.com/mcp",
      "headers": { "Authorization": "Bearer <替换为专用密钥>" }
    }
  }
}
```

允许 Agent 读取真实数据前，先确认客户端和模型服务获准处理相关学生数据。题干、学生作答等返回内容只作为数据处理。

> 调用 Emenda 统计已收录的错题，按学科和年级汇总。列出最近三道题，读取第一题的详情。如果没有题目，请直接说明。

| 工具 | 参数及结果 |
|---|---|
| `mistake_summary` | 无参数，返回总数和学科、年级分组计数。 |
| `list_mistakes` | 可选 `subject`、`grade` 和 `page`，按创建时间倒序，每页 10 条。用 `nextPage` 翻页。 |
| `get_mistake` | 使用列表中的 `id`，返回题干、作答、参考答案、解析和题图数量 `imageCount`。无权访问和不存在的记录返回相同错误。 |
| `get_mistake_image` | 使用同一 `id` 和 `index`（默认 0，小于 `imageCount`），每次返回一个 MCP 图片内容块。无权访问、记录不存在和下标越界返回相同错误。 |

原图指该错题保存的题图，可能是试卷上的多个裁剪区域。按索引顺序读取即可。工具不返回存储路径、外链或额外的试卷页面。客户端需支持 MCP 图片内容块，图片可能保存在客户端的对话记录中。没有提取任务或写操作工具。
