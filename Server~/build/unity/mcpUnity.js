import { v4 as uuidv4 } from 'uuid';
import { McpUnityError, ErrorType } from '../utils/errors.js';
import { promises as fs } from 'fs';
import path from 'path';
import { UnityConnection, ConnectionState } from './unityConnection.js';
import { CommandQueue } from './commandQueue.js';
import { createBridgeTokenProvider } from './bridgeAuthentication.js';
import { diagnosticMethod, diagnosticRequestId } from './requestDiagnostics.js';
// Re-export connection types for consumers
export { ConnectionState } from './unityConnection.js';
export class McpUnity {
    logger;
    port = 8090;
    host = 'localhost';
    requestTimeout = 10000;
    authTokenProvider;
    startupError = null;
    connection = null;
    pendingRequests = new Map();
    clientName = '';
    // Connection state listeners
    stateListeners = new Set();
    // Command queue for handling commands during disconnection
    commandQueue;
    queueingEnabled;
    // Flag to track if we're currently replaying queued commands
    isReplayingQueue = false;
    constructor(logger, config) {
        this.logger = logger;
        this.commandQueue = new CommandQueue(logger, config?.queue);
        this.queueingEnabled = config?.queueingEnabled ?? true;
    }
    /**
     * Enable or disable command queuing
     */
    setQueueingEnabled(enabled) {
        this.queueingEnabled = enabled;
        this.logger.info(`Command queuing ${enabled ? 'enabled' : 'disabled'}`);
    }
    /**
     * Check if command queuing is enabled
     */
    get isQueueingEnabled() {
        return this.queueingEnabled;
    }
    /**
     * Get command queue statistics
     */
    getQueueStats() {
        return this.commandQueue.getStats();
    }
    /**
     * Get number of commands currently queued
     */
    get queuedCommandCount() {
        return this.commandQueue.size;
    }
    /**
     * Start the Unity connection
     * @param clientName Optional name of the MCP client connecting to Unity
     */
    async start(clientName) {
        try {
            this.logger.info('Attempting to read startup parameters...');
            await this.parseAndSetConfig();
            this.clientName = clientName || '';
            // Create connection with configuration
            const config = {
                host: this.host,
                port: this.port,
                requestTimeout: this.requestTimeout,
                authTokenProvider: this.authTokenProvider,
                clientName: this.clientName,
                // Use defaults for reconnection and heartbeat from UnityConnection
            };
            this.connection = new UnityConnection(this.logger, config);
            // Set up event handlers
            this.connection.on('stateChange', (change) => {
                this.handleStateChange(change);
            });
            this.connection.on('message', (data) => {
                this.handleMessage(data);
            });
            this.connection.on('error', (error) => {
                this.logger.error(`Connection error: ${error.message}`);
                if (error.type === ErrorType.AUTHENTICATION) {
                    this.startupError = error;
                    this.commandQueue.clear(error.message);
                }
                // Reject pending requests on connection error
                this.rejectAllPendingRequests(error);
            });
            this.logger.info('Attempting to connect to Unity WebSocket...');
            await this.connection.connect();
            this.startupError = null;
            this.logger.info('Successfully connected to Unity WebSocket');
        }
        catch (error) {
            if (error instanceof McpUnityError && error.type === ErrorType.AUTHENTICATION) {
                this.startupError = error;
            }
            this.logger.warn('Could not connect to Unity WebSocket');
            if (!this.startupError)
                this.logger.warn('Automatic reconnection will retry when Unity is ready');
        }
        return Promise.resolve();
    }
    /**
     * Reads our configuration file and sets parameters of the server based on them.
     */
    async parseAndSetConfig() {
        const config = await this.readConfigFileAsJson();
        const configPort = config.Port;
        this.port = configPort ? parseInt(configPort, 10) : 8090;
        this.logger.info(`Using port: ${this.port} for Unity WebSocket connection`);
        // Check environment variable first, then config file, then default to localhost
        const configHost = process.env.UNITY_HOST || config.Host;
        this.host = configHost || 'localhost';
        this.authTokenProvider = createBridgeTokenProvider(this.host, process.cwd());
        // Initialize timeout from environment variable (in seconds; it is the same as Cline) or use default (10 seconds)
        const configTimeout = config.RequestTimeoutSeconds;
        this.requestTimeout = configTimeout ? parseInt(configTimeout, 10) * 1000 : 10000;
        this.logger.info(`Using request timeout: ${this.requestTimeout / 1000} seconds`);
    }
    /**
     * Handle connection state changes
     */
    handleStateChange(change) {
        this.logger.debug(`Connection state changed: ${change.previousState} -> ${change.currentState}`);
        // Notify all listeners
        for (const listener of this.stateListeners) {
            try {
                listener(change);
            }
            catch {
                this.logger.error('Error in connection state listener');
            }
        }
        // Handle specific state transitions
        if (change.currentState === ConnectionState.Connected &&
            (change.previousState === ConnectionState.Reconnecting ||
                change.previousState === ConnectionState.Connecting)) {
            this.startupError = null;
            // Connection restored - replay queued commands
            this.replayQueuedCommands();
        }
        else if (change.currentState === ConnectionState.Disconnected ||
            change.currentState === ConnectionState.Reconnecting ||
            change.currentState === ConnectionState.Connecting) {
            // Clear the queue when we're fully disconnected (not reconnecting)
            // This happens when max reconnection attempts are reached
            if (change.reason?.includes('Max reconnection attempts')) {
                this.commandQueue.clear(change.reason);
            }
            // Reject all pending requests when disconnected
            this.rejectAllPendingRequests(new McpUnityError(ErrorType.CONNECTION, change.reason || 'Connection lost'));
        }
    }
    /**
     * Replay queued commands after connection is restored
     */
    async replayQueuedCommands() {
        if (this.isReplayingQueue) {
            this.logger.debug('Already replaying queue, skipping');
            return;
        }
        const commands = this.commandQueue.drain();
        if (commands.length === 0) {
            return;
        }
        this.isReplayingQueue = true;
        this.logger.info(`Replaying ${commands.length} queued commands`);
        for (const command of commands) {
            try {
                // Send the command directly using internal method
                const result = await this.sendRequestInternal(command.request, command.timeout);
                command.resolve(result);
                this.commandQueue.recordReplaySuccess();
            }
            catch (error) {
                command.reject(error);
            }
        }
        this.isReplayingQueue = false;
        this.logger.info(`Finished replaying queued commands (${this.commandQueue.getStats().replayedCount} successful)`);
    }
    /**
     * Handle messages received from Unity
     */
    handleMessage(data) {
        try {
            const response = JSON.parse(data);
            const pendingCount = this.pendingRequests.size;
            if (!response || typeof response !== 'object' || Array.isArray(response) ||
                typeof response.id !== 'string' || !response.id) {
                this.logger.warn(`Ignoring Unity WebSocket message without request id; pending requests: ${pendingCount}`);
                return;
            }
            if (!this.pendingRequests.has(response.id)) {
                this.logger.warn(`Ignoring Unity response for unknown request id; pending requests: ${pendingCount}`);
                return;
            }
            const request = this.pendingRequests.get(response.id);
            this.logger.info(`Received Unity response for request ${diagnosticRequestId(response.id)} (${diagnosticMethod(request.method)}); ` +
                `elapsed: ${Date.now() - request.startedAt}ms; pending requests before match: ${pendingCount}`);
            clearTimeout(request.timeout);
            this.pendingRequests.delete(response.id);
            if (response.error) {
                request.reject(new McpUnityError(ErrorType.TOOL_EXECUTION, response.error.message || 'Unknown error', response.error.details));
            }
            else {
                request.resolve(response.result);
            }
        }
        catch {
            this.logger.error(`Error parsing Unity WebSocket message; pending requests: ${this.pendingRequests.size}`);
        }
    }
    /**
     * Reject all pending requests with an error
     */
    rejectAllPendingRequests(error) {
        for (const [id, request] of this.pendingRequests.entries()) {
            clearTimeout(request.timeout);
            request.reject(error);
            this.pendingRequests.delete(id);
        }
    }
    /**
     * Stop the Unity connection and clean up resources
     */
    async stop() {
        // Dispose the command queue
        this.commandQueue.dispose();
        if (this.connection) {
            this.connection.disconnect('Server stopping');
            this.connection.removeAllListeners();
            this.connection = null;
        }
        this.rejectAllPendingRequests(new McpUnityError(ErrorType.CONNECTION, 'Server stopped'));
        this.logger.info('Unity WebSocket client stopped');
        return Promise.resolve();
    }
    /**
     * Send a request to the Unity server
     * @param request The request to send
     * @param options Optional settings for the request
     */
    async sendRequest(request, options = {}) {
        if (this.startupError)
            throw this.startupError;
        const { queueIfDisconnected = this.queueingEnabled, timeout } = options;
        const requestId = request.id || uuidv4();
        const message = {
            ...request,
            id: requestId
        };
        // If connected, send directly
        if (this.isConnected) {
            return this.sendRequestInternal(message, timeout);
        }
        // If not started, throw error
        if (!this.connection) {
            throw new McpUnityError(ErrorType.CONNECTION, 'Not started - call start() first');
        }
        // If reconnecting and queuing is enabled, queue the command
        if (queueIfDisconnected && this.connectionState === ConnectionState.Reconnecting) {
            this.logger.debug(`Queuing command ${diagnosticRequestId(requestId)} (${diagnosticMethod(request.method)}) - reconnecting...`);
            return new Promise((resolve, reject) => {
                const result = this.commandQueue.enqueue({
                    id: requestId,
                    request: message,
                    resolve,
                    reject,
                    timeout
                });
                if (result.success) {
                    this.logger.info(`Command ${diagnosticRequestId(requestId)} queued at position ${result.position}`);
                }
                // If queuing failed, the command was already rejected by the queue
            });
        }
        // If connecting and queuing is enabled, queue the command
        if (queueIfDisconnected && this.connectionState === ConnectionState.Connecting) {
            this.logger.debug(`Queuing command ${diagnosticRequestId(requestId)} (${diagnosticMethod(request.method)}) - connecting...`);
            return new Promise((resolve, reject) => {
                const result = this.commandQueue.enqueue({
                    id: requestId,
                    request: message,
                    resolve,
                    reject,
                    timeout
                });
                if (result.success) {
                    this.logger.info(`Command ${diagnosticRequestId(requestId)} queued at position ${result.position}`);
                }
            });
        }
        // Not connected - try to connect first
        this.logger.info('Not connected to Unity, connecting first...');
        try {
            await this.connection.connect();
            // Connection successful, send the request
            return this.sendRequestInternal(message, timeout);
        }
        catch (error) {
            if (error instanceof McpUnityError && error.type === ErrorType.AUTHENTICATION) {
                this.startupError = error;
                throw error;
            }
            // Connection failed - if queuing is enabled, queue the command
            if (queueIfDisconnected) {
                this.logger.debug(`Queuing command ${diagnosticRequestId(requestId)} (${diagnosticMethod(request.method)}) - connection failed, will retry`);
                return new Promise((resolve, reject) => {
                    const result = this.commandQueue.enqueue({
                        id: requestId,
                        request: message,
                        resolve,
                        reject,
                        timeout
                    });
                    if (result.success) {
                        this.logger.info(`Command ${diagnosticRequestId(requestId)} queued at position ${result.position}, waiting for reconnection`);
                    }
                });
            }
            throw new McpUnityError(ErrorType.CONNECTION, `Not connected to Unity: ${error instanceof Error ? error.message : String(error)}`);
        }
    }
    /**
     * Internal method to send a request directly to Unity
     * Bypasses queuing logic - assumes connection is already established
     */
    sendRequestInternal(request, customTimeout) {
        const requestId = request.id;
        const timeoutMs = customTimeout ?? this.requestTimeout;
        return new Promise((resolve, reject) => {
            if (!this.connection || !this.isConnected) {
                reject(new McpUnityError(ErrorType.CONNECTION, 'Not connected to Unity'));
                return;
            }
            // Create timeout for the request
            const startedAt = Date.now();
            const timeout = setTimeout(() => {
                if (this.pendingRequests.has(requestId)) {
                    this.logger.error(`Request ${diagnosticRequestId(requestId)} (${diagnosticMethod(request.method)}) timed out after ${timeoutMs}ms; ` +
                        `elapsed: ${Date.now() - startedAt}ms; connection state: ${this.connectionState}; pending requests: ${this.pendingRequests.size}`);
                    this.pendingRequests.delete(requestId);
                    reject(new McpUnityError(ErrorType.TIMEOUT, 'Request timed out'));
                }
            }, timeoutMs);
            // Store pending request
            const pendingBeforeSend = this.pendingRequests.size;
            this.pendingRequests.set(requestId, {
                resolve,
                reject,
                timeout,
                method: request.method,
                startedAt
            });
            try {
                this.logger.info(`Sending Unity request ${diagnosticRequestId(requestId)} (${diagnosticMethod(request.method)}) ` +
                    `while connection state is ${this.connectionState}; pending requests before send: ${pendingBeforeSend}`);
                this.connection.send(JSON.stringify(request));
            }
            catch {
                clearTimeout(timeout);
                this.pendingRequests.delete(requestId);
                reject(new McpUnityError(ErrorType.CONNECTION, 'Send failed'));
            }
        });
    }
    /**
     * Check if connected to Unity
     * Only returns true if the connection is guaranteed to be active
     */
    get isConnected() {
        return this.connection !== null && this.connection.isConnected;
    }
    /**
     * Get current connection state
     */
    get connectionState() {
        return this.connection?.connectionState ?? ConnectionState.Disconnected;
    }
    /**
     * Check if currently connecting or reconnecting
     */
    get isConnecting() {
        return this.connection?.isConnecting ?? false;
    }
    /**
     * Add a listener for connection state changes
     * @param callback Function to call when connection state changes
     * @returns Function to remove the listener
     */
    onConnectionStateChange(callback) {
        this.stateListeners.add(callback);
        return () => {
            this.stateListeners.delete(callback);
        };
    }
    /**
     * Wait for a disconnect+reconnect cycle to complete (e.g., after Unity domain reload).
     * Returns a Promise that resolves when the connection transitions back to Connected
     * after being disconnected/reconnecting, or rejects after timeout.
     * If already disconnected/reconnecting, waits for the next Connected state.
     * @param timeoutMs Maximum time to wait (default: 60000ms = 60s)
     */
    waitForReconnect(timeoutMs = 60000) {
        return new Promise((resolve, reject) => {
            // If not connected, we might already be in a disconnect phase
            let sawDisconnect = !this.isConnected;
            const cleanup = () => {
                removeListener();
                clearTimeout(timer);
            };
            const timer = setTimeout(() => {
                cleanup();
                reject(new McpUnityError(ErrorType.TIMEOUT, `Timed out waiting for reconnection after ${timeoutMs}ms`));
            }, timeoutMs);
            const removeListener = this.onConnectionStateChange((change) => {
                if (change.currentState === ConnectionState.Disconnected ||
                    change.currentState === ConnectionState.Reconnecting) {
                    sawDisconnect = true;
                }
                if (sawDisconnect && change.currentState === ConnectionState.Connected) {
                    cleanup();
                    resolve();
                }
            });
        });
    }
    /**
     * Force a reconnection to Unity
     * Useful when Unity has reloaded and the connection may be stale
     */
    forceReconnect() {
        if (this.connection) {
            this.startupError = null;
            this.connection.forceReconnect();
        }
        else {
            this.logger.warn('Cannot force reconnect - not started');
        }
    }
    /**
     * Get connection statistics
     */
    getConnectionStats() {
        const stats = this.connection?.getStats();
        return {
            state: stats?.state ?? ConnectionState.Disconnected,
            pendingRequests: this.pendingRequests.size,
            reconnectAttempt: stats?.reconnectAttempt,
            timeSinceLastPong: stats?.timeSinceLastPong
        };
    }
    /**
     * Read the McpUnitySettings.json file and return its contents as a JSON object.
     * @returns a JSON object with the contents of the McpUnitySettings.json file.
     */
    async readConfigFileAsJson() {
        const configPath = path.resolve(process.cwd(), 'ProjectSettings/McpUnitySettings.json');
        try {
            const content = await fs.readFile(configPath, 'utf-8');
            const json = JSON.parse(content);
            return json;
        }
        catch {
            this.logger.debug('McpUnitySettings.json not found or unreadable; using defaults');
            return {};
        }
    }
}
