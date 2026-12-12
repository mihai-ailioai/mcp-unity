using System;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using McpUnity.Unity;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace McpUnity.Tests
{
    public class McpBridgeDispatchTests
    {
        private static Type QueueType => typeof(McpUnityServer).Assembly.GetType("McpUnity.Unity.McpDispatchQueue");

        [Test]
        public void WorkerDispatchWaitsForMainThreadDrainAndKeepsOrder()
        {
            var queue = Activator.CreateInstance(QueueType);
            var enqueue = QueueType.GetMethod("Enqueue");
            int calls = 0;
            int executionThread = 0;
            int testThread = Thread.CurrentThread.ManagedThreadId;
            var worker = new Thread(() =>
            {
                enqueue.Invoke(queue, new object[] { (Action)(() => { calls = calls * 10 + 1; executionThread = Thread.CurrentThread.ManagedThreadId; }) });
                enqueue.Invoke(queue, new object[] { (Action)(() => calls = calls * 10 + 2) });
            });
            worker.Start();
            Assert.IsTrue(worker.Join(2000));
            Assert.AreEqual(0, calls);
            QueueType.GetMethod("Drain").Invoke(queue, null);
            Assert.AreEqual(12, calls);
            Assert.AreEqual(testThread, executionThread);
        }

        [Test]
        public void ReloadCleanupDropsQueuedWork()
        {
            bool called = false;
            var queue = Activator.CreateInstance(QueueType);
            QueueType.GetMethod("Enqueue").Invoke(queue, new object[] { (Action)(() => called = true) });
            QueueType.GetMethod("Clear").Invoke(queue, null);
            QueueType.GetMethod("Drain").Invoke(queue, null);
            Assert.IsFalse(called);
        }

        [Test]
        public void RetryDelayIsBounded()
        {
            var delay = typeof(McpUnityServer).GetMethod("GetDelayedStartDelaySeconds", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.AreEqual(0.25d, delay.Invoke(null, new object[] { 0 }));
            Assert.AreEqual(0.5d, delay.Invoke(null, new object[] { 2 }));
            Assert.AreEqual(5d, delay.Invoke(null, new object[] { int.MaxValue }));
        }

        [Test]
        public void StopCancelsPendingRestartEvenWithoutAListener()
        {
            // Do not touch the live singleton or open a port in this regression test.
            var server = (McpUnityServer)FormatterServices.GetUninitializedObject(typeof(McpUnityServer));
            typeof(McpUnityServer).GetField("<Clients>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(server, new System.Collections.Concurrent.ConcurrentDictionary<string, string>());
            try
            {
                server.StartServer();
                Assert.IsTrue(server.HasScheduledStart);
                server.StopServer();
                Assert.IsFalse(server.HasScheduledStart);
                Assert.IsFalse(server.IsListening);
                server.RestartServer();
                Assert.IsTrue(server.HasScheduledStart);
            }
            finally { server.StopServer(); }
        }

        [TestCase(42)]
        [TestCase("request-42")]
        public void ResponsePreservesRequestIdType(object id)
        {
            var handler = new McpUnitySocketHandler(null, 1);
            var create = typeof(McpUnitySocketHandler).GetMethod("CreateResponse", BindingFlags.Instance | BindingFlags.NonPublic);
            JToken token = JToken.FromObject(id);
            var response = (JObject)create.Invoke(handler, new object[] { token, new JObject { ["ok"] = true } });
            Assert.AreEqual(token.Type, response["id"].Type);
            Assert.IsTrue(JToken.DeepEquals(token, response["id"]));
        }

        [Test]
        public void DiagnosticLabelsAreBoundedAndCannotInjectLines()
        {
            var label = typeof(McpUnitySocketHandler).GetMethod("DiagnosticLabel", BindingFlags.Static | BindingFlags.NonPublic);
            string value = (string)label.Invoke(null, new object[] { "method\n\r" + new string('x', 100) });
            Assert.LessOrEqual(value.Length, 80);
            StringAssert.DoesNotContain("\n", value);
            StringAssert.DoesNotContain("\r", value);
            var secret = new string('a', 64);
            Assert.AreEqual("[invalid method]", label.Invoke(null, new object[] { secret }));
            var id = typeof(McpUnitySocketHandler).GetMethod("DiagnosticId", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.AreEqual("[custom id]", id.Invoke(null, new object[] { new JValue(secret) }));
            var guid = Guid.NewGuid().ToString("D");
            Assert.AreEqual(guid, id.Invoke(null, new object[] { new JValue(guid) }));
        }
    }
}
