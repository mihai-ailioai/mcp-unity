import WebSocket from 'ws';
import { EventEmitter } from 'events';
import { Logger } from '../utils/logger.js';
import { McpUnityError, ErrorType } from '../utils/errors.js';
import { normalizeUnityHost, validateBridgeToken } from './bridgeAuthentication.js';

/**
 * Connection states for the Unity WebSocket connection
 */
export enum ConnectionState {
  Disconnected = 'disconnected',
  Connecting = 'connecting',
  Connected = 'connected',
  Reconnecting = 'reconnecting'
}

/**
 * Custom WebSocket close codes for Unity-specific events
 * Range 4000-4999 is reserved for application use
 */
export const UnityCloseCode = {
  /** Unity is entering Play mode - use fast polling instead of backoff */
  PLAY_MODE: 4001
} as const;

/**
 * Connection state change event data
 */
export interface ConnectionStateChange {
  previousState: ConnectionState;
  currentState: ConnectionState;
  reason?: string;
  attemptNumber?: number;
}

/**
 * Configuration for the Unity connection
 */
export interface UnityConnectionConfig {
  host: string;
  port: number;
  requestTimeout: number;
  authToken?: string;
  authTokenProvider?: () => Promise<string>;
  connectTimeout?: number;
  clientName?: string;

  // Reconnection settings
  minReconnectDelay?: number;      // Default: 1000ms
  maxReconnectDelay?: number;      // Default: 30000ms
  reconnectBackoffMultiplier?: number;  // Default: 2
  maxReconnectAttempts?: number;   // Default: unlimited (-1)

  // Heartbeat settings
  heartbeatInterval?: number;      // Default: 30000ms (30 seconds)
  heartbeatTimeout?: number;       // Default: 5000ms (5 seconds)

  // Play mode settings
  playModePollingInterval?: number; // Default: 3000ms (3 seconds) - used instead of backoff during Play mode
}

/**
 * Default configuration values
 */
const DEFAULT_CONFIG = {
  connectTimeout: 5000,
  minReconnectDelay: 1000,
  maxReconnectDelay: 30000,
  reconnectBackoffMultiplier: 2,
  maxReconnectAttempts: 50,  // Prevent unbounded file descriptor accumulation (see #110)
  heartbeatInterval: 30000,
  heartbeatTimeout: 5000,
  playModePollingInterval: 3000  // Fixed 3 second polling during Play mode
};

/**
 * UnityConnection manages the WebSocket connection to Unity Editor
 * with automatic reconnection, exponential backoff, and heartbeat monitoring.
 *
 * Events:
 * - 'stateChange': Emitted when connection state changes
 * - 'message': Emitted when a message is received from Unity
 * - 'error': Emitted when an error occurs
 */
export class UnityConnection extends EventEmitter {
  private logger: Logger;
  private config: Required<UnityConnectionConfig>;
  private ws: WebSocket | null = null;
  private state: ConnectionState = ConnectionState.Disconnected;

  // Reconnection state
  private reconnectAttempt: number = 0;
  private reconnectTimer: NodeJS.Timeout | null = null;
  private connectionTimeoutTimer: NodeJS.Timeout | null = null;
  private isManualDisconnect: boolean = false;
  private isPlayModeReconnect: boolean = false;  // True when reconnecting due to Unity Play mode
  private connectPromise: Promise<void> | null = null;
  private cancelConnect: ((error: McpUnityError) => void) | null = null;

  // Heartbeat state
  private heartbeatTimer: NodeJS.Timeout | null = null;
  private heartbeatTimeoutTimer: NodeJS.Timeout | null = null;
  private lastPongTime: number = 0;
  private awaitingPong: boolean = false;

  constructor(logger: Logger, config: UnityConnectionConfig) {
    super();
    this.logger = logger;
    this.config = {
      ...DEFAULT_CONFIG,
      ...config
    } as Required<UnityConnectionConfig>;
  }

  /**
   * Get the current connection state
   */
  public get connectionState(): ConnectionState {
    return this.state;
  }

  /**
   * Check if currently connected
   */
  public get isConnected(): boolean {
    return this.state === ConnectionState.Connected &&
           this.ws !== null &&
           this.ws.readyState === WebSocket.OPEN;
  }

  /**
   * Check if currently connecting or reconnecting
   */
  public get isConnecting(): boolean {
    return this.state === ConnectionState.Connecting ||
           this.state === ConnectionState.Reconnecting;
  }

  /**
   * Get time since last successful heartbeat response (pong)
   */
  public get timeSinceLastPong(): number {
    if (this.lastPongTime === 0) return -1;
    return Date.now() - this.lastPongTime;
  }

  /**
   * Update configuration dynamically
   */
  public updateConfig(config: Partial<UnityConnectionConfig>): void {
    this.config = { ...this.config, ...config };
  }

  /**
   * Connect to Unity WebSocket server
   */
  public async connect(): Promise<void> {
    if (this.isConnected) {
      this.logger.debug('Already connected to Unity');
      return;
    }

    if (this.connectPromise) {
      return this.connectPromise;
    }

    this.isManualDisconnect = false;
    if (this.reconnectTimer) {
      clearTimeout(this.reconnectTimer);
      this.reconnectTimer = null;
    }
    return this.doConnect();
  }

  /**
   * Disconnect from Unity WebSocket server
   */
  public disconnect(reason?: string): void {
    this.isManualDisconnect = true;
    this.stopReconnectTimer();
    this.stopHeartbeat();
    this.closeWebSocket(reason || 'Manual disconnect');
    this.setState(ConnectionState.Disconnected, reason || 'Manual disconnect');
  }

  /**
   * Send a message to Unity
   */
  public send(message: string): void {
    if (!this.isConnected || !this.ws) {
      throw new McpUnityError(ErrorType.CONNECTION, 'Not connected to Unity');
    }

    try {
      this.ws.send(message);
    } catch {
      throw new McpUnityError(ErrorType.CONNECTION, 'WebSocket send failed');
    }
  }

  /**
   * Get WebSocket instance (for advanced use)
   */
  public get webSocket(): WebSocket | null {
    return this.ws;
  }

  /**
   * Internal: Perform the actual connection
   */
  private doConnect(): Promise<void> {
    this.closeWebSocket('Preparing new connection');
    this.stopHeartbeat();
    const isReconnecting = this.reconnectAttempt > 0;
    this.setState(
      isReconnecting ? ConnectionState.Reconnecting : ConnectionState.Connecting,
      isReconnecting ? `Reconnection attempt ${this.reconnectAttempt}` : 'Connecting'
    );

    const attempt = new Promise<void>((resolve, reject) => {
      let active = true;
      let settled = false;
      const settle = (error?: McpUnityError) => {
        if (settled) return;
        settled = true;
        if (this.cancelConnect === cancel) this.cancelConnect = null;
        if (error) reject(error);
        else resolve();
      };
      const cancel = (error: McpUnityError) => {
        active = false;
        settle(error);
      };
      this.cancelConnect = cancel;
      const fail = (error: McpUnityError) => {
        if (!active) return;
        active = false;
        settle(error);
        this.closeWebSocket('Connection failed');
        this.stopHeartbeat();
        this.handleConnectionFailure(error);
      };

      void (async () => {
        try {
          const host = normalizeUnityHost(this.config.host);
          const token = this.config.authTokenProvider
            ? await this.config.authTokenProvider()
            : this.config.authToken;
          if (!active) return;
          validateBridgeToken(token);
          const address = host.includes(':') ? `[${host}]` : host;
          const wsUrl = `ws://${address}:${this.config.port}/McpUnity`;
          const socket = new WebSocket(wsUrl, {
            // Bundled websocket-sharp can negotiate deflate but fail to deliver compressed replies.
            perMessageDeflate: false,
            headers: {
              'X-Client-Name': this.config.clientName || '',
              'Authorization': `Basic ${Buffer.from(`mcp-unity:${token}`, 'utf8').toString('base64')}`
            }
          });
          this.ws = socket;

          this.connectionTimeoutTimer = setTimeout(() => {
            fail(new McpUnityError(ErrorType.CONNECTION, 'Connection timeout'));
          }, this.config.connectTimeout);

          socket.onopen = () => {
            if (!active || this.ws !== socket) return;
            this.clearConnectionTimeout();
            this.logger.info('WebSocket connected to Unity');
            this.reconnectAttempt = 0;
            this.isPlayModeReconnect = false;
            this.lastPongTime = Date.now();
            settle();
            this.setState(ConnectionState.Connected, 'Connection established');
            this.startHeartbeat();
          };

          socket.onerror = () => {
            fail(new McpUnityError(ErrorType.CONNECTION, 'Unity WebSocket connection failed'));
          };

          socket.onmessage = event => {
            if (active && this.ws === socket) this.emit('message', event.data.toString());
          };

          socket.onclose = event => {
            if (!active || this.ws !== socket) return;
            if (event.code === UnityCloseCode.PLAY_MODE) {
              this.logger.info('Unity entering Play mode - using fast polling for reconnection');
              this.isPlayModeReconnect = true;
            }
            // Close reason is remote-controlled and may contain payloads/secrets.
            fail(new McpUnityError(ErrorType.CONNECTION, `Unity WebSocket closed (code ${event.code})`));
          };

          socket.on('pong', () => {
            if (active && this.ws === socket) this.handlePong();
          });

          socket.on('unexpected-response', (_request, response) => {
            const status = response.statusCode;
            response.destroy();
            const authenticationFailure = status === 401 || status === 403;
            fail(new McpUnityError(
              authenticationFailure ? ErrorType.AUTHENTICATION : ErrorType.CONNECTION,
              authenticationFailure
                ? `Unity rejected MCP authentication (HTTP ${status}). Check the configured bridge token.`
                : `Unity WebSocket handshake rejected (HTTP ${status ?? 'unknown'})`
            ));
          });
        } catch (error) {
          fail(error instanceof McpUnityError
            ? error
            : new McpUnityError(ErrorType.CONNECTION, 'Could not establish the Unity WebSocket connection'));
        }
      })();
    });
    this.connectPromise = attempt;
    const cleanup = () => {
      if (this.connectPromise === attempt) this.connectPromise = null;
    };
    void attempt.then(cleanup, cleanup);
    return attempt;
  }

  /**
   * Handle connection failure and schedule reconnection
   */
  private handleConnectionFailure(error: McpUnityError): void {
    if (this.listenerCount('error') > 0) this.emit('error', error);
    if (error.type === ErrorType.AUTHENTICATION) {
      this.stopReconnectTimer();
      this.setState(ConnectionState.Disconnected, error.message);
      return;
    }

    if (this.isManualDisconnect) {
      this.setState(ConnectionState.Disconnected, 'Manual disconnect');
      return;
    }

    // Check max reconnect attempts (skip for Play mode - unlimited retries)
    if (!this.isPlayModeReconnect &&
        this.config.maxReconnectAttempts !== -1 &&
        this.reconnectAttempt >= this.config.maxReconnectAttempts) {
      this.logger.error(`Max reconnection attempts (${this.config.maxReconnectAttempts}) reached`);
      this.setState(ConnectionState.Disconnected, 'Max reconnection attempts reached');
      if (this.listenerCount('error') > 0) {
        this.emit('error', new McpUnityError(ErrorType.CONNECTION, 'Max reconnection attempts reached'));
      }
      return;
    }

    // Use fixed polling interval for Play mode, exponential backoff otherwise
    const delay = this.isPlayModeReconnect
      ? this.config.playModePollingInterval
      : this.calculateBackoffDelay();

    this.reconnectAttempt++;

    const modeInfo = this.isPlayModeReconnect ? ' (Play mode polling)' : '';
    this.logger.info(`Scheduling reconnection attempt ${this.reconnectAttempt} in ${delay}ms${modeInfo}`);
    this.setState(ConnectionState.Reconnecting, `Waiting ${delay}ms before attempt ${this.reconnectAttempt}${modeInfo}`);

    this.reconnectTimer = setTimeout(() => {
      this.reconnectTimer = null;
      this.doConnect().catch(() => {
        this.logger.warn(`Reconnection attempt ${this.reconnectAttempt} failed`);
      });
    }, delay);
  }

  /**
   * Calculate exponential backoff delay
   */
  private calculateBackoffDelay(): number {
    const baseDelay = this.config.minReconnectDelay;
    const multiplier = this.config.reconnectBackoffMultiplier;
    const maxDelay = this.config.maxReconnectDelay;

    // Exponential backoff: base * multiplier^attempt
    const delay = baseDelay * Math.pow(multiplier, this.reconnectAttempt);

    // Add jitter (0-20% random variation) to prevent thundering herd
    const jitter = delay * 0.2 * Math.random();

    return Math.min(delay + jitter, maxDelay);
  }

  /**
   * Stop reconnection timer
   */
  private stopReconnectTimer(): void {
    if (this.reconnectTimer) {
      clearTimeout(this.reconnectTimer);
      this.reconnectTimer = null;
    }
    this.reconnectAttempt = 0;
  }

  /**
   * Start heartbeat monitoring
   */
  private startHeartbeat(): void {
    this.stopHeartbeat();

    if (this.config.heartbeatInterval <= 0) {
      this.logger.debug('Heartbeat disabled');
      return;
    }

    this.logger.debug(`Starting heartbeat with ${this.config.heartbeatInterval}ms interval`);

    this.heartbeatTimer = setInterval(() => {
      this.sendHeartbeat();
    }, this.config.heartbeatInterval);
  }

  /**
   * Stop heartbeat monitoring
   */
  private stopHeartbeat(): void {
    if (this.heartbeatTimer) {
      clearInterval(this.heartbeatTimer);
      this.heartbeatTimer = null;
    }
    if (this.heartbeatTimeoutTimer) {
      clearTimeout(this.heartbeatTimeoutTimer);
      this.heartbeatTimeoutTimer = null;
    }
    this.awaitingPong = false;
  }

  /**
   * Send heartbeat ping
   */
  private sendHeartbeat(): void {
    if (!this.isConnected || !this.ws) {
      return;
    }

    // If we're still waiting for a pong from the last ping, connection may be stale
    if (this.awaitingPong) {
      this.logger.warn('No pong received for previous ping, connection may be stale');
      this.handleStaleConnection();
      return;
    }

    try {
      this.awaitingPong = true;
      this.ws.ping();
      this.logger.debug('Heartbeat ping sent');

      // Set timeout for pong response
      this.heartbeatTimeoutTimer = setTimeout(() => {
        if (this.awaitingPong) {
          this.logger.warn('Heartbeat timeout - no pong received');
          this.handleStaleConnection();
        }
      }, this.config.heartbeatTimeout);
    } catch {
      this.logger.error('Failed to send heartbeat');
      this.awaitingPong = false;
      this.handleStaleConnection();
    }
  }

  /**
   * Handle pong response
   */
  private handlePong(): void {
    this.awaitingPong = false;
    this.lastPongTime = Date.now();

    if (this.heartbeatTimeoutTimer) {
      clearTimeout(this.heartbeatTimeoutTimer);
      this.heartbeatTimeoutTimer = null;
    }

    this.logger.debug('Heartbeat pong received');
  }

  /**
   * Handle stale connection detected by heartbeat
   */
  private handleStaleConnection(): void {
    this.logger.warn('Stale connection detected, forcing reconnection');
    this.awaitingPong = false;

    // Force close and trigger reconnection
    this.closeWebSocket('Stale connection detected');
    this.handleConnectionFailure(new McpUnityError(ErrorType.CONNECTION, 'Stale connection detected'));
  }

  /**
   * Close WebSocket immediately
   *
   * Always uses terminate() instead of close() to prevent file descriptor
   * accumulation. A graceful close (ws.close()) leaves the socket alive
   * during the TCP close handshake, which can overlap with the next
   * connection attempt and accumulate file descriptors on the Unity side.
   * websocket-sharp uses Mono's IOSelector/select(), which crashes when
   * file descriptor values exceed ~1024 (POSIX FD_SETSIZE limit).
   * See: https://github.com/CoderGamester/mcp-unity/issues/110
   */
  private closeWebSocket(reason?: string): void {
    this.clearConnectionTimeout();
    this.cancelConnect?.(new McpUnityError(ErrorType.CONNECTION, 'Connection attempt cancelled'));
    if (!this.ws) return;

    this.logger.debug('Closing Unity WebSocket');

    // Capture reference and null the field first to prevent any
    // event handler from seeing a stale socket during teardown
    const socket = this.ws;
    this.ws = null;

    // Remove all event handlers before terminating
    socket.onopen = null;
    socket.onmessage = null;
    // terminate() while CONNECTING emits an asynchronous error in ws@8.
    // Keep an error sink after detaching lifecycle handlers.
    socket.onerror = () => {};
    socket.onclose = null;
    socket.removeAllListeners('pong');

    try {
      // Always terminate immediately — no graceful close handshake.
      // This ensures the underlying socket FD is released right away.
      socket.terminate();
    } catch {
      this.logger.error('Error closing Unity WebSocket');
    }
  }

  private clearConnectionTimeout(): void {
    if (this.connectionTimeoutTimer) {
      clearTimeout(this.connectionTimeoutTimer);
      this.connectionTimeoutTimer = null;
    }
  }

  /**
   * Set connection state and emit event
   */
  private setState(newState: ConnectionState, reason?: string): void {
    if (this.state === newState) return;

    const previousState = this.state;
    this.state = newState;

    const change: ConnectionStateChange = {
      previousState,
      currentState: newState,
      reason,
      attemptNumber: this.reconnectAttempt > 0 ? this.reconnectAttempt : undefined
    };

    this.logger.debug(`Connection state: ${previousState} -> ${newState}`);
    this.emit('stateChange', change);
  }

  /**
   * Force a reconnection (useful after Unity domain reload)
   */
  public forceReconnect(): void {
    this.logger.info('Forcing reconnection...');
    this.isManualDisconnect = false;
    this.stopReconnectTimer();
    this.stopHeartbeat();
    this.closeWebSocket('Force reconnect');
    this.reconnectAttempt = 0;  // Reset attempts for fresh reconnect

    this.doConnect().catch(() => {
      this.logger.warn('Force reconnect failed');
    });
  }

  /**
   * Get connection statistics
   */
  public getStats(): {
    state: ConnectionState;
    reconnectAttempt: number;
    timeSinceLastPong: number;
    isAwaitingPong: boolean;
  } {
    return {
      state: this.state,
      reconnectAttempt: this.reconnectAttempt,
      timeSinceLastPong: this.timeSinceLastPong,
      isAwaitingPong: this.awaitingPong
    };
  }
}
