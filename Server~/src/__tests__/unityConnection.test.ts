import { jest, describe, it, expect, beforeEach, afterEach } from '@jest/globals';

// Mock WebSocket before importing modules that use it
const mockWebSocketInstances: any[] = [];

const createMockWebSocket = (overrides: Record<string, any> = {}) => ({
  readyState: 1,
  onopen: null,
  onclose: null,
  onerror: null,
  onmessage: null,
  send: jest.fn(),
  close: jest.fn(),
  terminate: jest.fn(),
  ping: jest.fn(),
  on: jest.fn(),
  removeAllListeners: jest.fn(),
  ...overrides
});

const mockWebSocketConstructor = jest.fn(() => {
  const socket = createMockWebSocket();
  mockWebSocketInstances.push(socket);
  return socket;
});

const mockWebSocketModule = Object.assign(mockWebSocketConstructor, {
  CONNECTING: 0,
  OPEN: 1,
  CLOSING: 2,
  CLOSED: 3
});

jest.unstable_mockModule('ws', () => ({
  default: mockWebSocketModule,
  WebSocket: mockWebSocketModule
}));

// Dynamic imports after mocking
const { UnityConnection, ConnectionState } = await import('../unity/unityConnection');
const { Logger, LogLevel } = await import('../utils/logger');
const { McpUnityError, ErrorType } = await import('../utils/errors');

// Type imports
import type { ConnectionStateChange } from '../unity/unityConnection';

// Create a logger that doesn't output anything (for testing)
const createTestLogger = () => {
  process.env.LOGGING = 'false';
  process.env.LOGGING_FILE = 'false';
  return new Logger('Test', LogLevel.ERROR);
};

describe('UnityConnection', () => {
  let connection: InstanceType<typeof UnityConnection>;
  let testLogger: InstanceType<typeof Logger>;

  beforeEach(() => {
    testLogger = createTestLogger();
    mockWebSocketConstructor.mockImplementation(() => {
      const socket = createMockWebSocket();
      mockWebSocketInstances.push(socket);
      return socket;
    });
    mockWebSocketConstructor.mockClear();
    mockWebSocketInstances.length = 0;

    connection = new UnityConnection(testLogger, {
      host: 'localhost',
      port: 8090,
      requestTimeout: 5000,
      authToken: 'a'.repeat(64),
      clientName: 'TestClient',
      minReconnectDelay: 100,
      maxReconnectDelay: 1000,
      heartbeatInterval: 0
    });
  });

  afterEach(() => {
    connection.disconnect();
    jest.clearAllMocks();
  });

  describe('Initial State', () => {
    it('should start in disconnected state', () => {
      expect(connection.connectionState).toBe(ConnectionState.Disconnected);
    });

    it('should not be connected initially', () => {
      expect(connection.isConnected).toBe(false);
    });

    it('should not be connecting initially', () => {
      expect(connection.isConnecting).toBe(false);
    });

    it('should have -1 for timeSinceLastPong before any connection', () => {
      expect(connection.timeSinceLastPong).toBe(-1);
    });
  });

  describe('State Change Events', () => {
    it('should emit stateChange event when connect is called', (done) => {
      let firstEvent = true;
      connection.on('stateChange', (change: ConnectionStateChange) => {
        // Only check the first state change event
        if (firstEvent && change.currentState === ConnectionState.Connecting) {
          firstEvent = false;
          expect(change.previousState).toBe(ConnectionState.Disconnected);
          expect(change.currentState).toBe(ConnectionState.Connecting);
          done();
        }
      });

      connection.connect().catch(() => {});
    });

    it('should include reason in state change', (done) => {
      let eventReceived = false;
      connection.on('stateChange', (change: ConnectionStateChange) => {
        if (!eventReceived && change.currentState === ConnectionState.Connecting) {
          eventReceived = true;
          expect(change.reason).toBeDefined();
          done();
        }
      });

      connection.connect().catch(() => {});
    });
  });

  describe('Configuration', () => {
    it('should update configuration dynamically', () => {
      connection.updateConfig({ heartbeatInterval: 60000 });
      expect(connection.connectionState).toBe(ConnectionState.Disconnected);
    });
  });

  describe('getStats', () => {
    it('should return correct stats in initial state', () => {
      const stats = connection.getStats();
      expect(stats.state).toBe(ConnectionState.Disconnected);
      expect(stats.reconnectAttempt).toBe(0);
      expect(stats.timeSinceLastPong).toBe(-1);
      expect(stats.isAwaitingPong).toBe(false);
    });
  });

  describe('Disconnect', () => {
    it('should set state to disconnected on manual disconnect', () => {
      connection.disconnect('Test disconnect');
      expect(connection.connectionState).toBe(ConnectionState.Disconnected);
    });

    it('should emit stateChange event when disconnecting from connecting state', (done) => {
      // First start connecting, then disconnect
      connection.on('stateChange', (change: ConnectionStateChange) => {
        if (change.currentState === ConnectionState.Disconnected &&
            change.previousState !== ConnectionState.Disconnected) {
          done();
        }
      });

      // Start connection then immediately disconnect
      connection.connect().catch(() => {});
      // Give time for the connecting state to be set
      setTimeout(() => {
        connection.disconnect('Test disconnect');
      }, 10);
    });
  });

  describe('Send', () => {
    it('should throw error when not connected', () => {
      expect(() => connection.send('test')).toThrow(McpUnityError);
    });
  });

  describe('forceReconnect', () => {
    it('should trigger connecting state', () => {
      connection.forceReconnect();
      expect(connection.isConnecting).toBe(true);
    });
  });
});

describe('ConnectionState Enum', () => {
  it('should have correct values', () => {
    expect(ConnectionState.Disconnected).toBe('disconnected');
    expect(ConnectionState.Connecting).toBe('connecting');
    expect(ConnectionState.Connected).toBe('connected');
    expect(ConnectionState.Reconnecting).toBe('reconnecting');
  });
});

describe('Exponential Backoff Configuration', () => {
  it('should accept backoff configuration', () => {
    const testLogger = createTestLogger();
    const connection = new UnityConnection(testLogger, {
      host: 'localhost',
      port: 8090,
      requestTimeout: 5000,
      authToken: 'a'.repeat(64),
      minReconnectDelay: 1000,
      maxReconnectDelay: 30000,
      reconnectBackoffMultiplier: 2
    });

    expect(connection.connectionState).toBe(ConnectionState.Disconnected);
    connection.disconnect();
  });
});

describe('Connection timeout handling', () => {
  beforeEach(() => {
    jest.useFakeTimers();
    mockWebSocketConstructor.mockImplementation(() => {
      const socket = createMockWebSocket({ readyState: 0 });
      mockWebSocketInstances.push(socket);
      return socket;
    });
    mockWebSocketConstructor.mockClear();
    mockWebSocketInstances.length = 0;
  });

  afterEach(() => {
    jest.useRealTimers();
  });

  it('uses a dedicated connect timeout instead of the request timeout', async () => {
    const testLogger = createTestLogger();
    const connection = new UnityConnection(testLogger, {
      host: 'localhost',
      port: 8090,
      requestTimeout: 60000,
      authToken: 'a'.repeat(64),
      connectTimeout: 250,
      minReconnectDelay: 100,
      maxReconnectDelay: 1000,
      heartbeatInterval: 0
    });

    const connectPromise = connection.connect();
    const connectResult = expect(connectPromise).rejects.toMatchObject({
      type: ErrorType.CONNECTION,
      message: 'Connection timeout'
    });

    await jest.advanceTimersByTimeAsync(250);

    await connectResult;
    expect(mockWebSocketConstructor).toHaveBeenCalledTimes(1);
    expect(connection.connectionState).toBe(ConnectionState.Reconnecting);

    connection.disconnect();
  });
});

describe('Authenticated connection lifecycle', () => {
  let connection: InstanceType<typeof UnityConnection>;

  beforeEach(() => {
    jest.useFakeTimers();
    mockWebSocketInstances.length = 0;
    mockWebSocketConstructor.mockClear();
    mockWebSocketConstructor.mockImplementation(() => {
      const socket = createMockWebSocket({ readyState: 0 });
      mockWebSocketInstances.push(socket);
      return socket;
    });
    connection = new UnityConnection(createTestLogger(), {
      host: 'localhost',
      port: 8090,
      requestTimeout: 10000,
      authToken: 'a'.repeat(64),
      connectTimeout: 100,
      minReconnectDelay: 10,
      maxReconnectDelay: 20,
      playModePollingInterval: 5,
      heartbeatInterval: 0
    });
    connection.on('error', () => {});
  });

  afterEach(() => {
    connection.disconnect();
    jest.useRealTimers();
  });

  it('sends websocket-sharp Basic authentication without an Origin header', async () => {
    const connecting = connection.connect();
    void connecting.catch(() => {});
    await jest.advanceTimersByTimeAsync(0);
    const options = mockWebSocketConstructor.mock.calls[0][1] as any;
    expect(options.headers.Authorization).toBe(`Basic ${Buffer.from(`mcp-unity:${'a'.repeat(64)}`).toString('base64')}`);
    expect(options.origin).toBeUndefined();
    expect(options.headers.Origin).toBeUndefined();
    mockWebSocketInstances[0].readyState = 1;
    mockWebSocketInstances[0].onopen();
    await connecting;
  });

  it.each(['', 'invalid', `${'a'.repeat(64)}\r\nInjected: true`])('rejects invalid credentials without opening a socket (%s)', async token => {
    connection.updateConfig({ authToken: token });
    await expect(connection.connect()).rejects.toMatchObject({ type: 'authentication_error' });
    expect(mockWebSocketInstances).toHaveLength(0);
    await jest.advanceTimersByTimeAsync(1000);
    expect(mockWebSocketInstances).toHaveLength(0);
  });

  it('settles every caller when a connecting socket closes and schedules one retry', async () => {
    const results = Promise.allSettled([connection.connect(), connection.connect()]);
    await jest.advanceTimersByTimeAsync(0);
    mockWebSocketInstances[0].onclose({ code: 1006, reason: 'sensitive close payload' });
    await jest.advanceTimersByTimeAsync(0);
    expect(await Promise.race([results, Promise.resolve('unsettled')])).not.toBe('unsettled');
    expect((await results).map(result => result.status)).toEqual(['rejected', 'rejected']);
    await jest.advanceTimersByTimeAsync(25);
    expect(mockWebSocketInstances).toHaveLength(2);
  });

  it('settles connect and retains an error sink when terminated during the handshake', async () => {
    const result = connection.connect().catch(error => error);
    await jest.advanceTimersByTimeAsync(0);
    const socket = mockWebSocketInstances[0];
    connection.disconnect();
    expect(socket.onerror).toEqual(expect.any(Function));
    expect(() => socket.onerror({ message: 'late handshake error' })).not.toThrow();
    await jest.advanceTimersByTimeAsync(0);
    expect(await Promise.race([result, Promise.resolve('unsettled')])).toMatchObject({ type: ErrorType.CONNECTION });
    await jest.advanceTimersByTimeAsync(1000);
    expect(mockWebSocketInstances).toHaveLength(1);
  });

  it.each([401, 403, 500])('settles HTTP %s handshake failures and retries only non-authentication failures', async statusCode => {
    const result = connection.connect().catch(error => error);
    await jest.advanceTimersByTimeAsync(0);
    const socket = mockWebSocketInstances[0];
    const handler = socket.on.mock.calls.find((call: any[]) => call[0] === 'unexpected-response')[1];
    handler({}, { statusCode, destroy() {} });
    await jest.advanceTimersByTimeAsync(0);
    expect(await result).toMatchObject({
      type: statusCode === 500 ? 'connection_error' : 'authentication_error'
    });
    expect(connection.webSocket).toBeNull();
    await jest.advanceTimersByTimeAsync(25);
    expect(mockWebSocketInstances).toHaveLength(statusCode === 500 ? 2 : 1);
  });

  it('ignores a late credential read after shutdown', async () => {
    let provideToken!: (token: string) => void;
    connection.updateConfig({
      authTokenProvider: () => new Promise(resolve => { provideToken = resolve; })
    });
    const result = connection.connect().catch(error => error);
    connection.disconnect();
    provideToken('a'.repeat(64));
    await jest.advanceTimersByTimeAsync(0);
    expect(await result).toMatchObject({ type: 'connection_error' });
    expect(mockWebSocketInstances).toHaveLength(0);
    expect(connection.connectionState).toBe(ConnectionState.Disconnected);
  });
});
