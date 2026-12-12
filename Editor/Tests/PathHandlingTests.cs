using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using McpUnity.Utils;
using UnityEngine;
using UnityEngine.TestTools;

namespace McpUnity.Tests
{
    /// <summary>
    /// Tests for path handling with spaces and special characters
    /// </summary>
    public class PathHandlingTests
    {
        private string _tempDir;
        private string _tempDirWithSpaces;

        [SetUp]
        public void SetUp()
        {
            // Create temp directories for testing
            _tempDir = Path.Combine(Path.GetTempPath(), "McpUnityTest");
            _tempDirWithSpaces = Path.Combine(Path.GetTempPath(), "MCP Unity Test With Spaces");

            // Clean up if exists from previous test
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
            if (Directory.Exists(_tempDirWithSpaces))
                Directory.Delete(_tempDirWithSpaces, true);
        }

        [TearDown]
        public void TearDown()
        {
            // Clean up temp directories
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, true);
            if (Directory.Exists(_tempDirWithSpaces))
                Directory.Delete(_tempDirWithSpaces, true);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void Wrapper_UsesProjectRootAndUnitySelection_WhenLaunchedFromElsewhere(bool hasResolution)
        {
            string root = _tempDirWithSpaces;
            string library = Path.Combine(root, "Library");
            string cache = Path.Combine(library, "PackageCache");
            const string package = "com.gamelovers.mcp-unity";
            string selected = Path.Combine(cache, package + "@zzz");
            string build = Path.Combine(selected, "Server~", "build");
            Directory.CreateDirectory(build);
            File.WriteAllText(Path.Combine(build, "index.js"),
                "require('fs').writeFileSync('selected.txt', 'ok');");
            if (hasResolution)
            {
                string stale = Path.Combine(cache, package + "@aaa", "Server~", "build");
                Directory.CreateDirectory(stale);
                File.WriteAllText(Path.Combine(stale, "index.js"), "throw Error('stale package');");
                string manager = Directory.CreateDirectory(Path.Combine(library, "PackageManager")).FullName;
                var resolution = new { outputs = new { active = new { name = package, resolvedPath = selected } } };
                File.WriteAllText(Path.Combine(manager, "projectResolution.json"),
                    Newtonsoft.Json.JsonConvert.SerializeObject(resolution));
            }

            string wrapper = Path.Combine(root, "mcp-unity-server.mjs");
            File.WriteAllText(wrapper, McpUtils.GenerateWrapperScript());
            Directory.CreateDirectory(_tempDir);
            var start = new System.Diagnostics.ProcessStartInfo("node", $"\"{wrapper}\"")
            {
                WorkingDirectory = _tempDir,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (var process = System.Diagnostics.Process.Start(start))
            {
                if (!process.WaitForExit(10000))
                {
                    process.Kill();
                    Assert.Fail("MCP wrapper timed out.");
                }
                Assert.AreEqual(0, process.ExitCode);
            }
            Assert.AreEqual("ok", File.ReadAllText(Path.Combine(root, "selected.txt")));
        }

        [Test]
        public void ValidateServerPath_WithValidPath_ReturnsTrue()
        {
            // Arrange
            Directory.CreateDirectory(_tempDir);
            File.WriteAllText(Path.Combine(_tempDir, "package.json"), "{}");

            // Act
            bool result = McpUtils.ValidateServerPath(_tempDir);

            // Assert
            Assert.IsTrue(result, "ValidateServerPath should return true for valid path with package.json");
        }

        [Test]
        public void ValidateServerPath_WithSpacesInPath_ReturnsTrue()
        {
            // Arrange
            Directory.CreateDirectory(_tempDirWithSpaces);
            File.WriteAllText(Path.Combine(_tempDirWithSpaces, "package.json"), "{}");

            // Act
            bool result = McpUtils.ValidateServerPath(_tempDirWithSpaces);

            // Assert
            Assert.IsTrue(result, "ValidateServerPath should return true for path with spaces");
        }

        [Test]
        public void ValidateServerPath_WithNonExistentPath_ReturnsFalse()
        {
            // Arrange
            string nonExistentPath = Path.Combine(Path.GetTempPath(), "NonExistentMcpUnityPath12345");
            LogAssert.Expect(LogType.Error, new Regex(@"\[MCP Unity\] Server path does not exist:"));

            // Act
            bool result = McpUtils.ValidateServerPath(nonExistentPath);

            // Assert
            Assert.IsFalse(result, "ValidateServerPath should return false for non-existent path");
        }

        [Test]
        public void ValidateServerPath_WithMissingPackageJson_ReturnsFalse()
        {
            // Arrange
            Directory.CreateDirectory(_tempDir);
            // Don't create package.json
            LogAssert.Expect(LogType.Error, new Regex(@"\[MCP Unity\] package\.json not found in server path:"));

            // Act
            bool result = McpUtils.ValidateServerPath(_tempDir);

            // Assert
            Assert.IsFalse(result, "ValidateServerPath should return false when package.json is missing");
        }

        [Test]
        public void ValidateServerPath_WithNullPath_ReturnsFalse()
        {
            // Arrange
            LogAssert.Expect(LogType.Error, "[MCP Unity] Server path is null or empty. Cannot validate.");

            // Act
            bool result = McpUtils.ValidateServerPath(null);

            // Assert
            Assert.IsFalse(result, "ValidateServerPath should return false for null path");
        }

        [Test]
        public void ValidateServerPath_WithEmptyPath_ReturnsFalse()
        {
            // Arrange
            LogAssert.Expect(LogType.Error, "[MCP Unity] Server path is null or empty. Cannot validate.");

            // Act
            bool result = McpUtils.ValidateServerPath("");

            // Assert
            Assert.IsFalse(result, "ValidateServerPath should return false for empty path");
        }

        [Test]
        public void GetServerStartupIssue_WithMissingDependenciesAndNoAutoInstall_ReturnsGracefulWarning()
        {
            // Arrange
            Directory.CreateDirectory(_tempDir);
            File.WriteAllText(Path.Combine(_tempDir, "package.json"), "{}");
            Directory.CreateDirectory(Path.Combine(_tempDir, "build"));
            File.WriteAllText(Path.Combine(_tempDir, "build", "index.js"), "export {};\n");

            // Act
            string issue = McpUtils.GetServerStartupIssue(_tempDir, canAutoInstall: false, installInProgress: false);

            // Assert
            Assert.IsNotNull(issue);
            StringAssert.Contains("missing dependencies (node_modules)", issue);
            StringAssert.Contains("Unity will continue opening", issue);
            StringAssert.Contains("Force Install Server", issue);
        }

        [Test]
        public void GetServerStartupIssue_WithMissingDependenciesAndBackgroundInstall_ReturnsProgressMessage()
        {
            // Arrange
            Directory.CreateDirectory(_tempDir);
            File.WriteAllText(Path.Combine(_tempDir, "package.json"), "{}");
            Directory.CreateDirectory(Path.Combine(_tempDir, "build"));
            File.WriteAllText(Path.Combine(_tempDir, "build", "index.js"), "export {};\n");

            // Act
            string issue = McpUtils.GetServerStartupIssue(_tempDir, canAutoInstall: true, installInProgress: true);

            // Assert
            Assert.IsNotNull(issue);
            StringAssert.Contains("being installed in the background", issue);
            StringAssert.Contains("Unity will continue opening", issue);
        }

        [Test]
        public void GetServerStartupIssue_WithDependenciesAndBuild_ReturnsNull()
        {
            // Arrange
            Directory.CreateDirectory(_tempDir);
            File.WriteAllText(Path.Combine(_tempDir, "package.json"), "{}");
            Directory.CreateDirectory(Path.Combine(_tempDir, "node_modules"));
            Directory.CreateDirectory(Path.Combine(_tempDir, "build"));
            File.WriteAllText(Path.Combine(_tempDir, "build", "index.js"), "export {};\n");

            // Act
            string issue = McpUtils.GetServerStartupIssue(_tempDir);

            // Assert
            Assert.IsNull(issue, "Startup validation should allow a fully prepared server without attempting npm during Unity open.");
        }

        [Test]
        public void EncodePathForFileUrl_WithSpaces_EncodesCorrectly()
        {
            // Arrange
            string pathWithSpaces = "/Users/John Doe/My Project/package.json";
            string expected = "/Users/John%20Doe/My%20Project/package.json";

            // Act
            string result = McpUtils.EncodePathForFileUrl(pathWithSpaces);

            // Assert
            Assert.AreEqual(expected, result, "Spaces should be encoded as %20");
        }

        [Test]
        public void EncodePathForFileUrl_WithoutSpaces_ReturnsUnchanged()
        {
            // Arrange
            string pathWithoutSpaces = "/Users/JohnDoe/MyProject/package.json";

            // Act
            string result = McpUtils.EncodePathForFileUrl(pathWithoutSpaces);

            // Assert
            Assert.AreEqual(pathWithoutSpaces, result, "Path without spaces should remain unchanged");
        }

        [Test]
        public void EncodePathForFileUrl_WithMultipleSpaces_EncodesAll()
        {
            // Arrange
            string pathWithMultipleSpaces = "C:/Users/John Doe/Game Projects/My Unity Game/Assets";
            string expected = "C:/Users/John%20Doe/Game%20Projects/My%20Unity%20Game/Assets";

            // Act
            string result = McpUtils.EncodePathForFileUrl(pathWithMultipleSpaces);

            // Assert
            Assert.AreEqual(expected, result, "All spaces should be encoded as %20");
        }

    }
}
