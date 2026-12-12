import { jest, describe, it, expect, afterEach } from '@jest/globals';
import { promises as fs } from 'fs';
import path from 'path';
import { createBridgeTokenProvider } from '../unity/bridgeAuthentication.js';

const TOKEN = 'A'.repeat(64);
const PROJECT = '/Unity Project With Spaces';

afterEach(() => jest.restoreAllMocks());

describe('Bridge credential selection', () => {
  it.each(['localhost', 'LOCALHOST', '127.0.0.1', '127.0.0.2', '::1', '[::1]'])(
    'discovers project credentials only for loopback host %s', async host => {
      const read = jest.spyOn(fs, 'readFile').mockResolvedValue(`${TOKEN}\n`);
      expect(await createBridgeTokenProvider(host, PROJECT, {})()).toBe(TOKEN);
      expect(read).toHaveBeenCalledWith(
        path.join(PROJECT, 'Library', 'McpUnity', 'bridge-token'), 'utf8'
      );
    }
  );

  it.each(['remote.invalid', '192.0.2.1', '0.0.0.0', 'localhost.remote.invalid', '::'])(
    'requires explicit credentials before reading a secret for %s', async host => {
      const read = jest.spyOn(fs, 'readFile');
      await expect(createBridgeTokenProvider(host, PROJECT, {})()).rejects.toMatchObject({
        type: 'authentication_error', message: expect.stringContaining('explicit')
      });
      expect(read).not.toHaveBeenCalled();
    }
  );

  it('permits a remote host only with an explicitly supplied credential', async () => {
    const read = jest.spyOn(fs, 'readFile').mockResolvedValue(TOKEN);
    expect(await createBridgeTokenProvider('192.0.2.1', PROJECT, {
      MCP_UNITY_AUTH_TOKEN: TOKEN, MCP_UNITY_AUTH_TOKEN_PATH: 'ignored'
    })()).toBe(TOKEN);
    expect(read).not.toHaveBeenCalled();
    expect(await createBridgeTokenProvider('192.0.2.1', PROJECT, {
      MCP_UNITY_AUTH_TOKEN_PATH: 'explicit-token'
    })()).toBe(TOKEN);
    expect(read).toHaveBeenCalledWith(path.join(PROJECT, 'explicit-token'), 'utf8');
  });

  it('does not fall back when the explicit credential path is empty', async () => {
    const read = jest.spyOn(fs, 'readFile');
    await expect(createBridgeTokenProvider('localhost', PROJECT, {
      MCP_UNITY_AUTH_TOKEN_PATH: ' '
    })()).rejects.toMatchObject({ type: 'authentication_error' });
    expect(read).not.toHaveBeenCalled();
  });

  it.each(['', 'secret-invalid-file-content', 'x'.repeat(64), 'a'.repeat(63), 'a'.repeat(65)])(
    'rejects malformed token files without including their contents in errors (%s)', async contents => {
      jest.spyOn(fs, 'readFile').mockResolvedValue(contents);
      const error = await createBridgeTokenProvider('localhost', PROJECT, {})().catch(error => error);
      expect(error).toMatchObject({ type: 'authentication_error' });
      if (contents) expect(error.message).not.toContain(contents);
    }
  );

  it('rereads a missing token on a later attempt without generating or writing one', async () => {
    const read = jest.spyOn(fs, 'readFile')
      .mockRejectedValueOnce(Object.assign(new Error('secret-fs-path'), { code: 'ENOENT' }))
      .mockResolvedValueOnce(TOKEN);
    const provider = createBridgeTokenProvider('localhost', PROJECT, {});
    await expect(provider()).rejects.toMatchObject({ type: 'connection_error' });
    expect(await provider()).toBe(TOKEN);
    expect(read).toHaveBeenCalledTimes(2);
  });

  it('reports unreadable credentials without disclosing filesystem details', async () => {
    jest.spyOn(fs, 'readFile').mockRejectedValue(Object.assign(new Error('secret-fs-path'), { code: 'EACCES' }));
    const error = await createBridgeTokenProvider('localhost', PROJECT, {})().catch(error => error);
    expect(error).toMatchObject({ type: 'authentication_error' });
    expect(error.message).not.toContain('secret-fs-path');
  });

  it.each(['localhost@remote.invalid', 'localhost/path', 'localhost?query', 'ws://localhost', 'localhost\r\nHeader: value'])(
    'rejects URL/header injection in the host (%s)', host => {
      expect(() => createBridgeTokenProvider(host, PROJECT, {})).toThrow('Invalid Unity host');
    }
  );
});
