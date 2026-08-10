'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const http = require('node:http');
const net = require('node:net');
const os = require('node:os');
const path = require('node:path');
const readline = require('node:readline');
const { spawn } = require('node:child_process');
const { afterEach, test } = require('node:test');

const proxyEntry = path.resolve(__dirname, '..', 'index.js');
const children = new Set();
const servers = new Set();
const tempDirectories = new Set();

afterEach(async () => {
  for (const child of children) {
    if (!child.killed) child.kill();
  }
  children.clear();

  await Promise.all(
    [...servers].map(
      (server) => new Promise((resolve) => server.close(() => resolve()))
    )
  );
  servers.clear();

  for (const directory of tempDirectories) {
    fs.rmSync(directory, { recursive: true, force: true });
  }
  tempDirectories.clear();
});

function createLogDirectory() {
  const directory = fs.mkdtempSync(path.join(os.tmpdir(), 'unitymcp-proxy-test-'));
  tempDirectories.add(directory);
  return directory;
}

async function listen(server, port = 0) {
  await new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(port, '127.0.0.1', resolve);
  });
  servers.add(server);
  return server.address().port;
}

async function unusedPort() {
  const probe = net.createServer();
  const port = await listen(probe);
  await new Promise((resolve) => probe.close(resolve));
  servers.delete(probe);
  return port;
}

function startStdioProxy(targetUrl, overrides = {}) {
  const logDirectory = createLogDirectory();
  const child = spawn(process.execPath, [proxyEntry, '--stdio'], {
    env: {
      ...process.env,
      TARGET_URL: targetUrl,
      MAX_RETRIES: '2',
      RETRY_DELAY_MS: '10',
      UPSTREAM_TIMEOUT_MS: '1000',
      UNITYMCP_PROXY_LOG_DIR: logDirectory,
      ...overrides,
    },
    stdio: ['pipe', 'pipe', 'pipe'],
  });
  children.add(child);
  child.stderr.resume();
  return {
    child,
    logDirectory,
    output: readline.createInterface({ input: child.stdout, terminal: false }),
  };
}

function waitForOutput(stream, pattern, timeoutMs = 3000) {
  return new Promise((resolve, reject) => {
    let output = '';
    const timeout = setTimeout(() => {
      cleanup();
      reject(new Error(`Timed out waiting for ${pattern} in process output.`));
    }, timeoutMs);

    function cleanup() {
      clearTimeout(timeout);
      stream.off('data', onData);
      stream.off('close', onClose);
    }

    function onData(chunk) {
      output += chunk.toString('utf8');
      if (pattern.test(output)) {
        cleanup();
        resolve(output);
      }
    }

    function onClose() {
      cleanup();
      reject(new Error('Process output closed before the expected text appeared.'));
    }

    stream.on('data', onData);
    stream.once('close', onClose);
  });
}

function nextLine(output, timeoutMs = 3000) {
  return new Promise((resolve, reject) => {
    const timeout = setTimeout(() => {
      cleanup();
      reject(new Error(`Timed out waiting for proxy output after ${timeoutMs}ms.`));
    }, timeoutMs);

    function cleanup() {
      clearTimeout(timeout);
      output.off('line', onLine);
      output.off('close', onClose);
    }

    function onLine(line) {
      cleanup();
      resolve(line);
    }

    function onClose() {
      cleanup();
      reject(new Error('Proxy stdout closed before a response was received.'));
    }

    output.once('line', onLine);
    output.once('close', onClose);
  });
}

function send(child, payload) {
  child.stdin.write(`${JSON.stringify(payload)}\n`);
}

async function readBody(request) {
  const chunks = [];
  for await (const chunk of request) chunks.push(chunk);
  return Buffer.concat(chunks).toString('utf8');
}

test('stdio mode forwards SSE and JSON, preserves the session, and retries reload responses', async () => {
  const received = [];
  let toolsListAttempts = 0;
  const upstream = http.createServer(async (request, response) => {
    const payload = JSON.parse(await readBody(request));
    received.push({ payload, sessionId: request.headers['mcp-session-id'] });

    if (payload.method === 'initialize') {
      response.writeHead(200, {
        'content-type': 'text/event-stream',
        'mcp-session-id': 'test-session',
      });
      response.end(`event: message\ndata: ${JSON.stringify({ jsonrpc: '2.0', id: payload.id, result: { protocolVersion: '2025-03-26' } })}\n\n`);
      return;
    }

    toolsListAttempts += 1;
    if (toolsListAttempts === 1) {
      response.writeHead(503, { 'content-type': 'application/json' });
      response.end(JSON.stringify({
        jsonrpc: '2.0',
        id: payload.id,
        error: { code: -32003, message: 'Unity backend unavailable during domain reload.' },
      }));
      return;
    }

    if (toolsListAttempts === 2) {
      response.writeHead(200, {
        'content-type': 'application/json',
        server: 'Mono-HTTPAPI/1.0',
      });
      response.end();
      return;
    }

    response.writeHead(200, { 'content-type': 'application/json' });
    response.end(JSON.stringify({ jsonrpc: '2.0', id: payload.id, result: { tools: [] } }));
  });
  const port = await listen(upstream);
  const proxy = startStdioProxy(`http://127.0.0.1:${port}/`, { MAX_RETRIES: '3' });

  const initializeResponse = nextLine(proxy.output);
  send(proxy.child, { jsonrpc: '2.0', id: 1, method: 'initialize', params: {} });
  assert.deepEqual(JSON.parse(await initializeResponse), {
    jsonrpc: '2.0',
    id: 1,
    result: { protocolVersion: '2025-03-26' },
  });

  const toolsResponse = nextLine(proxy.output);
  send(proxy.child, { jsonrpc: '2.0', id: 2, method: 'tools/list', params: {} });
  assert.deepEqual(JSON.parse(await toolsResponse), {
    jsonrpc: '2.0',
    id: 2,
    result: { tools: [] },
  });

  assert.equal(toolsListAttempts, 3);
  assert.equal(received[1].sessionId, 'test-session');
  assert.equal(received[2].sessionId, 'test-session');
  assert.equal(received[3].sessionId, 'test-session');
});

test('stdio mode sends the configured UnityMCP bearer token', async () => {
  let authorization;
  const upstream = http.createServer(async (request, response) => {
    authorization = request.headers.authorization;
    const payload = JSON.parse(await readBody(request));
    response.writeHead(200, { 'content-type': 'application/json' });
    response.end(JSON.stringify({ jsonrpc: '2.0', id: payload.id, result: {} }));
  });
  const port = await listen(upstream);
  const proxy = startStdioProxy(`http://127.0.0.1:${port}/`, {
    UNITYMCP_AUTH_TOKEN: 'test-token',
  });

  const response = nextLine(proxy.output);
  send(proxy.child, {
    jsonrpc: '2.0',
    id: 3,
    method: 'ping',
    params: { secret: 'sensitive-test-value' },
  });
  await response;
  assert.equal(authorization, 'Bearer test-token');
  const log = fs.readFileSync(path.join(proxy.logDirectory, 'proxy.log'), 'utf8');
  assert.doesNotMatch(log, /test-token|sensitive-test-value/);
  assert.match(log, /body logging disabled/);
});

test('stdio mode returns a retryable UnityMCP JSON-RPC error when the endpoint is unavailable', async () => {
  const port = await unusedPort();
  const proxy = startStdioProxy(`http://127.0.0.1:${port}/`, { MAX_RETRIES: '1' });

  const response = nextLine(proxy.output);
  send(proxy.child, { jsonrpc: '2.0', id: 7, method: 'tools/list', params: {} });
  const payload = JSON.parse(await response);

  assert.equal(payload.jsonrpc, '2.0');
  assert.equal(payload.id, 7);
  assert.equal(payload.error.code, -32003);
  assert.match(payload.error.message, /UnityMCP is temporarily unavailable/);
  assert.equal(payload.error.data.retryable, true);
});

test('HTTP mode listens on loopback and forwards requests', async () => {
  const upstream = http.createServer(async (request, response) => {
    const payload = JSON.parse(await readBody(request));
    response.writeHead(200, { 'content-type': 'application/json' });
    response.end(JSON.stringify({ jsonrpc: '2.0', id: payload.id, result: { ok: true } }));
  });
  const upstreamPort = await listen(upstream);
  const proxyPort = await unusedPort();
  const child = spawn(process.execPath, [proxyEntry], {
    env: {
      ...process.env,
      TARGET_URL: `http://127.0.0.1:${upstreamPort}/`,
      PORT: String(proxyPort),
      MAX_RETRIES: '1',
      UPSTREAM_TIMEOUT_MS: '1000',
      UNITYMCP_PROXY_LOG_DIR: createLogDirectory(),
    },
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  children.add(child);
  child.stderr.resume();
  await waitForOutput(child.stdout, /UnityMCP proxy listening/);

  const response = await fetch(`http://127.0.0.1:${proxyPort}/`, {
    method: 'POST',
    headers: { 'content-type': 'application/json' },
    body: JSON.stringify({ jsonrpc: '2.0', id: 9, method: 'tools/list' }),
  });

  assert.equal(response.status, 200);
  assert.deepEqual(await response.json(), {
    jsonrpc: '2.0',
    id: 9,
    result: { ok: true },
  });
});
