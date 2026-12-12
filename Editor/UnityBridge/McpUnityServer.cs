using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using UnityEditor;
using UnityEngine;
using McpUnity.Tools;
using McpUnity.Resources;
using McpUnity.Services;
using McpUnity.Utils;
using WebSocketSharp.Net;
using WebSocketSharp.Server;
using System.IO;
using System.Net.Sockets;
using System.Threading.Tasks;
using UnityEditor.Callbacks;

namespace McpUnity.Unity
{
    /// <summary>
    /// Custom WebSocket close codes for Unity-specific events.
    /// Range 4000-4999 is reserved for application use.
    /// </summary>
    public static class UnityCloseCode
    {
        /// <summary>
        /// Unity is entering Play mode - clients should use fast polling instead of backoff
        /// </summary>
        public const ushort PlayMode = 4001;
    }

    /// <summary>
    /// MCP Unity Server to communicate Node.js MCP server.
    /// Uses WebSockets to communicate with Node.js.
    /// </summary>
    [InitializeOnLoad]
    public class McpUnityServer : IDisposable
    {
        private static McpUnityServer _instance;

        private readonly Dictionary<string, McpToolBase> _tools = new Dictionary<string, McpToolBase>();
        private readonly Dictionary<string, McpResourceBase> _resources = new Dictionary<string, McpResourceBase>();

        private WebSocketServer _webSocketServer;
        private CancellationTokenSource _cts;
        private TestRunnerService _testRunnerService;
        private ConsoleLogsService _consoleLogsService;
        private bool _isInstallingServer;
        private const int DelayedStartMaxAttempts = 10;
        private static readonly double[] DelayedStartRetryDelaySeconds = { 0.25d, 0.5d, 1d, 2d, 3d, 5d };
        private bool _delayedStartScheduled;
        private bool _delayedStartRequiresAutoStart;
        private int _delayedStartAttempt;
        private double _delayedStartEarliestTime;
        private int _connectionGeneration;
        private int _activeConnectionGeneration;
        private CancellationTokenSource _livenessProbeCancellation;

        private enum StartServerResult { Started, AlreadyListening, Skipped, AddressAlreadyInUse, Failed }

        public bool HasScheduledStart => _delayedStartScheduled;

        public string StartupIssue { get; private set; }
        public bool IsInstallingServer => _isInstallingServer;
        
        /// <summary>
        /// Called after every domain reload
        /// </summary>
        [DidReloadScripts]
        private static void AfterReload()
        {
            // Skip initialization in batch mode (Unity Cloud Build, CI, headless builds)
            // This prevents npm commands from hanging the build process
            if (Application.isBatchMode)
            {
                return;
            }
            
            // Ensure Instance is created and hooks are set up after initial domain load
            var currentInstance = Instance;
        }
        
        /// <summary>
        /// Singleton instance accessor. Returns null in batch mode.
        /// </summary>
        public static McpUnityServer Instance
        {
            get
            {
                // Don't create instance in batch mode to avoid hanging builds
                if (Application.isBatchMode)
                {
                    return null;
                }
                
                if (_instance == null)
                {
                    _instance = new McpUnityServer();
                }
                return _instance;
            }
        }

        /// <summary>
        /// Current Listening state
        /// </summary>
        public bool IsListening => _webSocketServer?.IsListening ?? false;

        /// <summary>
        /// Thread-safe dictionary of connected clients with this server.
        /// WebSocketSharp dispatches OnOpen/OnClose on thread pool threads,
        /// so concurrent access must be safe.
        /// </summary>
        public ConcurrentDictionary<string, string> Clients { get; } = new ConcurrentDictionary<string, string>();

        /// <summary>
        /// Private constructor to enforce singleton pattern
        /// </summary>
        private McpUnityServer()
        {
            // Skip all initialization in batch mode (Unity Cloud Build, CI, headless builds)
            // The npm install/build commands can hang indefinitely without node.js available
            if (Application.isBatchMode)
            {
                McpLogger.LogInfo("MCP Unity server disabled: Running in batch mode (Unity Cloud Build or CI)");
                return;
            }
            
            EditorApplication.quitting -= OnEditorQuitting; // Prevent multiple subscriptions on domain reload
            EditorApplication.quitting += OnEditorQuitting;

            AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;

            AssemblyReloadEvents.afterAssemblyReload -= OnAfterAssemblyReload;
            AssemblyReloadEvents.afterAssemblyReload += OnAfterAssemblyReload;

            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;

            EnsureServerReady();
            InitializeServices();
            RegisterResources();
            RegisterTools();

            // Initial start if auto-start is enabled and not recovering from a reload where it was off
            if (McpUnitySettings.Instance.AutoStartServer)
            {
                ScheduleStartServer(true);
            }
        }

        private void EnsureServerReady()
        {
            string serverPath = McpUtils.GetServerPath();

            if (McpUtils.NeedsServerInstall(serverPath))
            {
                StartBackgroundInstallIfNeeded(serverPath);
                if (_isInstallingServer)
                {
                    StartupIssue = McpUtils.GetServerStartupIssue(serverPath, canAutoInstall: true, installInProgress: true);
                    return;
                }
            }

            RefreshStartupIssue();
        }

        private void RefreshStartupIssue()
        {
            StartupIssue = McpUtils.GetServerStartupIssue(McpUtils.GetServerPath(), canAutoInstall: _isInstallingServer, installInProgress: _isInstallingServer);

            if (!string.IsNullOrEmpty(StartupIssue))
            {
                McpLogger.LogWarning(StartupIssue);
            }
        }

        private void StartBackgroundInstallIfNeeded(string serverPath)
        {
            if (_isInstallingServer || !McpUtils.NeedsServerInstall(serverPath))
            {
                return;
            }

            _isInstallingServer = true;
            McpLogger.LogInfo("MCP Unity server is missing dependencies or build output. Starting background install.");

            Task.Run(() => InstallServerInternal(serverPath)).ContinueWith(task =>
            {
                McpMainThreadDispatcher.Enqueue(() =>
                {
                    _isInstallingServer = false;

                    if (task.IsFaulted)
                    {
                        Exception ex = task.Exception?.GetBaseException();
                        McpLogger.LogError($"Background MCP Unity server install failed: {ex?.Message}");
                    }
                    else if (task.Result.Success)
                    {
                        McpLogger.LogInfo("Background MCP Unity server install completed successfully.");
                    }
                    else if (!string.IsNullOrEmpty(task.Result.ErrorMessage))
                    {
                        McpLogger.LogError(task.Result.ErrorMessage);
                    }

                    RefreshStartupIssue();
                });
            });
        }

        private struct InstallServerResult
        {
            public bool Success;
            public string ErrorMessage;
        }

        private InstallServerResult InstallServerInternal(string serverPath)
        {
            if (string.IsNullOrEmpty(serverPath) || !Directory.Exists(serverPath))
            {
                return new InstallServerResult
                {
                    Success = false,
                    ErrorMessage = $"Server path not found or invalid: {serverPath}. Make sure that MCP Node.js server is installed."
                };
            }

            if (!McpUtils.ValidateServerPath(serverPath))
            {
                return new InstallServerResult
                {
                    Success = false,
                    ErrorMessage = "Server path validation failed. See previous errors for details."
                };
            }

            if (!Directory.Exists(Path.Combine(serverPath, "node_modules")))
            {
                McpUtils.ProcessCommandResult installResult = McpUtils.ExecuteNpmCommand("install", serverPath);
                if (!installResult.Success)
                {
                    return new InstallServerResult
                    {
                        Success = false,
                        ErrorMessage = $"[MCP Unity] {installResult.FailureMessage}"
                    };
                }
            }

            if (!File.Exists(Path.Combine(serverPath, "build", "index.js")))
            {
                McpUtils.ProcessCommandResult buildResult = McpUtils.ExecuteNpmCommand("run build", serverPath);
                if (!buildResult.Success)
                {
                    return new InstallServerResult
                    {
                        Success = false,
                        ErrorMessage = $"[MCP Unity] {buildResult.FailureMessage}"
                    };
                }
            }

            return new InstallServerResult { Success = true };
        }

        /// <summary>
        /// Disposes the McpUnityServer instance, stopping the WebSocket server and unsubscribing from Unity Editor events.
        /// This method ensures proper cleanup of resources and prevents memory leaks or unexpected behavior during domain reloads or editor shutdown.
        /// </summary>
        public void Dispose()
        {
            StopServer();

            EditorApplication.quitting -= OnEditorQuitting;
            AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeAssemblyReload;
            AssemblyReloadEvents.afterAssemblyReload -= OnAfterAssemblyReload;
            EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;

            GC.SuppressFinalize(this);
        }
        
        /// <summary>
        /// Start the WebSocket Server to communicate with Node.js
        /// </summary>
        public void StartServer()
        {
            CancelScheduledStart();
            ScheduleStartServer(false);
        }

        public void RestartServer()
        {
            StopServer();
            ScheduleStartServer(false);
        }

        internal bool ShouldTrackClient(int connectionGeneration)
        {
            return connectionGeneration == Volatile.Read(ref _activeConnectionGeneration) && IsListening;
        }

        private StartServerResult StartServerInternal(bool finalAttempt)
        {
            // Skip starting server if this is a Multiplayer Play Mode clone instance
            // Only the main editor should run the WebSocket server to avoid port conflicts
            if (McpUtils.IsMultiplayerPlayModeClone())
            {
                McpLogger.LogInfo("Server startup skipped: Running as Multiplayer Play Mode clone instance. Only the main editor runs the MCP server.");
                return StartServerResult.Skipped;
            }

            if (IsListening)
            {
                McpLogger.LogInfo($"Server start requested, but already listening on port {McpUnitySettings.Instance.Port}.");
                return StartServerResult.AlreadyListening;
            }

            if (_webSocketServer != null)
                StopServer();
            WebSocketServer candidate = null;
            try
            {
                string token = McpUnityAuthentication.GetOrCreateToken();
                int generation = Interlocked.Increment(ref _connectionGeneration);
                var host = McpUnitySettings.Instance.AllowRemoteConnections ? "0.0.0.0" : "localhost";
                candidate = new WebSocketServer($"ws://{host}:{McpUnitySettings.Instance.Port}");
                ConfigureWebSocketSecurity(candidate, token);
                // websocket-sharp diagnostics can include handshake headers/credentials.
                candidate.Log.Output = (data, path) => { };
                candidate.AddWebSocketService("/McpUnity", () => new McpUnitySocketHandler(this, generation));
                candidate.Start();
                _webSocketServer = candidate;
                Volatile.Write(ref _activeConnectionGeneration, generation);
                McpLogger.LogInfo($"WebSocket server started successfully on {host}:{McpUnitySettings.Instance.Port}.");
                _livenessProbeCancellation?.Cancel();
                _livenessProbeCancellation = new CancellationTokenSource();
                VerifyServerIsActuallyServing(host, McpUnitySettings.Instance.Port, generation, _livenessProbeCancellation.Token);
                return StartServerResult.Started;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                CleanupFailedStart(candidate);
                string message = $"MCP bridge port {McpUnitySettings.Instance.Port} is already in use.";
                if (finalAttempt) McpLogger.LogError(message);
                else McpLogger.LogWarning(message + " Retrying after socket cleanup.");
                return StartServerResult.AddressAlreadyInUse;
            }
            catch (Exception ex)
            {
                CleanupFailedStart(candidate);
                McpLogger.LogError($"Failed to start authenticated MCP bridge ({ex.GetType().Name}). Check token file access/format and port availability.");
                return StartServerResult.Failed;
            }
        }

        private static void ConfigureWebSocketSecurity(WebSocketServer server, string token)
        {
            if (server == null) throw new ArgumentNullException(nameof(server));
            if (!McpUnityAuthentication.IsValidToken(token))
                throw new InvalidDataException("Cannot start the MCP bridge with an invalid token.");
            server.AuthenticationSchemes = AuthenticationSchemes.Basic;
            server.Realm = McpUnityAuthentication.Realm;
            server.UserCredentialsFinder = identity =>
                identity != null && string.Equals(identity.Name, McpUnityAuthentication.Username, StringComparison.Ordinal)
                    ? new NetworkCredential(McpUnityAuthentication.Username, token)
                    : null;
        }

        private static double GetDelayedStartDelaySeconds(int attempt)
        {
            return DelayedStartRetryDelaySeconds[Math.Min(Math.Max(attempt, 1) - 1, DelayedStartRetryDelaySeconds.Length - 1)];
        }

        private void ScheduleStartServer(bool requireAutoStart, int attempt = 1)
        {
            if (_delayedStartScheduled)
            {
                _delayedStartRequiresAutoStart &= requireAutoStart;
                return;
            }
            _delayedStartScheduled = true;
            _delayedStartRequiresAutoStart = requireAutoStart;
            _delayedStartAttempt = Math.Min(Math.Max(attempt, 1), DelayedStartMaxAttempts);
            _delayedStartEarliestTime = EditorApplication.timeSinceStartup + GetDelayedStartDelaySeconds(_delayedStartAttempt);
            EditorApplication.update += RunScheduledStart;
        }

        private void CancelScheduledStart()
        {
            EditorApplication.update -= RunScheduledStart;
            _delayedStartScheduled = false;
            _delayedStartRequiresAutoStart = false;
            _delayedStartAttempt = 0;
        }

        private void RunScheduledStart()
        {
            if (!_delayedStartScheduled || EditorApplication.timeSinceStartup < _delayedStartEarliestTime) return;
            bool requireAutoStart = _delayedStartRequiresAutoStart;
            int attempt = _delayedStartAttempt;
            CancelScheduledStart();
            if (Application.isBatchMode || _instance != this || (requireAutoStart && !McpUnitySettings.Instance.AutoStartServer))
                return;
            bool finalAttempt = attempt >= DelayedStartMaxAttempts;
            if (StartServerInternal(finalAttempt) == StartServerResult.AddressAlreadyInUse && !finalAttempt)
                ScheduleStartServer(requireAutoStart, attempt + 1);
        }

        private void CleanupFailedStart(WebSocketServer candidate)
        {
            Volatile.Write(ref _activeConnectionGeneration, 0);
            try { candidate?.Stop(); }
            catch (Exception ex) { McpLogger.LogWarning($"MCP failed-start cleanup: {ex.GetType().Name}."); }
            finally
            {
                _webSocketServer = null;
                Clients.Clear();
            }
        }

        // A bind is not proof of a serviced socket. Probe a non-service path without credentials,
        // off the main thread. Only an accepted connection held open in silence is diagnosed.
        private void VerifyServerIsActuallyServing(string host, int port, int generation, CancellationToken cancellation)
        {
            var probe = new Thread(() =>
            {
                bool IsCurrent() => !cancellation.IsCancellationRequested
                    && Volatile.Read(ref _activeConnectionGeneration) == generation;
                try
                {
                    if (cancellation.WaitHandle.WaitOne(250)) return;
                    string probeHost = host == "0.0.0.0" ? "localhost" : host;
                    foreach (var address in System.Net.Dns.GetHostAddresses(probeHost))
                    {
                        if (!IsCurrent()) return;
                        using (var client = new TcpClient(address.AddressFamily))
                        {
                            try
                            {
                                if (!client.ConnectAsync(address, port).Wait(2000, cancellation)) continue;
                            }
                            catch (OperationCanceledException) { return; }
                            catch { continue; }
                            var stream = client.GetStream();
                            stream.ReadTimeout = 2000;
                            stream.WriteTimeout = 2000;
                            byte[] request = System.Text.Encoding.ASCII.GetBytes(
                                "GET /__mcp_liveness__ HTTP/1.1\r\n" +
                                $"Host: {probeHost}:{port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                                "Sec-WebSocket-Key: AAAAAAAAAAAAAAAAAAAAAA==\r\nSec-WebSocket-Version: 13\r\n\r\n");
                            stream.Write(request, 0, request.Length);
                            try { stream.Read(new byte[64], 0, 64); }
                            catch (IOException ex)
                            {
                                if ((ex.InnerException as SocketException)?.SocketErrorCode == SocketError.TimedOut && IsCurrent())
                                    McpMainThreadDispatcher.Enqueue(() =>
                                    {
                                        if (IsCurrent())
                                            McpLogger.LogError($"MCP bridge port {port} accepted TCP but did not answer within 2s. Clients may be unable to connect.");
                                    });
                            }
                            return;
                        }
                    }
                }
                catch (Exception)
                {
                    // Shutdown, DNS and connection errors are ambiguous, not proof of a dead listener.
                }
            });
            probe.IsBackground = true;
            probe.Name = "McpUnity Liveness Probe";
            probe.Start();
        }
        
        /// <summary>
        /// Stop the WebSocket server
        /// </summary>
        /// <param name="closeCode">Optional custom close code to send to clients before stopping</param>
        /// <param name="closeReason">Optional reason message for the close</param>
        public void StopServer(ushort? closeCode = null, string closeReason = null)
        {
            CancelScheduledStart();
            Volatile.Write(ref _activeConnectionGeneration, 0);
            // Do not dispose here: the probe can still be waiting on this token.
            _livenessProbeCancellation?.Cancel();
            if (_webSocketServer == null)
            {
                Clients.Clear();
                return;
            }

            try
            {
                // Close sessions explicitly before tearing down the listener.
                CloseAllClients(closeCode ?? 1000, closeReason ?? "Server stopping");

                _webSocketServer?.Stop();

                McpLogger.LogInfo("WebSocket server stopped");
            }
            catch (Exception ex)
            {
                McpLogger.LogError($"Error during WebSocketServer.Stop() ({ex.GetType().Name}).");
            }
            finally
            {
                _webSocketServer = null;
                Clients.Clear();
                McpLogger.LogInfo("WebSocket server stopped and resources cleaned up.");
            }
        }

        /// <summary>
        /// Close all connected clients with a specific close code
        /// </summary>
        /// <param name="closeCode">WebSocket close code (4000-4999 for application use)</param>
        /// <param name="reason">Reason message for the close</param>
        private void CloseAllClients(ushort closeCode, string reason)
        {
            if (_webSocketServer == null)
            {
                return;
            }

            try
            {
                var service = _webSocketServer.WebSocketServices["/McpUnity"];
                if (service?.Sessions != null)
                {
                    // Get all active session IDs and close each with the custom code
                    var sessionIds = new List<string>(service.Sessions.IDs);
                    foreach (var sessionId in sessionIds)
                    {
                        service.Sessions.CloseSession(sessionId, closeCode, reason);
                    }
                    McpLogger.LogInfo($"Closed {sessionIds.Count} client connection(s) with code {closeCode}: {reason}");
                }
            }
            catch (Exception ex)
            {
                McpLogger.LogError($"Error closing client connections ({ex.GetType().Name}).");
            }
        }
        
        /// <summary>
        /// Try to get a tool by name
        /// </summary>
        public bool TryGetTool(string name, out McpToolBase tool)
        {
            return _tools.TryGetValue(name, out tool);
        }
        
        /// <summary>
        /// Try to get a resource by name
        /// </summary>
        public bool TryGetResource(string name, out McpResourceBase resource)
        {
            return _resources.TryGetValue(name, out resource);
        }

        /// <summary>
        /// Installs the MCP Node.js server by running 'npm install' and 'npm run build'
        /// in the server directory if 'node_modules' or 'build' folders are missing.
        /// </summary>
        public bool InstallServer()
        {
            string serverPath = McpUtils.GetServerPath();
            InstallServerResult result = InstallServerInternal(serverPath);
            if (!result.Success && !string.IsNullOrEmpty(result.ErrorMessage))
            {
                McpLogger.LogError(result.ErrorMessage);
            }

            RefreshStartupIssue();
            return result.Success && string.IsNullOrEmpty(StartupIssue);
        }
        
        /// <summary>
        /// Register all available tools
        /// </summary>
        private void RegisterTools()
        {
            // Register MenuItemTool
            MenuItemTool menuItemTool = new MenuItemTool();
            _tools.Add(menuItemTool.Name, menuItemTool);
            
            // Register SelectGameObjectTool
            SelectGameObjectTool selectGameObjectTool = new SelectGameObjectTool();
            _tools.Add(selectGameObjectTool.Name, selectGameObjectTool);

            // Register UpdateGameObjectTool
            UpdateGameObjectTool updateGameObjectTool = new UpdateGameObjectTool();
            _tools.Add(updateGameObjectTool.Name, updateGameObjectTool);
            
            // Register PackageManagerTool
            AddPackageTool addPackageTool = new AddPackageTool();
            _tools.Add(addPackageTool.Name, addPackageTool);
            
            // Register RunTestsTool
            RunTestsTool runTestsTool = new RunTestsTool(_testRunnerService);
            _tools.Add(runTestsTool.Name, runTestsTool);
            
            // Register SendConsoleLogTool
            SendConsoleLogTool sendConsoleLogTool = new SendConsoleLogTool();
            _tools.Add(sendConsoleLogTool.Name, sendConsoleLogTool);
            
            // Register UpdateComponentTool
            UpdateComponentTool updateComponentTool = new UpdateComponentTool();
            _tools.Add(updateComponentTool.Name, updateComponentTool);
            
            // Register AddAssetToSceneTool
            AddAssetToSceneTool addAssetToSceneTool = new AddAssetToSceneTool();
            _tools.Add(addAssetToSceneTool.Name, addAssetToSceneTool);
            
            // Register CreatePrefabTool
            CreatePrefabTool createPrefabTool = new CreatePrefabTool();
            _tools.Add(createPrefabTool.Name, createPrefabTool);

            // Register CreateSceneTool
            CreateSceneTool createSceneTool = new CreateSceneTool();
            _tools.Add(createSceneTool.Name, createSceneTool);

            // Register DeleteSceneTool
            DeleteSceneTool deleteSceneTool = new DeleteSceneTool();
            _tools.Add(deleteSceneTool.Name, deleteSceneTool);

            // Register LoadSceneTool
            LoadSceneTool loadSceneTool = new LoadSceneTool();
            _tools.Add(loadSceneTool.Name, loadSceneTool);

            // Register SaveSceneTool
            SaveSceneTool saveSceneTool = new SaveSceneTool();
            _tools.Add(saveSceneTool.Name, saveSceneTool);

            // Register GetSceneInfoTool
            GetSceneInfoTool getSceneInfoTool = new GetSceneInfoTool();
            _tools.Add(getSceneInfoTool.Name, getSceneInfoTool);

            // Register UnloadSceneTool
            UnloadSceneTool unloadSceneTool = new UnloadSceneTool();
            _tools.Add(unloadSceneTool.Name, unloadSceneTool);

            // Register RecompileScriptsTool
            RecompileScriptsTool recompileScriptsTool = new RecompileScriptsTool();
            _tools.Add(recompileScriptsTool.Name, recompileScriptsTool);
            
            // Register GetGameObjectTool
            GetGameObjectTool getGameObjectTool = new GetGameObjectTool();
            _tools.Add(getGameObjectTool.Name, getGameObjectTool);

            // Register GetSelectionTool
            GetSelectionTool getSelectionTool = new GetSelectionTool();
            _tools.Add(getSelectionTool.Name, getSelectionTool);

            // Register GetHierarchyTool (wraps GetScenesHierarchyResource)
            GetHierarchyTool getHierarchyTool = new GetHierarchyTool(
                (GetScenesHierarchyResource)_resources["get_scenes_hierarchy"]);
            _tools.Add(getHierarchyTool.Name, getHierarchyTool);

            // Register GetMenuItemsTool (wraps GetMenuItemsResource)
            GetMenuItemsTool getMenuItemsTool = new GetMenuItemsTool(
                (GetMenuItemsResource)_resources["get_menu_items"]);
            _tools.Add(getMenuItemsTool.Name, getMenuItemsTool);

            // Register DuplicateGameObjectTool
            DuplicateGameObjectTool duplicateGameObjectTool = new DuplicateGameObjectTool();
            _tools.Add(duplicateGameObjectTool.Name, duplicateGameObjectTool);

            // Register DeleteGameObjectTool
            DeleteGameObjectTool deleteGameObjectTool = new DeleteGameObjectTool();
            _tools.Add(deleteGameObjectTool.Name, deleteGameObjectTool);

            // Register ReparentGameObjectTool
            ReparentGameObjectTool reparentGameObjectTool = new ReparentGameObjectTool();
            _tools.Add(reparentGameObjectTool.Name, reparentGameObjectTool);

            // Register Transform Tools
            MoveGameObjectTool moveGameObjectTool = new MoveGameObjectTool();
            _tools.Add(moveGameObjectTool.Name, moveGameObjectTool);

            RotateGameObjectTool rotateGameObjectTool = new RotateGameObjectTool();
            _tools.Add(rotateGameObjectTool.Name, rotateGameObjectTool);

            ScaleGameObjectTool scaleGameObjectTool = new ScaleGameObjectTool();
            _tools.Add(scaleGameObjectTool.Name, scaleGameObjectTool);

            SetTransformTool setTransformTool = new SetTransformTool();
            _tools.Add(setTransformTool.Name, setTransformTool);

            // Register Material Tools
            CreateMaterialTool createMaterialTool = new CreateMaterialTool();
            _tools.Add(createMaterialTool.Name, createMaterialTool);

            AssignMaterialTool assignMaterialTool = new AssignMaterialTool();
            _tools.Add(assignMaterialTool.Name, assignMaterialTool);

            ModifyMaterialTool modifyMaterialTool = new ModifyMaterialTool();
            _tools.Add(modifyMaterialTool.Name, modifyMaterialTool);

            GetMaterialInfoTool getMaterialInfoTool = new GetMaterialInfoTool();
            _tools.Add(getMaterialInfoTool.Name, getMaterialInfoTool);

            // Register CreatePrimitiveTool
            CreatePrimitiveTool createPrimitiveTool = new CreatePrimitiveTool();
            _tools.Add(createPrimitiveTool.Name, createPrimitiveTool);

            // Register CreateTagTool
            CreateTagTool createTagTool = new CreateTagTool();
            _tools.Add(createTagTool.Name, createTagTool);

            // Register RemoveComponentTool
            RemoveComponentTool removeComponentTool = new RemoveComponentTool();
            _tools.Add(removeComponentTool.Name, removeComponentTool);

            // Register SetRectTransformTool
            SetRectTransformTool setRectTransformTool = new SetRectTransformTool();
            _tools.Add(setRectTransformTool.Name, setRectTransformTool);

            // Register SaveAsPrefabTool
            SaveAsPrefabTool saveAsPrefabTool = new SaveAsPrefabTool();
            _tools.Add(saveAsPrefabTool.Name, saveAsPrefabTool);

            // Register CreateScriptableObjectTool
            CreateScriptableObjectTool createScriptableObjectTool = new CreateScriptableObjectTool();
            _tools.Add(createScriptableObjectTool.Name, createScriptableObjectTool);

            // Register GetScriptableObjectTool
            GetScriptableObjectTool getScriptableObjectTool = new GetScriptableObjectTool();
            _tools.Add(getScriptableObjectTool.Name, getScriptableObjectTool);

            // Register UpdateScriptableObjectTool
            UpdateScriptableObjectTool updateScriptableObjectTool = new UpdateScriptableObjectTool();
            _tools.Add(updateScriptableObjectTool.Name, updateScriptableObjectTool);

            // Register Asset Management Tools
            MoveAssetTool moveAssetTool = new MoveAssetTool();
            _tools.Add(moveAssetTool.Name, moveAssetTool);

            RenameAssetTool renameAssetTool = new RenameAssetTool();
            _tools.Add(renameAssetTool.Name, renameAssetTool);

            CopyAssetTool copyAssetTool = new CopyAssetTool();
            _tools.Add(copyAssetTool.Name, copyAssetTool);

            DeleteAssetTool deleteAssetTool = new DeleteAssetTool();
            _tools.Add(deleteAssetTool.Name, deleteAssetTool);

            // Register Import Settings Tools
            GetImportSettingsTool getImportSettingsTool = new GetImportSettingsTool();
            _tools.Add(getImportSettingsTool.Name, getImportSettingsTool);

            UpdateImportSettingsTool updateImportSettingsTool = new UpdateImportSettingsTool();
            _tools.Add(updateImportSettingsTool.Name, updateImportSettingsTool);

            // Register SetupAnimationClipTool
            SetupAnimationClipTool setupAnimationClipTool = new SetupAnimationClipTool();
            _tools.Add(setupAnimationClipTool.Name, setupAnimationClipTool);

            // Register SetupAnimatorControllerTool
            SetupAnimatorControllerTool setupAnimatorControllerTool = new SetupAnimatorControllerTool();
            _tools.Add(setupAnimatorControllerTool.Name, setupAnimatorControllerTool);

            // Register GetAnimatorInfoTool
            GetAnimatorInfoTool getAnimatorInfoTool = new GetAnimatorInfoTool();
            _tools.Add(getAnimatorInfoTool.Name, getAnimatorInfoTool);

            // Register FindGameObjectsTool
            FindGameObjectsTool findGameObjectsTool = new FindGameObjectsTool();
            _tools.Add(findGameObjectsTool.Name, findGameObjectsTool);

            // Register Prefab Tools
            GetPrefabInfoTool getPrefabInfoTool = new GetPrefabInfoTool();
            _tools.Add(getPrefabInfoTool.Name, getPrefabInfoTool);

            ModifyPrefabTool modifyPrefabTool = new ModifyPrefabTool(this);
            _tools.Add(modifyPrefabTool.Name, modifyPrefabTool);

            // Register ControlEditorTool
            ControlEditorTool controlEditorTool = new ControlEditorTool();
            _tools.Add(controlEditorTool.Name, controlEditorTool);

            // Register GetEditorStateTool
            GetEditorStateTool getEditorStateTool = new GetEditorStateTool();
            _tools.Add(getEditorStateTool.Name, getEditorStateTool);

            // Register CollectProjectAssetsTool
            CollectProjectAssetsTool collectProjectAssetsTool = new CollectProjectAssetsTool();
            _tools.Add(collectProjectAssetsTool.Name, collectProjectAssetsTool);

            // Register BatchExecuteTool (must be registered last as it needs access to other tools)
            BatchExecuteTool batchExecuteTool = new BatchExecuteTool(this);
            _tools.Add(batchExecuteTool.Name, batchExecuteTool);
        }
        
        /// <summary>
        /// Register all available resources
        /// </summary>
        private void RegisterResources()
        {
            // Register GetMenuItemsResource
            GetMenuItemsResource getMenuItemsResource = new GetMenuItemsResource();
            _resources.Add(getMenuItemsResource.Name, getMenuItemsResource);
            
            // Register GetConsoleLogsResource
            GetConsoleLogsResource getConsoleLogsResource = new GetConsoleLogsResource(_consoleLogsService);
            _resources.Add(getConsoleLogsResource.Name, getConsoleLogsResource);
            
            // Register GetScenesHierarchyResource
            GetScenesHierarchyResource getScenesHierarchyResource = new GetScenesHierarchyResource();
            _resources.Add(getScenesHierarchyResource.Name, getScenesHierarchyResource);
            
            // Register GetPackagesResource
            GetPackagesResource getPackagesResource = new GetPackagesResource();
            _resources.Add(getPackagesResource.Name, getPackagesResource);
            
            // Register GetAssetsResource
            GetAssetsResource getAssetsResource = new GetAssetsResource();
            _resources.Add(getAssetsResource.Name, getAssetsResource);
            
            // Register GetTestsResource
            GetTestsResource getTestsResource = new GetTestsResource(_testRunnerService);
            _resources.Add(getTestsResource.Name, getTestsResource);
            
            // Register GetGameObjectResource
            GetGameObjectResource getGameObjectResource = new GetGameObjectResource();
            _resources.Add(getGameObjectResource.Name, getGameObjectResource);
            
            // Register GetSelectionResource
            GetSelectionResource getSelectionResource = new GetSelectionResource();
            _resources.Add(getSelectionResource.Name, getSelectionResource);
        }
        
        /// <summary>
        /// Initialize services used by the server
        /// </summary>
        private void InitializeServices()
        {
            // Initialize the test runner service
            _testRunnerService = new TestRunnerService();
            
            // Initialize the console logs service
            _consoleLogsService = new ConsoleLogsService();
        }

        /// <summary>
        /// Handles the Unity Editor quitting event. Ensures the server is properly stopped and disposed.
        /// </summary>
        private static void OnEditorQuitting()
        {
            if (Application.isBatchMode || _instance == null) return;
            
            McpLogger.LogInfo("Editor is quitting. Ensuring server is stopped.");
            _instance.Dispose();
        }

        /// <summary>
        /// Handles the Unity Editor's 'before assembly reload' event.
        /// Stops the WebSocket server to prevent port conflicts and ensure a clean state before scripts are recompiled.
        /// </summary>
        private static void OnBeforeAssemblyReload()
        {
            if (Application.isBatchMode || _instance == null) return;
            
            _instance.StopServer();
        }

        /// <summary>
        /// Handles the Unity Editor's 'after assembly reload' event.
        /// If auto-start is enabled, attempts to restart the WebSocket server if it's not already listening.
        /// This ensures the server is operational after script recompilation.
        /// </summary>
        private static void OnAfterAssemblyReload()
        {
            if (Application.isBatchMode || _instance == null) return;
            
            if (McpUnitySettings.Instance.AutoStartServer && !_instance.IsListening)
            {
                _instance.ScheduleStartServer(true);
            }
        }

        /// <summary>
        /// Handles changes in Unity Editor's play mode state.
        /// Stops the server when exiting Edit Mode if configured, and restarts it when entering Play Mode or returning to Edit Mode if auto-start is enabled.
        /// </summary>
        /// <param name="state">The current play mode state change.</param>
        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (Application.isBatchMode || _instance == null) return;
            
            switch (state)
            {
                case PlayModeStateChange.ExitingEditMode:
                    // About to enter Play Mode - use custom close code so clients use fast polling
                    _instance.StopServer(UnityCloseCode.PlayMode, "Unity entering Play mode");
                    break;
                case PlayModeStateChange.EnteredPlayMode:
                    // Required when domain reload is disabled; reload hooks alone never run.
                    if (!_instance.IsListening && McpUnitySettings.Instance.AutoStartServer)
                        _instance.ScheduleStartServer(true);
                    break;
                case PlayModeStateChange.ExitingPlayMode:
                    _instance.StopServer(UnityCloseCode.PlayMode, "Unity exiting Play mode");
                    break;
                case PlayModeStateChange.EnteredEditMode:
                    // Returned to Edit Mode
                    if (!_instance.IsListening && McpUnitySettings.Instance.AutoStartServer)
                    {
                        _instance.ScheduleStartServer(true);
                    }
                    break;
            }
        }
    }
}
