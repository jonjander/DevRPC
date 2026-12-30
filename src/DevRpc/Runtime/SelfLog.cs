using System;
using System.IO;

namespace DevRpc.Runtime
{
    /// <summary>
    /// DevRpc's own diagnostics. Written to the process' original stderr (never through the console
    /// capture) so it does not loop back into the captured logs. Silenced with DEVRPC_QUIET=1.
    /// </summary>
    internal static class SelfLog
    {
        private static readonly object Lock = new object();
        private static TextWriter? s_writer;
        private static string? s_last;
        private static readonly bool Quiet = IsQuiet();

        /// <summary>Set by the console capture before it replaces Console.Error.</summary>
        public static void UseWriter(TextWriter writer)
        {
            lock (Lock) s_writer = writer;
        }

        /// <summary>Informational status (e.g. "connected"). Hidden when hosted: devrpc-host and the server already report it.</summary>
        public static void Info(string message)
        {
            if (Hosted) return;
            Write(message);
        }

        /// <summary>Set by the agent (devrpc-host reports connection state itself).</summary>
        public static volatile bool Hosted;

        public static void Write(string message)
        {
            if (Quiet) return;
            try
            {
                lock (Lock)
                {
                    // Avoid spamming the same message (e.g. reconnect failures).
                    if (message == s_last) return;
                    s_last = message;
                    var w = s_writer ?? Console.Error;
                    w.WriteLine("[DevRpc] " + message);
                    w.Flush();
                }
            }
            catch
            {
                // Diagnostics must never break the host application.
            }
        }

        private static bool IsQuiet()
        {
            try
            {
                var v = Environment.GetEnvironmentVariable("DEVRPC_QUIET");
                return v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }
    }
}
