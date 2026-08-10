const fs = require('fs');
const path = require('path');
const http = require('http');
const { URL } = require('url');

const PROXY_PORT = Number(process.env.PORT || 8091);
const TARGET_URL = process.env.TARGET_URL || 'http://127.0.0.1:8090';
const MAX_RETRIES = Number(process.env.MAX_RETRIES || 5);
const RETRY_DELAY_MS = Number(process.env.RETRY_DELAY_MS || 3000);
const UPSTREAM_TIMEOUT_MS = Number(process.env.UPSTREAM_TIMEOUT_MS || 15000);
const AUTH_TOKEN = process.env.UNITYMCP_AUTH_TOKEN || '';
const LOG_BODIES = process.env.UNITYMCP_PROXY_LOG_BODIES === '1';

const LOG_DIR = process.env.UNITYMCP_PROXY_LOG_DIR
  ? path.resolve(process.env.UNITYMCP_PROXY_LOG_DIR)
  : path.join(__dirname, 'logs');
const LOG_FILE = path.join(LOG_DIR, 'proxy.log');
const LOG_ROTATE_BYTES = 10 * 1024 * 1024;
const LOG_MAX_FILES = 20;

const FALLBACK_RESULT = 'UnityMCP is temporarily unavailable, probably due to a Unity domain reload.';
const FALLBACK_HINT = 'Repeat your request again in 5 seconds.';
const UNITY_EMPTY_DEBUG = 'Unity empty response, try again in 5 seconds.';

const STDIO_MODE = process.argv.includes('--stdio');

const target = new URL(TARGET_URL);

if (target.protocol !== 'http:') {
  throw new Error(`TARGET_URL must use http for the local UnityMCP endpoint, received ${target.protocol}`);
}

for (const [name, value, minimum] of [
  ['PORT', PROXY_PORT, 1],
  ['MAX_RETRIES', MAX_RETRIES, 1],
  ['RETRY_DELAY_MS', RETRY_DELAY_MS, 0],
  ['UPSTREAM_TIMEOUT_MS', UPSTREAM_TIMEOUT_MS, 1],
]) {
  if (!Number.isFinite(value) || !Number.isInteger(value) || value < minimum) {
    throw new Error(`${name} must be an integer greater than or equal to ${minimum}.`);
  }
}

class RotatingFileLogger {
  constructor(filePath, maxBytes, maxFiles) {
    this.filePath = filePath;
    this.maxBytes = maxBytes;
    this.maxFiles = maxFiles;
    this.currentSize = 0;
    this.initialized = false;
    this.failed = false;
  }

  init() {
    if (this.initialized || this.failed) return;
    try {
      fs.mkdirSync(path.dirname(this.filePath), { recursive: true });
      if (fs.existsSync(this.filePath)) {
        this.currentSize = fs.statSync(this.filePath).size;
      } else {
        this.currentSize = 0;
      }
      this.initialized = true;
    } catch (err) {
      this.failed = true;
      console.error(`[${new Date().toISOString()}] Logger init failed ${JSON.stringify({ error: err.message })}`);
    }
  }

  rotateIfNeeded(incomingBytes) {
    if (this.currentSize + incomingBytes <= this.maxBytes) return;

    try {
      const lastRotated = `${this.filePath}.${this.maxFiles - 1}`;
      if (fs.existsSync(lastRotated)) {
        fs.unlinkSync(lastRotated);
      }

      for (let i = this.maxFiles - 2; i >= 1; i -= 1) {
        const src = `${this.filePath}.${i}`;
        const dst = `${this.filePath}.${i + 1}`;
        if (fs.existsSync(src)) {
          fs.renameSync(src, dst);
        }
      }

      if (fs.existsSync(this.filePath)) {
        fs.renameSync(this.filePath, `${this.filePath}.1`);
      }

      this.currentSize = 0;
    } catch (err) {
      console.error(`[${new Date().toISOString()}] Logger rotate failed ${JSON.stringify({ error: err.message })}`);
    }
  }

  writeLine(line) {
    this.init();
    if (this.failed) return;

    const withNewline = `${line}\n`;
    const bytes = Buffer.byteLength(withNewline);

    this.rotateIfNeeded(bytes);

    try {
      fs.appendFileSync(this.filePath, withNewline);
      this.currentSize += bytes;
    } catch (err) {
      console.error(`[${new Date().toISOString()}] Logger write failed ${JSON.stringify({ error: err.message })}`);
    }
  }
}

const fileLogger = new RotatingFileLogger(LOG_FILE, LOG_ROTATE_BYTES, LOG_MAX_FILES);

function sleep(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

function nowIso() {
  return new Date().toISOString();
}

function toLogBody(buffer, contentType) {
  if (!LOG_BODIES) return '[body logging disabled]';
  if (!buffer || buffer.length === 0) return '';
  const ct = String(contentType || '').toLowerCase();
  const isTextLike =
    ct.includes('json') ||
    ct.includes('text') ||
    ct.includes('xml') ||
    ct.includes('x-www-form-urlencoded') ||
    ct.includes('javascript') ||
    ct.includes('html');

  if (isTextLike) {
    return buffer.toString('utf8');
  }

  return `[binary base64 ${buffer.length} bytes] ${buffer.toString('base64')}`;
}

function redactHeaders(headers) {
  const redacted = { ...headers };
  for (const name of ['authorization', 'x-unitymcp-token']) {
    if (redacted[name]) redacted[name] = '[redacted]';
  }
  return redacted;
}

function writeLog(level, message, details) {
  const payload = details ? ` ${JSON.stringify(details)}` : '';
  const line = `[${nowIso()}] ${message}${payload}`;
  if (STDIO_MODE) {
    process.stderr.write(line + '\n');
  } else if (level === 'error') {
    console.error(line);
  } else {
    console.log(line);
  }
  fileLogger.writeLine(line);
}

function logInfo(message, details) {
  writeLog('info', message, details);
}

function logError(message, details) {
  writeLog('error', message, details);
}

function buildFallbackBody(includeDebug) {
  const payload = {
    result: FALLBACK_RESULT,
    hint: FALLBACK_HINT,
  };

  if (includeDebug) {
    payload.debug = UNITY_EMPTY_DEBUG;
  }

  return JSON.stringify(payload);
}

function tryParseJsonBody(bodyBuffer) {
  if (!bodyBuffer || bodyBuffer.length === 0) return null;
  try {
    return JSON.parse(bodyBuffer.toString('utf8'));
  } catch {
    return null;
  }
}

function isJsonRpcRequestPayload(payload) {
  return (
    payload &&
    typeof payload === 'object' &&
    !Array.isArray(payload) &&
    payload.jsonrpc === '2.0' &&
    typeof payload.method === 'string'
  );
}

function hasJsonRpcId(payload) {
  return Object.prototype.hasOwnProperty.call(payload || {}, 'id');
}

function buildJsonRpcFallbackBody(id, reasonCode, includeDebug) {
  const data = {
    hint: FALLBACK_HINT,
    retryable: true,
  };

  if (reasonCode) {
    data.reasonCode = reasonCode;
  }

  if (includeDebug) {
    data.debug = UNITY_EMPTY_DEBUG;
  }

  return JSON.stringify({
    jsonrpc: '2.0',
    id,
    error: {
      code: -32003,
      message: FALLBACK_RESULT,
      data,
    },
  });
}

function readIncomingBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    let finished = false;

    req.on('data', (chunk) => {
      chunks.push(chunk);
    });

    req.on('end', () => {
      if (finished) return;
      finished = true;
      resolve(Buffer.concat(chunks));
    });

    req.on('aborted', () => {
      if (finished) return;
      finished = true;
      reject(new Error('Client request aborted while reading body'));
    });

    req.on('error', (err) => {
      if (finished) return;
      finished = true;
      reject(err);
    });
  });
}

function readUpstreamBody(upstreamRes) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    let finished = false;

    upstreamRes.on('data', (chunk) => {
      chunks.push(chunk);
    });

    upstreamRes.on('end', () => {
      if (finished) return;
      finished = true;
      resolve(Buffer.concat(chunks));
    });

    upstreamRes.on('aborted', () => {
      if (finished) return;
      finished = true;
      const err = new Error('Upstream response aborted before completion');
      err.code = 'UPSTREAM_ABORTED';
      reject(err);
    });

    upstreamRes.on('error', (err) => {
      if (finished) return;
      finished = true;
      err.code = err.code || 'UPSTREAM_RESPONSE_ERROR';
      reject(err);
    });
  });
}

function makeUpstreamRequest({ method, pathValue, headers, bodyBuffer, requestId, attempt, signalAborted }) {
  return new Promise((resolve, reject) => {
    let settled = false;

    const upstreamReq = http.request(
      {
        protocol: target.protocol,
        hostname: target.hostname,
        port: target.port || 80,
        method,
        path: pathValue,
        headers,
        agent: false,
      },
      (upstreamRes) => {
        if (settled) return;
        settled = true;
        resolve({ upstreamReq, upstreamRes });
      }
    );

    upstreamReq.setTimeout(UPSTREAM_TIMEOUT_MS, () => {
      const err = new Error(`Upstream timeout after ${UPSTREAM_TIMEOUT_MS}ms`);
      err.code = 'UPSTREAM_TIMEOUT';
      upstreamReq.destroy(err);
    });

    upstreamReq.on('error', (err) => {
      if (settled) return;
      settled = true;
      reject(err);
    });

    if (signalAborted) {
      const abortErr = new Error('Client disconnected before upstream response');
      abortErr.code = 'CLIENT_ABORT';
      upstreamReq.destroy(abortErr);
      return;
    }

    if (bodyBuffer.length > 0) {
      upstreamReq.write(bodyBuffer);
    }
    upstreamReq.end();

    logInfo('Upstream request attempt', {
      requestId,
      attempt,
      method,
      url: `${target.origin}${pathValue}`,
      timeoutMs: UPSTREAM_TIMEOUT_MS,
    });
  });
}

function isUnityEmpty200(upstreamRes, upstreamBodyBuffer) {
  const status = upstreamRes.statusCode || 0;
  const serverHeader = String(upstreamRes.headers.server || '');
  const isUnityServer = /mono-httpapi\/1\.0/i.test(serverHeader);
  const isEmptyBody = upstreamBodyBuffer.length === 0;

  return status === 200 && isUnityServer && isEmptyBody;
}

function isRetryableUpstreamStatus(statusCode) {
  return statusCode === 502 || statusCode === 503 || statusCode === 504;
}

function throwForRetryableUpstreamResponse(upstreamRes) {
  const statusCode = upstreamRes.statusCode || 0;
  if (!isRetryableUpstreamStatus(statusCode)) return;

  const error = new Error(`UnityMCP upstream returned retryable HTTP ${statusCode}`);
  error.code = `UPSTREAM_HTTP_${statusCode}`;
  throw error;
}

async function handleProxy(req, res) {
  const requestId = `${Date.now()}-${Math.random().toString(16).slice(2)}`;
  let clientAborted = false;

  req.on('aborted', () => {
    clientAborted = true;
    logError('Client aborted request', { requestId });
  });

  req.on('error', (err) => {
    clientAborted = true;
    logError('Client request stream error', {
      requestId,
      error: err.message,
      code: err.code || null,
    });
  });

  res.on('error', (err) => {
    logError('Client response stream error', {
      requestId,
      error: err.message,
      code: err.code || null,
    });
  });

  let bodyBuffer;
  try {
    bodyBuffer = await readIncomingBody(req);
  } catch (err) {
    logError('Failed to read incoming body', {
      requestId,
      error: err.message,
      code: err.code || null,
    });
    if (!res.headersSent && !res.writableEnded) {
      res.writeHead(400, { 'content-type': 'application/json', connection: 'close' });
      res.end(JSON.stringify({ error: 'Bad request body' }));
    } else if (!res.writableEnded) {
      res.destroy();
    }
    return;
  }

  const incomingHeaders = { ...req.headers };
  incomingHeaders.host = target.host;
  incomingHeaders.connection = 'close';
  incomingHeaders['content-length'] = String(bodyBuffer.length);
  if (AUTH_TOKEN) {
    incomingHeaders.authorization = `Bearer ${AUTH_TOKEN}`;
  }

  logInfo('Incoming request', {
    requestId,
    type: 'request',
    method: req.method,
    url: req.url,
    headers: redactHeaders(req.headers),
    body: toLogBody(bodyBuffer, req.headers['content-type']),
  });

  const parsedIncomingPayload = tryParseJsonBody(bodyBuffer);
  const isJsonRpcRequest = isJsonRpcRequestPayload(parsedIncomingPayload);
  const jsonRpcHasId = isJsonRpcRequest && hasJsonRpcId(parsedIncomingPayload);

  let lastError = null;

  for (let attempt = 1; attempt <= MAX_RETRIES; attempt += 1) {
    if (clientAborted) {
      return;
    }

    try {
      const { upstreamReq, upstreamRes } = await makeUpstreamRequest({
        method: req.method,
        pathValue: req.url,
        headers: incomingHeaders,
        bodyBuffer,
        requestId,
        attempt,
        signalAborted: clientAborted,
      });

      if (clientAborted) {
        upstreamReq.destroy();
        upstreamRes.destroy();
        return;
      }

      const upstreamBodyBuffer = await readUpstreamBody(upstreamRes);

      if (isUnityEmpty200(upstreamRes, upstreamBodyBuffer)) {
        const unityErr = new Error('Unity empty 200 response, retrying');
        unityErr.code = 'UNITY_EMPTY_RESPONSE';
        throw unityErr;
      }

      throwForRetryableUpstreamResponse(upstreamRes);

      const responseHeaders = { ...upstreamRes.headers, connection: 'close' };
      delete responseHeaders['transfer-encoding'];
      responseHeaders['content-length'] = String(upstreamBodyBuffer.length);

      res.writeHead(upstreamRes.statusCode || 500, responseHeaders);
      res.end(upstreamBodyBuffer);

      logInfo('Outgoing response', {
        requestId,
        type: 'response',
        status: upstreamRes.statusCode,
        statusMessage: upstreamRes.statusMessage,
        headers: responseHeaders,
        body: toLogBody(upstreamBodyBuffer, upstreamRes.headers['content-type']),
      });

      return;
    } catch (err) {
      lastError = err;
      logError('Upstream request failed without usable response', {
        requestId,
        attempt,
        maxRetries: MAX_RETRIES,
        error: err.message,
        code: err.code || null,
      });

      if (attempt < MAX_RETRIES) {
        await sleep(RETRY_DELAY_MS);
      }
    }
  }

  if (!res.headersSent && !res.writableEnded && !clientAborted) {
    const includeDebug = lastError && lastError.code === 'UNITY_EMPTY_RESPONSE';
    const reason = lastError ? lastError.message : 'Unknown network failure';
    const reasonCode = lastError ? lastError.code || null : null;

    if (isJsonRpcRequest) {
      if (!jsonRpcHasId) {
        res.writeHead(204, { connection: 'close' });
        res.end();

        logInfo('Fallback response sent', {
          requestId,
          type: 'response',
          status: 204,
          headers: {
            connection: 'close',
          },
          body: '',
          reason,
          reasonCode,
          format: 'jsonrpc-notification',
        });
        return;
      }

      const fallbackBody = buildJsonRpcFallbackBody(parsedIncomingPayload.id, reasonCode, includeDebug);
      res.writeHead(503, {
        'content-type': 'application/json; charset=utf-8',
        'content-length': Buffer.byteLength(fallbackBody),
        connection: 'close',
      });
      res.end(fallbackBody);

      logInfo('Fallback response sent', {
        requestId,
        type: 'response',
        status: 503,
        headers: {
          'content-type': 'application/json; charset=utf-8',
          connection: 'close',
        },
        body: fallbackBody,
        reason,
        reasonCode,
        format: 'jsonrpc-error',
      });
      return;
    }

    const fallbackBody = buildFallbackBody(includeDebug);
    res.writeHead(200, {
      'content-type': 'application/json; charset=utf-8',
      'content-length': Buffer.byteLength(fallbackBody),
      connection: 'close',
    });
    res.end(fallbackBody);

    logInfo('Fallback response sent', {
      requestId,
      type: 'response',
      status: 200,
      headers: {
        'content-type': 'application/json; charset=utf-8',
        connection: 'close',
      },
      body: fallbackBody,
      reason,
      reasonCode,
      format: 'legacy',
    });
  }
}

// ---------------------------------------------------------------------------
// Stdio mode: stdin/stdout MCP proxy (launched via `node index.js --stdio`)
// ---------------------------------------------------------------------------

function parseSSEData(buffer) {
  const text = buffer.toString('utf8');
  const messages = [];
  const blocks = text.split(/\r?\n\r?\n/);
  for (const block of blocks) {
    if (!block.trim()) continue;
    const lines = block.split(/\r?\n/);
    for (const line of lines) {
      if (line.startsWith('data:')) {
        const data = line.startsWith('data: ') ? line.slice(6) : line.slice(5);
        if (data.trim()) messages.push(data);
      }
    }
  }
  return messages;
}

async function forwardStdioRequest(bodyBuffer, sessionId) {
  const requestId = `${Date.now()}-${Math.random().toString(16).slice(2)}`;
  const upstreamPath = target.pathname || '/';

  const headers = {
    host: target.host,
    'content-type': 'application/json',
    accept: 'application/json, text/event-stream',
    connection: 'close',
    'content-length': String(bodyBuffer.length),
  };

  if (AUTH_TOKEN) {
    headers.authorization = `Bearer ${AUTH_TOKEN}`;
  }

  if (sessionId) {
    headers['mcp-session-id'] = sessionId;
  }

  logInfo('Stdio incoming', {
    requestId,
    body: toLogBody(bodyBuffer, 'application/json'),
  });

  let lastError = null;

  for (let attempt = 1; attempt <= MAX_RETRIES; attempt += 1) {
    try {
      const { upstreamRes } = await makeUpstreamRequest({
        method: 'POST',
        pathValue: upstreamPath,
        headers,
        bodyBuffer,
        requestId,
        attempt,
        signalAborted: false,
      });

      const upstreamBodyBuffer = await readUpstreamBody(upstreamRes);

      if (isUnityEmpty200(upstreamRes, upstreamBodyBuffer)) {
        const err = new Error('Unity empty 200 response, retrying');
        err.code = 'UNITY_EMPTY_RESPONSE';
        throw err;
      }

      throwForRetryableUpstreamResponse(upstreamRes);

      return {
        statusCode: upstreamRes.statusCode || 500,
        headers: { ...upstreamRes.headers },
        body: upstreamBodyBuffer,
        requestId,
      };
    } catch (err) {
      lastError = err;
      logError('Stdio upstream failed', {
        requestId,
        attempt,
        maxRetries: MAX_RETRIES,
        error: err.message,
        code: err.code || null,
      });

      if (attempt < MAX_RETRIES) {
        await sleep(RETRY_DELAY_MS);
      }
    }
  }

  const error = new Error('All upstream retries exhausted');
  error.code = 'RETRIES_EXHAUSTED';
  error.lastError = lastError;
  throw error;
}

function runStdioMode() {
  const readline = require('readline');
  let sessionId = null;
  const queue = [];
  let processing = false;

  logInfo('Stdio proxy started', {
    target: target.href,
    path: target.pathname || '/',
    maxRetries: MAX_RETRIES,
    retryDelayMs: RETRY_DELAY_MS,
    upstreamTimeoutMs: UPSTREAM_TIMEOUT_MS,
  });

  async function handleLine(line) {
    const bodyBuffer = Buffer.from(line, 'utf8');
    const parsed = tryParseJsonBody(bodyBuffer);
    const isJsonRpc = isJsonRpcRequestPayload(parsed);
    const hasId = isJsonRpc && hasJsonRpcId(parsed);

    try {
      const result = await forwardStdioRequest(bodyBuffer, sessionId);

      const newSessionId = result.headers['mcp-session-id'];
      if (newSessionId) sessionId = newSessionId;

      const contentType = String(result.headers['content-type'] || '').toLowerCase();

      if (result.statusCode === 204) {
        logInfo('Stdio upstream 204', { requestId: result.requestId });
        return;
      }

      if (contentType.includes('text/event-stream')) {
        const messages = parseSSEData(result.body);
        for (const msg of messages) {
          process.stdout.write(msg + '\n');
        }
        logInfo('Stdio SSE response', {
          requestId: result.requestId,
          messageCount: messages.length,
        });
      } else {
        const bodyStr = result.body.toString('utf8').replace(/\r?\n/g, '');
        process.stdout.write(bodyStr + '\n');
        logInfo('Stdio JSON response', {
          requestId: result.requestId,
          body: toLogBody(result.body, contentType),
        });
      }
    } catch (err) {
      logError('Stdio forward failed', {
        error: err.message,
        code: err.code || null,
      });

      if (hasId) {
        const includeDebug = err.lastError && err.lastError.code === 'UNITY_EMPTY_RESPONSE';
        const reasonCode = err.lastError ? err.lastError.code || null : null;
        const errorResponse = buildJsonRpcFallbackBody(parsed.id, reasonCode, includeDebug);
        process.stdout.write(errorResponse + '\n');
      }
    }
  }

  async function drain() {
    if (processing) return;
    processing = true;
    while (queue.length > 0) {
      try {
        await handleLine(queue.shift());
      } catch (err) {
        logError('Unhandled stdio error', { error: err.message, stack: err.stack });
      }
    }
    processing = false;
  }

  const rl = readline.createInterface({ input: process.stdin, terminal: false });

  rl.on('line', (line) => {
    if (!line.trim()) return;
    queue.push(line);
    drain();
  });

  rl.on('close', () => {
    logInfo('Stdin closed, shutting down');
    process.exit(0);
  });

  process.on('SIGINT', () => {
    logInfo('SIGINT received, shutting down stdio proxy');
    rl.close();
    process.exit(0);
  });

  process.on('SIGTERM', () => {
    logInfo('SIGTERM received, shutting down stdio proxy');
    rl.close();
    process.exit(0);
  });
}

// ---------------------------------------------------------------------------
// Entry point
// ---------------------------------------------------------------------------

if (STDIO_MODE) {
  runStdioMode();
} else {
  const server = http.createServer((req, res) => {
    handleProxy(req, res).catch((err) => {
      logError('Unhandled proxy error', {
        error: err.message,
        code: err.code || null,
        stack: err.stack,
      });

      if (!res.headersSent && !res.writableEnded) {
        const body = JSON.stringify({ error: 'Proxy internal error' });
        res.writeHead(500, {
          'content-type': 'application/json; charset=utf-8',
          'content-length': Buffer.byteLength(body),
          connection: 'close',
        });
        res.end(body);
      } else if (!res.writableEnded) {
        res.destroy();
      }
    });
  });

  server.keepAliveTimeout = 0;
  server.headersTimeout = 65000;
  server.requestTimeout = 0;

  server.on('clientError', (err, socket) => {
    logError('Client socket error', {
      error: err.message,
      code: err.code || null,
    });

    if (socket.writable) {
      socket.end('HTTP/1.1 400 Bad Request\\r\\nConnection: close\\r\\n\\r\\n');
    }
    socket.destroy();
  });

  server.listen(PROXY_PORT, '127.0.0.1', () => {
    logInfo('UnityMCP proxy listening', {
      port: PROXY_PORT,
      target: target.href,
      maxRetries: MAX_RETRIES,
      retryDelayMs: RETRY_DELAY_MS,
      upstreamTimeoutMs: UPSTREAM_TIMEOUT_MS,
      logFile: LOG_FILE,
      logRotateBytes: LOG_ROTATE_BYTES,
      logMaxFiles: LOG_MAX_FILES,
    });
  });

  process.on('SIGINT', () => {
    logInfo('SIGINT received, shutting down server');
    server.close(() => process.exit(0));
  });

  process.on('SIGTERM', () => {
    logInfo('SIGTERM received, shutting down server');
    server.close(() => process.exit(0));
  });
}
