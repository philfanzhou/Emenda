# 远程 Agent 读取 Emenda 错题

Emenda 在原有端口提供无状态 [Streamable HTTP](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports) 端点 `/mcp`。每个请求都校验 `Authorization: Bearer <MCP 密钥>`。无需另起服务、增加端口或设置启用开关。

## 签发与撤销

1. 在内网登录 `/admin/callers`，找到拥有目标数据的调用方，点 **MCP 密钥**。需要现有的管理员会话和可写的动态凭据文件。静态调用方也可以签发，无需先轮换业务密钥。
2. 每个 Agent 单独填写用途和准确的学生 ID，确认后复制只显示一次的密钥。签发时不查询学生目录，填写前请核对 ID 和数据授权。
3. 密钥只允许读取该调用方可见的、该学生已确认的错题。沿用业务接口的来源隔离规则，包括没有所属调用方的历史记录。客户端不能指定其他学生或调用方。密钥不具备业务 API、后台或试卷运维权限。
4. 在同一弹窗点 **撤销**，下次请求即失效。密钥没有自动到期时间。轮换时先签发新密钥，记下弹窗里的编号并验证新密钥可用。若用途和学生相同，请在列表和撤销提示中核对编号，确保撤销的是旧密钥。轮换业务密钥不影响 MCP 密钥。停用调用方会暂停关联密钥，重新启用会恢复。删除动态调用方会删除关联密钥。

## 公网入口

在现有网关配置单独的 HTTPS 主机，只向 Emenda 转发精确路径 `/mcp`。后端和内网管理页可继续使用现有 HTTP 地址。限制后端端口的访问来源，避免公网绕过网关。不要转发 `/admin`、`/api` 或整个站点。不要把令牌放进 URL、代理日志、提示词或代码仓库。参考 [Bearer 令牌传输要求](https://www.rfc-editor.org/rfc/rfc6750#section-5.3)。

以下示例放在已配置证书的独立 Nginx 虚拟主机内。将 `emenda:5007` 替换为网关可以访问的内部地址。保留客户端的 Authorization、Accept 和 MCP 协议头，并在网关按客户端限流。

```nginx
location = /mcp {
    proxy_pass http://emenda:5007;
    proxy_http_version 1.1;
    proxy_buffering off;
    proxy_cache off;
    client_max_body_size 64k;
}
location / { return 404; }
```

当前支持原生 Agent 直接连接，拒绝携带 `Origin` 的浏览器请求。收到 403 时检查客户端是否从网页发起请求。401 表示未通过密钥校验，503 表示凭据存储不可用。通过 MCP 客户端验证初始化和工具调用，直接在浏览器打开地址无法验证连接。

## WorkBuddy 试用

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

首次验证建议使用合成数据。允许 Agent 读取真实数据前，先确认客户端和模型服务获准处理相关学生数据。题干、学生作答等返回内容只作为数据处理。

> 调用 Emenda 统计已确认的错题，按学科和年级汇总。列出最近三道题，读取第一题的详情。如果没有题目，请直接说明。

| 工具 | 参数及结果 |
|---|---|
| `mistake_summary` | 无参数，返回总数和学科、年级分组计数。 |
| `list_mistakes` | 可选 `subject`、`grade` 和 `page`，按创建时间倒序，每页 10 条。用 `nextPage` 翻页。 |
| `get_mistake` | 使用列表中的 `id`，返回题干、作答、参考答案和解析。无权访问和不存在的记录返回相同错误。 |

首版只提供文本和统计。纯图片题可能没有题干文字。没有图片下载、提取任务或写操作工具。
