using System;
using System.IO;
using System.Reflection;
using McpUnity.Unity;
using NUnit.Framework;
using WebSocketSharp.Net;
using WebSocketSharp.Server;

namespace McpUnity.Tests
{
    public class McpBridgeSecurityTests
    {
        private static Type Authentication => typeof(McpUnityServer).Assembly.GetType("McpUnity.Unity.McpUnityAuthentication");

        private static object Call(string method, params object[] args)
        {
            return Authentication.GetMethod(method, BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, args);
        }

        [TestCase(null, false)]
        [TestCase("", false)]
        [TestCase("abcd", false)]
        public void RejectsInvalidTokens(string token, bool expected)
        {
            Assert.AreEqual(expected, Call("IsValidToken", token));
            Assert.AreEqual(false, Call("IsValidToken", new string('g', 64)));
            Assert.AreEqual(true, Call("IsValidToken", new string('a', 64)));
            Assert.AreEqual(true, Call("IsValidToken", new string('F', 64)));
        }

        [Test]
        public void TokenIsStableAndMalformedFileFailsClosed()
        {
            string directory = Path.Combine(Path.GetTempPath(), "mcp-auth-test-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(directory, "bridge-token");
            try
            {
                string token = (string)Call("GetOrCreateTokenAtPath", path);
                Assert.AreEqual(true, Call("IsValidToken", token));
                Assert.AreEqual(token, Call("GetOrCreateTokenAtPath", path));
                File.WriteAllText(path, "malformed");
                var exception = Assert.Throws<TargetInvocationException>(() => Call("GetOrCreateTokenAtPath", path));
                Assert.IsInstanceOf<InvalidDataException>(exception.InnerException);
                Assert.AreEqual("malformed", File.ReadAllText(path), "Must not silently rotate a malformed token.");
            }
            finally
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
            }
        }

        [Test]
        public void SecurityRequiresBasicAuthenticationAndRejectsBrowserOrigins()
        {
            var server = new WebSocketServer("ws://localhost:8090");
            var configure = typeof(McpUnityServer).GetMethod("ConfigureWebSocketSecurity", BindingFlags.Static | BindingFlags.NonPublic);
            configure.Invoke(null, new object[] { server, new string('a', 64) });
            Assert.AreEqual(AuthenticationSchemes.Basic, server.AuthenticationSchemes);
            Assert.AreEqual("MCP Unity", server.Realm);
            var handler = new McpUnitySocketHandler(null, 1);
            Assert.IsTrue(handler.OriginValidator(null));
            Assert.IsFalse(handler.OriginValidator(""));
            Assert.IsFalse(handler.OriginValidator("http://localhost"));
            var exception = Assert.Throws<TargetInvocationException>(() => configure.Invoke(null, new object[] { server, "bad" }));
            Assert.IsInstanceOf<InvalidDataException>(exception.InnerException);
        }
    }
}
