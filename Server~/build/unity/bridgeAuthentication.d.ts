export declare function validateBridgeToken(token: unknown): asserts token is string;
export declare function normalizeUnityHost(host: string): string;
/**
 * Keep project discovery anchored to the launcher's cwd. Never send a locally
 * discovered project secret to a remote UNITY_HOST/Host override.
 * Files are reread on every attempt so Unity may start (or rotate its token)
 * after the stdio process has already started.
 */
export declare function createBridgeTokenProvider(host: string, projectRoot: string, environment?: NodeJS.ProcessEnv): () => Promise<string>;
