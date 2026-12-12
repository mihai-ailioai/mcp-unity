using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Threading.Tasks;
using UnityEngine;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using WebSocketSharp;
using WebSocketSharp.Server;
using McpUnity.Tools;
using McpUnity.Resources;
using Unity.EditorCoroutines.Editor;
using System.Collections;
using System.Collections.Specialized;
using McpUnity.Utils;

namespace McpUnity.Unity
{
    /// <summary>
    /// WebSocket handler for MCP Unity communications
    /// </summary>
    public class McpUnitySocketHandler : WebSocketBehavior
    {
        private readonly McpUnityServer _server;
        private readonly int _connectionGeneration;
        private readonly TaskCompletionSource<bool> _closed = new TaskCompletionSource<bool>();
        
        /// <summary>
        /// A handler belongs to one listener generation, not to the singleton's next listener.
        /// </summary>
        public McpUnitySocketHandler(McpUnityServer server, int connectionGeneration)
        {
            _server = server;
            _connectionGeneration = connectionGeneration;
            // Native bridge clients omit Origin. Any browser Origin (including empty) is denied.
            OriginValidator = origin => origin == null;
        }
        
        /// <summary>
        /// Create a standardized error response
        /// </summary>
        /// <param name="message">Error message</param>
        /// <param name="errorType">Type of error</param>
        /// <returns>A JObject containing the error information</returns>
        public static JObject CreateErrorResponse(string message, string errorType)
        {
            return new JObject
            {
                ["error"] = new JObject
                {
                    ["type"] = errorType,
                    ["message"] = message
                }
            };
        }
        
        /// <summary>
        /// WebSocketSharp calls this on a worker; queue all Editor work for update.
        /// </summary>
        protected override void OnMessage(MessageEventArgs e)
        {
            string data = e.Data;
            var elapsed = Stopwatch.StartNew();
            McpMainThreadDispatcher.Enqueue(() => HandleMessageAsync(data, elapsed));
        }

        private bool IsCurrent => !_closed.Task.IsCompleted && _server.ShouldTrackClient(_connectionGeneration);

        private async void HandleMessageAsync(string data, Stopwatch elapsed)
        {
            if (!IsCurrent) return;
            JToken requestId = null;
            string method = null;
            try
            {
                JObject requestJson;
                try
                {
                    requestJson = JObject.Parse(data);
                }
                catch (JsonReaderException)
                {
                    SendResponse(null, null, CreateErrorResponse("Invalid JSON format", "invalid_json"), elapsed);
                    return;
                }

                method = requestJson["method"]?.Type == JTokenType.String ? (string)requestJson["method"] : null;
                var parameters = requestJson["params"] as JObject ?? new JObject();
                requestId = requestJson["id"]?.DeepClone();
                McpLogger.LogInfo($"MCP request id={DiagnosticId(requestId)} method={DiagnosticLabel(method)} received queue_ms={elapsed.ElapsedMilliseconds}.");
                var tcs = new TaskCompletionSource<JObject>();
                
                if (string.IsNullOrEmpty(method))
                {
                    tcs.SetResult(CreateErrorResponse("Missing method in request", "invalid_request"));
                }
                else if (_server.TryGetTool(method, out var tool))
                {
                    EditorCoroutineUtility.StartCoroutineOwnerless(ExecuteTool(tool, parameters, tcs));
                }
                else if (_server.TryGetResource(method, out var resource))
                {
                    EditorCoroutineUtility.StartCoroutineOwnerless(FetchResourceCoroutine(resource, parameters, tcs));
                }
                else
                {
                    tcs.SetResult(CreateErrorResponse($"Unknown method: {method}", "unknown_method"));
                }
                
                // Closing one client releases its waiter without affecting other clients.
                Task completed = await Task.WhenAny(tcs.Task, _closed.Task);
                if (completed != tcs.Task)
                {
                    McpMainThreadDispatcher.Enqueue(() => LogOutcome(requestId, method, "disconnected", elapsed));
                    return;
                }
                JObject responseJson = await tcs.Task;
                // Async tools can complete on workers. Even response logging/sending stays queued.
                McpMainThreadDispatcher.Enqueue(() => SendResponse(requestId, method, responseJson, elapsed));
            }
            catch (Exception ex)
            {
                McpMainThreadDispatcher.Enqueue(() =>
                {
                    McpLogger.LogError($"MCP request processing failed ({ex.GetType().Name}).");
                    SendResponse(requestId, method, CreateErrorResponse("Internal server error", "internal_error"), elapsed);
                });
            }
        }

        private void SendResponse(JToken requestId, string method, JObject result, Stopwatch elapsed)
        {
            if (!IsCurrent)
            {
                LogOutcome(requestId, method, "stale_connection", elapsed);
                return;
            }
            try
            {
                result = result ?? CreateErrorResponse("Empty response", "internal_error");
                Send(CreateResponse(requestId, result).ToString(Formatting.None));
                LogOutcome(requestId, method, result["error"] == null ? "success" : "error", elapsed);
            }
            catch (Exception ex)
            {
                LogOutcome(requestId, method, "send_failed_" + ex.GetType().Name, elapsed);
            }
        }

        private static void LogOutcome(JToken id, string method, string outcome, Stopwatch elapsed)
        {
            McpLogger.LogInfo($"MCP request id={DiagnosticId(id)} method={DiagnosticLabel(method)} outcome={outcome} elapsed_ms={elapsed.ElapsedMilliseconds}.");
        }

        private static string DiagnosticId(JToken id)
        {
            if (id == null) return "-";
            return id.Type == JTokenType.String && Guid.TryParseExact((string)id, "D", out var guid)
                ? guid.ToString("D") : "[custom id]";
        }

        private static string DiagnosticLabel(string value)
        {
            if (string.IsNullOrEmpty(value)) return "-";
            if (value.Length >= McpUnityAuthentication.TokenLength ||
                value.Any(c => !char.IsLetterOrDigit(c) && c != '_' && c != '-' && c != '.'))
                return "[invalid method]";
            return value;
        }
        
        /// <summary>
        /// Handle WebSocket connection open.
        /// Supports multiple concurrent MCP clients (e.g. multiple Claude Code instances).
        /// Cleans up only inactive (dead) sessions to prevent file descriptor accumulation
        /// while keeping other active clients connected.
        /// websocket-sharp uses Mono's IOSelector/select(), which can crash when FD
        /// values exceed ~1024, so stale session cleanup is important.
        /// See: https://github.com/CoderGamester/mcp-unity/issues/110
        /// </summary>
        protected override void OnOpen()
        {
            if (!_server.ShouldTrackClient(_connectionGeneration))
            {
                Context.WebSocket.Close(CloseStatusCode.Away, "Server restarting");
                return;
            }
            // Clean up inactive (dead) sessions to prevent file descriptor accumulation.
            // Only removes sessions that are no longer connected — active clients are preserved.
            // Note: Do NOT use ActiveIDs here — it pings every client and blocks.
            var inactiveIds = Sessions.InactiveIDs.ToList();
            if (inactiveIds.Count > 0)
            {
                foreach (var oldId in inactiveIds)
                {
                    // Also remove from our tracking dictionary
                    _server.Clients.TryRemove(oldId, out _);
                    try
                    {
                        Sessions.CloseSession(oldId, CloseStatusCode.Normal, "Stale session cleanup");
                    }
                    catch (Exception ex)
                    {
                        string errorType = ex.GetType().Name;
                        McpMainThreadDispatcher.Enqueue(() => McpLogger.LogWarning($"Error closing stale session ({errorType})."));
                    }
                }
                McpMainThreadDispatcher.Enqueue(() => McpLogger.LogInfo($"Cleaned up {inactiveIds.Count} inactive session(s)"));
            }

            // Extract client name from the X-Client-Name header (if available)
            string clientName = "";
            NameValueCollection headers = Context.Headers;
            if (headers != null && headers.Contains("X-Client-Name"))
            {
                clientName = headers["X-Client-Name"];
            }

            // Add the client to the server's tracking dictionary
            if (!_server.ShouldTrackClient(_connectionGeneration))
            {
                Context.WebSocket.Close(CloseStatusCode.Away, "Server restarting");
                return;
            }
            _server.Clients[ID] = clientName;

            McpMainThreadDispatcher.Enqueue(() => McpLogger.LogInfo($"WebSocket client connected (ID: {ID}, Total clients: {_server.Clients.Count})"));
        }
        
        /// <summary>
        /// Handle WebSocket connection close
        /// </summary>
        protected override void OnClose(CloseEventArgs e)
        {
            _closed.TrySetResult(true);

            // Remove the client from the server
            _server.Clients.TryRemove(ID, out _);
            
            McpMainThreadDispatcher.Enqueue(() => McpLogger.LogInfo($"WebSocket client disconnected (ID: {ID}, Remaining clients: {_server.Clients.Count})"));
        }
        
        /// <summary>
        /// Handle WebSocket errors
        /// </summary>
        protected override void OnError(ErrorEventArgs e)
        {
            McpMainThreadDispatcher.Enqueue(() => McpLogger.LogError("MCP WebSocket transport error."));
        }
        
        /// <summary>
        /// Execute a tool with the provided parameters
        /// </summary>
        private IEnumerator ExecuteTool(McpToolBase tool, JObject parameters, TaskCompletionSource<JObject> tcs)
        {
            if (!IsCurrent)
            {
                tcs.TrySetCanceled();
                yield break;
            }
            try
            {
                if (tool.IsAsync)
                {
                    tool.ExecuteAsync(parameters, tcs);
                }
                else
                {
                    var result = tool.Execute(parameters);
                    tcs.TrySetResult(result);
                }
            }
            catch (Exception ex)
            {
                McpLogger.LogError($"MCP tool {DiagnosticLabel(tool.Name)} failed ({ex.GetType().Name}).");
                tcs.TrySetResult(CreateErrorResponse(
                    $"Failed to execute tool {tool.Name}: {ex.Message}",
                    "tool_execution_error"
                ));
            }
            
            yield return null;
        }
        
        /// <summary>
        /// Fetch a resource with the provided parameters
        /// </summary>
        private IEnumerator FetchResourceCoroutine(McpResourceBase resource, JObject parameters, TaskCompletionSource<JObject> tcs)
        {
            if (!IsCurrent)
            {
                tcs.TrySetCanceled();
                yield break;
            }
            try
            {
                if (resource.IsAsync)
                {
                    resource.FetchAsync(parameters, tcs);
                }
                else
                {
                    var result = resource.Fetch(parameters);
                    tcs.TrySetResult(result);
                }
            }
            catch (Exception ex)
            {
                McpLogger.LogError($"MCP resource {DiagnosticLabel(resource.Name)} failed ({ex.GetType().Name}).");
                tcs.TrySetResult(CreateErrorResponse(
                    $"Failed to fetch resource {resource.Name}: {ex.Message}",
                    "resource_fetch_error"
                ));
            }
            yield return null;
        }
        
        /// <summary>
        /// Create a JSON-RPC 2.0 response
        /// </summary>
        /// <param name="requestId">Request ID</param>
        /// <param name="result">Result object</param>
        /// <returns>JSON-RPC 2.0 response</returns>
        private JObject CreateResponse(JToken requestId, JObject result)
        {
            // Format as JSON-RPC 2.0 response
            JObject jsonRpcResponse = new JObject
            {
                ["id"] = requestId
            };
            
            // Add result or error
            if (result.TryGetValue("error", out var errorObj))
            {
                jsonRpcResponse["error"] = errorObj;
            }
            else
            {
                jsonRpcResponse["result"] = result;
            }
            
            return jsonRpcResponse;
        }
    }
}
