#if UNITY_EDITOR
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using McpUnity.Utils;
using Newtonsoft.Json.Linq;

namespace McpUnity.Unity
{
    /// <summary>
    /// Thin wrapper over the two Winsock calls needed to inspect and close a socket by handle
    /// alone, without a managed Socket object to go through.
    /// </summary>
    internal static class McpNativeSocket
    {
        private const int AF_INET = 2;
        private const int AF_INET6 = 23;

        [DllImport("Ws2_32.dll", SetLastError = true)]
        private static extern int closesocket(IntPtr s);

        [DllImport("Ws2_32.dll", SetLastError = true)]
        private static extern int getsockname(IntPtr s, byte[] addr, ref int addrlen);

        /// <summary>
        /// Reads the local port a handle is bound to, or -1 when the handle is not a bound socket.
        ///
        /// This is the guard that makes closing a remembered handle safe: handle values are indexes
        /// into the process handle table and get recycled, so a remembered value can end up pointing
        /// at something entirely different. Asking the OS what the handle actually is, and refusing
        /// to touch it unless it is a socket bound to the port we expect, is what stops this from
        /// closing an unrelated socket, file, or pipe.
        /// </summary>
        public static int GetBoundPort(IntPtr handle)
        {
            return GetBoundPort(handle, out _);
        }

        /// <summary>
        /// As above, additionally reporting the Winsock error so a failure can be told apart from a
        /// handle that simply is not a socket.
        /// </summary>
        public static int GetBoundPort(IntPtr handle, out int winsockError)
        {
            winsockError = 0;

            if (handle == IntPtr.Zero)
            {
                return -1;
            }

            try
            {
                // Large enough for sockaddr_in6. Both sockaddr_in and sockaddr_in6 carry the family
                // in the first two bytes and the port, network byte order, in the next two.
                var buffer = new byte[128];
                int length = buffer.Length;

                if (getsockname(handle, buffer, ref length) != 0)
                {
                    winsockError = Marshal.GetLastWin32Error();
                    return -1;
                }

                short family = BitConverter.ToInt16(buffer, 0);
                if (family != AF_INET && family != AF_INET6)
                {
                    return -1;
                }

                return (buffer[2] << 8) | buffer[3];
            }
            catch (Exception ex)
            {
                McpLogger.LogWarning($"Could not inspect socket handle: {ex.Message}");
                return -1;
            }
        }

        /// <summary>
        /// Closes a socket by handle. This is the call that actually releases the port; it needs no
        /// managed object and cannot be blocked by a close handshake.
        /// </summary>
        public static bool Close(IntPtr handle)
        {
            try
            {
                if (closesocket(handle) == 0)
                {
                    return true;
                }

                McpLogger.LogWarning($"closesocket failed with Winsock error {Marshal.GetLastWin32Error()}.");
                return false;
            }
            catch (Exception ex)
            {
                McpLogger.LogWarning($"Could not close socket handle: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// Remembers the listening socket's raw handle outside the managed domain, so the port it holds
    /// can still be released after that domain is gone.
    ///
    /// A domain reload destroys every managed object, including the WebSocketServer and the Socket
    /// wrapper around the listener, but the socket itself is a kernel object owned by the process
    /// and survives untouched -- still bound, still holding the port, and now with nothing left in
    /// the Editor that knows it exists. That is why the port can end up stuck until the Editor is
    /// restarted: it is not that closing it fails, it is that the handle needed to close it was
    /// lost. Writing the handle somewhere that outlives the domain is what makes recovery possible.
    ///
    /// The record is written to Library/, which is machine-local, per-project and not version
    /// controlled. Because a file also outlives the process -- unlike the handle it describes -- it
    /// records the process id and start time, and is ignored unless both match the running Editor.
    /// Without that a record left behind by a crashed Editor would be read by a later one, where
    /// the same handle value means something else entirely.
    /// </summary>
    internal static class McpListenerHandleStore
    {
        private const string RelativePath = "Library/McpUnity/listener.json";

        private static string FilePath => Path.Combine(
            Path.GetDirectoryName(UnityEngine.Application.dataPath) ?? string.Empty,
            RelativePath);

        /// <summary>
        /// Records the handle of a listener that has just started.
        /// </summary>
        public static void Save(int port, IntPtr handle)
        {
            if (handle == IntPtr.Zero)
            {
                return;
            }

            try
            {
                Process process = Process.GetCurrentProcess();
                var record = new JObject
                {
                    ["processId"] = process.Id,
                    ["processStartTicks"] = process.StartTime.Ticks.ToString(CultureInfo.InvariantCulture),
                    ["port"] = port,
                    ["handle"] = handle.ToInt64().ToString(CultureInfo.InvariantCulture)
                };

                string path = FilePath;
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, record.ToString());
            }
            catch (Exception ex)
            {
                McpLogger.LogWarning($"Could not record the listener handle: {ex.Message}");
            }
        }

        /// <summary>
        /// Reads back a handle recorded by this same Editor process. Returns false when there is no
        /// record, when it belongs to a different process, or when it cannot be read.
        /// </summary>
        public static bool TryLoad(out int port, out IntPtr handle)
        {
            port = 0;
            handle = IntPtr.Zero;

            try
            {
                string path = FilePath;
                if (!File.Exists(path))
                {
                    return false;
                }

                JObject record = JObject.Parse(File.ReadAllText(path));
                Process process = Process.GetCurrentProcess();

                // Process ids are recycled, so the start time has to agree as well before the
                // recorded handle can be assumed to mean anything in this process.
                if ((int?)record["processId"] != process.Id ||
                    (string)record["processStartTicks"] != process.StartTime.Ticks.ToString(CultureInfo.InvariantCulture))
                {
                    McpLogger.LogInfo("Ignoring a listener handle recorded by a different Editor process.");
                    return false;
                }

                port = (int?)record["port"] ?? 0;
                handle = new IntPtr(long.Parse((string)record["handle"], CultureInfo.InvariantCulture));
                return handle != IntPtr.Zero;
            }
            catch (Exception ex)
            {
                McpLogger.LogWarning($"Could not read the recorded listener handle: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Drops the record. Called once the listener has been closed normally, and after a handle
        /// has been reclaimed, so a stale entry is never acted on twice.
        /// </summary>
        public static void Clear()
        {
            try
            {
                string path = FilePath;
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                McpLogger.LogWarning($"Could not clear the recorded listener handle: {ex.Message}");
            }
        }
    }
}
#endif
