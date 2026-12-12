using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;

namespace T3LabRevit.Core
{
    /// <summary>
    /// Wire protocol 1: every request line carries the add-in's token as a top-level "auth" field
    /// ({"id", "method", "params", "auth"}). The token is 64 random hex characters, written to
    /// %APPDATA%\T3LabRevit\auth_token when the server starts; only programs of the same Windows user can read it
    /// [ASSUMPTION: the default ACL of the user profile's AppData folder, not set again here].
    /// Without the right token, health answers a short record (authorized: false) and every other method the error
    /// {code: -32001, error_code: "unauthorized"}; nothing runs. docs/review-before-apply.md, section "Wire protocol 1".
    /// Several Revit windows share one token file: a window that starts while another T3LabRevit answers keeps the
    /// token in the file, otherwise it writes a new one. No Revit API here (tests/preview_test runs it).
    /// </summary>
    internal static class Auth
    {
        /// <summary>The wire protocol this add-in speaks (health "protocol"; none = 0, before the token).</summary>
        public const int Protocol = 1;
        /// <summary>The JSON-RPC error code of a refused request (T3Lab Harness also reads error_code "unauthorized").</summary>
        public const int UnauthorizedCode = -32001;
        public const string TokenFileName = "auth_token";

        static volatile string _token;

        /// <summary>The token this add-in accepts; null until Start (then every request is refused).</summary>
        public static string Token => _token;

        /// <summary>%APPDATA%\T3LabRevit\auth_token.</summary>
        public static string DefaultFile =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "T3LabRevit", TokenFileName);

        /// <summary>A new token: 32 random bytes as 64 lower-case hex characters.</summary>
        public static string NewToken()
        {
            var bytes = new byte[32];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            var sb = new StringBuilder(64);
            foreach (byte b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>A token as this add-in writes it (64 hex); anything else in the file is ignored.</summary>
        public static bool IsWellFormed(string token)
        {
            if (token == null || token.Length != 64) return false;
            foreach (char c in token)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
            return true;
        }

        /// <summary>The token in a file, or null (missing, unreadable, malformed).</summary>
        public static string Read(string file)
        {
            try
            {
                if (!File.Exists(file)) return null;
                string t = File.ReadAllText(file).Trim();
                return IsWellFormed(t) ? t : null;
            }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// Picks the token and makes sure the file holds it. keepExisting: another window of ours is running, so the token
        /// already in the file stays (a new one would lock that window's clients out). Returns the token.
        /// </summary>
        public static string Start(string file, bool keepExisting)
        {
            string token = keepExisting ? Read(file) : null;
            if (token == null)
            {
                token = NewToken();
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                // write next to it, then swap in, so a reader never sees half a token
                string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmp, token, new UTF8Encoding(false));
                if (File.Exists(file)) File.Delete(file);
                File.Move(tmp, file);
            }
            _token = token;
            return token;
        }

        /// <summary>
        /// Another T3LabRevit add-in answers health on one of these ports (called before this one listens): then the token file is
        /// shared and must stay. Loopback only; the ports are probed in parallel, so Revit's start waits at most about
        /// 2 x timeoutMs (Windows may take a while to refuse a closed port).
        /// </summary>
        public static bool OtherInstanceAnswers(int portMin, int portMax, int timeoutMs = 400)
        {
            if (portMax < portMin) return false;
            var probes = new List<Task<bool>>();
            for (int port = portMin; port <= portMax; port++)
            {
                int p = port;
                probes.Add(Task.Run(() => Answers(p, timeoutMs)));
            }
            try { Task.WaitAll(probes.ToArray(), timeoutMs * 2); }
            catch (AggregateException) { /* a probe failed: it answers false */ }
            return probes.Any(t => t.Status == TaskStatus.RanToCompletion && t.Result);
        }

        static bool Answers(int port, int timeoutMs)
        {
            try
            {
                using (var client = new TcpClient())
                {
                    IAsyncResult ar = client.BeginConnect(IPAddress.Loopback, port, null, null);
                    if (!ar.AsyncWaitHandle.WaitOne(timeoutMs) || !client.Connected) return false;
                    client.EndConnect(ar);
                    client.ReceiveTimeout = timeoutMs;
                    client.SendTimeout = timeoutMs;
                    NetworkStream stream = client.GetStream();
                    byte[] ask = Encoding.UTF8.GetBytes("{\"id\":0,\"method\":\"health\"}\n");
                    stream.Write(ask, 0, ask.Length);
                    var buffer = new byte[4096];
                    int n = stream.Read(buffer, 0, buffer.Length);
                    string reply = Encoding.UTF8.GetString(buffer, 0, Math.Max(0, n));
                    return reply.Replace(" ", "").IndexOf("\"app\":\"T3LabRevit\"", StringComparison.Ordinal) >= 0;
                }
            }
            catch (Exception) { return false; }   // nothing of ours there
        }

        /// <summary>Stops accepting any token (the file stays: another window may use the same token).</summary>
        public static void Stop() => _token = null;

        /// <summary>Test hook: accept exactly this token (no file).</summary>
        internal static void UseForTest(string token) => _token = token;

        /// <summary>True when the request's "auth" is the token (compared in constant time).</summary>
        public static bool Check(object presented)
        {
            string expected = _token;
            if (expected == null || !(presented is string given)) return false;
            return SameText(expected, given.Trim());
        }

        /// <summary>Constant-time comparison of two strings (the time does not tell how many characters match).</summary>
        public static bool SameText(string a, string b)
        {
            if (a == null || b == null) return false;
            int diff = a.Length ^ b.Length;
            int n = Math.Max(a.Length, b.Length);
            for (int i = 0; i < n; i++)
            {
                char x = i < a.Length ? a[i] : '\0';
                char y = i < b.Length ? b[i] : '\0';
                diff |= x ^ y;
            }
            return diff == 0;
        }
    }
}
