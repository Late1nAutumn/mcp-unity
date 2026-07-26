#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using McpUnity.Utils;

namespace McpUnity.Unity
{
    /// <summary>
    /// Finds and closes listening sockets in this process by asking Winsock about handles directly,
    /// without needing a managed Socket to go through.
    ///
    /// This exists because a domain reload destroys every managed object without closing the sockets
    /// beneath them. A listening socket is a kernel object owned by the process, so it survives the
    /// reload still bound to its port while the object that opened it does not, leaving the port
    /// held with nothing in the Editor able to reach it -- and every later bind failing with
    /// AddressAlreadyInUse until the Editor is restarted.
    ///
    /// Sockets are located by scanning rather than by remembering a handle from when the listener
    /// started. Remembering does not work: handle values are indexes into the process handle table
    /// and are recycled, so a value saved earlier can name an entirely different socket by the time
    /// it is used. Observed in the Editor -- a handle recorded at startup answered getsockname with
    /// WSAEINVAL after the server stopped, meaning it had become a live but unbound socket, while
    /// the port stayed held by one that was never recorded. Scanning asks the OS what each handle is
    /// at the moment it matters, which is both self-validating and immune to recycling.
    /// </summary>
    internal static class McpNativeSocket
    {
        private const int AF_INET = 2;
        private const int AF_INET6 = 23;

        /// <summary>
        /// Windows hands out handles in multiples of four, and the table stays small in practice. A
        /// full sweep of this range costs a few milliseconds.
        /// </summary>
        private const long MaxHandleValue = 65536;

        [DllImport("Ws2_32.dll", SetLastError = true)]
        private static extern int closesocket(IntPtr s);

        [DllImport("Ws2_32.dll", SetLastError = true)]
        private static extern int getsockname(IntPtr s, byte[] addr, ref int addrlen);

        [DllImport("Ws2_32.dll", SetLastError = true)]
        private static extern int getpeername(IntPtr s, byte[] addr, ref int addrlen);

        /// <summary>
        /// The local port a handle is bound to, or -1 when it is not a bound TCP/IP socket.
        /// </summary>
        public static int GetLocalPort(IntPtr handle, out int winsockError)
        {
            winsockError = 0;

            if (handle == IntPtr.Zero)
            {
                return -1;
            }

            try
            {
                // Large enough for sockaddr_in6. Both sockaddr_in and sockaddr_in6 carry the family
                // in the first two bytes and the port, in network byte order, in the next two.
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
            catch (Exception)
            {
                return -1;
            }
        }

        /// <summary>
        /// Whether the handle is a connected socket. Listening sockets have no peer, so this is what
        /// separates the listener holding a port from the connections accepted through it -- which
        /// share that local port and must not be closed, since they may belong to a live client.
        /// </summary>
        private static bool IsConnected(IntPtr handle)
        {
            try
            {
                var buffer = new byte[128];
                int length = buffer.Length;
                return getpeername(handle, buffer, ref length) == 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>
        /// Every listening socket in this process bound to the given port.
        /// </summary>
        public static List<IntPtr> FindListeners(int port)
        {
            var listeners = new List<IntPtr>();

            for (long value = 4; value <= MaxHandleValue; value += 4)
            {
                var handle = new IntPtr(value);

                if (GetLocalPort(handle, out _) != port)
                {
                    continue;
                }

                if (IsConnected(handle))
                {
                    continue;
                }

                listeners.Add(handle);
            }

            return listeners;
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

                McpLogger.LogWarning($"closesocket(0x{handle.ToInt64():X}) failed with Winsock error {Marshal.GetLastWin32Error()}.");
                return false;
            }
            catch (Exception ex)
            {
                McpLogger.LogWarning($"Could not close socket handle 0x{handle.ToInt64():X}: {ex.Message}");
                return false;
            }
        }
    }
}
#endif
