import { jest, describe, it, expect, beforeEach, afterEach } from '@jest/globals';
import { promises as fs } from 'fs';
import path from 'path';
import { once } from 'events';
import { createServer, Socket } from 'net';
import { WebSocketServer } from 'ws';
import { McpUnity, ConnectionState } from '../unity/mcpUnity.js';
import { UnityConnection } from '../unity/unityConnection.js';
import type { Logger } from '../utils/logger.js';

const TOKEN = 'a'.repeat(64);
const ENVIRONMENT_KEYS = ['UNITY_HOST', 'MCP_UNITY_AUTH_TOKEN', 'MCP_UNITY_AUTH_TOKEN_PATH'] as const;

describe('Authenticated Unity transport', () => {
  let server: WebSocketServer;
  let unity: McpUnity;
  let port: number;
  let config: Record<string, unknown>;
  let tokenFile: string | NodeJS.ErrnoException;
  let expectedToken: string;
  let tokenReads: string[];
  let handshakes: Array<{ authorization?: string; origin?: string; extensions?: string; client?: string | string[] }>;
  let requests: any[];
  let messages: string[];
  let savedEnvironment: NodeJS.ProcessEnv;
  let readSpy: ReturnType<typeof jest.spyOn>;

  async function listen(listenPort = 0): Promise<void> {
    server = new WebSocketServer({
      host: '127.0.0.1',
      port: listenPort,
      verifyClient: info => {
        handshakes.push({
          authorization: info.req.headers.authorization,
          origin: info.req.headers.origin,
          extensions: info.req.headers['sec-websocket-extensions'],
          client: info.req.headers['x-client-name']
        });
        return info.req.headers.authorization === `Basic ${Buffer.from(`mcp-unity:${expectedToken}`).toString('base64')}`;
      }
    });
    server.on('connection', socket => {
      socket.on('message', data => {
        const request = JSON.parse(data.toString());
        requests.push(request);
        if (request.method !== 'no_response') {
          socket.send(JSON.stringify({ jsonrpc: '2.0', id: request.id, result: request.params }));
        }
      });
    });
    await once(server, 'listening');
    port = (server.address() as { port: number }).port;
  }

  function waitForConnection(): Promise<void> {
    if (unity.isConnected) return Promise.resolve();
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => {
        remove();
        reject(new Error('Transport did not reconnect'));
      }, 2000);
      const remove = unity.onConnectionStateChange(change => {
        if (change.currentState === ConnectionState.Connected) {
          clearTimeout(timer);
          remove();
          resolve();
        }
      });
    });
  }

  beforeEach(async () => {
    savedEnvironment = { ...process.env };
    for (const key of ENVIRONMENT_KEYS) delete process.env[key];
    tokenFile = TOKEN;
    expectedToken = TOKEN;
    tokenReads = [];
    handshakes = [];
    requests = [];
    messages = [];
    await listen();
    config = { Port: port, Host: '127.0.0.1', RequestTimeoutSeconds: 2 };
    const originalRead = fs.readFile.bind(fs);
    readSpy = jest.spyOn(fs, 'readFile').mockImplementation((async (file: any, options: any) => {
      const filename = String(file);
      if (filename === path.resolve('ProjectSettings/McpUnitySettings.json')) return JSON.stringify(config);
      if (filename === path.resolve('Library/McpUnity/bridge-token') ||
          filename === path.resolve('explicit-token')) {
        tokenReads.push(filename);
        if (tokenFile instanceof Error) throw tokenFile;
        return tokenFile;
      }
      return originalRead(file, options);
    }) as any);
    const logger = Object.fromEntries(['info', 'debug', 'warn', 'error'].map(level => [
      level, (message: string) => messages.push(message)
    ])) as unknown as Logger;
    unity = new McpUnity(logger);
  });

  afterEach(async () => {
    await unity.stop();
    for (const socket of server.clients) socket.terminate();
    await new Promise<void>(resolve => server.close(() => resolve()));
    readSpy.mockRestore();
    for (const key of ENVIRONMENT_KEYS) {
      if (savedEnvironment[key] === undefined) delete process.env[key];
      else process.env[key] = savedEnvironment[key];
    }
  });

  it('authenticates with the project token, preserves client identification and UUID request IDs', async () => {
    await unity.start('transport-test');
    expect(unity.isConnected).toBe(true);
    expect(await unity.sendRequest({ method: 'echo', params: { secret: 'request-payload' } })).toEqual({ secret: 'request-payload' });
    expect(requests[0].id).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i);
    expect(handshakes[0]).toEqual({
      authorization: `Basic ${Buffer.from(`mcp-unity:${TOKEN}`).toString('base64')}`,
      origin: undefined,
      extensions: undefined,
      client: 'transport-test'
    });
    expect(tokenReads).toEqual([path.resolve('Library/McpUnity/bridge-token')]);
    expect(messages.join('\n')).not.toContain('request-payload');
    expect(messages.join('\n')).not.toContain(TOKEN);
    expect(messages.join('\n')).not.toContain(handshakes[0].authorization);
  });

  it('prefers an explicit token over the configured token path', async () => {
    process.env.MCP_UNITY_AUTH_TOKEN = ` ${TOKEN}\n`;
    process.env.MCP_UNITY_AUTH_TOKEN_PATH = 'not-readable';
    await unity.start();
    expect(unity.isConnected).toBe(true);
    expect(await unity.sendRequest({ id: 'preserved-id', method: 'echo', params: {} })).toEqual({});
    expect(requests[0].id).toBe('preserved-id');
    expect(tokenReads).toHaveLength(0);
  });

  it('resolves an explicit token path against launcher cwd', async () => {
    process.env.MCP_UNITY_AUTH_TOKEN_PATH = 'explicit-token';
    await unity.start();
    expect(unity.isConnected).toBe(true);
    expect(tokenReads).toEqual([path.resolve('explicit-token')]);
  });

  it.each(['', 'not-a-token', `${TOKEN}x`])('rejects invalid explicit tokens without falling back (%s)', async token => {
    process.env.MCP_UNITY_AUTH_TOKEN = token;
    await unity.start();
    await expect(unity.sendRequest({ method: 'echo', params: {} }, { queueIfDisconnected: false })).rejects.toMatchObject({ type: 'authentication_error' });
    expect(handshakes).toHaveLength(0);
    expect(tokenReads).toHaveLength(0);
    if (token) expect(messages.join('\n')).not.toContain(token);
  });

  it('does not auto-discover a project secret for a remote UNITY_HOST', async () => {
    process.env.UNITY_HOST = 'remote.invalid';
    await unity.start();
    await expect(unity.sendRequest({ method: 'echo', params: {} }, { queueIfDisconnected: false })).rejects.toMatchObject({
      type: 'authentication_error',
      message: expect.stringContaining('explicit')
    });
    expect(tokenReads).toHaveLength(0);
    expect(handshakes).toHaveLength(0);
  });

  it('starts while the project token is absent and reconnects when Unity generates it', async () => {
    tokenFile = Object.assign(new Error('file is absent'), { code: 'ENOENT' });
    await unity.start();
    expect(unity.connectionState).toBe(ConnectionState.Reconnecting);
    expect(handshakes).toHaveLength(0);
    tokenFile = TOKEN;
    const queued = unity.sendRequest({ id: TOKEN, method: 'echo', params: { queued: true } });
    await waitForConnection();
    expect(await queued).toEqual({ queued: true });
    expect(messages.join('\n')).not.toContain(TOKEN);
  });

  it.each([1001, 4001])('reconnects after a restart (close code %s), rereads rotated tokens and replays queued requests in order', async closeCode => {
    await unity.start();
    expect(unity.isConnected).toBe(true);
    (unity as any).connection.updateConfig({
      minReconnectDelay: 10, maxReconnectDelay: 20, playModePollingInterval: 10
    });
    const reconnecting = new Promise<void>(resolve => {
      const remove = unity.onConnectionStateChange(change => {
        if (change.currentState === ConnectionState.Reconnecting) {
          remove();
          resolve();
        }
      });
    });
    for (const socket of server.clients) socket.close(closeCode, 'sensitive-close-payload');
    await reconnecting;
    await new Promise<void>(resolve => server.close(() => resolve()));
    tokenFile = 'b'.repeat(64);
    expectedToken = tokenFile;
    const first = unity.sendRequest({ id: 'queued-first', method: 'echo', params: { order: 1 } });
    const second = unity.sendRequest({ id: 'queued-second', method: 'echo', params: { order: 2 } });
    await listen(port);
    await waitForConnection();
    expect(await Promise.all([first, second])).toEqual([{ order: 1 }, { order: 2 }]);
    expect(requests.map(request => request.id)).toEqual(['queued-first', 'queued-second']);
    expect(tokenReads.length).toBeGreaterThanOrEqual(2);
    expect(messages.join('\n')).not.toContain('sensitive-close-payload');
  });

  it('reports request matching and malformed responses without logging raw payloads or unknown IDs', async () => {
    await unity.start();
    expect(unity.isConnected).toBe(true);
    const socket = [...server.clients][0];
    socket.send('{"secret":"payload-secret" invalid');
    socket.send(JSON.stringify({ result: 'payload-secret' }));
    socket.send(JSON.stringify({ id: TOKEN, result: 'payload-secret' }));
    socket.send('null');
    expect(await unity.sendRequest({ method: 'echo', params: { secret: 'payload-secret' } })).toEqual({ secret: 'payload-secret' });
    const output = messages.join('\n');
    expect(output).toContain('Sending Unity request');
    expect(output).toContain('(echo)');
    expect(output).toContain('Received Unity response');
    expect(output).toContain('without request id');
    expect(output).toContain('unknown request');
    expect(output).toContain('pending requests');
    expect(output).not.toContain('payload-secret');
    expect(output).not.toContain(TOKEN);
  });

  it('reports timeout context without reconnecting or logging request parameters', async () => {
    await unity.start();
    expect(unity.isConnected).toBe(true);
    await expect(unity.sendRequest({
      method: 'no_response', params: { secret: 'timeout-payload' }
    }, { timeout: 10 })).rejects.toMatchObject({ type: 'timeout_error' });
    expect(unity.isConnected).toBe(true);
    expect(unity.getConnectionStats().pendingRequests).toBe(0);
    const timeoutLog = messages.find(message => message.includes('timed out'))!;
    expect(timeoutLog).toContain('no_response');
    expect(timeoutLog).toContain('connected');
    expect(timeoutLog).toContain('pending requests');
    expect(messages.join('\n')).not.toContain('timeout-payload');
  });

  it('rejects unauthorized handshakes terminally without retrying or leaking credentials', async () => {
    expectedToken = 'b'.repeat(64);
    await unity.start();
    await expect(unity.sendRequest({ method: 'echo', params: {} })).rejects.toMatchObject({ type: 'authentication_error' });
    expect(unity.connectionState).toBe(ConnectionState.Disconnected);
    expect(handshakes).toHaveLength(1);
    expect((unity as any).connection.webSocket).toBeNull();
    expect(messages.join('\n')).not.toContain(TOKEN);
    expectedToken = TOKEN;
    unity.forceReconnect();
    await waitForConnection();
    expect(await unity.sendRequest({ method: 'echo', params: {} })).toEqual({});
  });

  it('allows independent authenticated clients without disconnecting the first client', async () => {
    await unity.start('first-client');
    expect(unity.isConnected).toBe(true);
    const other = new McpUnity({
      info() {}, debug() {}, warn() {}, error() {}
    } as unknown as Logger);
    try {
      await other.start('second-client');
      expect(await Promise.all([
        unity.sendRequest({ method: 'echo', params: { client: 1 } }),
        other.sendRequest({ method: 'echo', params: { client: 2 } })
      ])).toEqual([{ client: 1 }, { client: 2 }]);
      expect(server.clients.size).toBe(2);
      expect(unity.isConnected).toBe(true);
    } finally {
      await other.stop();
    }
  });

  it('starts while Unity is offline and reconnects when the listener returns', async () => {
    await new Promise<void>(resolve => server.close(() => resolve()));
    await unity.start();
    expect(unity.connectionState).toBe(ConnectionState.Reconnecting);
    await listen(port);
    const queued = unity.sendRequest({ method: 'echo', params: { afterStartup: true } });
    await waitForConnection();
    expect(await queued).toEqual({ afterStartup: true });
  });

  it('rejects in-flight requests immediately on forced reconnect instead of waiting for their timeout', async () => {
    await unity.start();
    const pending = unity.sendRequest({ method: 'no_response', params: {} }).catch(error => error);
    unity.forceReconnect();
    expect(await pending).toMatchObject({ type: 'connection_error' });
    expect(unity.getConnectionStats().pendingRequests).toBe(0);
    await waitForConnection();
    expect(await unity.sendRequest({ method: 'echo', params: {} })).toEqual({});
  });
});

describe('Real ws handshake teardown', () => {
  it('survives terminate during CONNECTING and settles the attempt before reconnecting', async () => {
    const sockets = new Set<Socket>();
    const listener = createServer(socket => {
      sockets.add(socket);
      socket.on('close', () => sockets.delete(socket));
      // Intentionally never answer the WebSocket HTTP upgrade.
    });
    listener.listen(0, '127.0.0.1');
    await once(listener, 'listening');
    const connection = new UnityConnection({
      info() {}, debug() {}, warn() {}, error() {}
    } as unknown as Logger, {
      host: '127.0.0.1',
      port: (listener.address() as { port: number }).port,
      requestTimeout: 10000,
      authToken: TOKEN,
      connectTimeout: 20,
      minReconnectDelay: 100,
      heartbeatInterval: 0
    });
    try {
      await expect(connection.connect()).rejects.toMatchObject({
        type: 'connection_error', message: 'Connection timeout'
      });
      expect(connection.connectionState).toBe(ConnectionState.Reconnecting);
      connection.disconnect();
      await new Promise<void>(resolve => setImmediate(resolve));
      expect(connection.webSocket).toBeNull();
    } finally {
      connection.disconnect();
      for (const socket of sockets) socket.destroy();
      await new Promise<void>(resolve => listener.close(() => resolve()));
    }
  });
});
