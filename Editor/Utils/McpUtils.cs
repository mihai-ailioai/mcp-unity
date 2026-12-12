using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using McpUnity.Unity;
using UnityEngine;
using UnityEditor;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace McpUnity.Utils
{
    /// <summary>
    /// Utility class for MCP configuration and system operations
    /// </summary>
    public static class McpUtils
    {
        public class ProcessCommandResult
        {
            public bool Success { get; set; }
            public int ExitCode { get; set; }
            public string Output { get; set; }
            public string Error { get; set; }
            public string FailureMessage { get; set; }
        }

        // Cached result for Multiplayer Play Mode clone detection
        private static bool? _isMultiplayerPlayModeClone;

        /// <summary>
        /// Gets the Unity project root directory (parent of Assets/).
        /// </summary>
        public static string GetProjectRoot()
        {
            return Directory.GetParent(Application.dataPath).FullName;
        }

        /// <summary>
        /// Returns true when the packaged Node server has installed dependencies.
        /// </summary>
        public static bool HasServerDependencies(string serverPath)
        {
            if (string.IsNullOrWhiteSpace(serverPath))
            {
                return false;
            }

            return Directory.Exists(Path.Combine(serverPath, "node_modules"));
        }

        /// <summary>
        /// Returns true when the packaged Node server has a built entrypoint ready to run.
        /// </summary>
        public static bool HasServerBuild(string serverPath)
        {
            if (string.IsNullOrWhiteSpace(serverPath))
            {
                return false;
            }

            return File.Exists(Path.Combine(serverPath, "build", "index.js"));
        }

        /// <summary>
        /// Returns true when the server still needs npm install and/or npm run build.
        /// </summary>
        public static bool NeedsServerInstall(string serverPath)
        {
            return !HasServerDependencies(serverPath) || !HasServerBuild(serverPath);
        }

        /// <summary>
        /// Returns a non-blocking startup warning when the MCP Node server is not ready.
        /// Unity can continue opening even when this warning is present.
        /// </summary>
        public static string GetServerStartupIssue(string serverPath, bool canAutoInstall = false, bool installInProgress = false)
        {
            if (string.IsNullOrWhiteSpace(serverPath) || !Directory.Exists(serverPath))
            {
                return "MCP Unity server files were not found. Unity will continue opening, but MCP will be unavailable.";
            }

            if (!File.Exists(Path.Combine(serverPath, "package.json")))
            {
                return "MCP Unity server package.json is missing. Unity will continue opening, but MCP will be unavailable.";
            }

            bool hasDependencies = HasServerDependencies(serverPath);
            bool hasBuild = HasServerBuild(serverPath);

            if (hasDependencies && hasBuild)
            {
                return null;
            }

            if (canAutoInstall && installInProgress)
            {
                return "MCP Unity server dependencies are being installed in the background. Unity will continue opening, and MCP will become available when installation completes.";
            }

            List<string> missingParts = new List<string>();
            if (!hasDependencies)
            {
                missingParts.Add("dependencies (node_modules)");
            }

            if (!hasBuild)
            {
                missingParts.Add("build output (build/index.js)");
            }

            return $"MCP Unity server is not fully installed: missing {string.Join(" and ", missingParts)}. Unity will continue opening, but MCP will be unavailable until Node.js is installed and you click 'Force Install Server'.";
        }

        private static System.Diagnostics.ProcessStartInfo CreateNpmProcessStartInfo(string arguments, string workingDirectory)
        {
            string npmExecutable = McpUnitySettings.Instance.NpmExecutablePath;
            bool useCustomNpmPath = !string.IsNullOrWhiteSpace(npmExecutable);

            System.Diagnostics.ProcessStartInfo startInfo = new System.Diagnostics.ProcessStartInfo
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            if (useCustomNpmPath)
            {
                startInfo.FileName = npmExecutable;
                startInfo.Arguments = arguments;
            }
            else if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                startInfo.FileName = "cmd.exe";
                startInfo.Arguments = $"/d /c npm {arguments}";

                // Unity Hub can inherit an older PATH. Add fallbacks only for the npm child.
                string systemNode = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs");
                string projectNode = Path.GetFullPath(Path.Combine("UserSettings", "McpUnity", "node"));
                startInfo.EnvironmentVariables["PATH"] = string.Join(Path.PathSeparator.ToString(),
                    Environment.GetEnvironmentVariable("PATH"), systemNode, projectNode);
            }
            else
            {
                string userShell = Environment.GetEnvironmentVariable("SHELL") ?? "/bin/bash";
                string shellName = Path.GetFileName(userShell);
                string rcFile = shellName == "zsh" ? ".zshrc" : ".bashrc";

                startInfo.FileName = userShell;
                startInfo.Arguments = $"-c \"source ~/{rcFile} 2>/dev/null || true; npm {arguments}\"";

                string currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                string homeDir = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                string extraPaths = string.Join(":",
                    "/usr/local/bin",
                    "/opt/homebrew/bin",
                    $"{homeDir}/.nvm/versions/node/default/bin"
                );
                startInfo.EnvironmentVariables["PATH"] = $"{extraPaths}:{currentPath}";
            }

            return startInfo;
        }

        public static ProcessCommandResult ExecuteNpmCommand(string arguments, string workingDirectory)
        {
            System.Diagnostics.ProcessStartInfo startInfo = CreateNpmProcessStartInfo(arguments, workingDirectory);

            try
            {
                using (var process = System.Diagnostics.Process.Start(startInfo))
                {
                    if (process == null)
                    {
                        return new ProcessCommandResult
                        {
                            Success = false,
                            FailureMessage = $"Failed to start npm process with arguments: {arguments} in {workingDirectory}. Process object is null."
                        };
                    }

                    string output = process.StandardOutput.ReadToEnd();
                    string error = process.StandardError.ReadToEnd();

                    process.WaitForExit();

                    return new ProcessCommandResult
                    {
                        Success = process.ExitCode == 0,
                        ExitCode = process.ExitCode,
                        Output = output,
                        Error = error,
                        FailureMessage = process.ExitCode == 0
                            ? null
                            : $"npm {arguments} failed in {workingDirectory}. Exit Code: {process.ExitCode}. Error: {error}"
                    };
                }
            }
            catch (Exception ex)
            {
                return new ProcessCommandResult
                {
                    Success = false,
                    FailureMessage = $"Exception while running npm {arguments} in {workingDirectory}. Error: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// Gets the path to the wrapper script in the project root.
        /// </summary>
        private static string GetWrapperScriptPath()
        {
            return Path.Combine(GetProjectRoot(), "mcp-unity-server.mjs");
        }

        /// <summary>
        /// Writes the portable wrapper script (mcp-unity-server.mjs) to the Unity project root.
        /// This script dynamically resolves the mcp-unity package at runtime,
        /// eliminating machine-specific paths from config files.
        /// </summary>
        /// <returns>True if the wrapper script was written successfully.</returns>
        private static bool WriteWrapperScriptToProjectRoot()
        {
            try
            {
                string wrapperPath = GetWrapperScriptPath();
                string wrapperContent = GenerateWrapperScript();
                File.WriteAllText(wrapperPath, wrapperContent);
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[MCP Unity] Failed to write wrapper script: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Writes slash command files into the specified commands directory relative to the project root.
        /// Creates the directory if it doesn't exist. Overwrites existing command files.
        /// </summary>
        /// <param name="commandsDir">Relative path from project root, e.g. ".opencode/commands" or ".claude/commands"</param>
        private static void WriteSlashCommands(string commandsDir)
        {
            try
            {
                string projectRoot = Directory.GetParent(Application.dataPath).FullName;
                string fullDir = Path.Combine(projectRoot, commandsDir);
                Directory.CreateDirectory(fullDir);

                // index-project: Full re-index of Unity project assets for semantic search
                string indexProjectCmd =
                    "---\n" +
                    "description: Index Unity project assets for semantic search via Context Engine\n" +
                    "---\n\n" +
                    "Call the `index_project` MCP tool with no arguments to perform a full re-index of the Unity project.\n\n" +
                    "This indexes all scripts, prefabs, and scenes (based on the Unity editor's Context Engine settings) " +
                    "into the Augment Context Engine for semantic search via `search_project`.\n\n" +
                    "If the tool responds with a \"call again to continue\" message, keep calling `index_project` " +
                    "(with no arguments) until it reports completion. This happens on large projects where indexing " +
                    "is split across multiple invocations to avoid timeouts.\n\n" +
                    "Report the final summary when done.\n";

                File.WriteAllText(Path.Combine(fullDir, "index-project.md"), indexProjectCmd);

                // index-changes: Incremental re-index of only the files touched in this session
                string indexChangesCmd =
                    "---\n" +
                    "description: Re-index only files changed in this session\n" +
                    "---\n\n" +
                    "Determine which project files you created or modified during this conversation, " +
                    "then call the `index_project` MCP tool with a `paths` array containing those asset paths.\n\n" +
                    "For example, if you edited `Assets/Scripts/Player.cs` and `Assets/Prefabs/Enemy.prefab`:\n\n" +
                    "```json\n" +
                    "{ \"paths\": [\"Assets/Scripts/Player.cs\", \"Assets/Prefabs/Enemy.prefab\"] }\n" +
                    "```\n\n" +
                    "Only include files that exist in the Unity project (Assets/ or Packages/ paths). " +
                    "Skip files outside the project (e.g. Server~/, docs/, config files).\n\n" +
                    "Report what was re-indexed when done.\n";

                File.WriteAllText(Path.Combine(fullDir, "index-changes.md"), indexChangesCmd);
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MCP Unity] Failed to write slash commands to {commandsDir}: {ex.Message}");
            }
        }

        /// <summary>
        /// Generates the MCP configuration JSON to setup the Unity MCP server in different AI Clients.
        /// Uses the portable wrapper script (mcp-unity-server.mjs) with an absolute path to the project root.
        /// </summary>
        public static string GenerateMcpConfigJson()
        {
            // Absolute path to the wrapper script in the project root
            string wrapperPath = GetWrapperScriptPath().Replace("\\", "/");

            var config = new Dictionary<string, object>
            {
                { "mcpServers", new Dictionary<string, object>
                    {
                        { "mcp-unity", new Dictionary<string, object>
                            {
                                { "command", "node" },
                                { "args", new[] { wrapperPath } }
                            }
                        }
                    }
                }
            };

            return JsonConvert.SerializeObject(config, Formatting.Indented);
        }

        /// <summary>
        /// Generates the MCP configuration JSON for project-scoped configs (e.g., GitHub Copilot in .vscode/).
        /// Uses a relative path to the wrapper script.
        /// </summary>
        /// <param name="relativeWrapperPath">Relative path from the config file to the wrapper script (e.g., "../mcp-unity-server.mjs")</param>
        public static string GenerateProjectScopedMcpConfigJson(string relativeWrapperPath)
        {
            var config = new Dictionary<string, object>
            {
                { "mcpServers", new Dictionary<string, object>
                    {
                        { "mcp-unity", new Dictionary<string, object>
                            {
                                { "command", "node" },
                                { "args", new[] { relativeWrapperPath } }
                            }
                        }
                    }
                }
            };

            return JsonConvert.SerializeObject(config, Formatting.Indented);
        }

        /// <summary>
        /// Generates the MCP configuration TOML to setup the Unity MCP server in TOML-based AI Clients (e.g., Codex CLI).
        /// Uses the portable wrapper script with an absolute path to the project root.
        /// </summary>
        /// <returns>The TOML configuration string for mcp-unity server</returns>
        public static string GenerateMcpConfigToml()
        {
            string wrapperPath = GetWrapperScriptPath().Replace("\\", "/");
            
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("[mcp_servers.mcp-unity]");
            sb.AppendLine("command = \"node\"");
            sb.AppendLine($"args = [\"{wrapperPath}\"]");
            return sb.ToString();
        }

        /// <summary>
        /// Generates the MCP configuration JSON for OpenCode.
        /// OpenCode uses a different schema: { "$schema": "...", "mcp": { "mcp-unity": { "type": "local", "command": ["node", "path"] } } }
        /// Uses a portable wrapper script path instead of an absolute path to the server,
        /// making the config safe to commit to version control.
        /// </summary>
        public static string GenerateOpenCodeConfigJson()
        {
            var config = new JObject
            {
                ["$schema"] = "https://opencode.ai/config.json",
                ["mcp"] = new JObject
                {
                    ["mcp-unity"] = new JObject
                    {
                        ["type"] = "local",
                        ["command"] = new JArray("node", "./mcp-unity-server.mjs"),
                        ["timeout"] = 600000
                    }
                }
            };

            return config.ToString(Formatting.Indented);
        }

        /// <summary>
        /// Generates the wrapper script content that dynamically resolves the mcp-unity package
        /// at runtime. This eliminates machine-specific paths from config files,
        /// making them safe to commit to version control.
        /// Prefer Unity's resolved package, then fall back to Library/PackageCache and Packages/.
        /// </summary>
        public static string GenerateWrapperScript()
        {
            string packageName = McpUnitySettings.PackageName;

            return $@"#!/usr/bin/env node
// Auto-generated by MCP Unity — resolves the mcp-unity server at runtime.
// This avoids machine-specific absolute paths in MCP config files.
import {{ readdirSync, readFileSync, existsSync }} from ""fs"";
import {{ join, resolve }} from ""path"";
import {{ fileURLToPath, pathToFileURL }} from ""url"";
process.chdir(fileURLToPath(new URL(""."", import.meta.url)));
function findServer() {{
  // Unity may keep several versions in PackageCache after an upgrade.
  const resolution = ""Library/PackageManager/projectResolution.json"";
  if (existsSync(resolution)) {{
    try {{
      const {{ outputs }} = JSON.parse(readFileSync(resolution, ""utf8""));
      const selected = Object.values(outputs || {{}}).find(info => info?.name === ""{packageName}"");
      if (selected?.resolvedPath) {{
        const server = join(selected.resolvedPath, ""Server~"", ""build"", ""index.js"");
        if (existsSync(server)) return server;
      }}
    }} catch (error) {{
      console.error(`Cannot read Unity package resolution: ${{error.message}}`);
    }}
  }}
  // Library/PackageCache (git/registry installs — folder includes version hash)
  const cache = ""Library/PackageCache"";
  if (existsSync(cache)) {{
    for (const entry of readdirSync(cache)) {{
      if (!entry.startsWith(""{packageName}@"")) continue;
      const server = join(cache, entry, ""Server~"", ""build"", ""index.js"");
      if (existsSync(server)) return server;
    }}
  }}
  // Packages/ directory (local or embedded packages)
  const local = join(""Packages"", ""{packageName}"", ""Server~"", ""build"", ""index.js"");
  if (existsSync(local)) return local;
  console.error(""mcp-unity package not found. Searched Library/PackageCache and Packages/."");
  process.exit(1);
}}
const server = findServer();
await import(pathToFileURL(resolve(server)).href);
";
        }

        /// <summary>
        /// Gets the absolute path to the Server directory containing package.json (root server dir).
        /// Works whether MCP Unity is installed via Package Manager or directly in the Assets folder
        /// </summary>
        public static string GetServerPath()
        {
            // First, try to find the package info via Package Manager
            var packageInfo = UnityEditor.PackageManager.PackageInfo.FindForAssetPath($"Packages/{McpUnitySettings.PackageName}");
                
            if (packageInfo != null && !string.IsNullOrEmpty(packageInfo.resolvedPath))
            {
                string serverPath = Path.Combine(packageInfo.resolvedPath, "Server~");

                return CleanPathPrefix(serverPath);
            }
            
            var assets = AssetDatabase.FindAssets("tsconfig");

            if(assets.Length == 1)
            {
                // Convert relative path to absolute path
                var relativePath = AssetDatabase.GUIDToAssetPath(assets[0]);
                string fullPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", relativePath));

                return CleanPathPrefix(fullPath);
            }
            if (assets.Length > 0)
            {
                foreach (var assetJson in assets)
                {
                    string relativePath = AssetDatabase.GUIDToAssetPath(assetJson);
                    string fullPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", relativePath));

                    if(Path.GetFileName(Path.GetDirectoryName(fullPath)) == "Server~")
                    {
                        return CleanPathPrefix(Path.GetDirectoryName(fullPath));
                    }
                }
            }
            
            // If we get here, we couldn't find the server path
            var errorString = "[MCP Unity] Could not locate Server directory. Please check the installation of the MCP Unity package.";

            Debug.LogError(errorString);

            return errorString;
        }

        /// <summary>
        /// Cleans the path prefix by removing a leading "~" character if present on macOS.
        /// </summary>
        /// <param name="path">The path to clean.</param>
        /// <returns>The cleaned path.</returns>
        private static string CleanPathPrefix(string path)
        {
            if (path.StartsWith("~"))
            {
                return path.Substring(1);
            }
            return path;
        }

        /// <summary>
        /// Encodes a file path for use in file:// URLs by replacing spaces with %20.
        /// </summary>
        /// <param name="path">The path to encode.</param>
        /// <returns>The encoded path suitable for file:// URLs.</returns>
        public static string EncodePathForFileUrl(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;

            return path.Replace(" ", "%20");
        }

        /// <summary>
        /// Validates the server path and returns true if valid.
        /// </summary>
        /// <param name="serverPath">The server path to validate.</param>
        /// <returns>True if path is valid and usable, false if path has critical issues.</returns>
        public static bool ValidateServerPath(string serverPath)
        {
            if (string.IsNullOrEmpty(serverPath))
            {
                Debug.LogError("[MCP Unity] Server path is null or empty. Cannot validate.");
                return false;
            }

            // Verify the path exists
            if (!Directory.Exists(serverPath))
            {
                Debug.LogError($"[MCP Unity] Server path does not exist: {serverPath}");
                return false;
            }

            // Verify required files exist
            string packageJsonPath = Path.Combine(serverPath, "package.json");
            if (!File.Exists(packageJsonPath))
            {
                Debug.LogError($"[MCP Unity] package.json not found in server path: {serverPath}");
                return false;
            }

            return true;
        }

        /// <summary>
        /// Adds the MCP configuration to the Windsurf MCP config file
        /// </summary>
        public static bool AddToWindsurfIdeConfig()
        {
            if (!WriteWrapperScriptToProjectRoot()) return false;
            string configFilePath = GetWindsurfMcpConfigPath();
            return AddToConfigFile(configFilePath, "Windsurf");
        }
        
        /// <summary>
        /// Adds the MCP configuration to the Claude Desktop config file
        /// </summary>
        public static bool AddToClaudeDesktopConfig()
        {
            if (!WriteWrapperScriptToProjectRoot()) return false;
            string configFilePath = GetClaudeDesktopConfigPath();
            return AddToConfigFile(configFilePath, "Claude Desktop");
        }
        
        /// <summary>
        /// Adds the MCP configuration to the Cursor config file
        /// </summary>
        public static bool AddToCursorConfig()
        {
            if (!WriteWrapperScriptToProjectRoot()) return false;
            string configFilePath = GetCursorConfigPath();
            return AddToConfigFile(configFilePath, "Cursor");
        }
        
        /// <summary>
        /// Adds the MCP configuration to the Claude Code config file
        /// </summary>
        public static bool AddToClaudeCodeConfig()
        {
            if (!WriteWrapperScriptToProjectRoot()) return false;
            WriteSlashCommands(".claude/commands");
            string configFilePath = GetClaudeCodeConfigPath();
            return AddToConfigFile(configFilePath, "Claude Code");
        }

        /// <summary>
        /// Adds the MCP configuration to the Google Antigravity config file
        /// </summary>
        public static bool AddToAntigravityConfig()
        {
            if (!WriteWrapperScriptToProjectRoot()) return false;
            string configFilePath = GetAntigravityConfigPath();
            return AddToConfigFile(configFilePath, "Google Antigravity");
        }

        /// <summary>
        /// Adds the MCP configuration to the GitHub Copilot config file.
        /// GitHub Copilot config is project-scoped (.vscode/mcp.json), so uses a relative path to the wrapper.
        /// </summary>
        public static bool AddToGitHubCopilotConfig()
        {
            if (!WriteWrapperScriptToProjectRoot()) return false;
            string configFilePath = GetGitHubCopilotConfigPath();
            return AddToProjectScopedConfigFile(configFilePath, "../mcp-unity-server.mjs", "GitHub Copilot");
        }

        /// <summary>
        /// Adds the MCP configuration to the Codex CLI config file (TOML format)
        /// </summary>
        public static bool AddToCodexCliConfig()
        {
            if (!WriteWrapperScriptToProjectRoot()) return false;
            string configFilePath = GetCodexCliConfigPath();
            return AddToTomlConfigFile(configFilePath, "Codex CLI");
        }

        /// <summary>
        /// Adds the MCP configuration to the OpenCode config file (opencode.json in project root).
        /// OpenCode uses a different JSON schema from other clients, with "mcp" instead of "mcpServers".
        /// Also writes the portable wrapper script (mcp-unity-server.mjs) that the config references,
        /// and installs slash commands into .opencode/commands/.
        /// </summary>
        public static bool AddToOpenCodeConfig()
        {
            if (!WriteWrapperScriptToProjectRoot()) return false;
            WriteSlashCommands(".opencode/commands");
            string configFilePath = GetOpenCodeConfigPath();
            return AddToOpenCodeConfigFile(configFilePath, "OpenCode");
        }

        /// <summary>
        /// Common method to add MCP configuration to a specified config file (global/user-scoped).
        /// Uses absolute path to the wrapper script in the project root.
        /// </summary>
        /// <param name="configFilePath">Path to the config file</param>
        /// <param name="productName">Name of the product (for error messages)</param>
        /// <returns>True if successfully added the config, false otherwise</returns>
        private static bool AddToConfigFile(string configFilePath, string productName)
        {
            if (string.IsNullOrEmpty(configFilePath))
            {
                Debug.LogError($"{productName} config file not found. Please make sure {productName} is installed.");
                return false;
            }
                
            // Generate fresh MCP config JSON with wrapper script path
            string mcpConfigJson = GenerateMcpConfigJson();
            
            try
            {
                // Parse the MCP config JSON
                JObject mcpConfig = JObject.Parse(mcpConfigJson);

                // Check if the file exists
                if (File.Exists(configFilePath))
                {
                    return TryMergeMcpServers(configFilePath, mcpConfig, productName);
                }
                else if(Directory.Exists(Path.GetDirectoryName(configFilePath)))
                {
                    // Create a new config file with just our config
                    File.WriteAllText(configFilePath, mcpConfigJson);
                    return true;
                }
                else
                {
                    Debug.LogError($"Cannot find {productName} config file or {productName} is currently not installed. Expecting {productName} to be installed in the {configFilePath} path");
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"Failed to add MCP configuration to {productName}: {ex}");
            }

            return false;
        }

        /// <summary>
        /// Adds MCP configuration to a project-scoped config file using a relative wrapper path.
        /// </summary>
        /// <param name="configFilePath">Path to the config file</param>
        /// <param name="relativeWrapperPath">Relative path from config to wrapper script</param>
        /// <param name="productName">Name of the product (for error messages)</param>
        /// <returns>True if successfully added the config, false otherwise</returns>
        private static bool AddToProjectScopedConfigFile(string configFilePath, string relativeWrapperPath, string productName)
        {
            if (string.IsNullOrEmpty(configFilePath))
            {
                Debug.LogError($"{productName} config file not found.");
                return false;
            }

            string mcpConfigJson = GenerateProjectScopedMcpConfigJson(relativeWrapperPath);

            try
            {
                JObject mcpConfig = JObject.Parse(mcpConfigJson);
                string directoryPath = Path.GetDirectoryName(configFilePath);

                if (File.Exists(configFilePath))
                {
                    return TryMergeMcpServers(configFilePath, mcpConfig, productName);
                }
                else if (Directory.Exists(directoryPath))
                {
                    File.WriteAllText(configFilePath, mcpConfigJson);
                    return true;
                }
                else
                {
                    // Create directory (e.g., .vscode/) and write file
                    Directory.CreateDirectory(directoryPath);
                    File.WriteAllText(configFilePath, mcpConfigJson);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"Failed to add MCP configuration to {productName}: {ex}");
            }

            return false;
        }

        /// <summary>
        /// Gets the path to the Windsurf MCP config file based on the current OS
        /// </summary>
        /// <returns>The path to the Windsurf MCP config file</returns>
        private static string GetWindsurfMcpConfigPath()
        {
            // Base path depends on the OS
            string basePath;
            
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                // Windows: %USERPROFILE%/.codeium/windsurf
                basePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codeium/windsurf");
            }
            else if (Application.platform == RuntimePlatform.OSXEditor)
            {
                // macOS: ~/Library/Application Support/.codeium/windsurf
                string homeDir = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                basePath = Path.Combine(homeDir, ".codeium/windsurf");
            }
            else
            {
                // Unsupported platform
                Debug.LogError("Unsupported platform for Windsurf MCP config");
                return null;
            }
            
            // Return the path to the mcp_config.json file
            return Path.Combine(basePath, "mcp_config.json");
        }
        
        /// <summary>
        /// Gets the path to the Claude Desktop config file based on the current OS
        /// </summary>
        /// <returns>The path to the Claude Desktop config file</returns>
        private static string GetClaudeDesktopConfigPath()
        {
            // Base path depends on the OS
            string basePath;
            
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                // Windows: %USERPROFILE%/AppData/Roaming/Claude
                basePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude");
            }
            else if (Application.platform == RuntimePlatform.OSXEditor)
            {
                // macOS: ~/Library/Application Support/Claude
                string homeDir = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                basePath = Path.Combine(homeDir, "Library", "Application Support", "Claude");
            }
            else
            {
                // Unsupported platform
                Debug.LogError("Unsupported platform for Claude Desktop config");
                return null;
            }
            
            // Return the path to the claude_desktop_config.json file
            return Path.Combine(basePath, "claude_desktop_config.json");
        }

        /// <summary>
        /// Gets the path to the Cursor config file based on the current OS
        /// </summary>
        /// <returns>The path to the Cursor config file</returns>
        private static string GetCursorConfigPath()
        {
            // Base path depends on the OS
            string basePath;
            
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                // Windows: %USERPROFILE%/.cursor
                basePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cursor");
            }
            else if (Application.platform == RuntimePlatform.OSXEditor)
            {
                // macOS: ~/.cursor
                string homeDir = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                basePath = Path.Combine(homeDir, ".cursor");
            }
            else
            {
                // Unsupported platform
                Debug.LogError("Unsupported platform for Cursor MCP config");
                return null;
            }
            
            // Return the path to the mcp_config.json file
            return Path.Combine(basePath, "mcp.json");
        }

        /// <summary>
        /// Gets the path to the Claude Code config file based on the current OS
        /// </summary>
        /// <returns>The path to the Claude Code config file</returns>
        private static string GetClaudeCodeConfigPath()
        {
            // Returns the absolute path to the global Claude configuration file.
            // Windows: %USERPROFILE%\.claude.json
            // macOS/Linux: $HOME/.claude.json
            string homeDir;

            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                // Windows: %USERPROFILE%\.claude.json
                homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            else if (Application.platform == RuntimePlatform.OSXEditor)
            {
                // macOS: ~/.claude.json
                homeDir = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
            }
            else
            {
                Debug.LogError("Unsupported platform for Claude configuration path resolution");
                return null;
            }

            return Path.Combine(homeDir, ".claude.json");
        }

        /// <summary>
        /// Gets the path to the Google Antigravity MCP config file based on the current OS
        /// </summary>
        /// <returns>The path to the Google Antigravity MCP config file</returns>
        private static string GetAntigravityConfigPath()
        {
            // Base path depends on the OS
            string basePath;

            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                // Windows: %USERPROFILE%/.gemini/antigravity/mcp_config.json
                basePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity");
            }
            else if (Application.platform == RuntimePlatform.OSXEditor)
            {
                // macOS: ~/Library/Application Support/.gemini/antigravity/mcp_config.json
                string homeDir = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
                basePath = Path.Combine(homeDir, "Library", "Application Support", ".gemini", "antigravity");
            }
            else
            {
                // Unsupported platform
                Debug.LogError("Unsupported platform for Google Antigravity MCP config");
                return null;
            }

            // Return the path to the mcp_config.json file
            return Path.Combine(basePath, "mcp_config.json");
        }

        /// <summary>
        /// Gets the path to the GitHub Copilot config file (workspace .vscode/mcp.json)
        /// </summary>
        /// <returns>The path to the GitHub Copilot config file</returns>
        private static string GetGitHubCopilotConfigPath()
        {
            // Default to current Unity project root/.vscode/mcp.json
            string projectRoot = Directory.GetParent(Application.dataPath).FullName;
            string vscodeDir = Path.Combine(projectRoot, ".vscode");
            return Path.Combine(vscodeDir, "mcp.json");
        }

        /// <summary>
        /// Gets the path to the Codex CLI config file based on the current OS
        /// </summary>
        /// <returns>The path to the Codex CLI config file</returns>
        private static string GetCodexCliConfigPath()
        {
            // Codex CLI uses ~/.codex/config.toml on all platforms
            string homeDir;
            
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                // Windows: %USERPROFILE%\.codex\config.toml
                homeDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            }
            else if (Application.platform == RuntimePlatform.OSXEditor)
            {
                // macOS: ~/.codex/config.toml
                homeDir = Environment.GetFolderPath(Environment.SpecialFolder.Personal);
            }
            else
            {
                Debug.LogError("Unsupported platform for Codex CLI config");
                return null;
            }
            
            return Path.Combine(homeDir, ".codex", "config.toml");
        }

        /// <summary>
        /// Gets the path to the OpenCode config file (project-root opencode.json)
        /// </summary>
        /// <returns>The path to the OpenCode config file</returns>
        private static string GetOpenCodeConfigPath()
        {
            // OpenCode uses opencode.json in the Unity project root
            string projectRoot = Directory.GetParent(Application.dataPath).FullName;
            return Path.Combine(projectRoot, "opencode.json");
        }

        /// <summary>
        /// Common method to add MCP configuration to a TOML-based config file
        /// </summary>
        /// <param name="configFilePath">Path to the TOML config file</param>
        /// <param name="productName">Name of the product (for error messages)</param>
        /// <returns>True if successfully added the config, false otherwise</returns>
        private static bool AddToTomlConfigFile(string configFilePath, string productName)
        {
            if (string.IsNullOrEmpty(configFilePath))
            {
                Debug.LogError($"{productName} config file path not found. Please make sure {productName} is installed.");
                return false;
            }

            try
            {
                // Generate fresh MCP config TOML
                string mcpServerConfig = "\n" + GenerateMcpConfigToml();
                
                string directoryPath = Path.GetDirectoryName(configFilePath);
                
                // Check if the config file exists
                if (File.Exists(configFilePath))
                {
                    return TryMergeMcpServersToml(configFilePath, mcpServerConfig, productName);
                }
                else if (Directory.Exists(directoryPath))
                {
                    // Create a new config file
                    File.WriteAllText(configFilePath, mcpServerConfig.TrimStart());
                    return true;
                }
                else
                {
                    // Create directory and file
                    Directory.CreateDirectory(directoryPath);
                    File.WriteAllText(configFilePath, mcpServerConfig.TrimStart());
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"Failed to add MCP configuration to {productName}: {ex.Message}");
            }

            return false;
        }

        /// <summary>
        /// Helper to merge mcp_servers.mcp-unity section into an existing TOML config file.
        /// </summary>
        /// <param name="configFilePath">Path to the existing TOML config file</param>
        /// <param name="mcpServerConfig">The new mcp-unity TOML configuration to merge</param>
        /// <param name="productName">Name of the product (for error messages)</param>
        /// <returns>True if successfully merged, false otherwise</returns>
        private static bool TryMergeMcpServersToml(string configFilePath, string mcpServerConfig, string productName)
        {
            string existingContent = File.ReadAllText(configFilePath);
            
            // Check if mcp-unity is already configured
            if (existingContent.Contains("[mcp_servers.mcp-unity]"))
            {
                // Update existing configuration
                // Find the start of the mcp-unity section
                int startIndex = existingContent.IndexOf("[mcp_servers.mcp-unity]", StringComparison.Ordinal);
                
                // Find the end of this section (next section header or end of file)
                int endIndex = FindNextTomlSectionIndex(existingContent, startIndex + 23);
                
                string newContent = existingContent.Substring(0, startIndex) + 
                                  mcpServerConfig.TrimStart() + 
                                  existingContent.Substring(endIndex);
                File.WriteAllText(configFilePath, newContent);
            }
            else
            {
                // Append the new configuration
                File.AppendAllText(configFilePath, mcpServerConfig);
            }
            
            return true;
        }

        /// <summary>
        /// Finds the index of the next TOML section header starting from the given position.
        /// Returns the length of the content if no next section is found.
        /// </summary>
        /// <param name="content">The TOML content to search</param>
        /// <param name="startPosition">The position to start searching from</param>
        /// <returns>The index of the next section header, or content length if not found</returns>
        private static int FindNextTomlSectionIndex(string content, int startPosition)
        {
            // Look for patterns like [section] or [section.subsection]
            int nextSectionIndex = content.IndexOf("\n[", startPosition, StringComparison.Ordinal);
            
            if (nextSectionIndex == -1)
            {
                // No more sections, return end of content
                return content.Length;
            }
            
            return nextSectionIndex;
        }

        /// <summary>
        /// Runs an npm command (such as install or build) in the specified working directory.
        /// Handles cross-platform compatibility (Windows/macOS/Linux) for invoking npm.
        /// Logs output and errors to the Unity console.
        /// </summary>
        /// <param name="arguments">Arguments to pass to npm (e.g., "install" or "run build").</param>
        /// <param name="workingDirectory">The working directory where the npm command should be executed.</param>
        public static bool RunNpmCommand(string arguments, string workingDirectory)
        {
            ProcessCommandResult result = ExecuteNpmCommand(arguments, workingDirectory);

            if (result.Success)
            {
                Debug.Log($"[MCP Unity] npm {arguments} completed successfully in {workingDirectory}.\n{result.Output}");
                return true;
            }

            Debug.LogError($"[MCP Unity] {result.FailureMessage}");
            return false;
        }

        /// <summary>
        /// Returns the appropriate config JObject for merging MCP server settings,
        /// with special handling for "Claude Code":
        /// - For most products, returns the root config object.
        /// - For "Claude Code", returns the project-specific config under "projects/[projectRoot]".
        /// Creates the projects object and project entry when missing.
        /// </summary>
        private static JObject GetMcpServersConfig(JObject existingConfig, string productName)
        {
            // For most products, use the root config object.
            if (productName != "Claude Code")
            {
                return existingConfig;
            }

            // For Claude Code, use the Unity project root, not the package Server~ path.
            string projectRoot = Directory.GetParent(Application.dataPath).FullName.Replace("\\", "/");

            if (existingConfig["projects"] == null || existingConfig["projects"].Type != JTokenType.Object)
            {
                existingConfig["projects"] = new JObject();
            }

            JObject projects = (JObject)existingConfig["projects"];
            if (projects[projectRoot] == null || projects[projectRoot].Type != JTokenType.Object)
            {
                projects[projectRoot] = new JObject();
            }

            return (JObject)projects[projectRoot];
        }

        /// <summary>
        /// Helper to merge mcpServers from mcpConfig into the existing config file.
        /// </summary>
        private static bool TryMergeMcpServers(string configFilePath, JObject mcpConfig, string productName)
        {
            // Read the existing config
            string existingConfigJson = File.ReadAllText(configFilePath);
            JObject existingConfig = string.IsNullOrEmpty(existingConfigJson) ? new JObject() : JObject.Parse(existingConfigJson);
            JObject mcpServersConfig = GetMcpServersConfig(existingConfig, productName);

            // Merge the mcpServers from our config into the existing config
            if (mcpConfig["mcpServers"] != null && mcpConfig["mcpServers"] is JObject mcpServers)
            {
                // Create mcpServers object if it doesn't exist
                if (mcpServersConfig["mcpServers"] == null)
                {
                    mcpServersConfig["mcpServers"] = new JObject();
                }

                // Add or update the mcp-unity server config
                if (mcpServers["mcp-unity"] != null)
                {
                    ((JObject)mcpServersConfig["mcpServers"])["mcp-unity"] = mcpServers["mcp-unity"];
                }

                if (productName == "Claude Code")
                {
                    EnsureClaudeCodeServerDisabled(mcpServersConfig, "augment");
                }

                // Write the updated config back to the file
                File.WriteAllText(configFilePath, existingConfig.ToString(Formatting.Indented));
                return true;
            }

            return false;
        }

        private static void EnsureClaudeCodeServerDisabled(JObject projectConfig, string serverName)
        {
            if (projectConfig["disabledMcpServers"] == null || projectConfig["disabledMcpServers"].Type != JTokenType.Array)
            {
                projectConfig["disabledMcpServers"] = new JArray();
            }

            JArray disabledServers = (JArray)projectConfig["disabledMcpServers"];
            bool alreadyDisabled = disabledServers.Any(token => string.Equals((string)token, serverName, StringComparison.Ordinal));
            if (!alreadyDisabled)
            {
                disabledServers.Add(serverName);
            }
        }

        /// <summary>
        /// Adds MCP configuration to an OpenCode config file.
        /// OpenCode uses a different JSON schema: "mcp" key instead of "mcpServers", and "command" as an array.
        /// </summary>
        private static bool AddToOpenCodeConfigFile(string configFilePath, string productName)
        {
            if (string.IsNullOrEmpty(configFilePath))
            {
                Debug.LogError($"{productName} config file path could not be determined.");
                return false;
            }

            try
            {
                string openCodeJson = GenerateOpenCodeConfigJson();

                if (File.Exists(configFilePath))
                {
                    return TryMergeOpenCodeConfig(configFilePath, openCodeJson, productName);
                }
                else
                {
                    // Project root always exists, so create the file directly
                    File.WriteAllText(configFilePath, openCodeJson);
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"Failed to add MCP configuration to {productName}: {ex}");
            }

            return false;
        }

        /// <summary>
        /// Merges the mcp-unity entry into an existing OpenCode config file,
        /// preserving all other settings and MCP server entries.
        /// </summary>
        private static bool TryMergeOpenCodeConfig(string configFilePath, string openCodeJson, string productName)
        {
            string existingJson = File.ReadAllText(configFilePath);
            JObject existingConfig = string.IsNullOrEmpty(existingJson) ? new JObject() : JObject.Parse(existingJson);
            JObject newConfig = JObject.Parse(openCodeJson);

            // Ensure "mcp" object exists
            if (existingConfig["mcp"] == null)
            {
                existingConfig["mcp"] = new JObject();
            }

            // Add or update the mcp-unity server config under "mcp"
            JToken mcpUnityEntry = newConfig["mcp"]?["mcp-unity"];
            if (mcpUnityEntry != null)
            {
                ((JObject)existingConfig["mcp"])["mcp-unity"] = mcpUnityEntry;
            }

            // Preserve or set the $schema
            if (existingConfig["$schema"] == null && newConfig["$schema"] != null)
            {
                // Insert $schema at the beginning by rebuilding
                var ordered = new JObject { ["$schema"] = newConfig["$schema"] };
                foreach (var prop in existingConfig.Properties())
                {
                    ordered[prop.Name] = prop.Value;
                }
                existingConfig = ordered;
            }

            File.WriteAllText(configFilePath, existingConfig.ToString(Formatting.Indented));
            return true;
        }

        /// <summary>
        /// Detects if the current Unity Editor instance is a Multiplayer Play Mode clone (additional editor).
        /// Uses multiple detection methods in order of reliability:
        /// 1. Command line arguments (-name Player2/3/4 indicates clone)
        /// 2. Reflection on CurrentPlayer.IsMainEditor property
        /// 3. Library path heuristics
        /// Returns false if not a clone or detection fails (allowing normal operation).
        /// </summary>
        /// <returns>True if running as a clone instance, false if main editor or detection fails</returns>
        public static bool IsMultiplayerPlayModeClone()
        {
            // Return cached result if available
            if (_isMultiplayerPlayModeClone.HasValue)
            {
                return _isMultiplayerPlayModeClone.Value;
            }

            try
            {
                // Method 1: Check command line arguments (most reliable)
                // Unity MPPM passes "-name PlayerX" where X > 1 for clones
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length - 1; i++)
                {
                    if (args[i] == "-name" || args[i] == "--name")
                    {
                        string playerName = args[i + 1];
                        // Player1 is the main editor, Player2/3/4 are clones
                        if (playerName.StartsWith("Player") && playerName != "Player1")
                        {
                            _isMultiplayerPlayModeClone = true;
                            return true;
                        }
                        // Found -name argument but it's Player1 (main editor)
                        if (playerName == "Player1")
                        {
                            _isMultiplayerPlayModeClone = false;
                            return false;
                        }
                    }
                }

                // Method 2: Check for MPPM-specific command line flags
                foreach (string arg in args)
                {
                    // Check for clone-specific flags that Unity might pass
                    if (arg.Contains("mppm") && arg.Contains("clone"))
                    {
                        _isMultiplayerPlayModeClone = true;
                        return true;
                    }
                }

                // Method 3: Try reflection on CurrentPlayer.IsMainEditor (MPPM 1.4+)
                Assembly mppmAssembly = null;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    string assemblyName = assembly.GetName().Name;
                    if (assemblyName == "Unity.Multiplayer.Playmode" || 
                        assemblyName == "Unity.Multiplayer.Playmode.Editor")
                    {
                        mppmAssembly = assembly;
                        break;
                    }
                }

                if (mppmAssembly != null)
                {
                    // Try to find CurrentPlayer class
                    Type currentPlayerType = mppmAssembly.GetType("Unity.Multiplayer.Playmode.CurrentPlayer");
                    if (currentPlayerType != null)
                    {
                        // Try IsMainEditor property
                        PropertyInfo isMainEditorProperty = currentPlayerType.GetProperty(
                            "IsMainEditor", 
                            BindingFlags.Public | BindingFlags.Static);
                        
                        if (isMainEditorProperty != null)
                        {
                            bool isMainEditor = (bool)isMainEditorProperty.GetValue(null);
                            _isMultiplayerPlayModeClone = !isMainEditor;
                            return !isMainEditor;
                        }
                    }
                }

                // Method 4: Check if Unity's Library path indicates a VP (Virtual Player) subfolder
                // Clone instances may use a modified library path
                string libraryPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Library"));
                if (IsVirtualPlayerLibraryPath(libraryPath))
                {
                    // Looks like we're in a virtual player's library folder
                    _isMultiplayerPlayModeClone = true;
                    return true;
                }

                // Default: not a clone (or couldn't detect MPPM)
                _isMultiplayerPlayModeClone = false;
                return false;
            }
            catch (Exception ex)
            {
                // On any error, assume not a clone to avoid breaking functionality
                Debug.LogWarning($"[MCP Unity] Error detecting Multiplayer Play Mode clone status: {ex.Message}");
                _isMultiplayerPlayModeClone = false;
                return false;
            }
        }

        /// <summary>
        /// Returns true when the path contains a "Library" segment followed by a "VP" segment.
        /// This avoids false positives from names like "MVP" or "CountyLibraryApp".
        /// </summary>
        private static bool IsVirtualPlayerLibraryPath(string libraryPath)
        {
            if (string.IsNullOrEmpty(libraryPath))
            {
                return false;
            }

            string normalizedPath = libraryPath.Replace('\\', '/');
            string[] segments = normalizedPath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);

            int libraryIndex = -1;
            for (int i = 0; i < segments.Length; i++)
            {
                if (string.Equals(segments[i], "Library", StringComparison.OrdinalIgnoreCase))
                {
                    libraryIndex = i;
                    break;
                }
            }

            if (libraryIndex < 0)
            {
                return false;
            }

            for (int i = libraryIndex + 1; i < segments.Length; i++)
            {
                if (string.Equals(segments[i], "VP", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Resets the cached Multiplayer Play Mode clone detection result.
        /// Useful for testing or when the state might have changed.
        /// </summary>
        public static void ResetMultiplayerPlayModeCloneCache()
        {
            _isMultiplayerPlayModeClone = null;
        }
    }
}
