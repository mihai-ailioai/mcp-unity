using System;
using System.Collections.Concurrent;
using McpUnity.Utils;
using UnityEditor;

namespace McpUnity.Unity
{
    /// <summary>WebSocket workers never mutate Unity delegates or call Editor APIs.</summary>
    [InitializeOnLoad]
    internal static class McpMainThreadDispatcher
    {
        private static readonly McpDispatchQueue Queue = new McpDispatchQueue();

        static McpMainThreadDispatcher()
        {
            EditorApplication.update += Queue.Drain;
            AssemblyReloadEvents.beforeAssemblyReload += Queue.Clear;
            EditorApplication.quitting += Queue.Clear;
        }

        public static void Enqueue(Action action) => Queue.Enqueue(action);
    }

    // Keep the queue separate so tests never drain or clear live client requests.
    internal sealed class McpDispatchQueue
    {
        private readonly ConcurrentQueue<Action> _queue = new ConcurrentQueue<Action>();

        public void Enqueue(Action action)
        {
            if (action != null) _queue.Enqueue(action);
        }

        public void Drain()
        {
            // Bound this update's batch: producers must not monopolize the editor indefinitely.
            int count = _queue.Count;
            while (count-- > 0 && _queue.TryDequeue(out var action))
            {
                try { action(); }
                catch (Exception ex) { McpLogger.LogError($"MCP main-thread action failed ({ex.GetType().Name})."); }
            }
        }

        public void Clear()
        {
            while (_queue.TryDequeue(out _)) { }
        }
    }
}
