using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Avalonia.Controls;
using NebulaAuth.Model;

namespace NebulaAuth.Core;

/// <summary>
///     Forwards the FreeDesktop startup notification token (<c>DESKTOP_STARTUP_ID</c> / <c>XDG_ACTIVATION_TOKEN</c>)
///     to the first interactive X11 window before it is mapped, and broadcasts the X11 <c>remove: ID=...</c> completion
///     message right after the first frame. Avalonia's X11 backend does not implement startup notification, which on
///     compositors such as GNOME Mutter (Wayland / XWayland) otherwise leaves the app in <c>STARTING</c> until the
///     compositor timeout expires (delaying the dock running indicator / icon) and can open the window behind others.
/// </summary>
internal static class LinuxStartupNotification
{
    private const string ENV_STARTUP_ID = "DESKTOP_STARTUP_ID";
    private const string ENV_XDG_ACTIVATION_TOKEN = "XDG_ACTIVATION_TOKEN";
    private const int PROP_MODE_REPLACE = 0;
    private const int CLIENT_MESSAGE = 33;
    private const int CLIENT_MESSAGE_CHUNK_BYTES = 20;
    private const int MAX_STARTUP_ID_LENGTH = 4096;
    private const nint PROPERTY_CHANGE_MASK = 1 << 22;

    public static void ApplyBeforeShow(Window window)
    {
        if (!OperatingSystem.IsLinux()) return;

        var startupId = Environment.GetEnvironmentVariable(ENV_STARTUP_ID);
        if (string.IsNullOrEmpty(startupId))
            startupId = Environment.GetEnvironmentVariable(ENV_XDG_ACTIVATION_TOKEN);
        if (string.IsNullOrEmpty(startupId)) return;

        // Consume the launch token once (per the freedesktop startup-notification / xdg-activation specs) so child
        // processes such as the embedded browser do not inherit a stale token.
        Environment.SetEnvironmentVariable(ENV_STARTUP_ID, null);
        Environment.SetEnvironmentVariable(ENV_XDG_ACTIVATION_TOKEN, null);

        if (startupId.Length > MAX_STARTUP_ID_LENGTH || startupId.Contains('\0')) return;

        var handle = window.TryGetPlatformHandle();
        if (handle is not {HandleDescriptor: "XID"} || handle.Handle == IntPtr.Zero) return;

        var xid = handle.Handle;
        var display = IntPtr.Zero;
        try
        {
            display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) return;

            var startupIdAtom = XInternAtom(display, "_NET_STARTUP_ID", false);
            var utf8Atom = XInternAtom(display, "UTF8_STRING", false);
            if (startupIdAtom != IntPtr.Zero && utf8Atom != IntPtr.Zero)
            {
                var bytes = Encoding.UTF8.GetBytes(startupId);
                XChangeProperty(display, xid, startupIdAtom, utf8Atom, 8, PROP_MODE_REPLACE, bytes,
                    bytes.Length);
            }

            if (TryParseTimestamp(startupId, out var timestamp) && timestamp != 0)
            {
                var userTimeAtom = XInternAtom(display, "_NET_WM_USER_TIME", false);
                var cardinalAtom = XInternAtom(display, "CARDINAL", false);
                if (userTimeAtom != IntPtr.Zero && cardinalAtom != IntPtr.Zero)
                {
                    nuint value = timestamp;
                    XChangeProperty(display, xid, userTimeAtom, cardinalAtom, 32, PROP_MODE_REPLACE,
                        ref value, 1);
                }
            }

            // Round-trip sync guarantees the X server processes the properties before Avalonia's X11 connection maps the window
            XSync(display, false);
        }
        catch (Exception ex)
        {
            Shell.Logger.Debug(ex, "Failed to apply _NET_STARTUP_ID");
            return;
        }
        finally
        {
            if (display != IntPtr.Zero)
            {
                try
                {
                    XCloseDisplay(display);
                }
                catch
                {
                    // ignored
                }
            }
        }

        // Send the startup-notification "remove:" broadcast right after the window maps and renders its first frame
        // so the compositor first associates the mapped window with the launch token (focus / workspace) and then
        // immediately transitions the app from STARTING to RUNNING (dock indicator and busy cursor).
        var completed = 0;
        EventHandler? onOpened = null;
        EventHandler? onClosed = null;

        void CompleteOnce()
        {
            if (Interlocked.Exchange(ref completed, 1) != 0) return;
            window.Opened -= onOpened;
            window.Closed -= onClosed;
            BroadcastStartupComplete(xid, startupId);
        }

        onOpened = (_, _) => window.RequestAnimationFrame(_ => CompleteOnce());
        onClosed = (_, _) => CompleteOnce();
        window.Opened += onOpened;
        window.Closed += onClosed;
    }

    private static void BroadcastStartupComplete(IntPtr sourceWindow, string startupId)
    {
        var display = IntPtr.Zero;
        try
        {
            display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero) return;

            var beginAtom = XInternAtom(display, "_NET_STARTUP_INFO_BEGIN", false);
            var contAtom = XInternAtom(display, "_NET_STARTUP_INFO", false);
            if (beginAtom == IntPtr.Zero || contAtom == IntPtr.Zero) return;

            var rootWindow = XDefaultRootWindow(display);
            if (rootWindow == IntPtr.Zero) return;

            // Per freedesktop startup-notification spec: UTF-8 "remove: ID=\"<escaped>\"\0", chunked into 20-byte
            // ClientMessage events (_NET_STARTUP_INFO_BEGIN for the first chunk, _NET_STARTUP_INFO for the rest).
            var escaped = startupId.Replace("\\", "\\\\").Replace("\"", "\\\"");
            var textBytes = Encoding.UTF8.GetBytes($"remove: ID=\"{escaped}\"");
            var payload = new byte[textBytes.Length + 1];
            Buffer.BlockCopy(textBytes, 0, payload, 0, textBytes.Length);

            var ev = new XClientMessageEvent
            {
                Type = CLIENT_MESSAGE,
                SendEvent = 1,
                Display = display,
                Window = sourceWindow,
                MessageType = beginAtom,
                Format = 8
            };

            for (var offset = 0; offset < payload.Length; offset += CLIENT_MESSAGE_CHUNK_BYTES)
            {
                ev.Data = default;
                var len = Math.Min(CLIENT_MESSAGE_CHUNK_BYTES, payload.Length - offset);
                var dst = MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref ev.Data, 1));
                payload.AsSpan(offset, len).CopyTo(dst);

                XSendEvent(display, rootWindow, false, PROPERTY_CHANGE_MASK, ref ev);
                ev.MessageType = contAtom;
            }

            XSync(display, false);
        }
        catch (Exception ex)
        {
            Shell.Logger.Debug(ex, "Failed to broadcast X11 startup notification completion");
        }
        finally
        {
            if (display != IntPtr.Zero)
            {
                try
                {
                    XCloseDisplay(display);
                }
                catch
                {
                    // ignored
                }
            }
        }
    }

    private static bool TryParseTimestamp(string startupId, out uint timestamp)
    {
        timestamp = 0;
        var marker = startupId.LastIndexOf("_TIME", StringComparison.Ordinal);
        if (marker < 0) return false;
        var slice = startupId.AsSpan(marker + 5);
        return uint.TryParse(slice, NumberStyles.None, CultureInfo.InvariantCulture, out timestamp);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XClientMessageData
    {
        public nint Word0;
        public nint Word1;
        public nint Word2;
        public nint Word3;
        public nint Word4;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XClientMessageEvent
    {
        public int Type;
        public nint Serial;
        public int SendEvent;
        public nint Display;
        public nint Window;
        public nint MessageType;
        public int Format;
        public XClientMessageData Data;
        // Pad to full XEvent size (24 * sizeof(long) in Xlib)
        private nint _pad0, _pad1, _pad2, _pad3, _pad4, _pad5, _pad6, _pad7, _pad8, _pad9, _pad10, _pad11;
    }

    [DllImport("libX11.so.6")]
    private static extern IntPtr XOpenDisplay(IntPtr displayName);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern IntPtr XDefaultRootWindow(IntPtr display);

    [DllImport("libX11.so.6", CharSet = CharSet.Ansi)]
    private static extern IntPtr XInternAtom(IntPtr display, string atomName,
        [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);

    [DllImport("libX11.so.6")]
    private static extern int XChangeProperty(IntPtr display, IntPtr window, IntPtr property, IntPtr type,
        int format, int mode, byte[] data, int numElements);

    [DllImport("libX11.so.6")]
    private static extern int XChangeProperty(IntPtr display, IntPtr window, IntPtr property, IntPtr type,
        int format, int mode, ref nuint data, int numElements);

    [DllImport("libX11.so.6")]
    private static extern int XSendEvent(IntPtr display, IntPtr window,
        [MarshalAs(UnmanagedType.Bool)] bool propagate, nint eventMask, ref XClientMessageEvent eventSend);

    [DllImport("libX11.so.6")]
    private static extern int XSync(IntPtr display, [MarshalAs(UnmanagedType.Bool)] bool discard);
}
