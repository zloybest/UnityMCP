# UnityMCP Proxy

This optional, zero-dependency Node.js proxy keeps an MCP client's stdio process alive
while Unity recompiles scripts or reloads its domain. It forwards each JSON-RPC request
to UnityMCP's local Streamable HTTP endpoint, retries transient connection failures,
HTTP 502/503/504 responses, and Unity's empty reload response, then converts JSON or SSE
back to newline-delimited stdio JSON.

Use Node.js 18 or newer. No `npm install` step is required.

## Stdio mode

```powershell
node index.js --stdio
```

The process reads one JSON-RPC message per stdin line and writes only JSON-RPC messages
to stdout. Diagnostics go to stderr and `logs/proxy.log`.

## HTTP mode

```powershell
node index.js
```

This listens on `http://127.0.0.1:8091/` and forwards HTTP requests to UnityMCP. Stdio
mode is the usual choice for Codex and other clients that can launch local MCP servers.

## Environment variables

| Variable | Default | Purpose |
| --- | --- | --- |
| `TARGET_URL` | `http://127.0.0.1:8090` | UnityMCP Streamable HTTP endpoint. |
| `PORT` | `8091` | HTTP proxy port; ignored in stdio mode. |
| `MAX_RETRIES` | `5` | Total upstream attempts per request. |
| `RETRY_DELAY_MS` | `3000` | Delay between attempts. |
| `UPSTREAM_TIMEOUT_MS` | `15000` | Timeout for one upstream attempt. |
| `UNITYMCP_AUTH_TOKEN` | empty | Bearer token sent to an authenticated UnityMCP server. |
| `UNITYMCP_PROXY_LOG_DIR` | `logs` beside `index.js` | Log directory. |
| `UNITYMCP_PROXY_LOG_BODIES` | `0` | Set to `1` to include request/response bodies in logs. |

Request bodies are not logged by default, and authorization headers are always redacted.

## Tests

```powershell
npm test
```
