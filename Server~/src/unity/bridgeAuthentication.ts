import { promises as fs } from 'fs';
import { isIP } from 'net';
import path from 'path';
import { McpUnityError, ErrorType } from '../utils/errors.js';

export function validateBridgeToken(token: unknown): asserts token is string {
  if (typeof token !== 'string' || !/^[0-9a-fA-F]{64}$/.test(token)) {
    throw new McpUnityError(
      ErrorType.AUTHENTICATION,
      'The MCP authentication token must contain exactly 64 hexadecimal characters.'
    );
  }
}

export function normalizeUnityHost(host: string): string {
  const hostname = host.startsWith('[') && host.endsWith(']') ? host.slice(1, -1) : host;
  if (!hostname || (!isIP(hostname) && !/^[a-zA-Z0-9._-]+$/.test(hostname))) {
    throw new McpUnityError(ErrorType.CONNECTION, 'Invalid Unity host; use a hostname or IP address.');
  }
  return hostname;
}

/**
 * Keep project discovery anchored to the launcher's cwd. Never send a locally
 * discovered project secret to a remote UNITY_HOST/Host override.
 * Files are reread on every attempt so Unity may start (or rotate its token)
 * after the stdio process has already started.
 */
export function createBridgeTokenProvider(
  host: string,
  projectRoot: string,
  environment: NodeJS.ProcessEnv = process.env
): () => Promise<string> {
  const hostname = normalizeUnityHost(host);
  const loopback = hostname.toLowerCase() === 'localhost' || hostname === '::1' ||
    (isIP(hostname) === 4 && hostname.startsWith('127.'));

  if (environment.MCP_UNITY_AUTH_TOKEN !== undefined) {
    const token = environment.MCP_UNITY_AUTH_TOKEN.trim();
    return async () => {
      validateBridgeToken(token);
      return token;
    };
  }

  const configuredPath = environment.MCP_UNITY_AUTH_TOKEN_PATH;
  if (configuredPath !== undefined && !configuredPath.trim()) {
    return async () => {
      throw new McpUnityError(ErrorType.AUTHENTICATION, 'MCP_UNITY_AUTH_TOKEN_PATH must be a non-empty file path.');
    };
  }

  if (!loopback && configuredPath === undefined) {
    return async () => {
      throw new McpUnityError(
        ErrorType.AUTHENTICATION,
        'Remote Unity connections require explicit MCP_UNITY_AUTH_TOKEN or MCP_UNITY_AUTH_TOKEN_PATH credentials.'
      );
    };
  }

  const tokenPath = configuredPath !== undefined
    ? path.resolve(projectRoot, configuredPath.trim())
    : path.join(projectRoot, 'Library', 'McpUnity', 'bridge-token');

  return async () => {
    let token: string;
    try {
      token = (await fs.readFile(tokenPath, 'utf8')).trim();
    } catch (error) {
      if ((error as NodeJS.ErrnoException).code === 'ENOENT') {
        throw new McpUnityError(ErrorType.CONNECTION, 'Unity authentication token is not available yet; waiting for Unity.');
      }
      // Do not include paths, file contents or filesystem error text.
      throw new McpUnityError(ErrorType.AUTHENTICATION, 'Could not read the Unity authentication token file.');
    }
    validateBridgeToken(token);
    return token;
  };
}
