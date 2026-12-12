using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using UnityEngine;

namespace McpUnity.Unity
{
    /// <summary>Per-project native bridge secret. Never store it in settings or logs.</summary>
    internal static class McpUnityAuthentication
    {
        internal const string Username = "mcp-unity";
        internal const string Realm = "MCP Unity";
        internal const int TokenLength = 64;

#if UNITY_EDITOR_OSX || UNITY_EDITOR_LINUX
        // Unity's .NET profile does not expose File.SetUnixFileMode.
        [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "chmod", SetLastError = true)]
        private static extern int Chmod(string path, uint mode);
#endif

        internal static string GetOrCreateToken()
        {
            DirectoryInfo root = Directory.GetParent(Application.dataPath);
            if (root == null)
                throw new InvalidOperationException("Could not resolve the MCP project root.");
            return GetOrCreateTokenAtPath(Path.Combine(root.FullName, "Library", "McpUnity", "bridge-token"));
        }

        internal static string GetOrCreateTokenAtPath(string tokenPath)
        {
            if (File.Exists(tokenPath))
            {
                string existing = File.ReadAllText(tokenPath).Trim();
                if (!IsValidToken(existing))
                    throw new InvalidDataException("The MCP bridge token is malformed. Stop the bridge and remove Library/McpUnity/bridge-token to regenerate it.");
                return existing;
            }

            string directory = Path.GetDirectoryName(tokenPath);
            if (string.IsNullOrEmpty(directory))
                throw new InvalidOperationException("The MCP bridge token path has no parent directory.");
            Directory.CreateDirectory(directory);
            byte[] bytes = new byte[TokenLength / 2];
            using (RandomNumberGenerator random = RandomNumberGenerator.Create())
                random.GetBytes(bytes);
            string token = BitConverter.ToString(bytes).Replace("-", string.Empty).ToLowerInvariant();
            string temporaryPath = tokenPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
#if UNITY_EDITOR_OSX || UNITY_EDITOR_LINUX
                    // Set 0600 before any secret bytes reach disk, regardless of the editor's umask.
                    if (Chmod(temporaryPath, 0x180) != 0)
                        throw new IOException("Cannot restrict access to the MCP bridge token.");
#endif
                    byte[] encoded = Encoding.ASCII.GetBytes(token);
                    file.Write(encoded, 0, encoded.Length);
                }
                // Never overwrite an existing secret, including one created concurrently.
                File.Move(temporaryPath, tokenPath);
                return token;
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        internal static bool IsValidToken(string token)
        {
            if (string.IsNullOrEmpty(token) || token.Length != TokenLength)
                return false;
            foreach (char character in token)
            {
                if (!((character >= '0' && character <= '9')
                    || (character >= 'a' && character <= 'f')
                    || (character >= 'A' && character <= 'F')))
                    return false;
            }
            return true;
        }
    }
}
