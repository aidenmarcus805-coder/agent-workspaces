// SPDX-License-Identifier: MPL-2.0
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using WinTimer = System.Windows.Forms.Timer;

namespace Quartz.WorkspaceSwitcher
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            bool created = false;
            Mutex mutex = null;
            try
            {
                mutex = new Mutex(true, "QuartzWorkspaceSwitcher.SingleInstance", out created);
            }
            catch (AbandonedMutexException)
            {
                created = true;
            }

            if (!created)
            {
                Ipc.Send(args);
                if (mutex != null) mutex.Dispose();
                return;
            }

            Log.Write("dpi awareness: " + EnableDpiAwareness());

            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e)
            {
                Log.Write("unhandled UI exception: " + e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                Log.Write("fatal exception: " + e.ExceptionObject);
            };

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            using (SwitcherContext ctx = new SwitcherContext(args))
            {
                Application.Run(ctx);
            }

            if (mutex != null)
            {
                mutex.ReleaseMutex();
                mutex.Dispose();
            }
        }

        // Per-Monitor V2 keeps every coordinate the switcher handles (Screen,
        // GetWindowRect, thumbnails, cua-driver input) in physical pixels on
        // mixed-DPI setups. Windows older than 10 1703 fall back to system-aware.
        static string EnableDpiAwareness()
        {
            try
            {
                if (Native.SetProcessDpiAwarenessContext(Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2)) return "per-monitor-v2";
                Log.Write("SetProcessDpiAwarenessContext failed: error " + Marshal.GetLastWin32Error());
            }
            catch (EntryPointNotFoundException)
            {
            }
            return Native.SetProcessDPIAware() ? "system" : "unaware";
        }
    }

    // A second instance forwards its command line to the running switcher.
    static class Ipc
    {
        public const int WM_COPYDATA = 0x004A;
        const int CopyDataTag = 0x51575331;
        const uint SMTO_ABORTIFHUNG = 0x0002;
        public const string WindowTitle = "Quartz Workspace Switcher";

        [StructLayout(LayoutKind.Sequential)]
        public struct COPYDATASTRUCT
        {
            public IntPtr dwData;
            public int cbData;
            public IntPtr lpData;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr FindWindow(string className, string windowName);

        [DllImport("user32.dll")]
        static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam, ref COPYDATASTRUCT lParam, uint flags, uint timeout, out IntPtr result);

        [DllImport("user32.dll")]
        static extern bool AllowSetForegroundWindow(int processId);

        public static void Send(string[] args)
        {
            if (args == null || args.Length == 0) return;

            IntPtr hwnd = FindWindow(null, WindowTitle);
            if (hwnd == IntPtr.Zero) return;

            // We were launched by the foreground app (Codex); let the switcher take focus.
            try { AllowSetForegroundWindow(-1); }
            catch { }

            string payload = string.Join("\n", args);
            IntPtr mem = Marshal.StringToHGlobalUni(payload);
            try
            {
                COPYDATASTRUCT cds = new COPYDATASTRUCT();
                cds.dwData = (IntPtr)CopyDataTag;
                cds.cbData = (payload.Length + 1) * 2;
                cds.lpData = mem;
                IntPtr result;
                SendMessageTimeout(hwnd, WM_COPYDATA, IntPtr.Zero, ref cds, SMTO_ABORTIFHUNG, 5000, out result);
            }
            finally
            {
                Marshal.FreeHGlobal(mem);
            }
        }

        public static string[] Read(Message m)
        {
            if (m.LParam == IntPtr.Zero) return null;
            COPYDATASTRUCT cds = (COPYDATASTRUCT)Marshal.PtrToStructure(m.LParam, typeof(COPYDATASTRUCT));
            if (cds.dwData != (IntPtr)CopyDataTag || cds.lpData == IntPtr.Zero || cds.cbData < 2) return null;
            string text = Marshal.PtrToStringUni(cds.lpData, cds.cbData / 2 - 1);
            return text.Split('\n');
        }
    }

    static class Native
    {
        public const int WM_HOTKEY = 0x0312;
        public const int WM_MOUSEACTIVATE = 0x0021;
        public const int MA_NOACTIVATE = 3;
        public const uint MOD_ALT = 0x0001;
        public const uint MOD_CONTROL = 0x0002;
        public const uint MOD_SHIFT = 0x0004;
        public const uint MOD_NOREPEAT = 0x4000;
        public const int SW_RESTORE = 9;
        public const int SW_MAXIMIZE = 3;
        public const int GWLP_HWNDPARENT = -8;
        public const uint GA_ROOTOWNER = 3;
        public const int SW_HIDE = 0;
        public const int SW_SHOWNOACTIVATE = 4;
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOZORDER = 0x0004;
        public const uint SWP_NOACTIVATE = 0x0010;
        public const uint SWP_SHOWWINDOW = 0x0040;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public const int CURSOR_SHOWING = 0x1;
        public const int DWM_TNP_RECTDESTINATION = 0x00000001;
        public const int DWM_TNP_RECTSOURCE = 0x00000002;
        public const int DWM_TNP_OPACITY = 0x00000004;
        public const int DWM_TNP_VISIBLE = 0x00000008;
        public const int DWM_TNP_SOURCECLIENTAREAONLY = 0x00000010;
        public const int WS_EX_TOPMOST = 0x00000008;
        public const int WS_EX_TRANSPARENT = 0x00000020;
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_LAYERED = 0x00080000;
        public const int WS_EX_NOACTIVATE = 0x08000000;

        [StructLayout(LayoutKind.Sequential)]
        public struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE
        {
            public int cx;
            public int cy;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WINDOWPLACEMENT
        {
            public int length;
            public int flags;
            public int showCmd;
            public POINT ptMinPosition;
            public POINT ptMaxPosition;
            public RECT rcNormalPosition;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DWM_THUMBNAIL_PROPERTIES
        {
            public int dwFlags;
            public RECT rcDestination;
            public RECT rcSource;
            public byte opacity;
            public bool fVisible;
            public bool fSourceClientAreaOnly;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceKey;
        }

        public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsZoomed(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
        public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

        [StructLayout(LayoutKind.Sequential)]
        public struct CURSORINFO
        {
            public int cbSize;
            public int flags;
            public IntPtr hCursor;
            public POINT ptScreenPos;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ICONINFO
        {
            public bool fIcon;
            public int xHotspot;
            public int yHotspot;
            public IntPtr hbmMask;
            public IntPtr hbmColor;
        }

        [DllImport("user32.dll")]
        public static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        public static extern bool AttachThreadInput(uint attach, uint attachTo, bool on);

        [DllImport("kernel32.dll")]
        public static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        public static extern bool GetCursorInfo(ref CURSORINFO info);

        [DllImport("user32.dll")]
        public static extern bool GetIconInfo(IntPtr hIcon, out ICONINFO info);

        [DllImport("user32.dll")]
        public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string windowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(IntPtr hWnd, StringBuilder name, int count);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int command);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll")]
        public static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT placement);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT placement);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        public static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool EnumDisplayDevices(string device, uint devNum, ref DISPLAY_DEVICE displayDevice, uint flags);

        // Connecting and Configuring Displays (CCD) API, used for stable monitor identities.
        public const uint QDC_ONLY_ACTIVE_PATHS = 0x2;
        public const int ERROR_SUCCESS = 0;
        public const int ERROR_INSUFFICIENT_BUFFER = 122;
        public const int DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
        public const int DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME = 4;

        [StructLayout(LayoutKind.Sequential)]
        public struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DISPLAYCONFIG_RATIONAL
        {
            public uint Numerator;
            public uint Denominator;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DISPLAYCONFIG_PATH_SOURCE_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DISPLAYCONFIG_PATH_TARGET_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public int outputTechnology;
            public int rotation;
            public int scaling;
            public DISPLAYCONFIG_RATIONAL refreshRate;
            public int scanLineOrdering;
            public int targetAvailable;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DISPLAYCONFIG_PATH_INFO
        {
            public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
            public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
            public uint flags;
        }

        // Only its size matters here: QueryDisplayConfig requires the mode array.
        [StructLayout(LayoutKind.Sequential, Size = 64)]
        public struct DISPLAYCONFIG_MODE_INFO
        {
            public int infoType;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct DISPLAYCONFIG_DEVICE_INFO_HEADER
        {
            public int type;
            public int size;
            public LUID adapterId;
            public uint id;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string viewGdiDeviceName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct DISPLAYCONFIG_ADAPTER_NAME
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string adapterDevicePath;
        }

        [DllImport("user32.dll")]
        public static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        public static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
            ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        public static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

        [DllImport("user32.dll")]
        public static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_ADAPTER_NAME requestPacket);

        public const uint LWA_ALPHA = 0x2;
        public const uint SPI_GETDESKWALLPAPER = 0x0073;
        public const int ULW_ALPHA = 0x2;

        [DllImport("user32.dll")]
        public static extern bool SetLayeredWindowAttributes(IntPtr hWnd, uint colorKey, byte alpha, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleDC(IntPtr hDC);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern bool SystemParametersInfo(uint action, uint param, StringBuilder pvParam, uint winIni);

        [DllImport("dwmapi.dll")]
        public static extern int DwmRegisterThumbnail(IntPtr destination, IntPtr source, out IntPtr thumbnail);

        [DllImport("dwmapi.dll")]
        public static extern int DwmUnregisterThumbnail(IntPtr thumbnail);

        [DllImport("dwmapi.dll")]
        public static extern int DwmUpdateThumbnailProperties(IntPtr thumbnail, ref DWM_THUMBNAIL_PROPERTIES properties);

        public const int DWMWA_CLOAKED = 14;
        public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        public const int DWMWA_USE_IMMERSIVE_DARK_MODE_OLD = 19;
        public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
        public const int DWMWCP_DONOTROUND = 1;
        public const int DWMWCP_ROUND = 2;
        public const int DWMWCP_ROUNDSMALL = 3;
        public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
        public const int DWMSBT_MAINWINDOW = 2;
        public const int WM_NCACTIVATE = 0x0086;

        [StructLayout(LayoutKind.Sequential)]
        struct MARGINS { public int Left, Right, Top, Bottom; }

        [DllImport("dwmapi.dll")]
        static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("dwmapi.dll")]
        static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);

        // Best effort: unsupported attributes on older builds just return an error HRESULT.
        public static bool TrySetDwm(IntPtr hwnd, int attribute, int value)
        {
            if (hwnd == IntPtr.Zero) return false;
            try { return DwmSetWindowAttribute(hwnd, attribute, ref value, 4) == 0; }
            catch { return false; }
        }

        public static bool IsCloaked(IntPtr hwnd)
        {
            try
            {
                int cloaked;
                return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out cloaked, 4) == 0 && cloaked != 0;
            }
            catch { return false; }
        }

        public static void ApplyChrome(IntPtr hwnd, int cornerPreference)
        {
            if (!TrySetDwm(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, Glass.Dark ? 1 : 0))
            {
                TrySetDwm(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE_OLD, Glass.Dark ? 1 : 0);
            }
            TrySetDwm(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, cornerPreference);
        }

        // System chrome plus the native Mica backdrop under the whole client
        // area (Windows 11 22H2+): fully transparent pixels show Mica. False
        // where DWM has no system backdrop; the caller then paints its own.
        // Mica follows the window's active state, so callers keep their
        // frame active (WM_NCACTIVATE) for it not to drop to its flat fill.
        public static bool ApplyMica(IntPtr hwnd, int cornerPreference)
        {
            ApplyChrome(hwnd, cornerPreference);
            if (!Glass.Transparent)
            {
                TrySetDwm(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, 1);
                return false;
            }
            if (!TrySetDwm(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, DWMSBT_MAINWINDOW)) return false;
            MARGINS sheet = new MARGINS();
            sheet.Left = sheet.Right = sheet.Top = sheet.Bottom = -1;
            try { return DwmExtendFrameIntoClientArea(hwnd, ref sheet) == 0; }
            catch { return false; }
        }

        public static string GetClassName(IntPtr hWnd)
        {
            StringBuilder sb = new StringBuilder(256);
            GetClassName(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        public static string GetWindowText(IntPtr hWnd)
        {
            StringBuilder sb = new StringBuilder(512);
            GetWindowText(hWnd, sb, sb.Capacity);
            return sb.ToString();
        }

        public static Rectangle ToRectangle(RECT r)
        {
            return Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
        }

        // Per-pixel-alpha layered window update (smooth anti-aliased edges).
        public static void ApplyLayeredBitmap(IntPtr hwnd, Bitmap bitmap, Point location, byte alpha)
        {
            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr old = IntPtr.Zero;
            try
            {
                hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
                old = SelectObject(memDc, hBitmap);
                SIZE size = new SIZE();
                size.cx = bitmap.Width;
                size.cy = bitmap.Height;
                POINT source = new POINT();
                POINT dest = new POINT();
                dest.X = location.X;
                dest.Y = location.Y;
                BLENDFUNCTION blend = new BLENDFUNCTION();
                blend.BlendOp = 0;
                blend.BlendFlags = 0;
                blend.SourceConstantAlpha = alpha;
                blend.AlphaFormat = 1;
                UpdateLayeredWindow(hwnd, screenDc, ref dest, ref size, memDc, ref source, 0, ref blend, ULW_ALPHA);
            }
            finally
            {
                if (old != IntPtr.Zero) SelectObject(memDc, old);
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
            }
        }
    }

    // Structured JSON over System.Web.Extensions: objects are
    // Dictionary<string, object>, arrays object[], numbers int/long/decimal.
    static class Json
    {
        static JavaScriptSerializer Make()
        {
            JavaScriptSerializer s = new JavaScriptSerializer();
            s.MaxJsonLength = int.MaxValue;
            s.RecursionLimit = 256;
            return s;
        }

        public static Dictionary<string, object> ParseObject(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            if (text[0] == '﻿') text = text.Substring(1);
            return Make().DeserializeObject(text) as Dictionary<string, object>;
        }

        public static string Serialize(object value)
        {
            return Make().Serialize(value);
        }

        public static bool Bool(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v is bool && (bool)v;
        }

        public static Dictionary<string, object> Obj(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v)) return v as Dictionary<string, object>;
            return null;
        }

        public static string Str(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v)) return v as string;
            return null;
        }

        public static long Num(Dictionary<string, object> d, string key, long fallback)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return fallback;
            if (v is int || v is long || v is decimal || v is double || v is float)
            {
                try { return Convert.ToInt64(v); }
                catch { }
            }
            return fallback;
        }

        public static List<object> Items(Dictionary<string, object> d, string key)
        {
            List<object> result = new List<object>();
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null || v is string || v is IDictionary) return result;
            IEnumerable items = v as IEnumerable;
            if (items == null) return result;
            foreach (object item in items) result.Add(item);
            return result;
        }

    }

    // Cross-process lock shared with state.cjs: an exclusively created sibling
    // file. Locks older than 3s are from a crashed writer and are broken; after
    // the wait the caller proceeds unlocked rather than freezing the UI.
    sealed class FileLock : IDisposable
    {
        FileStream stream;

        public static FileLock Acquire(string path, int waitMs)
        {
            FileLock result = new FileLock();
            int deadline = Environment.TickCount + waitMs;
            while (true)
            {
                try
                {
                    result.stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Delete, 1, FileOptions.DeleteOnClose);
                    return result;
                }
                catch (IOException)
                {
                    try
                    {
                        if (File.Exists(path) && (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalMilliseconds > 3000)
                        {
                            File.Delete(path);
                            continue;
                        }
                    }
                    catch { }
                }
                catch (UnauthorizedAccessException) { }
                if (Environment.TickCount - deadline >= 0) throw new IOException("Workspace state lock timed out: " + path);
                Thread.Sleep(15);
            }
        }

        public void Dispose()
        {
            if (stream != null)
            {
                try { stream.Dispose(); }
                catch { }
                stream = null;
            }
        }
    }

    class WorkspaceInfo
    {
        public string Id;
        public string Label;
        public string Display;
        public string Status;
        public Rectangle Bounds;
        // False only when state.json says so: its monitor is gone.
        public bool Connected = true;
        // Ownership generation (state.cjs): bumped by every status transition.
        public long Generation = 1;
        public string AssignedThreadTitle;
        public object[] RouteApps;
    }

    class ActivityInfo
    {
        public string State;
        public string Tool;
        public string App;
        public long At;
        // Input commands the driver is executing right now; -1 when the
        // wrapper that wrote the entry does not report it.
        public long InFlight;

        // busy / waiting / idle; heartbeats from a vanished wrapper go stale.
        public string Effective()
        {
            long age = StateStore.NowMs() - At;
            if (State == "busy" && age < 15000) return "busy";
            if (State == "waiting" && age < 30000) return "waiting";
            return "idle";
        }

        // True while an agent's input may still be landing on its workspace.
        public bool InputInFlight()
        {
            if (StateStore.NowMs() - At >= 15000) return false;
            return InFlight >= 0 ? InFlight > 0 : State == "busy";
        }
    }

    class DisplayInfo
    {
        public string DeviceName;
        // Monitor device interface id (EnumDisplayDevices DeviceID); identical
        // for monitors of the same virtual-display driver on some setups.
        public string Key;
        // "<adapter device path>#<CCD target id>": unique per active monitor.
        public string TargetKey;
        public string Adapter;
        public Rectangle Bounds;
        public bool Primary;
    }

    static class Displays
    {
        const uint EDD_GET_DEVICE_INTERFACE_NAME = 0x1;

        public static List<DisplayInfo> Enumerate()
        {
            Dictionary<string, string> adapters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (uint i = 0; i < 64; i++)
            {
                Native.DISPLAY_DEVICE adapter = new Native.DISPLAY_DEVICE();
                adapter.cb = Marshal.SizeOf(typeof(Native.DISPLAY_DEVICE));
                if (!Native.EnumDisplayDevices(null, i, ref adapter, 0)) break;
                if (!string.IsNullOrEmpty(adapter.DeviceName)) adapters[adapter.DeviceName] = adapter.DeviceString ?? "";
            }

            Dictionary<string, string> targets = TargetKeys();
            List<DisplayInfo> list = new List<DisplayInfo>();
            foreach (Screen screen in Screen.AllScreens)
            {
                DisplayInfo d = new DisplayInfo();
                d.DeviceName = screen.DeviceName;
                d.Bounds = screen.Bounds;
                d.Primary = screen.Primary;
                string name;
                d.Adapter = adapters.TryGetValue(screen.DeviceName, out name) ? name : "";
                string target;
                if (targets.TryGetValue(screen.DeviceName, out target)) d.TargetKey = target;
                Native.DISPLAY_DEVICE monitor = new Native.DISPLAY_DEVICE();
                monitor.cb = Marshal.SizeOf(typeof(Native.DISPLAY_DEVICE));
                if (Native.EnumDisplayDevices(screen.DeviceName, 0, ref monitor, EDD_GET_DEVICE_INTERFACE_NAME))
                {
                    d.Key = monitor.DeviceID;
                }
                list.Add(d);
            }
            return list;
        }

        // GDI display name -> "<adapter device path>#<target id>" for every
        // active monitor. The CCD adapter LUID only lives for one boot, so it is
        // resolved to the adapter's device path; with the target id that is
        // stable across reboots and renumbering, and distinct even when monitors
        // share an EnumDisplayDevices DeviceID. A source driving several targets
        // (clone mode) is ambiguous and gets no key.
        static Dictionary<string, string> TargetKeys()
        {
            Dictionary<string, string> keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            Native.DISPLAYCONFIG_PATH_INFO[] paths = QueryActivePaths();
            if (paths == null) return keys;
            HashSet<string> ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<long, string> adapterPaths = new Dictionary<long, string>();
            foreach (Native.DISPLAYCONFIG_PATH_INFO path in paths)
            {
                string gdiName = SourceName(path.sourceInfo);
                string adapter = AdapterPath(path.targetInfo.adapterId, adapterPaths);
                if (string.IsNullOrEmpty(gdiName) || string.IsNullOrEmpty(adapter)) continue;
                if (keys.ContainsKey(gdiName)) ambiguous.Add(gdiName);
                else keys[gdiName] = adapter + "#" + path.targetInfo.id;
            }
            foreach (string gdiName in ambiguous) keys.Remove(gdiName);
            return keys;
        }

        static Native.DISPLAYCONFIG_PATH_INFO[] QueryActivePaths()
        {
            // The topology can change between sizing and querying; retry then.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint pathCount;
                uint modeCount;
                int rc = Native.GetDisplayConfigBufferSizes(Native.QDC_ONLY_ACTIVE_PATHS, out pathCount, out modeCount);
                if (rc != Native.ERROR_SUCCESS)
                {
                    Log.Write("GetDisplayConfigBufferSizes failed: error " + rc);
                    return null;
                }
                Native.DISPLAYCONFIG_PATH_INFO[] paths = new Native.DISPLAYCONFIG_PATH_INFO[pathCount];
                Native.DISPLAYCONFIG_MODE_INFO[] modes = new Native.DISPLAYCONFIG_MODE_INFO[modeCount];
                rc = Native.QueryDisplayConfig(Native.QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
                if (rc == Native.ERROR_SUCCESS)
                {
                    if (pathCount < paths.Length) Array.Resize(ref paths, (int)pathCount);
                    return paths;
                }
                if (rc != Native.ERROR_INSUFFICIENT_BUFFER)
                {
                    Log.Write("QueryDisplayConfig failed: error " + rc);
                    return null;
                }
            }
            Log.Write("QueryDisplayConfig: topology kept changing");
            return null;
        }

        static string SourceName(Native.DISPLAYCONFIG_PATH_SOURCE_INFO source)
        {
            Native.DISPLAYCONFIG_SOURCE_DEVICE_NAME request = new Native.DISPLAYCONFIG_SOURCE_DEVICE_NAME();
            request.header.type = Native.DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
            request.header.size = Marshal.SizeOf(typeof(Native.DISPLAYCONFIG_SOURCE_DEVICE_NAME));
            request.header.adapterId = source.adapterId;
            request.header.id = source.id;
            return Native.DisplayConfigGetDeviceInfo(ref request) == Native.ERROR_SUCCESS ? request.viewGdiDeviceName : null;
        }

        static string AdapterPath(Native.LUID adapterId, Dictionary<long, string> cache)
        {
            long luid = ((long)adapterId.HighPart << 32) | adapterId.LowPart;
            string cached;
            if (cache.TryGetValue(luid, out cached)) return cached;
            Native.DISPLAYCONFIG_ADAPTER_NAME request = new Native.DISPLAYCONFIG_ADAPTER_NAME();
            request.header.type = Native.DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME;
            request.header.size = Marshal.SizeOf(typeof(Native.DISPLAYCONFIG_ADAPTER_NAME));
            request.header.adapterId = adapterId;
            string result = Native.DisplayConfigGetDeviceInfo(ref request) == Native.ERROR_SUCCESS ? request.adapterDevicePath : null;
            cache[luid] = result;
            return result;
        }
    }

    class StateStore
    {
        public readonly string DataDir;
        public readonly string FilePath;
        public readonly string LockPath;
        public readonly string ActivityPath;
        public readonly string TakeoverPath;
        public readonly string DisplaysPath;

        static readonly Regex VirtualAdapter = new Regex("virtual|parsec|indirect|idd", RegexOptions.IgnoreCase);

        public StateStore()
        {
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            DataDir = Environment.GetEnvironmentVariable("AGENT_WORKSPACES_DATA_DIR") ?? Path.Combine(roaming, "AgentWorkspaces");
            FilePath = Path.Combine(DataDir, "state.json");
            LockPath = FilePath + ".lock";
            ActivityPath = Path.Combine(DataDir, "activity.json");
            TakeoverPath = Path.Combine(DataDir, "takeover.json");
            DisplaysPath = Path.Combine(DataDir, "displays.json");
            try { Directory.CreateDirectory(DataDir); }
            catch { }
        }

        public static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        // Workspaces left to right by monitor position.
        public List<WorkspaceInfo> Load()
        {
            List<WorkspaceInfo> list = new List<WorkspaceInfo>();
            Dictionary<string, object> all = Json.Obj(ReadJson(FilePath), "workspaces");
            if (all == null) return list;
            foreach (KeyValuePair<string, object> kv in all)
            {
                Dictionary<string, object> w = kv.Value as Dictionary<string, object>;
                if (w == null) continue;
                Dictionary<string, object> b = Json.Obj(w, "bounds");
                Rectangle r = new Rectangle(
                    (int)Json.Num(b, "x", 0), (int)Json.Num(b, "y", 0),
                    (int)Json.Num(b, "width", 0), (int)Json.Num(b, "height", 0));
                if (r.Width <= 0 || r.Height <= 0) continue;
                WorkspaceInfo ws = new WorkspaceInfo();
                ws.Id = kv.Key;
                ws.Label = Json.Str(w, "label");
                if (string.IsNullOrEmpty(ws.Label)) ws.Label = kv.Key;
                ws.Display = Json.Str(w, "display");
                ws.Status = Json.Str(w, "status") ?? "active";
                ws.Bounds = r;
                ws.Generation = Json.Num(w, "generation", 1);
                ws.AssignedThreadTitle = Json.Str(w, "assignedThreadTitle");
                object apps;
                if (w.TryGetValue("routeApps", out apps)) ws.RouteApps = apps as object[];
                object connected;
                ws.Connected = !(w.TryGetValue("connected", out connected) && connected is bool && !(bool)connected);
                list.Add(ws);
            }
            list.Sort(delegate(WorkspaceInfo a, WorkspaceInfo c)
            {
                int cmp = a.Bounds.X.CompareTo(c.Bounds.X);
                if (cmp != 0) return cmp;
                cmp = a.Bounds.Y.CompareTo(c.Bounds.Y);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Id, c.Id);
            });
            return list;
        }

        public static WorkspaceInfo Find(List<WorkspaceInfo> list, string id)
        {
            if (list == null || id == null) return null;
            foreach (WorkspaceInfo ws in list)
            {
                if (string.Equals(ws.Id, id, StringComparison.OrdinalIgnoreCase)) return ws;
            }
            return null;
        }

        public Dictionary<string, ActivityInfo> LoadActivity()
        {
            Dictionary<string, ActivityInfo> result = new Dictionary<string, ActivityInfo>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, object> all = Json.Obj(ReadJson(ActivityPath), "workspaces");
            if (all == null) return result;
            foreach (KeyValuePair<string, object> kv in all)
            {
                Dictionary<string, object> d = kv.Value as Dictionary<string, object>;
                if (d == null) continue;
                ActivityInfo a = new ActivityInfo();
                a.State = Json.Str(d, "state") ?? "idle";
                a.Tool = Json.Str(d, "tool");
                a.App = Json.Str(d, "app");
                a.At = Json.Num(d, "at", 0);
                a.InFlight = Json.Num(d, "inflight", -1);
                result[kv.Key] = a;
            }
            return result;
        }

        public static Dictionary<string, object> ReadJson(string path)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try { return Json.ParseObject(File.ReadAllText(path)); }
                catch (FileNotFoundException) { return null; }
                catch (DirectoryNotFoundException) { return null; }
                catch (IOException) { Thread.Sleep(30); }
                catch (UnauthorizedAccessException) { Thread.Sleep(30); }
                catch (ArgumentException) { return null; }
                catch (InvalidOperationException) { return null; }
            }
            return null;
        }

        // Locked read-modify-write of state.json; mutate returns true to write.
        public bool Update(Func<Dictionary<string, object>, bool> mutate)
        {
            for (int attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    using (FileLock.Acquire(LockPath, 1500))
                    {
                        Dictionary<string, object> root = Json.ParseObject(File.ReadAllText(FilePath));
                        if (root == null) return false;
                        if (mutate(root)) AtomicWrite(FilePath, Json.Serialize(root));
                        return true;
                    }
                }
                catch (FileNotFoundException) { return false; }
                catch (DirectoryNotFoundException) { return false; }
                catch (IOException) { Thread.Sleep(60); }
                catch (UnauthorizedAccessException) { Thread.Sleep(60); }
                catch (ArgumentException ex)
                {
                    Log.Write("state.json unreadable: " + ex.Message);
                    return false;
                }
                catch (InvalidOperationException ex)
                {
                    Log.Write("state.json unreadable: " + ex.Message);
                    return false;
                }
            }
            return false;
        }

        public bool SetStatus(string id, string status)
        {
            return SetStatusIf(id, null, status);
        }

        // Sets status when the current status equals expected (null = any). A
        // real transition also increments the workspace's ownership generation,
        // which agent calls in flight re-check before every input they send
        // (shared with state.cjs). Returns true when the workspace is in
        // `status` afterwards.
        public bool SetStatusIf(string id, string expected, string status)
        {
            bool applied = false;
            bool ok = Update(delegate(Dictionary<string, object> root)
            {
                applied = false;
                Dictionary<string, object> ws = Json.Obj(Json.Obj(root, "workspaces"), id);
                if (ws == null) return false;
                string current = Json.Str(ws, "status");
                if (expected != null && current != expected) return false;
                applied = true;
                if (current == status) return false;
                ws["status"] = status;
                ws["generation"] = Math.Max(1L, Json.Num(ws, "generation", 1)) + 1;
                ws["updatedAt"] = NowMs();
                return true;
            });
            return ok && applied;
        }

        // Keeps each workspace's display name, monitor ids and bounds in step
        // with the live topology. A workspace is bound by a stable monitor
        // identity: its device interface id while those are unique, else its
        // adapter + target key. The GDI display name, which renumbers, binds only
        // a workspace with no stable identity recorded yet. A workspace whose
        // monitor is gone is marked disconnected and keeps its bounds; it never
        // binds to whatever monitor now occupies them. A new virtual monitor
        // that no workspace claims becomes a workspace of its own.
        public bool SyncDisplays(List<DisplayInfo> displays)
        {
            bool changed = false;
            Update(delegate(Dictionary<string, object> root)
            {
                Dictionary<string, object> all = Json.Obj(root, "workspaces");
                if (all == null) return false;
                bool keysUsable = KeysUnique(displays);
                HashSet<string> used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (KeyValuePair<string, object> kv in all)
                {
                    Dictionary<string, object> ws = kv.Value as Dictionary<string, object>;
                    if (ws == null) continue;
                    DisplayInfo match = Match(ws, displays, keysUsable);
                    if (match != null && (match.Primary || used.Contains(match.DeviceName))) match = null;
                    if (match == null)
                    {
                        if (SetIfDifferent(ws, "connected", false))
                        {
                            ws["generation"] = Json.Num(ws, "generation", 1) + 1;
                            changed = true;
                        }
                        continue;
                    }
                    if (BoundsOf(ws) != match.Bounds || !SameId(Json.Str(ws, "display"), match.DeviceName) ||
                        !object.Equals(ws.ContainsKey("connected") ? ws["connected"] : null, true))
                    {
                        ws["generation"] = Json.Num(ws, "generation", 1) + 1;
                        changed = true;
                    }
                    used.Add(match.DeviceName);
                    if (SetIfDifferent(ws, "display", match.DeviceName)) changed = true;
                    if (keysUsable && SetIfDifferent(ws, "displayKey", match.Key)) changed = true;
                    if (!string.IsNullOrEmpty(match.TargetKey) && SetIfDifferent(ws, "displayTarget", match.TargetKey)) changed = true;
                    if (SetIfDifferent(ws, "connected", true)) changed = true;
                    if (BoundsOf(ws) != match.Bounds)
                    {
                        ws["bounds"] = BoundsObject(match.Bounds);
                        changed = true;
                    }
                }

                List<string> created = new List<string>();
                foreach (DisplayInfo d in displays)
                {
                    if (d.Primary || used.Contains(d.DeviceName) || !VirtualAdapter.IsMatch(d.Adapter ?? "")) continue;
                    string number = Regex.Match(d.DeviceName ?? "", @"(\d+)\s*$").Groups[1].Value;
                    if (number.Length == 0) number = (all.Count + 1).ToString();
                    string id = "display" + number;
                    int suffix = 2;
                    while (all.ContainsKey(id)) id = "display" + number + "-" + suffix++;
                    Dictionary<string, object> ws = new Dictionary<string, object>();
                    ws["id"] = id;
                    ws["label"] = "Display " + number;
                    ws["display"] = d.DeviceName;
                    if (keysUsable) ws["displayKey"] = d.Key;
                    if (!string.IsNullOrEmpty(d.TargetKey)) ws["displayTarget"] = d.TargetKey;
                    ws["bounds"] = BoundsObject(d.Bounds);
                    ws["allowedApps"] = new object[0];
                    ws["status"] = "active";
                    ws["generation"] = 1;
                    ws["assignedThreadId"] = null;
                    ws["assignedThreadTitle"] = null;
                    ws["connected"] = true;
                    ws["updatedAt"] = NowMs();
                    all[id] = ws;
                    used.Add(d.DeviceName);
                    created.Add(id);
                    changed = true;
                }
                if (created.Count > 0) Log.Write("display sync created workspaces: " + string.Join(", ", created.ToArray()));
                return changed;
            });
            return changed;
        }

        static bool KeysUnique(List<DisplayInfo> displays)
        {
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DisplayInfo d in displays)
            {
                if (string.IsNullOrEmpty(d.Key) || !seen.Add(d.Key)) return false;
            }
            return true;
        }

        // A recorded stable identity is authoritative: when its monitor is
        // absent the result is null (disconnected), never a fallback guess.
        // The live monitors, for Codex++'s "Add workspace" display picker.
        public void WriteDisplays(List<DisplayInfo> displays)
        {
            List<object> list = new List<object>();
            foreach (DisplayInfo d in displays)
            {
                Dictionary<string, object> o = new Dictionary<string, object>();
                o["display"] = d.DeviceName;
                o["bounds"] = BoundsObject(d.Bounds);
                o["primary"] = d.Primary;
                list.Add(o);
            }
            Dictionary<string, object> root = new Dictionary<string, object>();
            root["version"] = 1;
            root["displays"] = list;
            AtomicWrite(DisplaysPath, Json.Serialize(root));
        }

        static DisplayInfo Match(Dictionary<string, object> ws, List<DisplayInfo> displays, bool keysUnique)
        {
            string key = Json.Str(ws, "displayKey");
            string target = Json.Str(ws, "displayTarget");
            string device = Json.Str(ws, "display");
            if (keysUnique && !string.IsNullOrEmpty(key))
            {
                return displays.Find(delegate(DisplayInfo d) { return SameId(d.Key, key); });
            }
            if (!string.IsNullOrEmpty(target))
            {
                return displays.Find(delegate(DisplayInfo d) { return SameId(d.TargetKey, target); });
            }
            // First binding: by display name, limited to monitors that share the
            // recorded device id when there is one.
            if (string.IsNullOrEmpty(device)) return null;
            return displays.Find(delegate(DisplayInfo d)
            {
                return SameId(d.DeviceName, device) && (string.IsNullOrEmpty(key) || SameId(d.Key, key));
            });
        }

        static bool SameId(string a, string b)
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }

        static Rectangle BoundsOf(Dictionary<string, object> ws)
        {
            Dictionary<string, object> b = Json.Obj(ws, "bounds");
            return new Rectangle(
                (int)Json.Num(b, "x", 0), (int)Json.Num(b, "y", 0),
                (int)Json.Num(b, "width", 0), (int)Json.Num(b, "height", 0));
        }

        static Dictionary<string, object> BoundsObject(Rectangle r)
        {
            Dictionary<string, object> b = new Dictionary<string, object>();
            b["x"] = r.X;
            b["y"] = r.Y;
            b["width"] = r.Width;
            b["height"] = r.Height;
            return b;
        }

        static bool SetIfDifferent(Dictionary<string, object> d, string key, object value)
        {
            object current;
            if (d.TryGetValue(key, out current) && object.Equals(current, value)) return false;
            d[key] = value;
            return true;
        }

        public static void AtomicWrite(string path, string text)
        {
            string dir = Path.GetDirectoryName(path);
            string tmp = Path.Combine(dir, Path.GetFileName(path) + ".sw-" + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(tmp, text, new UTF8Encoding(false));
            try
            {
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch
            {
                File.Copy(tmp, path, true);
                try { File.Delete(tmp); }
                catch { }
            }
        }
    }

    static class Log
    {
        static readonly object Gate = new object();
        public static readonly string FilePath;

        static Log()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentWorkspaces");
            Directory.CreateDirectory(root);
            FilePath = Path.Combine(root, "switcher.log");
        }

        public static void Write(string message)
        {
            try
            {
                lock (Gate)
                {
                    string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + message + Environment.NewLine;
                    File.AppendAllText(FilePath, line, new UTF8Encoding(false));
                }
            }
            catch { }
        }
    }

    // Background input through cua-driver (the same driver the agents use), run
    // in order on one worker thread so the UI never waits on the driver, over
    // one persistent `cua-driver mcp` session. Consecutive scrolls on one window
    // are merged into a single call.
    static class Cua
    {
        const int CallTimeoutMs = 8000;

        class Job
        {
            public string Tool;
            public string MergeKey;
            public int Amount;
            public long Hwnd;
            public uint Pid;
            public Point At;
            public Func<int, Dictionary<string, object>> Args;
        }

        static readonly object Gate = new object();
        static readonly List<Job> Pending = new List<Job>();
        static readonly HashSet<long> Primed = new HashSet<long>();
        static readonly AutoResetEvent Signal = new AutoResetEvent(false);
        static readonly CuaSession Session = new CuaSession(Bin());
        static Thread worker;
        static bool stopping;

        static string Bin()
        {
            string custom = Environment.GetEnvironmentVariable("CUA_DRIVER_BIN");
            if (!string.IsNullOrEmpty(custom)) return custom;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Cua\cua-driver\bin\cua-driver.exe");
        }

        // at: the point relative to the window's top-left corner.
        public static void Click(IntPtr hwnd, uint pid, Point at)
        {
            Enqueue("click", null, 1, hwnd.ToInt64(), pid, at, delegate(int n) { return WindowArgs(hwnd, pid, at); });
        }

        public static void Scroll(IntPtr hwnd, uint pid, Point at, string direction, int amount)
        {
            Enqueue("scroll", hwnd.ToInt64() + ":" + direction, amount, hwnd.ToInt64(), pid, at, delegate(int n)
            {
                Dictionary<string, object> args = WindowArgs(hwnd, pid, at);
                args["direction"] = direction;
                args["amount"] = n;
                return args;
            });
        }

        // Stops the worker and closes the driver session; called on exit.
        public static void Shutdown()
        {
            Thread running;
            lock (Gate)
            {
                if (stopping) return;
                stopping = true;
                Pending.Clear();
                running = worker;
            }
            Session.Dispose();
            Signal.Set();
            if (running != null && !running.Join(2000)) Log.Write("cua input worker did not stop in time");
        }

        static Dictionary<string, object> WindowArgs(IntPtr hwnd, uint pid, Point at)
        {
            Dictionary<string, object> args = new Dictionary<string, object>();
            args["pid"] = (long)pid;
            args["window_id"] = hwnd.ToInt64();
            args["x"] = at.X;
            args["y"] = at.Y;
            args["session"] = "quickpoke";
            args["delivery_mode"] = "background";
            return args;
        }

        static void Enqueue(string tool, string mergeKey, int amount, long hwnd, uint pid, Point at, Func<int, Dictionary<string, object>> args)
        {
            lock (Gate)
            {
                if (stopping) return;
                Job last = Pending.Count > 0 ? Pending[Pending.Count - 1] : null;
                if (mergeKey != null && last != null && last.MergeKey == mergeKey)
                {
                    last.Amount += amount;
                }
                else
                {
                    Job job = new Job();
                    job.Tool = tool;
                    job.MergeKey = mergeKey;
                    job.Amount = amount;
                    job.Hwnd = hwnd;
                    job.Pid = pid;
                    job.At = at;
                    job.Args = args;
                    Pending.Add(job);
                }
                EnsureWorker();
            }
            Signal.Set();
        }

        // Caller holds Gate.
        static void EnsureWorker()
        {
            if (worker != null) return;
            worker = new Thread(Run);
            worker.IsBackground = true;
            worker.Name = "cua-input";
            worker.Start();
        }

        static void Run()
        {
            while (true)
            {
                if (!Signal.WaitOne(15000))
                {
                    Primed.Clear();
                    Session.CloseIdle();
                    Signal.WaitOne();
                }
                while (true)
                {
                    Job job;
                    lock (Gate)
                    {
                        if (stopping) return;
                        if (Pending.Count == 0) break;
                        job = Pending[0];
                        Pending.RemoveAt(0);
                    }
                    Execute(job);
                }
            }
        }

        static void Execute(string tool, Dictionary<string, object> arguments)
        {
            Execute(tool, arguments, null);
        }

        static void Execute(Job job)
        {
            Execute(job.Tool, job.Args(job.Amount), job);
        }

        static void Execute(string tool, Dictionary<string, object> arguments, Job job)
        {
            try
            {
                if (job != null) PrimeWindow(job);
                Dictionary<string, object> result = Session.CallTool(tool, arguments, CallTimeoutMs);
                if (Json.Bool(result, "isError"))
                {
                    string text = ResultText(result);
                    if (job != null && IsContextMissing(text))
                    {
                        Primed.Remove(job.Hwnd);
                        PrimeWindow(job);
                        result = Session.CallTool(tool, arguments, CallTimeoutMs);
                        if (!Json.Bool(result, "isError")) return;
                        text = ResultText(result);
                    }
                    Log.Write("cua " + tool + " failed: " + Clip(text));
                }
            }
            catch (CuaException ex)
            {
                Primed.Clear();
                Log.Write("cua " + tool + " failed: " + ex.Message);
            }
        }

        static bool IsContextMissing(string text)
        {
            return text != null && (text.IndexOf("screenshot_context_missing", StringComparison.OrdinalIgnoreCase) >= 0 ||
                text.IndexOf("window_never_read", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        // cua-driver refuses window-scoped input for a window this session has
        // never read. Prime it once (native resolution, so click coordinates
        // stay in physical pixels) and remember the HWND until the session
        // restarts or the driver reports the context missing again.
        static void PrimeWindow(Job job)
        {
            if (job == null || job.Hwnd == 0 || Primed.Contains(job.Hwnd)) return;
            Dictionary<string, object> args = new Dictionary<string, object>();
            args["session"] = "quickpoke";
            args["pid"] = (long)job.Pid;
            args["window_id"] = job.Hwnd;
            args["include_accessibility_tree"] = false;
            args["max_image_dimension"] = 0;
            Dictionary<string, object> result = Session.CallTool("get_window_state", args, CallTimeoutMs);
            if (Json.Bool(result, "isError")) throw new CuaException("could not prime window " + job.Hwnd + ": " + Clip(ResultText(result)));
            Primed.Add(job.Hwnd);
        }

        static string ResultText(Dictionary<string, object> result)
        {
            foreach (object item in Json.Items(result, "content"))
            {
                Dictionary<string, object> block = item as Dictionary<string, object>;
                if (block != null && Json.Str(block, "type") == "text") return Json.Str(block, "text") ?? "";
            }
            return "cua-driver reported an error";
        }

        static string Clip(string text)
        {
            text = (text ?? "").Trim();
            return text.Length > 300 ? text.Substring(0, 300) : text;
        }
    }

    sealed class CuaException : Exception
    {
        public CuaException(string message) : base(message)
        {
        }
    }

    // A long-lived `cua-driver mcp` child spoken to over newline-delimited
    // JSON-RPC on stdio. Started on first use (with the MCP handshake), replaced
    // on the next call after it exits or stops answering, and shut down by
    // Dispose. Calls come from one thread at a time (Cua's worker); a reader
    // thread per child routes responses and disposes the child once its output
    // ends.
    sealed class CuaSession : IDisposable
    {
        const int HandshakeTimeoutMs = 10000;
        const int ShutdownGraceMs = 500;
        static readonly Encoding Utf8 = new UTF8Encoding(false);

        sealed class PendingCall
        {
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
            public Dictionary<string, object> Response;
        }

        readonly string bin;
        readonly object gate = new object();
        readonly object writeGate = new object();
        readonly Dictionary<long, PendingCall> pending = new Dictionary<long, PendingCall>();
        Process process;
        Stream input;
        long lastId;
        volatile string lastStderr;
        bool disposed;

        public CuaSession(string bin)
        {
            this.bin = bin;
        }

        // Ensures a running, initialized driver.
        public void Start()
        {
            Process owner;
            int pid;
            lock (gate)
            {
                if (disposed) throw new CuaException("the driver session is closed");
                if (process != null) return;
                owner = Launch(out pid);
            }
            try
            {
                Dictionary<string, object> clientInfo = new Dictionary<string, object>();
                clientInfo["name"] = "quartz-workspace-switcher";
                clientInfo["version"] = "1";
                Dictionary<string, object> init = new Dictionary<string, object>();
                init["protocolVersion"] = "2024-11-05";
                init["capabilities"] = new Dictionary<string, object>();
                init["clientInfo"] = clientInfo;
                Dictionary<string, object> response = Request(owner, "initialize", init, HandshakeTimeoutMs);
                if (Json.Obj(response, "error") != null) throw new CuaException("the driver refused the session: " + ErrorMessage(response));
                Send(owner, Envelope(null, "notifications/initialized", null));
            }
            catch (CuaException)
            {
                Abandon(owner);
                throw;
            }
            Log.Write("cua-driver session started (pid " + pid + ")");
        }

        // tools/call. Returns the MCP result object (its isError is the
        // caller's to interpret); throws CuaException on a transport or
        // JSON-RPC failure.
        public Dictionary<string, object> CallTool(string tool, Dictionary<string, object> arguments, int timeoutMs)
        {
            Start();
            Process owner;
            lock (gate)
            {
                owner = process;
            }
            if (owner == null) throw new CuaException("the driver exited" + StderrSuffix());
            Dictionary<string, object> parameters = new Dictionary<string, object>();
            parameters["name"] = tool;
            parameters["arguments"] = arguments;
            Dictionary<string, object> response = Request(owner, "tools/call", parameters, timeoutMs);
            if (Json.Obj(response, "error") != null) throw new CuaException(ErrorMessage(response));
            Dictionary<string, object> result = Json.Obj(response, "result");
            if (result == null) throw new CuaException("the driver returned no result");
            return result;
        }

        public void CloseIdle()
        {
            Process owner;
            lock (gate)
            {
                if (disposed || process == null || pending.Count != 0) return;
                owner = process;
            }
            Abandon(owner);
        }

        public void Dispose()
        {
            Process owner;
            Stream stream;
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                owner = process;
                stream = input;
            }
            if (owner == null) return;
            // End of input is the MCP shutdown signal; a driver that lingers is killed.
            lock (writeGate)
            {
                try { stream.Close(); }
                catch (IOException) { }
            }
            bool exited;
            try { exited = owner.WaitForExit(ShutdownGraceMs); }
            catch (InvalidOperationException) { exited = true; }
            if (!exited) Abandon(owner);
        }

        // Caller holds gate. pid is read before the reader thread (which may
        // dispose the child as soon as it exits) is started.
        Process Launch(out int pid)
        {
            ProcessStartInfo psi = new ProcessStartInfo(bin, "mcp");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            psi.StandardOutputEncoding = Utf8;
            psi.StandardErrorEncoding = Utf8;
            Process p = new Process();
            p.StartInfo = psi;
            p.ErrorDataReceived += OnStderr;
            try
            {
                p.Start();
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                p.Dispose();
                throw new CuaException("could not start " + bin + ": " + ex.Message);
            }
            pid = p.Id;
            process = p;
            input = p.StandardInput.BaseStream;
            lastStderr = null;
            p.BeginErrorReadLine();
            Thread reader = new Thread(delegate() { ReadLoop(p); });
            reader.IsBackground = true;
            reader.Name = "cua-driver-reader";
            reader.Start();
            return p;
        }

        Dictionary<string, object> Request(Process owner, string method, Dictionary<string, object> parameters, int timeoutMs)
        {
            PendingCall call = new PendingCall();
            long id;
            lock (gate)
            {
                if (process != owner) throw new CuaException("the driver is not running");
                id = ++lastId;
                pending[id] = call;
            }
            try
            {
                Send(owner, Envelope(id, method, parameters));
                if (!call.Done.WaitOne(timeoutMs))
                {
                    Abandon(owner);
                    throw new CuaException(method + " got no answer in " + timeoutMs + " ms; the driver will be restarted");
                }
                if (call.Response == null) throw new CuaException("the driver exited" + StderrSuffix());
                return call.Response;
            }
            finally
            {
                lock (gate)
                {
                    pending.Remove(id);
                    call.Done.Close();
                }
            }
        }

        void Send(Process owner, string json)
        {
            Stream stream;
            lock (gate)
            {
                if (process != owner || input == null) throw new CuaException("the driver is not running");
                stream = input;
            }
            byte[] bytes = Utf8.GetBytes(json + "\n");
            lock (writeGate)
            {
                try
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush();
                }
                catch (IOException ex)
                {
                    throw new CuaException("the driver stopped reading input: " + ex.Message);
                }
                catch (ObjectDisposedException)
                {
                    throw new CuaException("the driver is not running");
                }
            }
        }

        void ReadLoop(Process p)
        {
            try
            {
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    if (line.Length == 0) continue;
                    Dictionary<string, object> message;
                    try { message = Json.ParseObject(line); }
                    catch (ArgumentException) { continue; } // not JSON-RPC: driver diagnostics
                    catch (InvalidOperationException) { continue; }
                    long id = Json.Num(message, "id", -1);
                    if (id < 0) continue; // a notification
                    lock (gate)
                    {
                        PendingCall call;
                        if (pending.TryGetValue(id, out call))
                        {
                            call.Response = message;
                            call.Done.Set();
                        }
                    }
                }
            }
            catch (IOException)
            {
                // The pipe broke: the same end of output as EOF.
            }
            finally
            {
                Reap(p);
            }
        }

        // Called once by p's reader when its output has ended.
        void Reap(Process p)
        {
            bool current;
            lock (gate)
            {
                current = process == p;
                if (current) Detach();
            }
            string code = "unknown";
            try
            {
                if (p.WaitForExit(2000))
                {
                    p.WaitForExit(); // drains the asynchronous stderr reader
                    code = p.ExitCode.ToString();
                }
                else
                {
                    p.Kill();
                }
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception ex) { Log.Write("cua-driver could not be reaped: " + ex.Message); }
            if (current) Log.Write("cua-driver exited (code " + code + ")" + StderrSuffix());
            p.Dispose();
        }

        // Stops using owner: fails its calls and kills it; its reader reaps it.
        void Abandon(Process owner)
        {
            lock (gate)
            {
                if (process != owner) return;
                Detach();
            }
            try
            {
                owner.Kill();
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                Log.Write("cua-driver could not be stopped: " + ex.Message);
            }
        }

        // Caller holds gate. Forgets the current child and fails its calls.
        void Detach()
        {
            process = null;
            input = null;
            foreach (PendingCall call in pending.Values)
            {
                call.Response = null;
                call.Done.Set();
            }
        }

        void OnStderr(object sender, DataReceivedEventArgs e)
        {
            string text = e.Data;
            if (string.IsNullOrEmpty(text)) return;
            lastStderr = text.Length > 300 ? text.Substring(0, 300) : text;
        }

        string StderrSuffix()
        {
            string text = lastStderr;
            return string.IsNullOrEmpty(text) ? "" : ": " + text;
        }

        static string ErrorMessage(Dictionary<string, object> response)
        {
            string message = Json.Str(Json.Obj(response, "error"), "message");
            return string.IsNullOrEmpty(message) ? "driver error" : message;
        }

        static string Envelope(object id, string method, Dictionary<string, object> parameters)
        {
            Dictionary<string, object> message = new Dictionary<string, object>();
            message["jsonrpc"] = "2.0";
            if (id != null) message["id"] = id;
            message["method"] = method;
            if (parameters != null) message["params"] = parameters;
            return Json.Serialize(message);
        }
    }

    // Window enumeration shared by Peek, the dock, takeover and Quick Poke.
    static class WindowScan
    {
        static readonly int MyPid = Process.GetCurrentProcess().Id;

        public static uint Pid(IntPtr hWnd)
        {
            uint pid;
            Native.GetWindowThreadProcessId(hWnd, out pid);
            return pid;
        }

        public static Rectangle Rect(IntPtr hWnd)
        {
            Native.RECT r;
            if (!Native.GetWindowRect(hWnd, out r)) return Rectangle.Empty;
            return Native.ToRectangle(r);
        }

        public static bool IsCandidate(IntPtr hWnd)
        {
            uint pid = Pid(hWnd);
            if (pid == (uint)MyPid) return false;
            if (!Native.IsWindowVisible(hWnd)) return false;
            if (Native.IsIconic(hWnd)) return false;

            string cls = Native.GetClassName(hWnd);
            if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd" ||
                cls == "ApplicationFrameWindow" || cls == "Windows.UI.Core.CoreWindow" ||
                cls == "SysShadow")
            {
                return false;
            }

            Rectangle wr = Rect(hWnd);
            if (wr.Width < 48 || wr.Height < 48) return false;

            string title = Native.GetWindowText(hWnd);
            if (title.Length == 0 && (cls == "tooltips_class32" || cls == "#32770")) return false;
            if (cls.IndexOf("AgentCursorOverlay", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (title.IndexOf("AgentCursorOverlay", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (Native.IsCloaked(hWnd)) return false;

            return true;
        }

        public static bool Belongs(Rectangle wr, Rectangle bounds)
        {
            Rectangle inter = Rectangle.Intersect(wr, bounds);
            if (inter.Width <= 0 || inter.Height <= 0) return false;
            int cx = wr.Left + wr.Width / 2;
            int cy = wr.Top + wr.Height / 2;
            if (!bounds.Contains(cx, cy))
            {
                double frac = ((double)inter.Width * inter.Height) / ((double)wr.Width * wr.Height);
                if (frac < 0.6) return false;
            }
            return true;
        }

        // Candidate windows on bounds, topmost first.
        public static List<IntPtr> TopDown(Rectangle bounds)
        {
            return TopDown(bounds, false);
        }

        // includeShell adds the monitor's own taskbar (in z-order) and the
        // desktop (last), so a view shows the whole screen, not just its apps.
        public static List<IntPtr> TopDown(Rectangle bounds, bool includeShell)
        {
            List<IntPtr> list = new List<IntPtr>();
            IntPtr desktop = IntPtr.Zero;
            Native.EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (includeShell && Native.IsWindowVisible(hWnd))
                {
                    string cls = Native.GetClassName(hWnd);
                    if (cls == "Progman")
                    {
                        desktop = hWnd;
                        return true;
                    }
                    if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
                    {
                        if (Belongs(Rect(hWnd), bounds)) list.Add(hWnd);
                        return true;
                    }
                }
                if (!IsCandidate(hWnd)) return true;
                if (!Belongs(Rect(hWnd), bounds)) return true;
                list.Add(hWnd);
                return true;
            }, IntPtr.Zero);
            if (desktop != IntPtr.Zero) list.Add(desktop);
            return list;
        }

        public static bool IsShell(IntPtr hWnd)
        {
            string cls = Native.GetClassName(hWnd);
            return cls == "Progman" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd";
        }

        // The topmost window on bounds under a virtual-desktop point; none
        // where the desktop or the monitor's taskbar is on top.
        public static IntPtr WindowAt(Rectangle bounds, Point pt)
        {
            foreach (IntPtr hWnd in TopDown(bounds, true))
            {
                if (!Rect(hWnd).Contains(pt)) continue;
                return IsShell(hWnd) ? IntPtr.Zero : hWnd;
            }
            return IntPtr.Zero;
        }

        // The shell surface under a point on bounds: that monitor's taskbar
        // when the point is on it, else the desktop (the visible Progman or
        // WorkerW covering most of bounds, the one hosting the icons first).
        public static IntPtr ShellSurfaceAt(Rectangle bounds, Point pt)
        {
            IntPtr taskbar = IntPtr.Zero;
            IntPtr desktop = IntPtr.Zero;
            long best = 0;
            bool bestIcons = false;
            Native.EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (!Native.IsWindowVisible(hWnd)) return true;
                string cls = Native.GetClassName(hWnd);
                Rectangle r = Rect(hWnd);
                if (cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd")
                {
                    if (taskbar == IntPtr.Zero && r.Contains(pt) && Belongs(r, bounds)) taskbar = hWnd;
                    return true;
                }
                if (cls != "Progman" && cls != "WorkerW") return true;
                Rectangle inter = Rectangle.Intersect(r, bounds);
                if (inter.Width <= 0 || inter.Height <= 0) return true;
                long area = (long)inter.Width * inter.Height;
                bool icons = Native.FindWindowEx(hWnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero;
                if ((icons && !bestIcons) || (icons == bestIcons && area > best))
                {
                    desktop = hWnd;
                    best = area;
                    bestIcons = icons;
                }
                return true;
            }, IntPtr.Zero);
            return taskbar != IntPtr.Zero ? taskbar : desktop;
        }

        // Every window on bounds (what Peek shows), with the windows they own.
        public static List<IntPtr> FindWorkspaceWindows(Rectangle bounds)
        {
            List<IntPtr> result = TopDown(bounds);
            ExpandOwned(result);
            return result;
        }

        // root plus every visible window it (transitively) owns.
        public static List<IntPtr> WithOwned(IntPtr root)
        {
            List<IntPtr> result = new List<IntPtr>();
            result.Add(root);
            ExpandOwned(result);
            return result;
        }

        static void ExpandOwned(List<IntPtr> result)
        {
            bool changed = true;
            while (changed)
            {
                changed = false;
                List<IntPtr> snapshot = new List<IntPtr>(result);
                Native.EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
                {
                    if (result.Contains(hWnd)) return true;
                    if (Pid(hWnd) == (uint)MyPid) return true;
                    if (!Native.IsWindowVisible(hWnd) || Native.IsIconic(hWnd)) return true;
                    IntPtr owner = GetOwner(hWnd);
                    if (owner == IntPtr.Zero || !snapshot.Contains(owner)) return true;
                    string cls = Native.GetClassName(hWnd);
                    if (cls == "tooltips_class32" || cls.IndexOf("AgentCursorOverlay", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    Rectangle wr = Rect(hWnd);
                    if (wr.Width < 80 || wr.Height < 40) return true;
                    result.Add(hWnd);
                    changed = true;
                    return true;
                }, IntPtr.Zero);
            }
        }

        static IntPtr GetOwner(IntPtr hWnd)
        {
            try { return Native.GetWindowLongPtr(hWnd, Native.GWLP_HWNDPARENT); }
            catch { return IntPtr.Zero; }
        }
    }

    // Pure mapping between a monitor's rectangle on the virtual desktop
    // (Source) and the rectangle it is drawn into (Target): the one transform
    // behind thumbnail placement, hit-testing and Quick Poke.
    struct ViewMap
    {
        public readonly Rectangle Source;
        public readonly Rectangle Target;

        public ViewMap(Rectangle source, Rectangle target)
        {
            Source = source;
            Target = target;
        }

        public bool IsEmpty
        {
            get { return Source.Width <= 0 || Source.Height <= 0 || Target.Width <= 0 || Target.Height <= 0; }
        }

        // The largest rectangle with source's aspect ratio, centred in area.
        public static Rectangle Fit(Rectangle area, Size source)
        {
            if (area.Width <= 0 || area.Height <= 0 || source.Width <= 0 || source.Height <= 0) return area;
            double scale = Math.Min((double)area.Width / source.Width, (double)area.Height / source.Height);
            int w = (int)Math.Round(source.Width * scale);
            int h = (int)Math.Round(source.Height * scale);
            return new Rectangle(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h);
        }

        // Virtual-desktop rectangle -> target rectangle.
        public Rectangle ToTarget(Rectangle r)
        {
            double sx = (double)Target.Width / Source.Width;
            double sy = (double)Target.Height / Source.Height;
            return Rectangle.FromLTRB(
                Target.Left + (int)Math.Round((r.Left - Source.Left) * sx),
                Target.Top + (int)Math.Round((r.Top - Source.Top) * sy),
                Target.Left + (int)Math.Round((r.Right - Source.Left) * sx),
                Target.Top + (int)Math.Round((r.Bottom - Source.Top) * sy));
        }

        // Target point -> virtual-desktop point; false outside the target.
        public bool TryToSource(Point p, out Point source)
        {
            source = Point.Empty;
            if (IsEmpty || !Target.Contains(p)) return false;
            double sx = (double)Source.Width / Target.Width;
            double sy = (double)Source.Height / Target.Height;
            source = new Point(
                Source.Left + (int)Math.Floor((p.X - Target.X) * sx),
                Source.Top + (int)Math.Floor((p.Y - Target.Y) * sy));
            return true;
        }
    }

    // Live DWM thumbnails of every window on one monitor, drawn into a
    // destination window through a ViewMap; DWM composites them on the GPU at
    // the display refresh rate. Sync re-enumerates the monitor's windows and
    // follows its window set and stacking; Place only moves and fades what is
    // registered, cheap enough for every animation frame. Clear unregisters
    // everything and must be called before a set is dropped.
    class ThumbSet
    {
        class Entry
        {
            public IntPtr Window;
            // Zero when DWM refused the window; it keeps its place in the stacking.
            public IntPtr Thumb;
            public Native.RECT Dest;
            public Native.RECT Src;
            public byte Opacity;
            public bool Shown;
        }

        readonly IntPtr destination;
        readonly bool includeShell;
        // Bottom-up: thumbnails registered later draw on top.
        List<Entry> entries = new List<Entry>();
        public bool Failed;
        // The monitor's desktop is drawn too (includeShell sets only).
        public bool ShowsDesktop;

        public ThumbSet(IntPtr destination) : this(destination, false)
        {
        }

        public ThumbSet(IntPtr destination, bool includeShell)
        {
            this.destination = destination;
            this.includeShell = includeShell;
        }

        public int Count
        {
            get
            {
                int n = 0;
                foreach (Entry e in entries)
                {
                    if (e.Thumb != IntPtr.Zero) n++;
                }
                return n;
            }
        }

        public void Clear()
        {
            Unregister(entries);
            entries = new List<Entry>();
            ShowsDesktop = false;
        }

        static void Unregister(List<Entry> list)
        {
            foreach (Entry e in list)
            {
                if (e.Thumb == IntPtr.Zero) continue;
                try { Native.DwmUnregisterThumbnail(e.Thumb); }
                catch { }
            }
        }

        public void Sync(ViewMap view, byte opacity)
        {
            if (view.IsEmpty)
            {
                Clear();
                return;
            }
            List<IntPtr> found = WindowScan.TopDown(view.Source, includeShell);
            found.Reverse();
            List<Entry> stale = Restack(found);
            Place(view, opacity);
            // Only once their replacements are placed, so no frame shows a gap.
            Unregister(stale);
        }

        // Follows the bottom-up window list found while keeping every
        // thumbnail whose stacking is unchanged: windows that went away are
        // dropped, and only windows from the lowest new or restacked one up
        // get new thumbnails (a popup opening or closing touches just itself).
        // Returns the dropped thumbnails, still registered.
        List<Entry> Restack(List<IntPtr> found)
        {
            HashSet<IntPtr> wanted = new HashSet<IntPtr>(found);
            List<Entry> next = new List<Entry>();
            List<Entry> stale = new List<Entry>();
            bool matching = true;
            foreach (Entry e in entries)
            {
                if (matching && wanted.Contains(e.Window))
                {
                    if (next.Count < found.Count && found[next.Count] == e.Window)
                    {
                        next.Add(e);
                        continue;
                    }
                    matching = false;
                }
                stale.Add(e);
            }
            if (stale.Count == 0 && next.Count == found.Count) return stale;

            for (int i = next.Count; i < found.Count; i++)
            {
                Entry e = new Entry();
                e.Window = found[i];
                int hr = Native.DwmRegisterThumbnail(destination, e.Window, out e.Thumb);
                if (hr != 0)
                {
                    e.Thumb = IntPtr.Zero;
                    Log.Write("DwmRegisterThumbnail failed hr=0x" + hr.ToString("X") + " hwnd=" + e.Window.ToInt64());
                }
                next.Add(e);
            }
            entries = next;
            Failed = found.Count > 0 && Count == 0;
            ShowsDesktop = includeShell && next.Count > 0 && next[0].Thumb != IntPtr.Zero && Native.GetClassName(next[0].Window) == "Progman";
            return stale;
        }

        // DWM draws thumbnails over the destination window regardless of its
        // layered alpha, so the opacity is set explicitly to fade with it.
        public void Place(ViewMap view, byte opacity)
        {
            if (view.IsEmpty) return;
            foreach (Entry e in entries)
            {
                if (e.Thumb == IntPtr.Zero) continue;
                Rectangle wr = WindowScan.Rect(e.Window);
                Rectangle vis = Rectangle.Intersect(wr, view.Source);
                Native.DWM_THUMBNAIL_PROPERTIES props = new Native.DWM_THUMBNAIL_PROPERTIES();
                if (vis.Width <= 0 || vis.Height <= 0)
                {
                    if (!e.Shown) continue;
                    props.dwFlags = Native.DWM_TNP_VISIBLE;
                    props.fVisible = false;
                    if (Native.DwmUpdateThumbnailProperties(e.Thumb, ref props) == 0) e.Shown = false;
                    continue;
                }

                Native.RECT dest = ToRect(view.ToTarget(vis));
                Native.RECT src = ToRect(new Rectangle(vis.X - wr.X, vis.Y - wr.Y, vis.Width, vis.Height));
                if (e.Shown && e.Opacity == opacity && SameRect(e.Dest, dest) && SameRect(e.Src, src)) continue;

                props.dwFlags = Native.DWM_TNP_RECTDESTINATION | Native.DWM_TNP_RECTSOURCE | Native.DWM_TNP_OPACITY |
                    Native.DWM_TNP_VISIBLE;
                props.rcDestination = dest;
                props.rcSource = src;
                props.opacity = opacity;
                props.fVisible = true;
                props.fSourceClientAreaOnly = false;
                if (Native.DwmUpdateThumbnailProperties(e.Thumb, ref props) == 0)
                {
                    e.Dest = dest;
                    e.Src = src;
                    e.Opacity = opacity;
                    e.Shown = true;
                }
            }
        }

        static Native.RECT ToRect(Rectangle r)
        {
            Native.RECT result = new Native.RECT();
            result.Left = r.Left;
            result.Top = r.Top;
            result.Right = r.Right;
            result.Bottom = r.Bottom;
            return result;
        }

        static bool SameRect(Native.RECT a, Native.RECT b)
        {
            return a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;
        }
    }

    // Moves a workspace's windows (or a single pulled window) onto Monitor 1 and
    // back. Placements are persisted to takeover.json before anything moves, so a
    // switcher that dies mid-takeover restores them on its next start. Control
    // fences the agent the same way but moves nothing, so it persists nothing:
    // an orphaned "takeover" status is released on the next start.
    class TakeoverManager
    {
        // Raised whenever a takeover or Control session ends, by any path.
        public event Action Ended;

        const int DrainPollMs = 25;
        const int DrainMaxMs = 300;

        class TakenWindow
        {
            public IntPtr Hwnd;
            public uint Pid;
            public Native.WINDOWPLACEMENT Placement;
            public Rectangle OriginalRect;
        }

        readonly StateStore state;
        readonly TakeoverPill pill;
        readonly List<TakenWindow> windows = new List<TakenWindow>();
        string prevStatus = "active";
        bool statusWritten;
        bool active;
        bool control;
        string workspaceId;
        string label;

        public TakeoverManager(StateStore state, TakeoverPill pill)
        {
            this.state = state;
            this.pill = pill;
        }

        public bool Active
        {
            get { return active; }
        }

        public string WorkspaceId
        {
            get { return workspaceId; }
        }

        public bool StatusWritten
        {
            get { return statusWritten; }
        }

        public bool Controlling
        {
            get { return active && control; }
        }

        public bool Contains(IntPtr hwnd)
        {
            foreach (TakenWindow t in windows)
            {
                if (t.Hwnd == hwnd) return true;
            }
            return false;
        }

        // Returns how many windows were moved onto Monitor 1.
        public int Begin(WorkspaceInfo ws, List<IntPtr> targets)
        {
            if (active && (control || !string.Equals(workspaceId, ws.Id, StringComparison.OrdinalIgnoreCase))) Restore(true);

            ws = StateStore.Find(state.Load(), ws.Id);
            if (ws == null || !ws.Connected) return 0;

            List<TakenWindow> added = new List<TakenWindow>();
            foreach (IntPtr hwnd in targets)
            {
                if (Contains(hwnd)) continue;
                Native.WINDOWPLACEMENT placement = new Native.WINDOWPLACEMENT();
                placement.length = Marshal.SizeOf(typeof(Native.WINDOWPLACEMENT));
                if (!Native.GetWindowPlacement(hwnd, ref placement)) continue;
                Native.RECT before;
                if (!Native.GetWindowRect(hwnd, out before)) continue;

                TakenWindow taken = new TakenWindow();
                taken.Hwnd = hwnd;
                taken.Pid = WindowScan.Pid(hwnd);
                taken.Placement = placement;
                taken.OriginalRect = Native.ToRectangle(before);
                added.Add(taken);
            }
            if (added.Count == 0) return 0;

            bool first = !active;
            if (first)
            {
                if (ws.Status != "active" && ws.Status != "paused") return 0;
                prevStatus = ws.Status;
                // The agent must be fenced before any window crosses monitors.
                if (!state.SetStatusIf(ws.Id, prevStatus, "takeover")) return 0;
                if (!DrainInFlightInput(ws.Id))
                {
                    state.SetStatusIf(ws.Id, "takeover", prevStatus);
                    return 0;
                }
                statusWritten = true;
            }
            workspaceId = ws.Id;
            label = ws.Label;
            windows.AddRange(added);
            if (!Persist())
            {
                windows.RemoveRange(windows.Count - added.Count, added.Count);
                if (first)
                {
                    state.SetStatusIf(ws.Id, "takeover", prevStatus);
                    statusWritten = false;
                }
                return 0;
            }
            active = true;

            MoveToMain(added, ws.Bounds);
            pill.ShowFor(label);
            Log.Write("takeover " + ws.Id + " +" + added.Count + " windows (total " + windows.Count + ") statusSet=" + statusWritten);
            return added.Count;
        }

        // Control: the user's own pointer and keyboard on the workspace monitor.
        // False (nothing changed) when the agent could not be fenced.
        public bool BeginControl(WorkspaceInfo ws)
        {
            if (active) Restore(true);
            prevStatus = ws.Status == "paused" ? "paused" : "active";
            // Bumps the ownership generation: agents send no further input.
            if (!state.SetStatus(ws.Id, "takeover")) return false;
            if (!DrainInFlightInput(ws.Id))
            {
                state.SetStatusIf(ws.Id, "takeover", prevStatus);
                return false;
            }
            statusWritten = true;
            workspaceId = ws.Id;
            label = ws.Label;
            control = true;
            active = true;
            Log.Write("control " + ws.Id + " begin");
            return true;
        }

            // Wait briefly for an admitted input command to settle before moving
            // windows or handing control to the user. A busy driver defers takeover.
        bool DrainInFlightInput(string workspaceId)
        {
            Stopwatch waited = Stopwatch.StartNew();
            while (true)
            {
                ActivityInfo a;
                if (!state.LoadActivity().TryGetValue(workspaceId, out a) || !a.InputInFlight())
                {
                    if (waited.ElapsedMilliseconds >= DrainPollMs) Log.Write("takeover " + workspaceId + ": agent input settled after " + waited.ElapsedMilliseconds + " ms");
                    return true;
                }
                if (waited.ElapsedMilliseconds >= DrainMaxMs)
                {
                    Log.Write("takeover " + workspaceId + ": agent input still in flight; takeover deferred");
                    return false;
                }
                Thread.Sleep(DrainPollMs);
            }
        }

        static void MoveToMain(List<TakenWindow> list, Rectangle bounds)
        {
            Rectangle work = Screen.PrimaryScreen.WorkingArea;
            double scaleX = (double)work.Width / bounds.Width;
            double scaleY = (double)work.Height / bounds.Height;
            IntPtr focusHwnd = IntPtr.Zero;
            double focusArea = -1;

            foreach (TakenWindow taken in list)
            {
                Rectangle inter = Rectangle.Intersect(taken.OriginalRect, bounds);
                double area = (double)inter.Width * inter.Height;
                if (area > focusArea) { focusArea = area; focusHwnd = taken.Hwnd; }
            }

            foreach (TakenWindow taken in list)
            {
                Native.ShowWindow(taken.Hwnd, Native.SW_RESTORE);
                Rectangle o = taken.OriginalRect;
                bool maximized = taken.Placement.showCmd == Native.SW_MAXIMIZE ||
                    (o.Width >= bounds.Width * 0.95 && o.Height >= bounds.Height * 0.95);

                if (maximized)
                {
                    Native.SetWindowPos(taken.Hwnd, IntPtr.Zero, work.Left, work.Top, work.Width, work.Height, Native.SWP_NOZORDER | Native.SWP_SHOWWINDOW);
                    Native.ShowWindow(taken.Hwnd, Native.SW_MAXIMIZE);
                }
                else
                {
                    Rectangle r = MapRect(o, bounds, work, scaleX, scaleY);
                    Native.SetWindowPos(taken.Hwnd, IntPtr.Zero, r.X, r.Y, r.Width, r.Height, Native.SWP_NOZORDER | Native.SWP_SHOWWINDOW);
                }
            }

            if (focusHwnd != IntPtr.Zero)
            {
                Native.SetForegroundWindow(focusHwnd);
                Native.SetCursorPos(work.Left + work.Width / 2, work.Top + work.Height / 2);
            }
        }

        // Maps a window rect from one monitor area to another, clamped inside it.
        public static Rectangle MapRect(Rectangle o, Rectangle from, Rectangle to, double scaleX, double scaleY)
        {
            int nw = (int)Math.Round(o.Width * scaleX);
            int nh = (int)Math.Round(o.Height * scaleY);
            if (nw < 200) nw = Math.Min(200, to.Width);
            if (nh < 120) nh = Math.Min(120, to.Height);
            if (nw > to.Width) nw = to.Width;
            if (nh > to.Height) nh = to.Height;
            int nx = to.Left + (int)Math.Round((o.Left - from.Left) * scaleX);
            int ny = to.Top + (int)Math.Round((o.Top - from.Top) * scaleY);
            if (nx + nw > to.Right) nx = to.Right - nw;
            if (ny + nh > to.Bottom) ny = to.Bottom - nh;
            if (nx < to.Left) nx = to.Left;
            if (ny < to.Top) ny = to.Top;
            return new Rectangle(nx, ny, nw, nh);
        }

        // writeStatus=false when the status was already changed elsewhere (Codex++).
        public void Restore(bool writeStatus)
        {
            if (!active) return;
            int restored = 0;
            for (int i = windows.Count - 1; i >= 0; i--)
            {
                TakenWindow taken = windows[i];
                if (taken.Hwnd == IntPtr.Zero || !Native.IsWindow(taken.Hwnd) || WindowScan.Pid(taken.Hwnd) != taken.Pid) continue;
                if (ApplyPlacement(taken.Hwnd, taken.Placement)) restored++;
            }
            windows.Clear();
            Finish(writeStatus, "restore windows=" + restored);
        }

        // A window maximized on Monitor 1 keeps that monitor when given a
        // maximized placement elsewhere: un-maximize it first so the placement
        // lands it (normal or maximized) back on its own monitor.
        static bool ApplyPlacement(IntPtr hwnd, Native.WINDOWPLACEMENT placement)
        {
            placement.length = Marshal.SizeOf(typeof(Native.WINDOWPLACEMENT));
            if (Native.IsZoomed(hwnd)) Native.ShowWindow(hwnd, Native.SW_RESTORE);
            return Native.SetWindowPlacement(hwnd, ref placement);
        }

        // A pulled window was flung elsewhere: stop tracking it.
        public void Forget(IntPtr hwnd)
        {
            for (int i = windows.Count - 1; i >= 0; i--)
            {
                if (windows[i].Hwnd == hwnd) windows.RemoveAt(i);
            }
            if (!active || control) return;
            if (windows.Count == 0) Finish(true, "last pulled window flung");
            else Persist();
        }

        void Finish(bool writeStatus, string what)
        {
            bool ok = true;
            if (writeStatus && !string.IsNullOrEmpty(workspaceId)) ok = state.SetStatusIf(workspaceId, "takeover", prevStatus);
            if (!control)
            {
                try { File.Delete(state.TakeoverPath); }
                catch { }
            }
            Log.Write((control ? "control end " : "takeover end ") + workspaceId + ": " + what + " status=" + (writeStatus ? prevStatus : "unchanged") + " ok=" + ok);
            active = false;
            control = false;
            workspaceId = null;
            statusWritten = false;
            pill.HideNow();
            Action handler = Ended;
            if (handler != null) handler();
        }

        bool Persist()
        {
            try
            {
                List<object> list = new List<object>();
                foreach (TakenWindow t in windows)
                {
                    Dictionary<string, object> w = new Dictionary<string, object>();
                    w["hwnd"] = t.Hwnd.ToInt64();
                    w["pid"] = (long)t.Pid;
                    w["flags"] = t.Placement.flags;
                    w["showCmd"] = t.Placement.showCmd;
                    w["minX"] = t.Placement.ptMinPosition.X;
                    w["minY"] = t.Placement.ptMinPosition.Y;
                    w["maxX"] = t.Placement.ptMaxPosition.X;
                    w["maxY"] = t.Placement.ptMaxPosition.Y;
                    w["left"] = t.Placement.rcNormalPosition.Left;
                    w["top"] = t.Placement.rcNormalPosition.Top;
                    w["right"] = t.Placement.rcNormalPosition.Right;
                    w["bottom"] = t.Placement.rcNormalPosition.Bottom;
                    list.Add(w);
                }
                Dictionary<string, object> root = new Dictionary<string, object>();
                root["version"] = 1;
                root["workspaceId"] = workspaceId;
                root["label"] = label;
                root["prevStatus"] = prevStatus;
                root["savedAt"] = StateStore.NowMs();
                root["windows"] = list;
                StateStore.AtomicWrite(state.TakeoverPath, Json.Serialize(root));
                return true;
            }
            catch (Exception ex)
            {
                Log.Write("takeover.json write failed: " + ex.Message);
                return false;
            }
        }

        // Puts back windows from a takeover the previous switcher never ended.
        // Returns the number of windows restored (-1 when there was nothing to do).
        public static int Recover(StateStore state)
        {
            if (!File.Exists(state.TakeoverPath)) return -1;
            Dictionary<string, object> root = StateStore.ReadJson(state.TakeoverPath);
            int restored = 0;
            string wsId = Json.Str(root, "workspaceId");
            string prev = Json.Str(root, "prevStatus") == "paused" ? "paused" : "active";
            List<object> items = Json.Items(root, "windows");
            for (int i = items.Count - 1; i >= 0; i--)
            {
                Dictionary<string, object> w = items[i] as Dictionary<string, object>;
                if (w == null) continue;
                IntPtr hwnd = new IntPtr(Json.Num(w, "hwnd", 0));
                uint pid = (uint)Json.Num(w, "pid", 0);
                if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd) || WindowScan.Pid(hwnd) != pid) continue;
                Native.WINDOWPLACEMENT p = new Native.WINDOWPLACEMENT();
                p.flags = (int)Json.Num(w, "flags", 0);
                p.showCmd = (int)Json.Num(w, "showCmd", 1);
                p.ptMinPosition.X = (int)Json.Num(w, "minX", -1);
                p.ptMinPosition.Y = (int)Json.Num(w, "minY", -1);
                p.ptMaxPosition.X = (int)Json.Num(w, "maxX", -1);
                p.ptMaxPosition.Y = (int)Json.Num(w, "maxY", -1);
                p.rcNormalPosition.Left = (int)Json.Num(w, "left", 0);
                p.rcNormalPosition.Top = (int)Json.Num(w, "top", 0);
                p.rcNormalPosition.Right = (int)Json.Num(w, "right", 0);
                p.rcNormalPosition.Bottom = (int)Json.Num(w, "bottom", 0);
                if (ApplyPlacement(hwnd, p)) restored++;
            }
            if (!string.IsNullOrEmpty(wsId)) state.SetStatusIf(wsId, "takeover", prev);
            try { File.Delete(state.TakeoverPath); }
            catch { }
            Log.Write("recovered interrupted takeover of " + wsId + ": restored " + restored + " of " + items.Count + " windows");
            return restored;
        }

        // Only a running switcher owns a takeover. After Recover, a workspace
        // still marked "takeover" has no owner to end it and would refuse its
        // agents forever: hand it back (bumping its generation).
        public static void ReleaseOrphaned(StateStore state)
        {
            foreach (WorkspaceInfo ws in state.Load())
            {
                if (ws.Status != "takeover") continue;
                if (state.SetStatusIf(ws.Id, "takeover", "active")) Log.Write("released ownerless takeover of " + ws.Id + " (status active)");
            }
        }
    }

    // Homes the windows of GUI dev servers an agent started through ws-run.cjs.
    // ws-run records { pid, workspaceId, generation } in claims.json for as long
    // as its command runs. While claims exist (and only then) a timer finds new
    // top-level windows whose process is the claimed pid or a descendant and
    // centres each once on its workspace monitor at its own size, clamped
    // inside it, if that workspace is still active, connected and at the
    // claimed generation. A window is moved at most once, so one the user has
    // since placed is never touched again. Claims of dead processes are dropped.
    //
    // Explicit executable routes apply to new windows. Process claims take precedence.
    sealed class ClaimHomer : IDisposable
    {
        const int PollMs = 250;
        const int MaxDepth = 32;
        const int ArmMs = 10000;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct PROCESSENTRY32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")]
        static extern bool Process32First(IntPtr snapshot, ref PROCESSENTRY32 entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")]
        static extern bool Process32Next(IntPtr snapshot, ref PROCESSENTRY32 entry);

        [DllImport("kernel32.dll")]
        static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

        [DllImport("kernel32.dll")]
        static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

        [DllImport("kernel32.dll")]
        static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
        static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref uint size);

        delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hWnd, int idObject, int idChild, uint thread, uint time);

        [DllImport("user32.dll")]
        static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc proc, uint pid, uint thread, uint flags);

        [DllImport("user32.dll")]
        static extern bool UnhookWinEvent(IntPtr hook);

        const uint EVENT_OBJECT_SHOW = 0x8002;
        const uint WINEVENT_SKIPOWNPROCESS = 0x2;
        const uint GA_ROOT = 2;
        const uint TH32CS_SNAPPROCESS = 0x2;
        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        const uint STILL_ACTIVE = 259;
        static readonly IntPtr InvalidHandle = new IntPtr(-1);

        class Claim
        {
            public uint Pid;
            public string WorkspaceId;
            public long Generation;
            public long StartedAt;
        }

        readonly StateStore state;
        readonly string claimsPath;
        readonly WinTimer timer = new WinTimer();
        readonly HashSet<IntPtr> homed = new HashSet<IntPtr>();
        // Auto-home memory, kept until exit: windows already placed once (by
        // a claim or auto-home) and the workspace generation at first sight.
        readonly HashSet<IntPtr> autoHomed = new HashSet<IntPtr>();
        readonly Dictionary<IntPtr, KeyValuePair<string, long>> firstSeen = new Dictionary<IntPtr, KeyValuePair<string, long>>();
        // Owned windows seen appearing, and the last gate logged per window.
        readonly HashSet<IntPtr> fresh = new HashSet<IntPtr>();
        readonly Dictionary<IntPtr, string> gated = new Dictionary<IntPtr, string>();
        readonly ShellHook hook;
        readonly WinEventProc showProc;
        readonly IntPtr showHook;
        DateTime armedUntil = DateTime.MinValue;

        public ClaimHomer(StateStore state)
        {
            this.state = state;
            claimsPath = Path.Combine(state.DataDir, "claims.json");
            timer.Interval = PollMs;
            timer.Tick += delegate { Run(false); };
            hook = new ShellHook(OnWindowCreated);
            showProc = OnShow;
            showHook = SetWinEventHook(EVENT_OBJECT_SHOW, EVENT_OBJECT_SHOW, IntPtr.Zero, showProc, 0, 0, WINEVENT_SKIPOWNPROCESS);
            if (showHook == IntPtr.Zero) Log.Write("show hook unavailable; owned windows are auto-homed by sweeps only");
        }

        // Windows a claim already had when the switcher started may have been
        // placed by the user since: treat them as homed. Existing windows retain their placement.
        public void Prime()
        {
            armedUntil = DateTime.UtcNow.AddMilliseconds(ArmMs);
            Run(true);
        }

        void OnWindowCreated(IntPtr hWnd)
        {
            if (RouteFor(WindowScan.Pid(hWnd), state.Load()) == null) return;
            fresh.Add(hWnd);
            Arm();
        }

        void Arm()
        {
            armedUntil = DateTime.UtcNow.AddMilliseconds(ArmMs);
            if (!timer.Enabled) timer.Start();
        }

        // A top-level owned window became visible: arm only if its root owner
        // sits in a workspace and the window does not (yet). One that opened
        // in place is recorded, so a later sweep never moves it.
        void OnShow(IntPtr hook, uint ev, IntPtr hWnd, int idObject, int idChild, uint thread, uint time)
        {
            if (idObject != 0 || idChild != 0 || hWnd == IntPtr.Zero || autoHomed.Contains(hWnd)) return;
            if (Native.GetAncestor(hWnd, GA_ROOT) != hWnd) return;
            if (Native.GetWindowLongPtr(hWnd, Native.GWLP_HWNDPARENT) == IntPtr.Zero)
            {
                OnWindowCreated(hWnd);
                return;
            }
            if (!WindowScan.IsCandidate(hWnd)) return;
            WorkspaceInfo ws = OwnerWorkspace(hWnd, state.Load());
            if (ws == null) return;
            if (autoHomed.Count > 4096) autoHomed.RemoveWhere(delegate(IntPtr h) { return !Native.IsWindow(h); });
            if (WindowScan.Belongs(WindowScan.Rect(hWnd), ws.Bounds))
            {
                autoHomed.Add(hWnd);
                return;
            }
            fresh.Add(hWnd);
            if (!firstSeen.ContainsKey(hWnd)) firstSeen[hWnd] = new KeyValuePair<string, long>(ws.Id, ws.Generation);
            Arm();
        }

        // claims.json changed.
        public void Refresh()
        {
            Run(false);
        }

        void Run(bool markOnly)
        {
            List<Claim> claims = LoadLiveClaims();
            bool armed = DateTime.UtcNow < armedUntil;
            if (claims.Count == 0) homed.Clear();
            if (claims.Count == 0 && !armed)
            {
                timer.Stop();
                return;
            }
            if (!timer.Enabled) timer.Start();
            homed.RemoveWhere(delegate(IntPtr h) { return !Native.IsWindow(h); });
            autoHomed.RemoveWhere(delegate(IntPtr h) { return !Native.IsWindow(h); });
            fresh.RemoveWhere(delegate(IntPtr h) { return !Native.IsWindow(h); });
            List<IntPtr> gone = new List<IntPtr>();
            foreach (IntPtr h in firstSeen.Keys) if (!Native.IsWindow(h)) gone.Add(h);
            foreach (IntPtr h in gone) firstSeen.Remove(h);
            gone.Clear();
            foreach (IntPtr h in gated.Keys) if (!Native.IsWindow(h)) gone.Add(h);
            foreach (IntPtr h in gone) gated.Remove(h);

            List<WorkspaceInfo> spaces = state.Load();
            Dictionary<uint, uint> parents = null;
            Dictionary<uint, long> created = new Dictionary<uint, long>();
            List<IntPtr> windows = new List<IntPtr>();
            Native.EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
            {
                if (!homed.Contains(hWnd) && (claims.Count > 0 || !autoHomed.Contains(hWnd)) && WindowScan.IsCandidate(hWnd)) windows.Add(hWnd);
                return true;
            }, IntPtr.Zero);

            foreach (IntPtr hWnd in windows)
            {
                uint pid = WindowScan.Pid(hWnd);
                Claim claim = null;
                bool owned = Native.GetWindowLongPtr(hWnd, Native.GWLP_HWNDPARENT) != IntPtr.Zero;
                if (claims.Count > 0 && !owned)
                {
                    if (parents == null) parents = ParentMap();
                    claim = OwningClaim(pid, claims, parents, created);
                }
                if (claim == null)
                {
                    if (armed && !autoHomed.Contains(hWnd))
                    {
                        WorkspaceInfo target = Target(hWnd, pid, owned, spaces);
                        if (target != null) AutoHome(hWnd, pid, target);
                    }
                    continue;
                }
                if (markOnly)
                {
                    homed.Add(hWnd);
                    autoHomed.Add(hWnd);
                    continue;
                }
                WorkspaceInfo ws = StateStore.Find(spaces, claim.WorkspaceId);
                if (ws == null || !ws.Connected || ws.Status != "active" || ws.Generation != claim.Generation) continue;
                Rectangle before = WindowScan.Rect(hWnd);
                Home(hWnd, ws.Bounds);
                homed.Add(hWnd);
                autoHomed.Add(hWnd);
                Log.Write("claim home hwnd=" + hWnd.ToInt64() + " pid=" + pid + " claim=" + claim.Pid + " ws=" + ws.Id +
                    " gen=" + claim.Generation + " " + before + " -> " + WindowScan.Rect(hWnd));
            }
        }

        // Only newly observed windows follow an owner or explicit route.
        WorkspaceInfo Target(IntPtr hWnd, uint pid, bool owned, List<WorkspaceInfo> spaces)
        {
            if (!fresh.Contains(hWnd)) return null;
            return owned ? OwnerWorkspace(hWnd, spaces) : RouteFor(pid, spaces);
        }

        internal static WorkspaceInfo RouteFor(uint pid, List<WorkspaceInfo> spaces)
        {
            if (!spaces.Exists(delegate(WorkspaceInfo ws) { return ws.RouteApps != null && ws.RouteApps.Length > 0; })) return null;
            IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (process == IntPtr.Zero) return null;
            try
            {
                StringBuilder path = new StringBuilder(32768);
                uint size = (uint)path.Capacity;
                if (!QueryFullProcessImageName(process, 0, path, ref size)) return null;
                string fullPath = path.ToString();
                string exe = Path.GetFileName(fullPath);
                WorkspaceInfo match = null;
                foreach (WorkspaceInfo ws in spaces)
                {
                    if (ws.RouteApps == null) continue;
                    foreach (object entry in ws.RouteApps)
                    {
                        if (!exe.Equals(entry as string, StringComparison.OrdinalIgnoreCase) &&
                            !fullPath.Equals(entry as string, StringComparison.OrdinalIgnoreCase)) continue;
                        if (match != null && match != ws) return null;
                        match = ws;
                    }
                }
                return match;
            }
            finally { CloseHandle(process); }
        }

        // The workspace holding a visible, unminimized root owner. The owner
        // chain is walked directly: GA_ROOTOWNER skips owners of non-popups.
        static WorkspaceInfo OwnerWorkspace(IntPtr hWnd, List<WorkspaceInfo> spaces)
        {
            IntPtr root = hWnd;
            for (int depth = 0; depth < MaxDepth; depth++)
            {
                IntPtr next = Native.GetWindowLongPtr(root, Native.GWLP_HWNDPARENT);
                if (next == IntPtr.Zero) break;
                root = next;
            }
            if (root == hWnd || !Native.IsWindowVisible(root) || Native.IsIconic(root)) return null;
            Rectangle r = WindowScan.Rect(root);
            foreach (WorkspaceInfo ws in spaces)
            {
                if (WindowScan.Belongs(r, ws.Bounds)) return ws;
            }
            return null;
        }

        // Once per window: skipped for good if its workspace changed
        // generation since first sight; retried (logged once per reason)
        // while it is not active and connected; only recorded if it already
        // sits on the workspace.
        void AutoHome(IntPtr hWnd, uint pid, WorkspaceInfo ws)
        {
            KeyValuePair<string, long> seen;
            if (!firstSeen.TryGetValue(hWnd, out seen))
            {
                seen = new KeyValuePair<string, long>(ws.Id, ws.Generation);
                firstSeen[hWnd] = seen;
            }
            if (!string.Equals(seen.Key, ws.Id, StringComparison.OrdinalIgnoreCase) || seen.Value != ws.Generation)
            {
                autoHomed.Add(hWnd);
                Log.Write("autohome skip hwnd=" + hWnd.ToInt64() + " pid=" + pid + " ws=" + ws.Id + " gen " + seen.Value + " -> " + ws.Generation);
                return;
            }
            if (!ws.Connected || ws.Status != "active")
            {
                string why = ws.Connected ? ws.Status : "disconnected";
                string last;
                if (!gated.TryGetValue(hWnd, out last) || last != why)
                {
                    gated[hWnd] = why;
                    Log.Write("autohome wait hwnd=" + hWnd.ToInt64() + " pid=" + pid + " ws=" + ws.Id + " " + why);
                }
                return;
            }
            Rectangle before = WindowScan.Rect(hWnd);
            autoHomed.Add(hWnd);
            if (WindowScan.Belongs(before, ws.Bounds)) return;
            Home(hWnd, ws.Bounds);
            Log.Write("autohome hwnd=" + hWnd.ToInt64() + " pid=" + pid + " ws=" + ws.Id + " gen=" + seen.Value + " " +
                before + " -> " + WindowScan.Rect(hWnd));
        }

        // Receives HSHELL_WINDOWCREATED for new top-level unowned windows.
        sealed class ShellHook : NativeWindow
        {
            [DllImport("user32.dll")]
            static extern bool RegisterShellHookWindow(IntPtr hWnd);

            [DllImport("user32.dll")]
            static extern bool DeregisterShellHookWindow(IntPtr hWnd);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            static extern uint RegisterWindowMessage(string name);

            const int HSHELL_WINDOWCREATED = 1;
            readonly int message;
            readonly Action<IntPtr> created;

            public ShellHook(Action<IntPtr> created)
            {
                this.created = created;
                CreateHandle(new CreateParams());
                message = (int)RegisterWindowMessage("SHELLHOOK");
                if (message == 0 || !RegisterShellHookWindow(Handle)) Log.Write("shell hook unavailable; dev windows are auto-homed at start only");
            }

            protected override void WndProc(ref Message m)
            {
                if (message != 0 && m.Msg == message && (m.WParam.ToInt64() & 0x7FFF) == HSHELL_WINDOWCREATED) created(m.LParam);
                base.WndProc(ref m);
            }

            public void Close()
            {
                if (Handle == IntPtr.Zero) return;
                DeregisterShellHookWindow(Handle);
                DestroyHandle();
            }
        }

        // Centred at its own size, clamped inside bounds. A maximized window is
        // maximized on the workspace monitor instead.
        static void Home(IntPtr hWnd, Rectangle wb)
        {
            if (Native.IsZoomed(hWnd))
            {
                Native.ShowWindow(hWnd, Native.SW_RESTORE);
                Native.SetWindowPos(hWnd, IntPtr.Zero, wb.X, wb.Y, wb.Width, wb.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                Native.ShowWindow(hWnd, Native.SW_MAXIMIZE);
                return;
            }
            if (WindowScan.Belongs(WindowScan.Rect(hWnd), wb)) return;
            // The second pass re-centres a window that rescaled itself for the
            // target monitor's DPI on arrival.
            for (int pass = 0; pass < 2; pass++)
            {
                Rectangle r = WindowScan.Rect(hWnd);
                Rectangle target = Centred(r.Size, wb);
                if (pass > 0 && r == target) break;
                Native.SetWindowPos(hWnd, IntPtr.Zero, target.X, target.Y, target.Width, target.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            }
        }

        static Rectangle Centred(Size size, Rectangle wb)
        {
            int w = Math.Min(size.Width, wb.Width);
            int h = Math.Min(size.Height, wb.Height);
            return new Rectangle(wb.X + (wb.Width - w) / 2, wb.Y + (wb.Height - h) / 2, w, h);
        }

        // The claim whose pid is pid or one of its ancestors. Every hop must go
        // to a process created no later than its child, so a reused parent pid
        // never links an unrelated process into a claim.
        Claim OwningClaim(uint pid, List<Claim> claims, Dictionary<uint, uint> parents, Dictionary<uint, long> created)
        {
            uint current = pid;
            for (int depth = 0; depth < MaxDepth && current != 0; depth++)
            {
                foreach (Claim c in claims)
                {
                    if (c.Pid == current) return c;
                }
                uint parent;
                if (!parents.TryGetValue(current, out parent) || parent == current) return null;
                long childTime = CreationTime(current, created);
                long parentTime = CreationTime(parent, created);
                if (childTime == 0 || parentTime == 0 || parentTime > childTime) return null;
                current = parent;
            }
            return null;
        }

        static long CreationTime(uint pid, Dictionary<uint, long> cache)
        {
            long t;
            if (cache.TryGetValue(pid, out t)) return t;
            t = 0;
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h != IntPtr.Zero)
            {
                long exit, kernel, user;
                if (!GetProcessTimes(h, out t, out exit, out kernel, out user)) t = 0;
                CloseHandle(h);
            }
            cache[pid] = t;
            return t;
        }

        static Dictionary<uint, uint> ParentMap()
        {
            Dictionary<uint, uint> map = new Dictionary<uint, uint>();
            IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snap == InvalidHandle || snap == IntPtr.Zero) return map;
            try
            {
                PROCESSENTRY32 e = new PROCESSENTRY32();
                e.dwSize = (uint)Marshal.SizeOf(typeof(PROCESSENTRY32));
                for (bool ok = Process32First(snap, ref e); ok; ok = Process32Next(snap, ref e))
                {
                    map[e.th32ProcessID] = e.th32ParentProcessID;
                }
            }
            finally
            {
                CloseHandle(snap);
            }
            return map;
        }

        // A claim is live while its process runs and was created before the
        // claim was written (not a reused pid).
        static bool Live(uint pid, long startedAt)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return false;
            try
            {
                uint code;
                long creation, exit, kernel, user;
                if (!GetExitCodeProcess(h, out code) || code != STILL_ACTIVE) return false;
                if (!GetProcessTimes(h, out creation, out exit, out kernel, out user)) return false;
                long createdMs = DateTimeOffset.FromFileTime(creation).ToUnixTimeMilliseconds();
                return createdMs <= startedAt + 2000;
            }
            finally
            {
                CloseHandle(h);
            }
        }

        // Live claims; dead ones are removed from claims.json under its lock
        // (the file goes when none are left).
        List<Claim> LoadLiveClaims()
        {
            List<Claim> live = new List<Claim>();
            List<object> raw = Json.Items(StateStore.ReadJson(claimsPath), "claims");
            bool dead = false;
            foreach (object o in raw)
            {
                Claim c = Parse(o as Dictionary<string, object>);
                if (c != null && Live(c.Pid, c.StartedAt)) live.Add(c);
                else dead = true;
            }
            if (dead) DropDead();
            return live;
        }

        void DropDead()
        {
            try
            {
                using (FileLock.Acquire(claimsPath + ".lock", 1500))
                {
                    Dictionary<string, object> root = StateStore.ReadJson(claimsPath);
                    if (root == null) return;
                    List<object> keep = new List<object>();
                    foreach (object o in Json.Items(root, "claims"))
                    {
                        Claim c = Parse(o as Dictionary<string, object>);
                        if (c != null && Live(c.Pid, c.StartedAt)) keep.Add(o);
                    }
                    if (keep.Count == 0)
                    {
                        File.Delete(claimsPath);
                    }
                    else
                    {
                        root["claims"] = keep;
                        StateStore.AtomicWrite(claimsPath, Json.Serialize(root));
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Write("claims.json cleanup failed: " + ex.Message);
            }
        }

        static Claim Parse(Dictionary<string, object> d)
        {
            if (d == null) return null;
            long pid = Json.Num(d, "pid", 0);
            string ws = Json.Str(d, "workspaceId");
            if (pid <= 0 || pid > uint.MaxValue || string.IsNullOrEmpty(ws)) return null;
            Claim c = new Claim();
            c.Pid = (uint)pid;
            c.WorkspaceId = ws;
            c.Generation = Json.Num(d, "generation", 0);
            c.StartedAt = Json.Num(d, "startedAt", 0);
            return c;
        }

        public void Dispose()
        {
            timer.Stop();
            timer.Dispose();
            hook.Close();
            if (showHook != IntPtr.Zero) UnhookWinEvent(showHook);
            homed.Clear();
            autoHomed.Clear();
            firstSeen.Clear();
            fresh.Clear();
            gated.Clear();

        }
    }

    class SwitcherContext : ApplicationContext
    {
        const int HK_PREV = 1;
        const int HK_NEXT = 2;
        const int HK_MAIN = 3;
        const int HK_PREV_ALT = 6;
        const int HK_NEXT_ALT = 7;
        const int HK_DOCK = 10;

        readonly StateStore state = new StateStore();
        readonly OverlayForm overlay;
        readonly TakeoverPill pill;
        readonly TakeoverManager takeover;
        readonly PipDock dock;
        readonly NotifyIcon tray;
        Icon trayIcon;
        readonly ContextMenuStrip menu;
        readonly Font menuFont;
        readonly FileSystemWatcher watcher;
        readonly ClaimHomer homer;
        readonly WinTimer externalTimer = new WinTimer();
        readonly WinTimer displayTimer = new WinTimer();
        readonly List<int> hotkeys = new List<int>();
        readonly int myPid = Process.GetCurrentProcess().Id;
        bool exiting;
        bool stateMissing;

        public SwitcherContext(string[] args)
        {
            pill = new TakeoverPill();
            takeover = new TakeoverManager(state, pill);
            overlay = new OverlayForm(state, takeover);
            overlay.Hotkey += OnHotkey;
            overlay.Command += RunCommand;
            overlay.EnsureHandle();
            pill.Clicked += delegate { overlay.GoMain(); };

            dock = new PipDock();
            dock.OpenRequested += delegate(string id) { overlay.GoWorkspace(id); };
            dock.ToggleRequested += ToggleAgent;

            RegisterHotkeys();

            trayIcon = MakeIcon();
            tray = new NotifyIcon();
            tray.Icon = trayIcon;
            tray.Text = "Agent Workspaces";
            menuFont = Glass.PickFont(Glass.TextFamilies, 9f);
            menu = new ContextMenuStrip();
            menu.Renderer = new GlassMenuRenderer();
            menu.ShowImageMargin = false;
            menu.Font = menuFont;
            menu.BackColor = GlassMenuRenderer.Surface;
            menu.ForeColor = GlassMenuRenderer.TextColor;
            menu.Padding = new Padding(0, 4, 0, 4);
            menu.HandleCreated += delegate { Native.ApplyChrome(menu.Handle, Native.DWMWCP_ROUNDSMALL); };
            menu.Opening += delegate(object s, System.ComponentModel.CancelEventArgs e) { BuildMenu(); e.Cancel = false; };
            BuildMenu();
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { overlay.GoWorkspace(WorkspaceIdFor(0)); };
            tray.Visible = true;

            int recovered = TakeoverManager.Recover(state);
            TakeoverManager.ReleaseOrphaned(state);
            SyncDisplays();
            homer = new ClaimHomer(state);
            homer.Prime();

            externalTimer.Interval = 80;
            externalTimer.Tick += delegate { externalTimer.Stop(); OnExternalChange(); };
            displayTimer.Interval = 800;
            displayTimer.Tick += delegate { displayTimer.Stop(); SyncDisplays(); if (dock.Visible) dock.Relayout(); };

            try
            {
                watcher = new FileSystemWatcher(state.DataDir, "*.json");
                watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size;
                watcher.Changed += OnFileEvent;
                watcher.Created += OnFileEvent;
                watcher.Renamed += OnFileEvent;
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex)
            {
                Log.Write("state watcher unavailable: " + ex.Message);
            }
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.UserPreferenceChanged += OnPreferenceChanged;

            if (args != null && args.Length > 0)
            {
                string[] startup = args;
                WinTimer starter = new WinTimer();
                starter.Interval = 450;
                starter.Tick += delegate
                {
                    starter.Stop();
                    starter.Dispose();
                    RunCommand(startup);
                };
                starter.Start();
            }
            else if (!File.Exists(WelcomeMarker()))
            {
                WinTimer welcome = new WinTimer();
                welcome.Interval = 2500;
                welcome.Tick += delegate
                {
                    welcome.Stop();
                    welcome.Dispose();
                    try
                    {
                        tray.ShowBalloonTip(4500, "Workspace Switcher is ready",
                            "Ctrl+Alt+1-9  View by display order   " + Glass.Dot + "   Ctrl+Alt+M  Main   " + Glass.Dot + "   Ctrl+Alt+P  Dock",
                            ToolTipIcon.None);
                        File.WriteAllText(WelcomeMarker(), "1");
                    }
                    catch { }
                };
                welcome.Start();
            }

            if (recovered >= 0)
            {
                string text = recovered == 1 ? "1 window was put back after an interrupted takeover." : recovered + " windows were put back after an interrupted takeover.";
                try { tray.ShowBalloonTip(4000, "Takeover restored", text, ToolTipIcon.None); }
                catch { }
            }

            Log.Write("started; hotkey handle=" + overlay.Handle.ToInt64());
        }

        static string WelcomeMarker()
        {
            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentWorkspaces");
            return Path.Combine(root, ".welcomed");
        }

        void BuildMenu()
        {
            ToolStripItem[] previous = new ToolStripItem[menu.Items.Count];
            menu.Items.CopyTo(previous, 0);
            menu.Items.Clear();
            foreach (ToolStripItem item in previous) item.Dispose();
            AddMenuItem(menu, dock.Visible ? "Hide dock" : "Show dock", delegate { ToggleDock(); });
            if (takeover.Active) AddMenuItem(menu, "Return to workspace", delegate { overlay.GoMain(); });
            foreach (WorkspaceInfo ws in state.Load())
            {
                menu.Items.Add(new ToolStripSeparator());
                string id = ws.Id;
                string label = ws.Label.Replace("&", "&&");
                AddMenuItem(menu, label, delegate { overlay.GoWorkspace(id); });
                if (ws.Connected) AddMenuItem(menu, "Bring window to Main...", delegate { overlay.PickWindow(id); }, true);
                AddMenuItem(menu, "Rename...", delegate { RenameWorkspace(id); }, true);
            }
            menu.Items.Add(new ToolStripSeparator());
            AddMenuItem(menu, "Exit", delegate { OnExitRequested(); });
        }

        void RenameWorkspace(string id)
        {
            WorkspaceInfo ws = StateStore.Find(state.Load(), id);
            if (ws == null) return;
            using (Form dialog = new Form())
            {
                dialog.Text = "Rename workspace";
                dialog.StartPosition = FormStartPosition.CenterScreen;
                dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
                dialog.ClientSize = new Size(360, 88);
                TextBox name = new TextBox { Text = ws.Label, MaxLength = 40, Left = 12, Top = 12, Width = 336 };
                Button save = new Button { Text = "Save", Left = 272, Top = 48, DialogResult = DialogResult.OK };
                dialog.BackColor = Glass.ChromeFill;
                dialog.HandleCreated += delegate { Native.ApplyChrome(dialog.Handle, Native.DWMWCP_ROUND); };
                name.BackColor = Glass.Canvas;
                name.ForeColor = Glass.TextPrimary;
                name.BorderStyle = BorderStyle.FixedSingle;
                save.FlatStyle = FlatStyle.Flat;
                save.BackColor = Glass.Selection;
                save.ForeColor = Glass.SelectedText;
                save.FlatAppearance.BorderSize = 0;
                dialog.Controls.Add(name);
                dialog.Controls.Add(save);
                dialog.AcceptButton = save;
                if (dialog.ShowDialog() != DialogResult.OK || name.Text.Trim().Length == 0) return;
                bool renamed = false;
                bool saved = state.Update(delegate(Dictionary<string, object> root)
                {
                    Dictionary<string, object> item = Json.Obj(Json.Obj(root, "workspaces"), id);
                    if (item == null || Json.Str(item, "label") != ws.Label) return false;
                    item["label"] = name.Text.Trim();
                    renamed = true;
                    return true;
                });
                if (!saved || !renamed) MessageBox.Show("The workspace changed. Reopen the menu to try again.");
            }
        }

        void RegisterHotkeys()
        {
            uint ca = Native.MOD_CONTROL | Native.MOD_ALT;
            SyncShortcuts(state.Load());
            Reg(HK_NEXT, ca, 0x27);
            bool prev = Reg(HK_PREV, ca, 0x25);
            Reg(HK_MAIN, ca, 0x4D);
            if (!prev) Reg(HK_PREV_ALT, ca, 0x21);
            Reg(HK_NEXT_ALT, ca, 0x22);
            if (!Reg(HK_DOCK, ca, 0x50)) Reg(HK_DOCK, ca | Native.MOD_SHIFT, 0x50);
        }

        int registeredSlots;
        void SyncShortcuts(List<WorkspaceInfo> spaces)
        {
            int count = Math.Min(9, spaces.FindAll(delegate(WorkspaceInfo ws) { return ws.Connected; }).Count);
            uint ca = Native.MOD_CONTROL | Native.MOD_ALT;
            for (int slot = count; slot < registeredSlots; slot++)
            {
                if (hotkeys.Remove(100 + slot)) Native.UnregisterHotKey(overlay.Handle, 100 + slot);
                if (hotkeys.Remove(200 + slot)) Native.UnregisterHotKey(overlay.Handle, 200 + slot);
            }
            for (int slot = registeredSlots; slot < count; slot++)
            {
                if (!Reg(100 + slot, ca, (uint)(0x31 + slot))) Reg(100 + slot, ca, (uint)(0x70 + slot));
                Reg(200 + slot, ca | Native.MOD_SHIFT, (uint)(0x31 + slot));
            }
            registeredSlots = count;
        }

        bool Reg(int id, uint modifiers, uint vk)
        {
            bool ok = Native.RegisterHotKey(overlay.Handle, id, modifiers | Native.MOD_NOREPEAT, vk);
            if (ok) hotkeys.Add(id);
            Log.Write("RegisterHotKey id=" + id + " mods=0x" + modifiers.ToString("X") + " vk=0x" + vk.ToString("X2") + " ok=" + ok);
            return ok;
        }

        string WorkspaceIdFor(int index)
        {
            List<WorkspaceInfo> spaces = state.Load();
            spaces.RemoveAll(delegate(WorkspaceInfo ws) { return !ws.Connected; });
            return index < spaces.Count ? spaces[index].Id : null;
        }

        void OnHotkey(int id)
        {
            if (exiting) return;
            Log.Write("hotkey " + id);
            if (id >= 100 && id < 109) overlay.GoWorkspace(WorkspaceIdFor(id - 100));
            else if (id >= 200 && id < 209) Fling(WorkspaceIdFor(id - 200));
            else if (id == HK_MAIN) overlay.GoMain();
            else if (id == HK_NEXT || id == HK_NEXT_ALT) overlay.Cycle(1);
            else if (id == HK_PREV || id == HK_PREV_ALT) overlay.Cycle(-1);
            else if (id == HK_DOCK) ToggleDock();
        }

        // --peek <id> | --control [id] | --bring [id] | --pick <id> | --main | --dock.
        // --takeover is Control: no caller can move windows by that name.
        void RunCommand(string[] args)
        {
            if (exiting || args == null || args.Length == 0) return;
            string verb = (args[0] ?? "").ToLowerInvariant();
            string arg = args.Length > 1 && !string.IsNullOrEmpty(args[1]) ? args[1].ToLowerInvariant() : null;
            Log.Write("command " + verb + (arg != null ? " " + arg : ""));
            if (verb == "--peek" && arg != null) overlay.GoWorkspace(arg);
            else if (verb == "--main") overlay.GoMain();
            else if (verb == "--control" || verb == "--takeover") overlay.ControlWorkspace(arg);
            else if (verb == "--bring") overlay.TakeOverWorkspace(arg);
            else if (verb == "--pick") overlay.PickWindow(arg);
            else if (verb == "--exit") OnExitRequested();
            else if (verb == "--dock") ToggleDock();
        }

        // Sends the focused Monitor 1 window to a workspace monitor.
        void Fling(string targetId)
        {
            WorkspaceInfo ws = StateStore.Find(state.Load(), targetId);
            if (ws == null || !ws.Connected || ws.Status != "active") return;
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero || WindowScan.Pid(fg) == (uint)myPid) return;
            string cls = Native.GetClassName(fg);
            if (cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd") return;

            Rectangle wr = WindowScan.Rect(fg);
            Rectangle primary = Screen.PrimaryScreen.Bounds;
            if (!primary.Contains(wr.Left + wr.Width / 2, wr.Top + wr.Height / 2))
            {
                Log.Write("fling ignored: focused window is not on Main");
                return;
            }
            if (takeover.Contains(fg)) takeover.Forget(fg);

            Native.WINDOWPLACEMENT placement = new Native.WINDOWPLACEMENT();
            placement.length = Marshal.SizeOf(typeof(Native.WINDOWPLACEMENT));
            Native.GetWindowPlacement(fg, ref placement);
            bool maximized = placement.showCmd == Native.SW_MAXIMIZE || Native.IsZoomed(fg);
            Rectangle work = Screen.PrimaryScreen.WorkingArea;

            Native.ShowWindow(fg, Native.SW_RESTORE);
            if (maximized)
            {
                Native.SetWindowPos(fg, IntPtr.Zero, ws.Bounds.X, ws.Bounds.Y, ws.Bounds.Width, ws.Bounds.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
                Native.ShowWindow(fg, Native.SW_MAXIMIZE);
            }
            else
            {
                Rectangle now = WindowScan.Rect(fg);
                Rectangle r = TakeoverManager.MapRect(now, work, ws.Bounds,
                    (double)ws.Bounds.Width / work.Width, (double)ws.Bounds.Height / work.Height);
                Native.SetWindowPos(fg, IntPtr.Zero, r.X, r.Y, r.Width, r.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            }
            Log.Write("fling hwnd=" + fg.ToInt64() + " -> " + ws.Id);
        }

        void ToggleDock()
        {
            if (dock.Visible)
            {
                dock.HideDock();
                return;
            }
            dock.SetData(state.Load(), state.LoadActivity());
            dock.ShowDock();
        }

        // Dock action: pause / resume, or end a takeover.
        void ToggleAgent(string id)
        {
            WorkspaceInfo ws = StateStore.Find(state.Load(), id);
            if (ws == null) return;
            if (ws.Status == "takeover")
            {
                if (takeover.Active && string.Equals(takeover.WorkspaceId, id, StringComparison.OrdinalIgnoreCase)) overlay.GoMain();
                return;
            }
            state.SetStatus(id, ws.Status == "paused" ? "active" : "paused");
        }

        void OnFileEvent(object sender, FileSystemEventArgs e)
        {
            string name = e.Name ?? "";
            if (name.Equals("claims.json", StringComparison.OrdinalIgnoreCase))
            {
                if (exiting) return;
                try { overlay.BeginInvoke((MethodInvoker)delegate { if (!exiting) homer.Refresh(); }); }
                catch { }
                return;
            }
            if (!name.Equals("state.json", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("activity.json", StringComparison.OrdinalIgnoreCase)) return;
            if (exiting) return;
            try
            {
                overlay.BeginInvoke((MethodInvoker)delegate { externalTimer.Stop(); externalTimer.Start(); });
            }
            catch { }
        }

        // state.json or activity.json changed (Codex++, an agent, or us).
        void OnExternalChange()
        {
            if (exiting) return;
            // Codex++ created state.json after our startup sync: bind it to the live displays now.
            if (stateMissing && File.Exists(state.FilePath)) SyncDisplays();
            List<WorkspaceInfo> spaces = state.Load();
            Dictionary<string, ActivityInfo> activity = state.LoadActivity();
            SyncShortcuts(spaces);
            overlay.ApplyExternal(spaces, activity);
            if (dock.Visible) dock.SetData(spaces, activity);

            // Resumed or paused from Codex++ while taken over: hand the windows back.
            if (takeover.Active && takeover.StatusWritten)
            {
                WorkspaceInfo ws = StateStore.Find(spaces, takeover.WorkspaceId);
                if (ws != null && ws.Status != "takeover")
                {
                    Log.Write("takeover of " + ws.Id + " ended from Codex++ (status " + ws.Status + ")");
                    takeover.Restore(false);
                }
            }
        }

        void OnDisplaySettingsChanged(object sender, EventArgs e)
        {
            if (exiting) return;
            try
            {
                overlay.BeginInvoke((MethodInvoker)delegate
                {
                    overlay.ReleaseControl("display change");
                    displayTimer.Stop();
                    displayTimer.Start();
                });
            }
            catch { }
        }

        void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            if (exiting || !overlay.IsHandleCreated) return;
            try
            {
                overlay.BeginInvoke((MethodInvoker)delegate
                {
                    if (exiting) return;
                    Glass.Refresh();
                    overlay.RefreshTheme();
                    pill.RefreshTheme();
                    dock.RefreshTheme();
                    menu.BackColor = Glass.ChromeFill;
                    menu.ForeColor = Glass.TextPrimary;
                    if (menu.IsHandleCreated) Native.ApplyChrome(menu.Handle, Native.DWMWCP_ROUNDSMALL);
                    menu.Invalidate(true);
                    Icon previous = trayIcon;
                    trayIcon = MakeIcon();
                    tray.Icon = trayIcon;
                    previous.Dispose();
                });
            }
            catch (InvalidOperationException) { } // The UI can exit during notification.
        }

        void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (exiting) return;
            string why = "session " + e.Reason;
            try
            {
                overlay.BeginInvoke((MethodInvoker)delegate { overlay.ReleaseControl(why); });
            }
            catch { }
        }

        void SyncDisplays()
        {
            try
            {
                List<DisplayInfo> displays = Displays.Enumerate();
                stateMissing = !File.Exists(state.FilePath);
                bool changed = state.SyncDisplays(displays);
                SyncShortcuts(state.Load());
                state.WriteDisplays(displays);
                Log.Write("display sync: " + displays.Count + " screens, changed=" + changed);
            }
            catch (Exception ex)
            {
                Log.Write("display sync failed: " + ex.Message);
            }
        }

        void OnExitRequested()
        {
            if (exiting) return;
            exiting = true;
            try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; }
            catch { }
            try { SystemEvents.UserPreferenceChanged -= OnPreferenceChanged; SystemEvents.SessionSwitch -= OnSessionSwitch; }
            catch { }
            try { if (watcher != null) watcher.Dispose(); }
            catch { }
            homer.Dispose();
            try { takeover.Restore(true); }
            catch { }
            Cua.Shutdown();
            try
            {
                foreach (int id in hotkeys) Native.UnregisterHotKey(overlay.Handle, id);
            }
            catch { }
            try { dock.HideDock(); }
            catch { }
            try { tray.Visible = false; tray.Dispose(); }
            catch { }
            try { overlay.CloseForExit(); }
            catch { }
            Log.Write("exiting");
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; }
                catch { }
                try { SystemEvents.UserPreferenceChanged -= OnPreferenceChanged; SystemEvents.SessionSwitch -= OnSessionSwitch; }
                catch { }
                try { if (watcher != null) watcher.Dispose(); }
                catch { }
                externalTimer.Dispose();
                displayTimer.Dispose();
                if (homer != null) homer.Dispose();
                Cua.Shutdown();
                try { if (tray != null) tray.Dispose(); }
                catch { }
                menu.Dispose();
                menuFont.Dispose();
                trayIcon.Dispose();
                try { if (dock != null) dock.Dispose(); }
                catch { }
                try { if (pill != null) pill.Dispose(); }
                catch { }
                try { if (overlay != null) overlay.Dispose(); }
                catch { }
            }
            base.Dispose(disposing);
        }

        static void AddMenuItem(ContextMenuStrip menu, string text, EventHandler onClick, bool secondary = false)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(text);
            item.ForeColor = GlassMenuRenderer.TextColor;
            item.Padding = new Padding(secondary ? 20 : 6, 5, 6, 5);
            item.Click += onClick;
            menu.Items.Add(item);
        }

        // Returns an icon that owns its handle; the caller disposes it.
        static Icon MakeIcon()
        {
            using (Bitmap bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            {
                DrawIcon(bmp);
                IntPtr handle = bmp.GetHicon();
                try
                {
                    // FromHandle does not own the HICON; the clone copies it.
                    using (Icon borrowed = Icon.FromHandle(handle))
                    {
                        return (Icon)borrowed.Clone();
                    }
                }
                finally
                {
                    Native.DestroyIcon(handle);
                }
            }
        }

        static void DrawIcon(Bitmap bmp)
        {
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                using (GraphicsPath tile = Glass.RoundedPath(new RectangleF(1f, 1f, 30f, 30f), 7f))
                using (SolidBrush bg = new SolidBrush(Glass.ChromeFill))
                {
                    g.FillPath(bg, tile);
                }
                using (GraphicsPath screen = Glass.RoundedPath(new RectangleF(7.5f, 9f, 17f, 12f), 2.5f))
                using (Pen pen = new Pen(Glass.TextPrimary, 2f))
                {
                    g.DrawPath(pen, screen);
                }
                using (GraphicsPath foot = Glass.RoundedPath(new RectangleF(12.5f, 23.5f, 7f, 2.5f), 1.25f))
                using (SolidBrush accent = new SolidBrush(Glass.Accent))
                {
                    g.FillPath(accent, foot);
                }
            }
        }
    }

    // View: one workspace monitor shown as a whole screen (its desktop, live
    // windows and own taskbar, all DWM thumbnails) at 1:1, edge to edge, on
    // Monitor 1, over a still of the main desktop that recedes and turns blue.
    // The still is taken just before the overlay appears, so the first frame
    // is the real screen. Screen captures of the workspace are only a fallback
    // when DWM refuses thumbnails, and run off the UI thread. Clicks and wheel
    // inside the frame are forwarded to the window underneath as background
    // input (Quick Poke); Shift+click pulls just that window onto Monitor 1.
    // Control hands the user's real pointer and keyboard to the workspace
    // monitor instead: the pointer moves there and is drawn in the frame.
    class OverlayForm : Form
    {
        public event Action<int> Hotkey;
        public event Action<string[]> Command;

        const int FadeMs = 240;
        const int SwitchMs = 260;
        const int PillMs = 240;
        const int NoticeMs = 2600;
        const int ControlTickMs = 15;
        // The Control rim sweeps in from top centre to bottom centre, and back out faster.
        const int RimInMs = 240;
        const int RimOutMs = 140;

        // The receded frosted glass: full-bleed, blue-tinted.
        const int BackdropTintAlpha = 150;
        static Color BackdropBase { get { return Glass.Canvas; } }
        static Color BackdropTint { get { return Glass.Veil; } }

        const int HIT_NONE = 0;
        const int HIT_TAKEOVER = 1;
        const int HIT_BACKDROP = 2;
        const int HIT_VIEWPORT = 3;
        const int HIT_BRING = 4;
        const int HIT_SEGMENT = 100;

        readonly StateStore state;
        readonly TakeoverManager takeover;
        readonly WinTimer refreshTimer = new WinTimer();
        readonly WinTimer thumbTimer = new WinTimer();
        readonly WinTimer animTimer = new WinTimer();
        readonly WinTimer noticeTimer = new WinTimer();
        readonly Stopwatch clock = Stopwatch.StartNew();
        ThumbSet liveThumbs;
        bool live;
        bool liveFailedLogged;
        // The card sliding out during a switch: its live thumbnails, or its
        // capture in fallback mode.
        ThumbSet outgoingThumbs;
        Bitmap outgoingCard;
        Rectangle outgoingRect;
        Rectangle outgoingSource;

        List<WorkspaceInfo> spaces = new List<WorkspaceInfo>();
        Dictionary<string, ActivityInfo> activity = new Dictionary<string, ActivityInfo>(StringComparer.OrdinalIgnoreCase);
        readonly List<string> segIds = new List<string>();
        readonly List<string> segNames = new List<string>();
        readonly List<Rectangle> segRects = new List<Rectangle>();
        readonly List<int> segTextW = new List<int>();

        readonly float dpi;
        readonly Font segmentFont;
        readonly Font buttonFont;
        readonly Font messageFont;
        // Cards are cut out to the window's Mica; false: painted glass.
        bool mica;

        Rectangle topPill;
        Rectangle viewport;
        Rectangle takeOverRect;
        Rectangle bringRect;
        // The strip under the frame: window actions, or a notice in their place.
        Rectangle bottomRow;
        int hoverHit;
        int pressHit;

        // The main desktop as it was when the overlay opened, and that still
        // fully receded (rendered once, blitted at rest). The frosted
        // wallpaper stands in when the capture fails. All three exist only
        // while the overlay is shown.
        Bitmap backdrop;
        Bitmap backdropRest;
        Bitmap wallpaper;
        // The still scaled to the screen once, so animation frames only blit it.
        Bitmap backdropFull;
        // Wallpaper drawn under live thumbnails when DWM will not draw the
        // monitor's desktop, per card size.
        readonly Dictionary<Size, Bitmap> baseCards = new Dictionary<Size, Bitmap>();

        // Control: the pointer is on the shown monitor, drawn in the frame by
        // the sprite; moving it off that monitor ends Control. savedCursor is
        // where it was on Monitor 1, controlEntry where Control put it.
        readonly WinTimer controlTimer = new WinTimer();
        CursorSprite sprite;
        bool controlling;
        bool controlExitToMain;
        Point savedCursor;
        Point controlEntry;

        // The overlay's own back buffer, reused for every frame while it is
        // shown: WinForms' shared one is capped far below a full screen and
        // would allocate (and page in) a fresh one every animation frame.
        readonly BufferedGraphicsContext buffers = new BufferedGraphicsContext();

        // Open timing and the slowest animation frame, logged once per open.
        readonly Stopwatch openWatch = new Stopwatch();
        long captureMs;
        double paintMaxMs;
        double drawMaxMs;
        int paintFrames;
        // Fallback capture of the shown monitor; captureTicket invalidates
        // captures still running for a monitor that is no longer shown.
        Bitmap card;
        bool captureFailed;
        bool captureInFlight;
        int captureTicket;
        string notice;

        string currentId = "main";
        Rectangle currentBounds = Rectangle.Empty;

        IntPtr previousForeground = IntPtr.Zero;
        bool closing;
        double fadeFrom;
        double fadeTo;
        long fadeStart = -100000;
        long switchStart = -100000;
        int switchDir = 1;
        RectangleF pillFrom;
        int pillTo;
        long pillStart = -100000;
        double rimFrom;
        double rimTo;
        long rimStart = -100000;
        bool closeForExit;

        public OverlayForm(StateStore state, TakeoverManager takeover)
        {
            this.state = state;
            this.takeover = takeover;
            Text = Ipc.WindowTitle;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            KeyPreview = true;
            BackColor = Glass.Canvas;
            // Double-buffered through buffers below, not OptimizedDoubleBuffer.
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Bounds = Screen.PrimaryScreen.Bounds;

            using (Graphics screen = Graphics.FromHwnd(IntPtr.Zero))
            {
                dpi = screen.DpiX / 96f;
            }

            segmentFont = Glass.PickFont(Glass.TextFamilies, Glass.ChromePt);
            buttonFont = Glass.PickFont(Glass.TextSemiboldFamilies, Glass.ChromePt);
            messageFont = Glass.PickFont(Glass.TextFamilies, Glass.ChromePt);

            controlTimer.Interval = ControlTickMs;
            controlTimer.Tick += delegate { OnControlTick(); };
            takeover.Ended += OnTakeoverEnded;

            // Fallback only: periodic captures when DWM thumbnails are unavailable.
            refreshTimer.Interval = 140;
            refreshTimer.Tick += delegate { if (Visible && !live) RequestCapture(); };

            // At rest, follows windows opening, closing, moving and restacking.
            thumbTimer.Interval = 250;
            thumbTimer.Tick += delegate { if (live && !animTimer.Enabled) Live.Sync(CurrentView(), 255); };

            // 15, not 16: with the default 15.6 ms timer tick, 16 waits two ticks.
            animTimer.Interval = 15;
            animTimer.Tick += OnAnimTick;

            noticeTimer.Interval = NoticeMs;
            noticeTimer.Tick += delegate { ClearNotice(); };

            Resize += delegate
            {
                LayoutChrome();
                if (live && !animTimer.Enabled) Live.Sync(CurrentView(), 255);
            };
            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (!closeForExit) e.Cancel = true;
            };

            SetSpaces(state.Load());
            pillFrom = segRects[0];
            pillTo = 0;
        }

        public void EnsureHandle()
        {
            IntPtr h = Handle;
        }

        ThumbSet Live
        {
            get
            {
                if (liveThumbs == null) liveThumbs = new ThumbSet(Handle, true);
                return liveThumbs;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RefreshTheme();
            SetAlpha(0.0);
        }

        public void RefreshTheme()
        {
            BackColor = Glass.ChromeFill;
            if (!IsHandleCreated) return;
            mica = Native.ApplyMica(Handle, Native.DWMWCP_DONOTROUND);
            ReleaseBaseCards();
            if (backdropRest != null) { backdropRest.Dispose(); backdropRest = null; }
            if (wallpaper != null) { wallpaper.Dispose(); wallpaper = null; }
            Log.Write("theme: " + (Glass.Contrast ? "contrast" : Glass.Dark ? "dark" : "light") +
                " material=" + (mica ? "mica" : "opaque") + " accent=" + Glass.Accent);
            Invalidate();
        }

        int S(float px)
        {
            return (int)Math.Round(px * dpi);
        }

        void SetAlpha(double v)
        {
            if (!IsHandleCreated) return;
            if (v < 0.0) v = 0.0;
            if (v > 1.0) v = 1.0;
            Native.SetLayeredWindowAttributes(Handle, 0, (byte)Math.Round(v * 255.0), Native.LWA_ALPHA);
        }

        void SetSpaces(List<WorkspaceInfo> next)
        {
            spaces = next ?? new List<WorkspaceInfo>();
            segIds.Clear();
            segNames.Clear();
            segIds.Add("main");
            segNames.Add("Main");
            foreach (WorkspaceInfo ws in spaces)
            {
                segIds.Add(ws.Id);
                segNames.Add(ws.Label);
            }
            pillTo = SegIndex(currentId);
            LayoutChrome();
        }

        WorkspaceInfo Find(string id)
        {
            return StateStore.Find(spaces, id);
        }

        int SegIndex(string id)
        {
            for (int i = 0; i < segIds.Count; i++)
            {
                if (string.Equals(segIds[i], id, StringComparison.OrdinalIgnoreCase)) return i;
            }
            return 0;
        }

        void LayoutChrome()
        {
            int w = ClientSize.Width;
            int h = ClientSize.Height;
            if (w <= 0 || h <= 0) return;

            // Center: the workspace screen, 1:1 when it fits inside Monitor 1
            // inset by 12.5% per side, scaled down to fit otherwise, never up.
            Size source = currentBounds.Width > 0 && currentBounds.Height > 0 ? currentBounds.Size : new Size(16, 9);
            double scale = Math.Min(1.0, Math.Min((w - w / 4) / (double)source.Width, (h - h / 4) / (double)source.Height));
            int vw = (int)Math.Round(source.Width * scale);
            int vh = (int)Math.Round(source.Height * scale);
            Rectangle next = new Rectangle((w - vw) / 2, (h - vh) / 2, vw, vh);
            if (next.Size != viewport.Size) ReleaseBaseCards();
            viewport = next;

            // Chrome hangs off the frame: one capsule height, FrameGap above and
            // below, centered on the frame.
            int chromeH = S(Glass.ChromeH);
            int gap = S(Glass.FrameGap);
            int edge = S(Glass.Edge);

            // Above: segmented Main / workspaces. Text keeps the capsule
            // padding inside the pill's inset; workspaces reserve room for a
            // status dot after their centered label.
            int inset = S(Glass.ChromeInset);
            int segH = chromeH - inset * 2;
            int segPad = S(Glass.ChromePadX - Glass.ChromeInset);
            int dotRoom = S(Glass.InlineGap + Glass.StatusDot);
            int total = 0;
            List<int> widths = new List<int>();
            segTextW.Clear();
            for (int i = 0; i < segNames.Count; i++)
            {
                int tw = Glass.MeasureWidth(segNames[i], segmentFont);
                segTextW.Add(tw);
                int sw = Math.Max(S(20 * Glass.Unit), tw + segPad * 2 + (i > 0 ? dotRoom : 0));
                widths.Add(sw);
                total += sw;
            }
            int available = Math.Max(1, w - 2 * (edge + inset));
            if (total > available)
            {
                total = 0;
                for (int i = 0; i < widths.Count; i++)
                {
                    widths[i] = Math.Min(widths[i], Math.Max(1, available / widths.Count));
                    segTextW[i] = Math.Min(segTextW[i], Math.Max(0, widths[i] - dotRoom * 2));
                    total += widths[i];
                }
            }
            int pillW = total + inset * 2;
            topPill = new Rectangle(viewport.Left + (viewport.Width - pillW) / 2, Math.Max(edge, viewport.Top - gap - chromeH), pillW, chromeH);
            segRects.Clear();
            int sx = topPill.X + inset;
            for (int i = 0; i < widths.Count; i++)
            {
                segRects.Add(new Rectangle(sx, topPill.Y + inset, widths[i], segH));
                sx += widths[i];
            }

            // Below: bring a window to Main or control it in place.
            int btnW = Glass.MeasureWidth("Take control", buttonFont) + S(Glass.ChromePadX) * 2;
            int bringW = Glass.MeasureWidth("Bring to Main", buttonFont) + S(Glass.ChromePadX) * 2;
            int buttonGap = S(1);
            int rowY = Math.Min(h - edge - chromeH, viewport.Bottom + gap);
            int firstX = viewport.Left + (viewport.Width - bringW - buttonGap - btnW) / 2;
            bringRect = new Rectangle(firstX, rowY, bringW, chromeH);
            takeOverRect = new Rectangle(bringRect.Right + buttonGap, rowY, btnW, chromeH);
            bottomRow = new Rectangle(viewport.Left, rowY, viewport.Width, chromeH);
        }

        // The shown monitor mapped onto the card at rest.
        ViewMap CurrentView()
        {
            return new ViewMap(currentBounds, viewport);
        }

        // The empty desktop drawn under live thumbnails, cached per card size.
        // Square, like the thumbnails drawn over it.
        Bitmap BaseCard(Size size)
        {
            Bitmap image;
            if (baseCards.TryGetValue(size, out image)) return image;
            if (size.Width <= 0 || size.Height <= 0) return null;
            using (Bitmap cover = Wallpaper.Cover(size))
            {
                image = Glass.RoundedImage(cover, size, 0f);
            }
            baseCards[size] = image;
            return image;
        }

        void ReleaseBaseCards()
        {
            foreach (Bitmap image in baseCards.Values) image.Dispose();
            baseCards.Clear();
        }

        // The frosted wallpaper as the receding glass layer: blurred wallpaper
        // only, never a picture of the main desktop's content. Built at half
        // size (a blur loses nothing) to keep the first frame inside budget.
        void CaptureBackdrop()
        {
            ReleaseBackdrop();
            Stopwatch watch = Stopwatch.StartNew();
            Size full = Screen.PrimaryScreen.Bounds.Size;
            backdrop = Wallpaper.LoadFrosted(new Size(full.Width / 2, full.Height / 2));
            captureMs = watch.ElapsedMilliseconds;
        }

        void ReleaseBackdrop()
        {
            if (backdrop != null) { backdrop.Dispose(); backdrop = null; }
            if (backdropRest != null) { backdropRest.Dispose(); backdropRest = null; }
            if (backdropFull != null) { backdropFull.Dispose(); backdropFull = null; }
            if (wallpaper != null) { wallpaper.Dispose(); wallpaper = null; }
        }

        // The receded desktop at visibility v: the frosted still edge to edge
        // and the blue tint deepening with v. No shrink or corners, so the
        // screen frame is the only inset. While animating,
        // hole is the frame's screen, where the workspace fading in covers the
        // still: tinting only around it keeps each frame inside budget.
        void DrawBackdrop(Graphics g, double v, InterpolationMode quality, Rectangle hole)
        {
            Rectangle r = ClientRectangle;
            g.CompositingMode = CompositingMode.SourceCopy;
            g.CompositingQuality = CompositingQuality.HighSpeed;
            g.InterpolationMode = quality;
            g.PixelOffsetMode = quality == InterpolationMode.NearestNeighbor ? PixelOffsetMode.None : PixelOffsetMode.Half;
            if (quality == InterpolationMode.NearestNeighbor)
            {
                if (backdropFull == null || backdropFull.Size != r.Size)
                {
                    if (backdropFull != null) backdropFull.Dispose();
                    backdropFull = new Bitmap(r.Width, r.Height, PixelFormat.Format32bppPArgb);
                    using (Graphics fg = Graphics.FromImage(backdropFull))
                    {
                        fg.CompositingMode = CompositingMode.SourceCopy;
                        fg.InterpolationMode = InterpolationMode.NearestNeighbor;
                        fg.PixelOffsetMode = PixelOffsetMode.None;
                        fg.DrawImage(backdrop, new Rectangle(Point.Empty, r.Size));
                    }
                }
                g.DrawImageUnscaled(backdropFull, r.X, r.Y);
            }
            else
            {
                g.Clear(BackdropBase);
                // Mirrored edges keep the filter from blending a dark rim in
                // at the screen border.
                using (ImageAttributes edges = new ImageAttributes())
                {
                    edges.SetWrapMode(WrapMode.TileFlipXY);
                    g.DrawImage(backdrop, r, 0, 0, backdrop.Width, backdrop.Height, GraphicsUnit.Pixel, edges);
                }
            }
            g.CompositingMode = CompositingMode.SourceOver;
            int tint = (int)Math.Round(BackdropTintAlpha * Math.Max(0.0, Math.Min(1.0, v)));
            if (tint > 0)
            {
                GraphicsState saved = g.Save();
                if (!hole.IsEmpty) g.SetClip(hole, CombineMode.Exclude);
                using (SolidBrush b = new SolidBrush(Color.FromArgb(tint, BackdropTint)))
                {
                    g.FillRectangle(b, r);
                }
                g.Restore(saved);
            }
        }

        void PaintBackdrop(Graphics g, double v, bool animating)
        {
            Rectangle client = ClientRectangle;
            if (Glass.Contrast)
            {
                g.Clear(Glass.Canvas);
                return;
            }
            if (backdrop == null)
            {
                // Capture failed: the frosted wallpaper, as before.
                if (wallpaper == null) wallpaper = Wallpaper.LoadFrosted(client.Size);
                g.CompositingMode = CompositingMode.SourceCopy;
                if (wallpaper != null)
                {
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.DrawImage(wallpaper, client);
                }
                else
                {
                    using (SolidBrush bg = new SolidBrush(BackdropBase))
                    {
                        g.FillRectangle(bg, client);
                    }
                }
                g.CompositingMode = CompositingMode.SourceOver;
                return;
            }
            if (animating || v < 1.0)
            {
                // Nearest-neighbour keeps every animation frame inside budget;
                // the rest frame below is filtered properly.
                DrawBackdrop(g, v, InterpolationMode.NearestNeighbor, currentId != "main" ? CardRect(clock.ElapsedMilliseconds) : Rectangle.Empty);
                return;
            }
            if (backdropRest == null)
            {
                Stopwatch watch = Stopwatch.StartNew();
                backdropRest = new Bitmap(client.Width, client.Height, PixelFormat.Format32bppPArgb);
                using (Graphics rg = Graphics.FromImage(backdropRest))
                {
                    DrawBackdrop(rg, 1.0, InterpolationMode.HighQualityBilinear, Rectangle.Empty);
                }
                Log.Write("backdrop rest frame rendered in " + watch.ElapsedMilliseconds + " ms");
            }
            g.CompositingMode = CompositingMode.SourceCopy;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.DrawImageUnscaled(backdropRest, 0, 0);
            g.CompositingMode = CompositingMode.SourceOver;
        }

        // Copies a monitor into a ready-to-blit rounded card. Runs on a pool
        // thread, so it touches no form state.
        static Bitmap CaptureCard(Rectangle bounds, Size size, float radius)
        {
            using (Bitmap shot = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppRgb))
            {
                using (Graphics g = Graphics.FromImage(shot))
                {
                    g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
                }
                return Glass.RoundedImage(shot, size, radius);
            }
        }

        // Fallback when live thumbnails are unavailable: captures the shown
        // monitor off the UI thread and swaps the card in when it is ready.
        void RequestCapture()
        {
            if (captureInFlight || !Visible || currentId == "main" || currentBounds.Width <= 0 || viewport.Width <= 0) return;
            captureInFlight = true;
            int ticket = captureTicket;
            Rectangle bounds = currentBounds;
            Size size = viewport.Size;
            float radius = 0f;
            ThreadPool.QueueUserWorkItem(delegate
            {
                Bitmap image = null;
                string error = null;
                try
                {
                    image = CaptureCard(bounds, size, radius);
                }
                catch (Exception ex)
                {
                    // Reported on the UI thread; a pool thread must not throw.
                    error = ex.Message;
                }
                PostCapture(ticket, image, error);
            });
        }

        void PostCapture(int ticket, Bitmap image, string error)
        {
            try
            {
                BeginInvoke((MethodInvoker)delegate { OnCaptured(ticket, image, error); });
            }
            catch (InvalidOperationException)
            {
                // The overlay was destroyed while capturing (exit).
                if (image != null) image.Dispose();
            }
        }

        void OnCaptured(int ticket, Bitmap image, string error)
        {
            captureInFlight = false;
            if (ticket != captureTicket || live)
            {
                if (image != null) image.Dispose();
                return;
            }
            if (error != null && !captureFailed) Log.Write("capture failed: " + error);
            captureFailed = error != null;
            if (image != null)
            {
                if (card != null) card.Dispose();
                card = image;
            }
            if (Visible && !animTimer.Enabled) Invalidate(Rectangle.Inflate(viewport, S(2), S(2)));
        }

        // Registers live thumbnails for the shown workspace at the card's
        // current (possibly still animating) position and opacity; falls back
        // to captures when DWM refuses them.
        void StartLive()
        {
            if (!Visible || closing || currentBounds.Width <= 0 || currentId == "main" || !CurrentConnected()) return;
            long now = clock.ElapsedMilliseconds;
            Live.Sync(new ViewMap(currentBounds, CardRect(now)), CardOpacity(now));
            if (Live.Failed)
            {
                Live.Clear();
                live = false;
                if (!liveFailedLogged) Log.Write("live thumbnails unavailable; falling back to captures");
                liveFailedLogged = true;
                refreshTimer.Start();
                RequestCapture();
            }
            else
            {
                live = true;
                thumbTimer.Start();
            }
            Invalidate(Rectangle.Inflate(viewport, S(2), S(2)));
        }

        void StopLive()
        {
            live = false;
            thumbTimer.Stop();
            refreshTimer.Stop();
            if (liveThumbs != null) liveThumbs.Clear();
        }

        // Moves the shown card (live thumbnails or capture) into the outgoing
        // slot, to slide out while the next workspace slides in.
        void BeginSwitch(int direction)
        {
            EndSwitch();
            outgoingRect = viewport;
            outgoingSource = currentBounds;
            if (live)
            {
                outgoingThumbs = liveThumbs;
                liveThumbs = null;
                live = false;
                thumbTimer.Stop();
            }
            else
            {
                outgoingCard = card;
                card = null;
            }
            switchDir = direction;
            switchStart = clock.ElapsedMilliseconds;
        }

        void EndSwitch()
        {
            if (outgoingThumbs != null)
            {
                outgoingThumbs.Clear();
                outgoingThumbs = null;
            }
            if (outgoingCard != null)
            {
                outgoingCard.Dispose();
                outgoingCard = null;
            }
        }

        bool Switching
        {
            get { return outgoingThumbs != null || outgoingCard != null; }
        }

        static double Ease(long elapsed, int duration)
        {
            if (elapsed <= 0) return 0.0;
            if (elapsed >= duration) return 1.0;
            double t = elapsed / (double)duration;
            return 1.0 - Math.Pow(1.0 - t, 3.0);
        }

        double Visibility(long now)
        {
            return fadeFrom + (fadeTo - fadeFrom) * Ease(now - fadeStart, FadeMs);
        }

        RectangleF CurrentPill(long now)
        {
            Rectangle to = segRects[Math.Min(pillTo, segRects.Count - 1)];
            double e = Ease(now - pillStart, PillMs);
            return new RectangleF(
                (float)(pillFrom.X + (to.X - pillFrom.X) * e),
                (float)(pillFrom.Y + (to.Y - pillFrom.Y) * e),
                (float)(pillFrom.Width + (to.Width - pillFrom.Width) * e),
                (float)(pillFrom.Height + (to.Height - pillFrom.Height) * e));
        }

        void StartFade(double to)
        {
            long now = clock.ElapsedMilliseconds;
            fadeFrom = Visibility(now);
            fadeTo = to;
            fadeStart = now;
            StartAnim();
        }

        int RimMs()
        {
            return rimTo > rimFrom ? RimInMs : RimOutMs;
        }

        double Rim(long now)
        {
            return rimFrom + (rimTo - rimFrom) * Ease(now - rimStart, RimMs());
        }

        void StartRim(double to)
        {
            long now = clock.ElapsedMilliseconds;
            rimFrom = Rim(now);
            rimTo = to;
            rimStart = now;
            StartAnim();
        }

        void StartPill(int index)
        {
            long now = clock.ElapsedMilliseconds;
            pillFrom = CurrentPill(now);
            pillTo = index;
            pillStart = now;
            StartAnim();
        }

        void StartAnim()
        {
            if (!animTimer.Enabled) animTimer.Start();
            Invalidate();
        }

        void OnAnimTick(object sender, EventArgs e)
        {
            long now = clock.ElapsedMilliseconds;
            SetAlpha(WindowAlpha(now));
            if (Switching && now - switchStart >= SwitchMs) EndSwitch();
            PlaceLive(now);

            bool busy = now - fadeStart < FadeMs || now - pillStart < PillMs || now - rimStart < RimMs() || Switching;
            Invalidate();
            if (busy) return;

            animTimer.Stop();
            if (paintFrames > 0)
            {
                Log.Write("animation: " + paintFrames + " frames, slowest draw " + drawMaxMs.ToString("0.0") + " ms, slowest paint incl. blit " + paintMaxMs.ToString("0.0") + " ms");
                paintFrames = 0;
                paintMaxMs = 0;
                drawMaxMs = 0;
            }
            if (closing) HideOverlay(true);
            else if (live) Live.Sync(CurrentView(), 255);
        }

        // Over the still of the main desktop the window is opaque almost at
        // once (its first frame is that screen) and the receding is painted;
        // the last quarter of a close cross-fades onto the live desktop, which
        // may have changed since the still. Over the wallpaper fallback the
        // whole window fades, as before.
        double WindowAlpha(long now)
        {
            double v = Visibility(now);
            return backdrop != null ? Math.Min(1.0, v * 4.0) : v;
        }

        // Card geometry while rising and fading, shared by painting and the
        // live thumbnails so both move as one.
        int SlideOffset(long now)
        {
            return (int)Math.Round((1.0 - Visibility(now)) * S(48));
        }

        double SwitchProgress(long now)
        {
            return Switching ? Ease(now - switchStart, SwitchMs) : 1.0;
        }

        Rectangle CardRect(long now)
        {
            int x = viewport.X + (int)Math.Round(switchDir * ClientSize.Width * (1.0 - SwitchProgress(now)));
            return new Rectangle(x, viewport.Y + SlideOffset(now), viewport.Width, viewport.Height);
        }

        Rectangle OutgoingRect(long now)
        {
            int x = outgoingRect.X - (int)Math.Round(switchDir * ClientSize.Width * SwitchProgress(now));
            return new Rectangle(x, outgoingRect.Y + SlideOffset(now), outgoingRect.Width, outgoingRect.Height);
        }

        // Chrome fades in paint over the still (the window is already
        // opaque); over the fallback the window alpha fades it.
        double ChromeAlpha(long now)
        {
            if (backdrop == null) return 1.0;
            return Math.Max(0.0, Math.Min(1.0, Visibility(now)));
        }

        static Color Fade(Color c, double a)
        {
            return Color.FromArgb((int)Math.Round(c.A * a), c);
        }

        bool CurrentConnected()
        {
            WorkspaceInfo ws = Find(currentId);
            return ws == null || ws.Connected;
        }

        byte CardOpacity(long now)
        {
            double v = Math.Max(0.0, Math.Min(1.0, Visibility(now)));
            return (byte)Math.Round(v * 255.0);
        }

        // Keeps live thumbnails glued to their cards while they slide and fade.
        void PlaceLive(long now)
        {
            byte opacity = CardOpacity(now);
            if (live) Live.Place(new ViewMap(currentBounds, CardRect(now)), opacity);
            if (outgoingThumbs != null) outgoingThumbs.Place(new ViewMap(outgoingSource, OutgoingRect(now)), opacity);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
            // Everything is painted in OnPaint.
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            // DWM can ask the invisible IPC window to paint during startup.
            if (!Visible) return;
            Stopwatch watch = Stopwatch.StartNew();
            Size size = ClientSize;
            if (size.Width <= 0 || size.Height <= 0) return;
            buffers.MaximumBuffer = new Size(size.Width + 1, size.Height + 1);
            double drawn;
            using (BufferedGraphics buffer = buffers.Allocate(e.Graphics, new Rectangle(Point.Empty, size)))
            {
                buffer.Graphics.SetClip(e.ClipRectangle);
                PaintOverlay(buffer.Graphics);
                drawn = watch.Elapsed.TotalMilliseconds;
                buffer.Render(e.Graphics);
            }
            if (openWatch.IsRunning)
            {
                // The first paint runs while the window is still transparent.
                Log.Write("open " + currentId + ": backdrop capture " + captureMs + " ms, first frame " + openWatch.ElapsedMilliseconds + " ms after the request; frame " + viewport + " pill " + topPill + " button " + takeOverRect);
                openWatch.Reset();
            }
            else if (animTimer.Enabled)
            {
                paintFrames++;
                paintMaxMs = Math.Max(paintMaxMs, watch.Elapsed.TotalMilliseconds);
                drawMaxMs = Math.Max(drawMaxMs, drawn);
            }
        }

        void PaintOverlay(Graphics g)
        {
            long now = clock.ElapsedMilliseconds;
            bool animating = animTimer.Enabled;

            PaintBackdrop(g, Visibility(now), animating);

            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            // ClearType needs an opaque background; over Mica it fringes.
            g.TextRenderingHint = mica ? TextRenderingHint.AntiAliasGridFit : TextRenderingHint.ClearTypeGridFit;

            int slide = SlideOffset(now);
            double a = ChromeAlpha(now);
            PaintCards(g, now, a);
            PaintSegments(g, now, slide, a, animating);
            PaintBottomRow(g, now, slide, a, animating);
        }

        // Each card is a screen, edge to edge. Live thumbnails (desktop included)
        // fill it; painted content only stands in for what DWM does not draw.
        void PaintCards(Graphics g, long now, double a)
        {
            if (Switching)
            {
                Rectangle o = OutgoingRect(now);
                if (outgoingThumbs == null || !outgoingThumbs.ShowsDesktop) DrawCard(g, outgoingCard ?? BaseCard(o.Size), o);
            }

            Rectangle r = CardRect(now);
            PaintRim(g, r, a, Rim(now));
            if (!CurrentConnected())
            {
                using (SolidBrush b = new SolidBrush(Fade(Glass.Canvas, a)))
                {
                    g.FillRectangle(b, r);
                }
                Glass.DrawText(g, "Display disconnected", messageFont, Fade(Glass.TextSecondary, a), r, StringAlignment.Center);
            }
            else if (live)
            {
                if (!Live.ShowsDesktop) DrawCard(g, BaseCard(r.Size), r);
            }
            else
            {
                DrawCard(g, captureFailed ? null : card, r);
                if (captureFailed) Glass.DrawText(g, "Could not capture this display.", messageFont, Glass.TextSecondary, r, StringAlignment.Center);
            }
        }

        // Control's rim: 2px of Control red just outside the screen (live
        // thumbnails cover the inside), drawn from top centre down both sides
        // to bottom centre as p goes 0 -> 1. At most six lines per frame.
        void PaintRim(Graphics g, Rectangle r, double a, double p)
        {
            if (a <= 0.0 || p <= 0.0) return;
            float w = S(2);
            float l = r.Left - w / 2f, t = r.Top - w / 2f, rt = r.Right + w / 2f, b = r.Bottom + w / 2f;
            float cx = (l + rt) / 2f;
            float half = rt - cx;
            float len = (float)((half + (b - t) + half) * Math.Min(1.0, p));
            SmoothingMode mode = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.None;
            using (Pen pen = new Pen(Fade(Glass.Takeover, a), w))
            {
                pen.StartCap = LineCap.Square;
                pen.EndCap = LineCap.Square;
                RimHalf(g, pen, cx, half, t, b, rt, len);
                RimHalf(g, pen, cx, -half, t, b, l, len);
            }
            g.SmoothingMode = mode;
        }

        // One side of the rim: top half, the side, bottom half, up to len.
        static void RimHalf(Graphics g, Pen pen, float cx, float half, float t, float b, float x, float len)
        {
            float top = Math.Min(len, Math.Abs(half));
            g.DrawLine(pen, cx, t, cx + Math.Sign(half) * top, t);
            len -= top;
            if (len <= 0f) return;
            float side = Math.Min(len, b - t);
            g.DrawLine(pen, x, t, x, t + side);
            len -= side;
            if (len <= 0f) return;
            g.DrawLine(pen, x, b, x - Math.Sign(half) * Math.Min(len, Math.Abs(half)), b);
        }

        // A card image, or an empty placeholder when there is none.
        void DrawCard(Graphics g, Bitmap image, Rectangle r)
        {
            if (image != null)
            {
                g.DrawImage(image, r);
                return;
            }
            using (SolidBrush empty = new SolidBrush(Glass.Canvas))
            {
                g.FillRectangle(empty, r);
            }
        }

        // Status dot for a workspace segment: shown only when something is going on.
        bool SegmentDot(string id, out Color color)
        {
            color = Color.Empty;
            WorkspaceInfo ws = Find(id);
            if (ws == null) return false;
            if (ws.Status == "takeover") { color = Glass.Takeover; return true; }
            if (ws.Status == "paused") { color = Glass.Paused; return true; }
            ActivityInfo a;
            if (activity.TryGetValue(id, out a))
            {
                string s = a.Effective();
                if (s == "busy") { color = Glass.Accent; return true; }
                if (s == "waiting") { color = Glass.Paused; return true; }
            }
            return false;
        }

        void PaintSegments(Graphics g, long now, int slide, double a, bool animating)
        {
            Rectangle pill = topPill;
            pill.Offset(0, slide);
            PaintSurface(g, pill, Glass.ChromeFill, a, now, animating);

            RectangleF active = CurrentPill(now);
            active.Y += slide;
            if (!Glass.Contrast)
            {
                active = new RectangleF(active.X + active.Width / 2 - S(10), pill.Bottom - S(5), S(20), S(3));
            }
            Glass.FillSurface(g, Rectangle.Round(active), S(Glass.CardRadius - Glass.ChromeInset),
                Fade(Glass.Contrast ? Glass.Selection : Glass.Accent, a));

            for (int i = 0; i < segRects.Count; i++)
            {
                Rectangle r = segRects[i];
                r.Offset(0, slide);
                bool selected = i == pillTo;
                bool hover = hoverHit == HIT_SEGMENT + i;
                Color text = selected ? Glass.SelectedText : (hover ? Glass.TextSecondaryHover : Glass.TextSecondary);
                Glass.DrawText(g, segNames[i], segmentFont, Fade(text, a), r, StringAlignment.Center);
                Color dot;
                if (i > 0 && SegmentDot(segIds[i], out dot))
                {
                    int d = S(Glass.StatusDot);
                    int dx = r.X + (r.Width + segTextW[i]) / 2 + S(Glass.InlineGap);
                    using (SolidBrush b = new SolidBrush(Fade(dot, a)))
                    {
                        g.FillEllipse(b, dx, r.Y + (r.Height - d) / 2, d, d);
                    }
                }
            }
        }

        bool ShowsControlButton()
        {
            return notice == null && !controlling && currentId != "main" && CurrentConnected();
        }

        // One centered slot under the frame: a notice, else in Control the
        // ways out (the keyboard is the workspace's, so Esc does not exit),
        // else Take control.
        void PaintBottomRow(Graphics g, long now, int slide, double a, bool animating)
        {
            if (Find(currentId) == null) return;
            string text = notice ?? (controlling ? "Move off the side or press Ctrl+Alt+M to return" : null);
            if (text != null)
            {
                int h = bottomRow.Height;
                int width = Math.Min(bottomRow.Width, Glass.MeasureWidth(text, messageFont) + S(Glass.ChromePadX) * 2);
                Rectangle label = new Rectangle(bottomRow.Left + (bottomRow.Width - width) / 2, bottomRow.Top + slide, width, h);
                PaintSurface(g, label, Glass.ChromeFill, a, now, animating);
                Glass.DrawText(g, text, messageFont, Fade(notice != null ? Glass.TextPrimary : Glass.TextSecondaryHover, a), label, StringAlignment.Center);
                return;
            }
            if (!ShowsControlButton()) return;

            Rectangle bar = Rectangle.Union(bringRect, takeOverRect);
            bar.Offset(0, slide);
            PaintSurface(g, bar, Glass.ChromeFill, a, now, animating);
            using (Pen line = new Pen(Fade(Glass.Border, a)))
                g.DrawLine(line, bringRect.Right, bar.Top + S(9), bringRect.Right, bar.Bottom - S(9));
            PaintWindowAction(g, bringRect, "Bring to Main", HIT_BRING, slide, a);
            PaintWindowAction(g, takeOverRect, "Take control", HIT_TAKEOVER, slide, a);
        }

        void PaintWindowAction(Graphics g, Rectangle r, string title, int hit, int slide, double a)
        {
            r.Offset(0, slide);
            bool hover = hoverHit == hit;
            bool pressed = hover && pressHit == hit;
            if (hover)
            {
                using (GraphicsPath shape = Glass.RoundedPath(Rectangle.Inflate(r, -S(4), -S(4)), S(6)))
                using (SolidBrush fill = new SolidBrush(Fade(pressed ? Glass.ChromeFillPressed : Glass.ChromeFillHover, a)))
                    g.FillPath(fill, shape);
            }
            Glass.DrawText(g, title, buttonFont, Fade(Glass.Contrast && (hover || pressed) ? Glass.SelectedText : Glass.TextPrimary, a), r, StringAlignment.Center);
        }

        // A card: cut out to the window's Mica, the backdrop kept outside its
        // anti-aliased corners and, while the chrome fades, showing through
        // inside in proportion. Painted glass where there is no Mica.
        void PaintSurface(Graphics g, Rectangle r, Color fill, double a, long now, bool animating)
        {
            float radius = S(Glass.CardRadius);
            if (!mica)
            {
                Glass.FillSurface(g, r, radius, Fade(fill, a));
                return;
            }
            Rectangle box = Rectangle.Inflate(r, 1, 1);
            using (Bitmap under = new Bitmap(box.Width, box.Height, PixelFormat.Format32bppPArgb))
            using (GraphicsPath shape = Glass.RoundedPath(new RectangleF(r.X, r.Y, r.Width, r.Height), radius))
            {
                using (Graphics ug = Graphics.FromImage(under))
                {
                    ug.TranslateTransform(-box.X, -box.Y);
                    PaintBackdrop(ug, Visibility(now), animating);
                }
                GraphicsState saved = g.Save();
                g.SetClip(box, CombineMode.Intersect);
                g.CompositingMode = CompositingMode.SourceCopy;
                g.SmoothingMode = SmoothingMode.None;
                g.FillRectangle(Brushes.Transparent, box);
                g.CompositingMode = CompositingMode.SourceOver;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                using (GraphicsPath ring = new GraphicsPath(FillMode.Alternate))
                using (TextureBrush outside = new TextureBrush(under, WrapMode.Clamp))
                {
                    ring.AddRectangle(box);
                    ring.AddPath(shape, false);
                    outside.TranslateTransform(box.X, box.Y);
                    g.FillPath(outside, ring);
                }
                if (a < 1.0)
                {
                    ColorMatrix fade = new ColorMatrix();
                    fade.Matrix33 = (float)(1.0 - a);
                    using (ImageAttributes attributes = new ImageAttributes())
                    {
                        attributes.SetColorMatrix(fade);
                        using (TextureBrush inside = new TextureBrush(under, new Rectangle(Point.Empty, box.Size), attributes))
                        {
                            inside.TranslateTransform(box.X, box.Y);
                            g.FillPath(inside, shape);
                        }
                    }
                }
                g.Restore(saved);
            }
        }

        int HitTest(Point p)
        {
            for (int i = 0; i < segRects.Count; i++)
            {
                if (segRects[i].Contains(p)) return HIT_SEGMENT + i;
            }
            if (ShowsControlButton() && takeOverRect.Contains(p)) return HIT_TAKEOVER;
            if (ShowsControlButton() && bringRect.Contains(p)) return HIT_BRING;
            if (viewport.Contains(p)) return HIT_VIEWPORT;
            if (topPill.Contains(p) || bottomRow.Contains(p) || Rectangle.Inflate(viewport, S(8), S(8)).Contains(p)) return HIT_NONE;
            return HIT_BACKDROP;
        }

        void InvalidateHud()
        {
            if (animTimer.Enabled) return;
            Invalidate(Rectangle.Inflate(topPill, S(2), S(2)));
            Invalidate(Rectangle.Inflate(bottomRow, S(2), S(2)));
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int hit = HitTest(e.Location);
            if (hit == hoverHit) return;
            hoverHit = hit;
            Cursor = (hit == HIT_NONE || hit == HIT_BACKDROP || hit == HIT_VIEWPORT) ? Cursors.Default : Cursors.Hand;
            InvalidateHud();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hoverHit = HIT_NONE;
            pressHit = HIT_NONE;
            Cursor = Cursors.Default;
            InvalidateHud();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || closing) return;
            pressHit = HitTest(e.Location);
            InvalidateHud();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            int hit = HitTest(e.Location);
            int pressed = pressHit;
            pressHit = HIT_NONE;
            InvalidateHud();
            if (closing || hit == HIT_NONE || hit != pressed) return;
            if (hit >= HIT_SEGMENT) GoSegment(hit - HIT_SEGMENT);
            else if (hit == HIT_TAKEOVER) ControlCurrent();
            else if (hit == HIT_BRING) ChooseWindowToBring();
            else if (hit == HIT_BACKDROP) GoMain();
            else if (hit == HIT_VIEWPORT)
            {
                if ((ModifierKeys & Keys.Shift) != 0) PullAt(e.Location);
                else PokeAt(e.Location);
            }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (closing || animTimer.Enabled || e.Delta == 0) return;
            IntPtr hWnd;
            Point local;
            if (!TryWindowAt(e.Location, out hWnd, out local)) return;
            int notches = Math.Max(1, Math.Abs(e.Delta) / 120);
            Cua.Scroll(hWnd, WindowScan.Pid(hWnd), local, e.Delta > 0 ? "up" : "down", notches);
        }

        // The workspace window under a card point, and that point relative to
        // the window's top-left corner (what window-scoped cua-driver input takes).
        bool TryWindowAt(Point p, out IntPtr hWnd, out Point local)
        {
            hWnd = IntPtr.Zero;
            local = Point.Empty;
            Point v;
            if (!CurrentConnected() || !CurrentView().TryToSource(p, out v)) return false;
            hWnd = WindowScan.WindowAt(currentBounds, v);
            if (hWnd == IntPtr.Zero) return false;
            Rectangle wr = WindowScan.Rect(hWnd);
            local = new Point(v.X - wr.Left, v.Y - wr.Top);
            return true;
        }

        // Quick Poke: a background click on whatever window is under the pointer.
        void PokeAt(Point p)
        {
            if (animTimer.Enabled) return;
            IntPtr hWnd;
            Point local;
            if (!TryWindowAt(p, out hWnd, out local)) return;
            Cua.Click(hWnd, WindowScan.Pid(hWnd), local);
            Log.Write("poke hwnd=" + hWnd.ToInt64() + " at " + local.X + "," + local.Y);
        }

        // Shift+click: pull only that window (and its dialogs) onto Monitor 1.
        void PullAt(Point p)
        {
            WorkspaceInfo ws = Find(currentId);
            IntPtr hWnd;
            Point local;
            if (ws == null || !TryWindowAt(p, out hWnd, out local)) return;
            IntPtr root = Native.GetAncestor(hWnd, Native.GA_ROOTOWNER);
            if (root == IntPtr.Zero) root = hWnd;
            StopLive();
            if (takeover.Begin(ws, WindowScan.WithOwned(root)) > 0) HideOverlay(false);
            else StartLive();
        }

        // Select a specific visible top-level app, including its owned dialogs.
        void ChooseWindowToBring()
        {
            WorkspaceInfo ws = Find(currentId);
            if (ws == null || !ws.Connected) return;
            List<IntPtr> roots = new List<IntPtr>();
            foreach (IntPtr hwnd in WindowScan.TopDown(ws.Bounds))
            {
                IntPtr root = Native.GetAncestor(hwnd, Native.GA_ROOTOWNER);
                if (root == IntPtr.Zero) root = hwnd;
                if (!roots.Contains(root) && Native.GetWindowText(root).Length > 0 && WindowScan.Belongs(WindowScan.Rect(root), ws.Bounds)) roots.Add(root);
            }
            if (roots.Count == 0) { ShowNotice("No app windows to bring here yet."); return; }
            if (roots.Count == 1) { BringWindow(ws.Id, roots[0], WindowScan.Pid(roots[0])); return; }

            ContextMenuStrip picker = new ContextMenuStrip();
            picker.Renderer = new GlassMenuRenderer();
            picker.ShowImageMargin = false;
            picker.BackColor = GlassMenuRenderer.Surface;
            picker.ForeColor = GlassMenuRenderer.TextColor;
            foreach (IntPtr root in roots)
            {
                IntPtr hwnd = root;
                uint pid = WindowScan.Pid(hwnd);
                ToolStripMenuItem item = new ToolStripMenuItem(Native.GetWindowText(hwnd).Replace("&", "&&"));
                item.Click += delegate { BringWindow(ws.Id, hwnd, pid); };
                picker.Items.Add(item);
            }
            picker.Closed += delegate { picker.Dispose(); };
            picker.Show(this, new Point(bringRect.Left, bringRect.Bottom));
        }

        public void PickWindow(string id)
        {
            if (id == null) return;
            GoWorkspace(id);
            if (Visible && currentId == id) ChooseWindowToBring();
        }

        void BringWindow(string workspaceId, IntPtr hwnd, uint pid)
        {
            WorkspaceInfo ws = StateStore.Find(state.Load(), workspaceId);
            if (ws == null || !ws.Connected || !Native.IsWindow(hwnd) || WindowScan.Pid(hwnd) != pid || !WindowScan.Belongs(WindowScan.Rect(hwnd), ws.Bounds))
            {
                ShowNotice("The selected window has moved or closed. Choose it again.");
                return;
            }
            StopLive();
            if (takeover.Begin(ws, WindowScan.WithOwned(hwnd)) > 0) { if (Visible) HideOverlay(false); }
            else
            {
                if (!Visible || closing || currentId != ws.Id) GoWorkspace(ws.Id);
                StartLive();
                ShowNotice("Could not bring the window. Try again when agent input settles.");
            }
        }

        void ShowNotice(string text)
        {
            notice = text;
            noticeTimer.Stop();
            noticeTimer.Start();
            InvalidateHud();
        }

        void ClearNotice()
        {
            noticeTimer.Stop();
            if (notice == null) return;
            notice = null;
            if (Visible) InvalidateHud();
        }

        void GoSegment(int index)
        {
            if (index <= 0 || index >= segIds.Count) GoMain();
            else GoWorkspace(segIds[index]);
        }

        public void GoWorkspace(string id)
        {
            if (id == null) return;
            if (!Visible) openWatch.Restart();
            if (takeover.Active) takeover.Restore(true);

            SetSpaces(state.Load());
            WorkspaceInfo ws = Find(id);
            if (ws == null)
            {
                Log.Write("workspace not found: " + id);
                return;
            }

            bool open = Visible && !closing;
            if (open && currentId == ws.Id)
            {
                ActivateOverlay();
                return;
            }

            int to = SegIndex(ws.Id);
            // Spaces-style slide: next comes in from the right, previous from the left.
            if (open) BeginSwitch(to >= SegIndex(currentId) ? 1 : -1);
            StopLive();
            captureTicket++;
            if (card != null)
            {
                card.Dispose();
                card = null;
            }
            captureFailed = false;

            currentId = ws.Id;
            currentBounds = ws.Bounds;

            hoverHit = HIT_NONE;
            pressHit = HIT_NONE;
            ClearNotice();
            closing = false;
            LayoutChrome();
            StartPill(to);

            if (!Visible)
            {
                // Never hand focus back to this (then hidden) overlay itself.
                IntPtr foreground = Native.GetForegroundWindow();
                previousForeground = foreground == Handle ? IntPtr.Zero : foreground;
                Bounds = Screen.PrimaryScreen.Bounds;
                CaptureBackdrop();
                SetAlpha(0.0);
                Show();
            }
            if (!open) StartFade(1.0);
            StartLive();
            ActivateOverlay();
        }

        public void GoMain()
        {
            if (takeover.Active)
            {
                bool control = takeover.Controlling;
                controlExitToMain = true;
                try { takeover.Restore(true); }
                finally { controlExitToMain = false; }
                if (!control)
                {
                    if (!Visible) currentId = "main";
                    return;
                }
            }
            if (Visible && !closing)
            {
                closing = true;
                StartPill(0);
                StartFade(0.0);
            }
            else if (!Visible)
            {
                currentId = "main";
            }
        }

        public void Cycle(int direction)
        {
            if (takeover.Active) takeover.Restore(true);
            SetSpaces(state.Load());
            int n = segIds.Count;
            string view = Visible && !closing ? currentId : "main";
            int index = SegIndex(view);
            index = (index + (direction > 0 ? 1 : n - 1)) % n;
            GoSegment(index);
        }

        // Enter / "Take control": Control of the workspace shown in View.
        void ControlCurrent()
        {
            if (!Visible || closing || currentId == "main") return;
            EnterControl();
        }

        // --control [id] / Codex++ "Take control": View that workspace, then Control.
        public void ControlWorkspace(string id)
        {
            SetSpaces(state.Load());
            if (id == null) id = Visible && !closing && currentId != "main" ? currentId : (spaces.Count > 0 ? spaces[0].Id : null);
            WorkspaceInfo ws = Find(id);
            if (ws == null) return;
            if (takeover.Controlling && string.Equals(takeover.WorkspaceId, ws.Id, StringComparison.OrdinalIgnoreCase)) return;
            GoWorkspace(ws.Id);
            if (string.Equals(currentId, ws.Id, StringComparison.OrdinalIgnoreCase)) ControlCurrent();
        }

        // The user's real pointer and keyboard on the shown workspace's own
        // monitor. Nothing moves: the agent is fenced exactly as for a
        // takeover, the pointer goes to the spot on that monitor where it
        // already appears (the nearest frame edge when it is outside the
        // frame, e.g. on Take control), and the window under it, else the
        // topmost one there, else the taskbar or desktop under it, gets focus.
        void EnterControl()
        {
            if (controlling) return;
            WorkspaceInfo ws = Find(currentId);
            if (ws == null) return;
            if (!ws.Connected)
            {
                ShowNotice(ws.Label + "\u2019s display is disconnected.");
                return;
            }
            Point from = Cursor.Position;
            Point local = PointToClient(from);
            Point inside = new Point(Math.Max(viewport.Left, Math.Min(viewport.Right - 1, local.X)), Math.Max(viewport.Top, Math.Min(viewport.Bottom - 1, local.Y)));
            Point target;
            if (!CurrentView().TryToSource(inside, out target)) return;
            IntPtr focus = WindowScan.WindowAt(currentBounds, target);
            if (focus == IntPtr.Zero)
            {
                List<IntPtr> top = WindowScan.TopDown(currentBounds);
                if (top.Count > 0) focus = top[0];
            }
            if (focus == IntPtr.Zero) focus = WindowScan.ShellSurfaceAt(currentBounds, target);
            if (focus == IntPtr.Zero)
            {
                ShowNotice("Nothing on " + ws.Label + " to control.");
                return;
            }
            if (!takeover.BeginControl(ws))
            {
                ShowNotice("Could not hold " + ws.Label + "\u2019s agent, so control was not taken.");
                return;
            }
            savedCursor = from;
            controlEntry = target;
            controlling = true;
            StartRim(1.0);
            // Sprite first, at the pointer's own spot, so it never vanishes.
            sprite = new CursorSprite();
            Native.SetCursorPos(target.X, target.Y);
            OnControlTick();
            controlTimer.Start();
            Native.SetForegroundWindow(focus);
            hoverHit = HIT_NONE;
            pressHit = HIT_NONE;
            Cursor = Cursors.Default;
            Invalidate();
            Log.Write("control " + ws.Id + ": pointer " + from.X + "," + from.Y + " -> " + target.X + "," + target.Y + " focus=" + focus.ToInt64());
        }

        // Every end of Control lands here, whoever ended it (exit, hotkeys,
        // Codex++, lock, display change, connection loss, leaving the
        // monitor): stop drawing the pointer and hand it back where the user
        // last saw it. Back to View, that is its spot in the frame (just
        // outside the edge it crossed when it left the monitor), or exactly
        // where it was before Control when it never moved; to Main, where it
        // was before Control.
        void OnTakeoverEnded()
        {
            if (!controlling) return;
            controlling = false;
            StartRim(0.0);
            controlTimer.Stop();
            if (sprite != null)
            {
                sprite.Dispose();
                sprite = null;
            }
            Point back = savedCursor;
            Point p = Cursor.Position;
            if (!controlExitToMain && Visible && !closing && p != controlEntry) back = FrameSpot(p);
            Native.SetCursorPos(back.X, back.Y);
            if (Visible && !closing && !controlExitToMain) ReclaimForeground();
            if (Visible) Invalidate();
            Log.Write("control ended; pointer back at " + back.X + "," + back.Y);
        }

        // Where a point on the shown monitor appears on Monitor 1: its spot in
        // the frame, or just outside the frame edge on the side it is off.
        Point FrameSpot(Point p)
        {
            Rectangle b = currentBounds;
            Point inside = new Point(Math.Max(b.Left, Math.Min(b.Right - 1, p.X)), Math.Max(b.Top, Math.Min(b.Bottom - 1, p.Y)));
            Point at = CurrentView().ToTarget(new Rectangle(inside, new Size(1, 1))).Location;
            int gap = S(12);
            if (p.X < b.Left) at.X = viewport.Left - gap;
            else if (p.X >= b.Right) at.X = viewport.Right + gap;
            if (p.Y < b.Top) at.Y = viewport.Top - gap;
            else if (p.Y >= b.Bottom) at.Y = viewport.Bottom + gap;
            return PointToScreen(at);
        }

        // Back to View, the overlay takes the keyboard again. A hotkey lets it
        // do so directly; when Control ended otherwise (the pointer crossed
        // onto a neighbouring monitor, Codex++ ended it) the workspace window
        // keeps the foreground and Windows refuses the switch, so the overlay
        // shares that window's input state for the hand-back.
        void ReclaimForeground()
        {
            ActivateOverlay();
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == Handle || fg == IntPtr.Zero) return;
            uint pid;
            uint other = Native.GetWindowThreadProcessId(fg, out pid);
            uint mine = Native.GetCurrentThreadId();
            if (other == 0 || other == mine || !Native.AttachThreadInput(mine, other, true)) return;
            try { ActivateOverlay(); }
            finally { Native.AttachThreadInput(mine, other, false); }
        }

        // Safety net (lock, display change): Control ends.
        public void ReleaseControl(string why)
        {
            if (!takeover.Controlling) return;
            Log.Write("control released: " + why);
            takeover.Restore(true);
        }

        void OnControlTick()
        {
            if (!controlling || sprite == null) return;
            Native.CURSORINFO info = new Native.CURSORINFO();
            info.cbSize = Marshal.SizeOf(typeof(Native.CURSORINFO));
            if (!Native.GetCursorInfo(ref info))
            {
                sprite.HideNow();
                return;
            }
            // Off the monitor onto a neighbour (no button held, so a drag is
            // never cut): Control ends, the pointer back on Monitor 1.
            Point p = new Point(info.ptScreenPos.X, info.ptScreenPos.Y);
            if (!currentBounds.Contains(p) && MouseButtons == MouseButtons.None)
            {
                Log.Write("control: pointer left " + currentId + " at " + p.X + "," + p.Y);
                takeover.Restore(true);
                return;
            }
            if ((info.flags & Native.CURSOR_SHOWING) == 0 || info.hCursor == IntPtr.Zero)
            {
                sprite.HideNow();
                return;
            }
            ViewMap view = new ViewMap(currentBounds, CardRect(clock.ElapsedMilliseconds));
            Rectangle at = view.ToTarget(new Rectangle(p.X, p.Y, 1, 1));
            sprite.Track(info.hCursor, PointToScreen(at.Location), (double)view.Target.Width / view.Source.Width);
        }

        // --bring [id]: all of a workspace's windows moved onto Monitor 1 (Shift+click
        // in View brings just one).
        public void TakeOverWorkspace(string id)
        {
            SetSpaces(state.Load());
            if (id == null) id = Visible && !closing && currentId != "main" ? currentId : (spaces.Count > 0 ? spaces[0].Id : null);
            WorkspaceInfo ws = Find(id);
            if (ws == null) return;
            if (takeover.Active && !takeover.Controlling && string.Equals(takeover.WorkspaceId, ws.Id, StringComparison.OrdinalIgnoreCase)) return;
            if (takeover.Active) takeover.Restore(true);

            List<IntPtr> targets = WindowScan.FindWorkspaceWindows(ws.Bounds);
            if (targets.Count == 0)
            {
                Log.Write("takeover of " + ws.Id + ": no windows on its monitor");
                if (!Visible || closing || currentId != ws.Id) GoWorkspace(ws.Id);
                ShowNotice("No windows to bring here on this workspace yet.");
                return;
            }
            StopLive();
            int moved = takeover.Begin(ws, targets);
            if (Visible) HideOverlay(false);
            if (moved == 0) Log.Write("takeover of " + ws.Id + " moved nothing");
        }

        // state.json / activity.json changed on disk.
        public void ApplyExternal(List<WorkspaceInfo> next, Dictionary<string, ActivityInfo> nextActivity)
        {
            activity = nextActivity ?? new Dictionary<string, ActivityInfo>(StringComparer.OrdinalIgnoreCase);
            if (takeover.Controlling)
            {
                WorkspaceInfo controlled = StateStore.Find(next, takeover.WorkspaceId);
                if (controlled == null || !controlled.Connected) ReleaseControl(takeover.WorkspaceId + " disconnected");
            }
            if (!animTimer.Enabled)
            {
                Rectangle before = viewport;
                SetSpaces(next);
                if (Visible && currentId != "main")
                {
                    WorkspaceInfo ws = Find(currentId);
                    if (ws == null)
                    {
                        GoMain();
                        return;
                    }
                    if (ws.Bounds != currentBounds)
                    {
                        currentBounds = ws.Bounds;
                        LayoutChrome();
                    }
                    if (viewport != before && live) Live.Sync(CurrentView(), 255);
                    if (!ws.Connected && (live || refreshTimer.Enabled)) StopLive();
                    else if (ws.Connected && !live && !refreshTimer.Enabled && !closing) StartLive();
                }
                if (Visible) Invalidate();
                return;
            }
            if (Visible) InvalidateHud();
        }

        void ActivateOverlay()
        {
            try
            {
                Activate();
                Native.SetForegroundWindow(Handle);
                Focus();
            }
            catch { }
        }

        // Hidden, the overlay holds no thumbnails, captures or timers.
        void HideOverlay(bool restoreForeground)
        {
            if (takeover.Controlling) takeover.Restore(true);
            animTimer.Stop();
            StopLive();
            EndSwitch();
            captureTicket++;
            closing = false;
            fadeFrom = 0.0;
            fadeTo = 0.0;
            SetAlpha(0.0);
            if (card != null) { card.Dispose(); card = null; }
            ClearNotice();
            Hide();
            ReleaseBackdrop();
            ReleaseBaseCards();
            buffers.Invalidate();
            openWatch.Reset();
            paintFrames = 0;
            paintMaxMs = 0;
            drawMaxMs = 0;
            currentId = "main";
            pillFrom = segRects[0];
            pillTo = 0;
            pillStart = -100000;
            if (restoreForeground && previousForeground != IntPtr.Zero)
            {
                try { Native.SetForegroundWindow(previousForeground); }
                catch { }
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (Visible && msg.Msg == 0x0100)
            {
                Keys key = keyData & Keys.KeyCode;
                if (key == Keys.Escape) { GoMain(); return true; }
                if (key == Keys.Enter) { ControlCurrent(); return true; }
                if (key == Keys.Left) { Cycle(-1); return true; }
                if (key == Keys.Right) { Cycle(1); return true; }
                int digit = -1;
                if (key >= Keys.D1 && key <= Keys.D9) digit = key - Keys.D1;
                else if (key >= Keys.NumPad1 && key <= Keys.NumPad9) digit = key - Keys.NumPad1;
                if (digit >= 0 && digit < segIds.Count) { GoSegment(digit); return true; }
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_HOTKEY)
            {
                int id = m.WParam.ToInt32();
                Action<int> handler = Hotkey;
                if (handler != null) handler(id);
                return;
            }
            // Keeps Mica in its active look in Control too, when the overlay
            // is not the foreground window.
            if (m.Msg == Native.WM_NCACTIVATE && mica) m.WParam = (IntPtr)1;
            if (m.Msg == Ipc.WM_COPYDATA)
            {
                string[] args = null;
                try { args = Ipc.Read(m); }
                catch { }
                m.Result = (IntPtr)1;
                Action<string[]> handler = Command;
                // Run after the sender's SendMessage has returned.
                if (args != null && handler != null) BeginInvoke((MethodInvoker)delegate { handler(args); });
                return;
            }
            base.WndProc(ref m);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_LAYERED;
                return cp;
            }
        }

        public void CloseForExit()
        {
            closeForExit = true;
            controlTimer.Stop();
            if (sprite != null) { sprite.Dispose(); sprite = null; }
            StopLive();
            EndSwitch();
            Close();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                refreshTimer.Dispose();
                thumbTimer.Dispose();
                animTimer.Dispose();
                noticeTimer.Dispose();
                controlTimer.Dispose();
                buffers.Dispose();
                if (sprite != null) { sprite.Dispose(); sprite = null; }
                if (liveThumbs != null) liveThumbs.Clear();
                EndSwitch();
                if (card != null) { card.Dispose(); card = null; }
                ReleaseBaseCards();
                ReleaseBackdrop();
                segmentFont.Dispose();
                buttonFont.Dispose();
                messageFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // Floating top-center pill shown while a workspace is taken over.
    // A Mica card that fades in, never takes focus; clicking it returns to Main.
    class TakeoverPill : Form
    {
        public event Action Clicked;

        const int FadeInMs = 180;

        readonly float dpi;
        readonly Font labelFont;
        readonly Font hintFont;
        readonly WinTimer fadeTimer = new WinTimer();
        readonly Stopwatch clock = Stopwatch.StartNew();
        string label = "";
        long fadeStart;
        bool mica;

        public TakeoverPill()
        {
            Text = "Workspace Takeover";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            Cursor = Cursors.Hand;
            using (Graphics screen = Graphics.FromHwnd(IntPtr.Zero))
            {
                dpi = screen.DpiX / 96f;
            }
            labelFont = Glass.PickFont(Glass.TextSemiboldFamilies, Glass.ChromePt);
            hintFont = Glass.PickFont(Glass.TextFamilies, Glass.ChromePt);
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            fadeTimer.Interval = 16;
            fadeTimer.Tick += delegate
            {
                double t = (clock.ElapsedMilliseconds - fadeStart) / (double)FadeInMs;
                if (t >= 1.0)
                {
                    t = 1.0;
                    fadeTimer.Stop();
                }
                Apply((byte)Math.Round(255.0 * (1.0 - Math.Pow(1.0 - t, 3.0))));
            };
        }

        int S(float px)
        {
            return (int)Math.Round(px * dpi);
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RefreshTheme();
        }

        public void RefreshTheme()
        {
            BackColor = Glass.ChromeFill;
            if (!IsHandleCreated) return;
            mica = Native.ApplyMica(Handle, Native.DWMWCP_ROUND);
            Invalidate();
        }

        const string Hint = "Return to workspace  (Ctrl+Alt+M)";

        public void ShowFor(string label)
        {
            this.label = label;
            int w = S(Glass.ChromePadX) * 2 + S(Glass.StatusDot) + S(Glass.InlineGap) * 3 + TextW(label, labelFont) + TextW(Glass.Dot, hintFont) + TextW(Hint, hintFont);
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            Bounds = new Rectangle(wa.Left + (wa.Width - w) / 2, wa.Top + S(Glass.Edge), w, S(Glass.ChromeH));
            Invalidate();
            bool wasVisible = Visible;
            if (!wasVisible) Show();
            if (wasVisible)
            {
                Apply(255);
            }
            else
            {
                fadeStart = clock.ElapsedMilliseconds;
                Apply(0);
                fadeTimer.Start();
            }
        }

        public void HideNow()
        {
            fadeTimer.Stop();
            if (Visible) Hide();
        }

        void Apply(byte alpha)
        {
            if (!IsHandleCreated) return;
            Native.SetLayeredWindowAttributes(Handle, 0, alpha, Native.LWA_ALPHA);
        }

        int TextW(string text, Font font)
        {
            return Glass.MeasureWidth(text, font) + S(2);
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            int h = ClientSize.Height;
            g.CompositingMode = CompositingMode.SourceCopy;
            Glass.PaintMaterial(g, ClientRectangle, mica);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            int dot = S(Glass.StatusDot);
            int pad = S(Glass.ChromePadX);
            int gap = S(Glass.InlineGap);
            using (SolidBrush b = new SolidBrush(Glass.Takeover))
            {
                g.FillEllipse(b, pad, (h - dot) / 2f, dot, dot);
            }
            int x = pad + dot + gap;
            int w = TextW(label, labelFont);
            Glass.DrawText(g, label, labelFont, Glass.TextPrimary, new Rectangle(x, 0, w, h), StringAlignment.Near);
            x += w + gap;
            w = TextW(Glass.Dot, hintFont);
            Glass.DrawText(g, Glass.Dot, hintFont, Glass.TextSecondary, new Rectangle(x, 0, w, h), StringAlignment.Near);
            x += w + gap;
            Glass.DrawText(g, Hint, hintFont, Glass.TextSecondary, new Rectangle(x, 0, TextW(Hint, hintFont), h), StringAlignment.Near);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            Action handler = Clicked;
            if (handler != null) handler();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_MOUSEACTIVATE)
            {
                m.Result = (IntPtr)Native.MA_NOACTIVATE;
                return;
            }
            if (m.Msg == Native.WM_NCACTIVATE && mica) m.WParam = (IntPtr)1;
            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                fadeTimer.Dispose();
                labelFont.Dispose();
                hintFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // Control: DWM thumbnails never include the pointer, so this small
    // click-through window draws the real cursor (arrow, I-beam, resize...) at
    // its mapped spot in the frame. It never takes focus or input.
    class CursorSprite : Form
    {
        IntPtr shownCursor = IntPtr.Zero;
        double shownScale;
        Bitmap image;
        Point hotspot;
        Point placed;
        bool shown;

        public CursorSprite()
        {
            Text = "Workspace Cursor";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST | Native.WS_EX_TRANSPARENT;
                return cp;
            }
        }

        // at: where the cursor's hotspot belongs on screen.
        public void Track(IntPtr cursor, Point at, double scale)
        {
            bool redraw = cursor != shownCursor || scale != shownScale;
            if (redraw)
            {
                shownCursor = cursor;
                shownScale = scale;
                if (image != null) { image.Dispose(); image = null; }
                image = Render(cursor, scale, out hotspot);
            }
            if (image == null)
            {
                HideNow();
                return;
            }
            Point location = new Point(at.X - hotspot.X, at.Y - hotspot.Y);
            if (redraw)
            {
                Bounds = new Rectangle(location, image.Size);
                Native.ApplyLayeredBitmap(Handle, image, location, 255);
            }
            else if (location != placed)
            {
                Native.SetWindowPos(Handle, IntPtr.Zero, location.X, location.Y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            }
            placed = location;
            if (!shown)
            {
                // Natively: Form.Show would activate it when the overlay, on the
                // same thread, is the foreground window.
                Native.ShowWindow(Handle, Native.SW_SHOWNOACTIVATE);
                // Above the overlay, which is topmost too.
                Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                shown = true;
            }
        }

        public void HideNow()
        {
            if (!shown) return;
            Native.ShowWindow(Handle, Native.SW_HIDE);
            shown = false;
        }

        static Bitmap Render(IntPtr cursor, double scale, out Point hotspot)
        {
            hotspot = Point.Empty;
            Native.ICONINFO info;
            if (!Native.GetIconInfo(cursor, out info)) return null;
            hotspot = new Point(info.xHotspot, info.yHotspot);
            Bitmap raw = null;
            try
            {
                if (info.hbmColor == IntPtr.Zero)
                {
                    raw = RenderMonochrome(info.hbmMask);
                }
                else
                {
                    // FromHandle does not own the cursor; disposing it leaves it alone.
                    using (Icon icon = Icon.FromHandle(cursor))
                    {
                        raw = icon.ToBitmap();
                    }
                }
            }
            catch (Exception)
            {
                raw = null;
            }
            finally
            {
                if (info.hbmMask != IntPtr.Zero) Native.DeleteObject(info.hbmMask);
                if (info.hbmColor != IntPtr.Zero) Native.DeleteObject(info.hbmColor);
            }
            if (raw == null) return null;
            if (Math.Abs(scale - 1.0) < 0.01) return raw;
            int w = Math.Max(1, (int)Math.Round(raw.Width * scale));
            int h = Math.Max(1, (int)Math.Round(raw.Height * scale));
            Bitmap scaled = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(scaled))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(raw, 0, 0, w, h);
            }
            raw.Dispose();
            hotspot = new Point((int)Math.Round(hotspot.X * scale), (int)Math.Round(hotspot.Y * scale));
            return scaled;
        }

        // A monochrome cursor (the classic I-beam) is an AND mask over an XOR
        // mask and inverts what is under it, which a layered window cannot do:
        // inverting pixels are drawn black with a white halo, readable on any
        // content.
        static Bitmap RenderMonochrome(IntPtr hbmMask)
        {
            using (Bitmap masks = Image.FromHbitmap(hbmMask))
            {
                int w = masks.Width;
                int h = masks.Height / 2;
                Bitmap result = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                bool[,] inverted = new bool[w, h];
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        bool and = masks.GetPixel(x, y).R > 127;
                        bool xor = masks.GetPixel(x, y + h).R > 127;
                        if (!and) result.SetPixel(x, y, xor ? Color.White : Color.Black);
                        else if (xor) { result.SetPixel(x, y, Color.Black); inverted[x, y] = true; }
                    }
                }
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        if (result.GetPixel(x, y).A != 0) continue;
                        bool edge = false;
                        for (int dy = -1; dy <= 1 && !edge; dy++)
                        {
                            for (int dx = -1; dx <= 1 && !edge; dx++)
                            {
                                int nx = x + dx;
                                int ny = y + dy;
                                edge = nx >= 0 && ny >= 0 && nx < w && ny < h && inverted[nx, ny];
                            }
                        }
                        if (edge) result.SetPixel(x, y, Color.White);
                    }
                }
                return result;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && image != null)
            {
                image.Dispose();
                image = null;
            }
            base.Dispose(disposing);
        }
    }

    // Ctrl+Alt+P: always-on-top corner strip with a live thumbnail of each
    // workspace. Click a row to view or use the trailing action to pause or resume.
    class PipDock : Form
    {
        public event Action<string> OpenRequested;
        public event Action<string> ToggleRequested;

        static Color Surface { get { return Glass.ChromeFill; } }

        readonly float dpi;
        readonly Font captionFont;
        readonly Font nameFont;
        readonly Font headingFont;
        Rectangle closeButton;
        bool closingHover;
        string pressedId;
        bool pressedAction;
        bool pressedClose;
        readonly List<Rectangle> rows = new List<Rectangle>();
        readonly ToolTip hints = new ToolTip();
        readonly WinTimer syncTimer = new WinTimer();
        readonly List<ThumbSet> thumbs = new List<ThumbSet>();
        readonly List<Rectangle> tiles = new List<Rectangle>();
        readonly List<Rectangle> actions = new List<Rectangle>();
        List<WorkspaceInfo> spaces = new List<WorkspaceInfo>();
        Dictionary<string, ActivityInfo> activity = new Dictionary<string, ActivityInfo>(StringComparer.OrdinalIgnoreCase);
        // Rounded wallpaper under each tile (parallel to tiles; null until painted).
        readonly List<Bitmap> tileBases = new List<Bitmap>();
        int hover = -1;
        bool hoverAction;
        // The dock is Mica; false: painted Surface.
        bool mica;

        public PipDock() : this(0) { }

        internal PipDock(float previewScale)
        {
            Text = "Agent Workspaces Dock";
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Surface;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            using (Graphics screen = Graphics.FromHwnd(IntPtr.Zero))
            {
                dpi = previewScale > 0 ? previewScale : screen.DpiX / 96f;
            }
            float fontScale = previewScale > 0 ? previewScale : 1f;
            captionFont = Glass.PickFont(Glass.TextFamilies, 9f * fontScale);
            nameFont = Glass.PickFont(Glass.TextSemiboldFamilies, 10.5f * fontScale);
            headingFont = Glass.PickFont(Glass.TextSemiboldFamilies, 11.5f * fontScale);
            hints.InitialDelay = 450;

            syncTimer.Interval = 200;
            syncTimer.Tick += delegate { SyncThumbs(); };
        }

        int S(float px)
        {
            return (int)Math.Round(px * dpi);
        }

        protected override bool ShowWithoutActivation
        {
            get { return true; }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RefreshTheme();
        }

        public void RefreshTheme()
        {
            BackColor = Glass.ChromeFill;
            if (!IsHandleCreated) return;
            mica = Native.ApplyMica(Handle, Native.DWMWCP_ROUND);
            ReleaseTileBases();
            Invalidate();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_MOUSEACTIVATE)
            {
                m.Result = (IntPtr)Native.MA_NOACTIVATE;
                return;
            }
            // Never activated, so Mica would otherwise stay in its inactive fill.
            if (m.Msg == Native.WM_NCACTIVATE && mica) m.WParam = (IntPtr)1;
            base.WndProc(ref m);
        }

        public void SetData(List<WorkspaceInfo> next, Dictionary<string, ActivityInfo> nextActivity)
        {
            bool relayout = next.Count != spaces.Count;
            for (int i = 0; !relayout && i < next.Count; i++)
            {
                relayout = next[i].Id != spaces[i].Id || next[i].Bounds != spaces[i].Bounds;
            }
            spaces = next;
            activity = nextActivity ?? new Dictionary<string, ActivityInfo>(StringComparer.OrdinalIgnoreCase);
            if (relayout && IsHandleCreated) Relayout();
            Invalidate();
        }

        public void ShowDock()
        {
            if (!IsHandleCreated) CreateHandle();
            Relayout();
            Show();
            syncTimer.Start();
            SyncThumbs();
        }

        // Hidden, the dock holds no thumbnails, tile bitmaps or running timers.
        public void HideDock()
        {
            syncTimer.Stop();
            ClearThumbs();
            ReleaseTileBases();
            Hide();
        }

        public void Relayout()
        {
            ClearThumbs();
            thumbs.Clear();
            tiles.Clear();
            actions.Clear();
            ReleaseTileBases();
            tileBases.Clear();

            rows.Clear();
            int n = Math.Max(1, spaces.Count);
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int edge = S(Glass.Edge);
            int pad = S(7);
            int header = S(42);
            int rowH = S(66);
            int perColumn = Math.Max(1, (wa.Height - edge * 2 - pad * 2 - header) / rowH);
            int columns = (n + perColumn - 1) / perColumn;
            int rowW = Math.Min(S(312), (wa.Width - edge * 2 - pad * 2) / columns);
            int height = header + pad * 2 + Math.Min(n, perColumn) * rowH;
            int width = pad * 2 + columns * rowW;
            closeButton = new Rectangle(width - S(43), S(9), S(28), S(28));
            Bounds = new Rectangle(wa.Right - width - edge, wa.Bottom - height - edge, width, height);

            for (int i = 0; i < spaces.Count; i++)
            {
                Rectangle row = new Rectangle(pad + (i / perColumn) * rowW, header + pad + (i % perColumn) * rowH, rowW, rowH);
                rows.Add(row);
                int previewW = Math.Min(S(88), rowW / 3);
                int previewH = S(50);
                tiles.Add(new Rectangle(row.Left + S(9), row.Top + (rowH - previewH) / 2, previewW, previewH));
                actions.Add(new Rectangle(row.Right - S(40), row.Top + (rowH - S(32)) / 2, S(32), S(32)));
                thumbs.Add(new ThumbSet(Handle));
                tileBases.Add(null);
            }
            SyncThumbs();
            Invalidate();
        }

        void ClearThumbs()
        {
            foreach (ThumbSet t in thumbs) t.Clear();
        }

        // Disposes the tile bitmaps; their slots stay, to be re-rendered on paint.
        void ReleaseTileBases()
        {
            for (int i = 0; i < tileBases.Count; i++)
            {
                if (tileBases[i] == null) continue;
                tileBases[i].Dispose();
                tileBases[i] = null;
            }
        }

        Bitmap TileBase(int index, Size size)
        {
            Bitmap image = tileBases[index];
            if (image != null && image.Size == size) return image;
            if (image != null) image.Dispose();
            using (Bitmap cover = Wallpaper.Cover(size))
            {
                image = Glass.RoundedImage(cover, size, 0f);
            }
            tileBases[index] = image;
            return image;
        }

        ViewMap TileView(int index)
        {
            Rectangle bounds = spaces[index].Bounds;
            return new ViewMap(bounds, ViewMap.Fit(tiles[index], bounds.Size));
        }

        void SyncThumbs()
        {
            if (!Visible && IsHandleCreated && !syncTimer.Enabled) return;
            for (int i = 0; i < thumbs.Count && i < spaces.Count; i++)
            {
                if (spaces[i].Connected) thumbs[i].Sync(TileView(i), 255);
                else thumbs[i].Clear();
            }
        }

        string Effective(string id)
        {
            ActivityInfo a;
            return activity.TryGetValue(id, out a) ? a.Effective() : "idle";
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            Glass.PaintMaterial(g, ClientRectangle, mica);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = mica ? TextRenderingHint.AntiAliasGridFit : TextRenderingHint.ClearTypeGridFit;

            Glass.DrawText(g, "Workspaces", headingFont, Glass.TextPrimary,
                new Rectangle(S(17), 0, closeButton.Left - S(20), S(46)), StringAlignment.Near);
            if (closingHover)
                using (SolidBrush fill = new SolidBrush(pressedClose ? Glass.ChromeFillPressed : Glass.Selection)) g.FillEllipse(fill, closeButton);
            using (Pen pen = new Pen(closingHover ? Glass.SelectedText : Glass.TextSecondary, 1.55f * dpi))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                int cx = closeButton.Left + closeButton.Width / 2;
                int cy = closeButton.Top + closeButton.Height / 2;
                int d = S(4);
                g.DrawLine(pen, cx - d, cy - d, cx + d, cy + d);
                g.DrawLine(pen, cx - d, cy + d, cx + d, cy - d);
            }
            if (spaces.Count == 0)
                Glass.DrawText(g, "No workspaces connected", nameFont, Glass.TextSecondary,
                    new Rectangle(S(17), S(44), ClientSize.Width - S(34), S(62)), StringAlignment.Center);
            for (int i = 0; i < tiles.Count && i < spaces.Count; i++)
            {
                WorkspaceInfo ws = spaces[i];
                Rectangle row = rows[i];
                Rectangle tile = ws.Connected ? TileView(i).Target : tiles[i];
                bool hot = hover == i;
                bool down = hot && pressedId == ws.Id && pressedAction == hoverAction;
                if (hot) Glass.FillSurface(g, row, S(8), down ? Glass.ChromeFillPressed : Glass.ChromeFillHover);
                Rectangle img = tile;
                using (GraphicsPath frame = Glass.RoundedPath(tile, S(5)))
                using (SolidBrush bg = new SolidBrush(Glass.Canvas))
                {
                    g.FillPath(bg, frame);
                    if (ws.Connected)
                    {
                        GraphicsState clip = g.Save();
                        g.SetClip(frame, CombineMode.Intersect);
                        g.DrawImage(TileBase(i, img.Size), img);
                        g.Restore(clip);
                    }
                    else
                    {
                        int x = tile.Left + tile.Width / 2, y = tile.Top + tile.Height / 2;
                        using (Pen pen = new Pen(Glass.TextTertiary, 1.5f * dpi))
                        {
                            g.DrawRectangle(pen, x - S(10), y - S(8), S(20), S(13));
                            g.DrawLine(pen, x - S(5), y + S(8), x + S(5), y + S(8));
                            g.DrawLine(pen, x - S(12), y - S(11), x + S(12), y + S(11));
                        }
                    }
                }
                string state = !ws.Connected ? "offline" : ws.Status == "active" ? Effective(ws.Id) : ws.Status;
                string meta = state == "offline" ? "Offline" : state == "busy" ? "Working" :
                    state == "waiting" ? "Waiting" : state == "paused" ? "Paused" :
                    state == "takeover" ? "In your control" : "Idle";
                Color ink = hot && Glass.Contrast ? Glass.SelectedText : Glass.TextPrimary;
                Color muted = hot && Glass.Contrast ? ink : Glass.TextSecondary;
                int left = tiles[i].Right + S(14);
                int center = row.Top + row.Height / 2;
                int room = Math.Max(1, actions[i].Left - left - S(5));
                Glass.DrawText(g, ws.Label, nameFont, ink, new Rectangle(left, center - S(21), room, S(22)), StringAlignment.Near);
                Color signal = state == "busy" ? Glass.Accent : state == "paused" || state == "waiting" ?
                    Glass.Paused : state == "takeover" ? Glass.Takeover : Glass.TextTertiary;
                using (SolidBrush brush = new SolidBrush(Glass.Contrast ? ink : signal))
                    g.FillEllipse(brush, left + S(1), center + S(8), S(6), S(6));
                Glass.DrawText(g, meta, captionFont, muted, new Rectangle(left + S(13), center + S(1), room, S(20)), StringAlignment.Near);
                if (ws.Connected) PaintAction(g, actions[i], ws.Status, hot && hoverAction, muted);
            }
        }

        void PaintAction(Graphics g, Rectangle action, string status, bool hot, Color ink)
        {
            int x = action.Left + action.Width / 2, y = action.Top + action.Height / 2;
            if (hot && pressedAction) action.Inflate(-S(2), -S(2));
            if (hot)
            {
                using (SolidBrush fill = new SolidBrush(Glass.Selection)) g.FillEllipse(fill, action);
                ink = Glass.SelectedText;
            }
            using (Pen pen = new Pen(ink, 1.8f * dpi))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                if (status == "paused")
                {
                    using (SolidBrush fill = new SolidBrush(ink))
                        g.FillPolygon(fill, new Point[] { new Point(x-S(4),y-S(6)), new Point(x+S(6),y), new Point(x-S(4),y+S(6)) });
                }
                else if (status == "takeover")
                {
                    g.DrawLines(pen, new Point[] { new Point(x+S(5),y-S(5)), new Point(x+S(5),y+S(2)), new Point(x-S(6),y+S(2)) });
                    g.DrawLines(pen, new Point[] { new Point(x-S(2),y-S(2)), new Point(x-S(6),y+S(2)), new Point(x-S(2),y+S(6)) });
                }
                else
                {
                    for (int side = -1; side <= 1; side += 2)
                        g.DrawLine(pen, x + side*S(3), y-S(5), x + side*S(3), y+S(5));
                }
            }
        }

        int HitTest(Point p, out bool onAction)
        {
            onAction = false;
            for (int i = 0; i < rows.Count && i < spaces.Count; i++)
            {
                if (!rows[i].Contains(p)) continue;
                onAction = spaces[i].Connected && actions[i].Contains(p);
                return i;
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            bool onAction;
            int hit = HitTest(e.Location, out onAction);
            bool overClose = closeButton.Contains(e.Location);
            if (hit == hover && onAction == hoverAction && overClose == closingHover) return;
            closingHover = overClose;
            hover = hit;
            hoverAction = onAction;
            string tip = closingHover ? "Hide dock" : null;
            if (hit >= 0)
            {
                WorkspaceInfo ws = spaces[hit];
                string action = ws.Status == "takeover" ? "Return to " : ws.Status == "paused" ? "Resume " : "Pause ";
                tip = (onAction ? action : "View ") + ws.Label;
            }
            hints.SetToolTip(this, tip);
            Cursor = hit >= 0 || closingHover ? Cursors.Hand : Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hover = -1;
            closingHover = false;
            hoverAction = false;
            Cursor = Cursors.Default;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            pressedClose = closeButton.Contains(e.Location);
            int hit = HitTest(e.Location, out pressedAction);
            pressedId = hit < 0 ? null : spaces[hit].Id;
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            bool onAction;
            int hit = HitTest(e.Location, out onAction);
            bool activate = hit >= 0 && spaces[hit].Id == pressedId && onAction == pressedAction;
            bool close = pressedClose && closeButton.Contains(e.Location);
            pressedId = null;
            pressedAction = pressedClose = false;
            Invalidate();
            if (close) { HideDock(); return; }
            if (!activate) return;
            Action<string> handler = onAction ? ToggleRequested : OpenRequested;
            if (handler != null) handler(spaces[hit].Id);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                syncTimer.Dispose();
                ClearThumbs();
                ReleaseTileBases();
                captionFont.Dispose();
                nameFont.Dispose();
                headingFont.Dispose();
                hints.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    static class Direct
    {
        const string Library = "WorkspaceDirect.dll";
        static bool available = File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Library));
        public static bool Painted { get; private set; }

        [DllImport(Library, ExactSpelling = true, CharSet = CharSet.Unicode)]
        static extern int PaintLabel(IntPtr dc, int x, int y, int width, int height, int color,
            string text, float size, int weight, int alignment);

        [DllImport(Library, ExactSpelling = true)]
        static extern int PaintRound(IntPtr dc, int x, int y, int width, int height, int color, float radius);

        public static bool Draw(Graphics g, Rectangle r, Color color, float radius, string text = null,
            Font font = null, StringAlignment align = StringAlignment.Near)
        {
            if (!available || r.Width < 1 || r.Height < 1) return false;
            float size = font == null ? 0 : font.SizeInPoints * g.DpiY / 72f;
            int weight = font != null && (font.Bold || font.Name.IndexOf("semibol", StringComparison.OrdinalIgnoreCase) >= 0) ? 600 : 400;
            IntPtr dc = g.GetHdc();
            try
            {
                int result = text == null
                    ? PaintRound(dc, r.X, r.Y, r.Width, r.Height, color.ToArgb(), radius)
                    : PaintLabel(dc, r.X, r.Y, r.Width, r.Height, color.ToArgb(), text, size, weight, (int)align);
                if (result != 0) Painted = true;
                return result != 0;
            }
            catch (DllNotFoundException) { available = false; return false; }
            catch (BadImageFormatException) { available = false; return false; }
            finally { g.ReleaseHdc(dc); }
        }
    }

    // Shared drawing primitives.
    static class Glass
    {
        public static readonly string Dot = ((char)0x00B7).ToString();

        public static bool Dark, Contrast, Transparent;
        public static Color Canvas, TextPrimary, TextSecondaryHover, TextSecondary, TextTertiary;
        public static Color Accent, Active, Paused, Takeover, Selection, SelectedText, Border;
        public static Color ChromeFill, ChromeFillHover, ChromeFillPressed, Veil;

        static Glass() { Refresh(); }

        public static void Refresh()
        {
            const string key = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
            bool dark = Equals(Registry.GetValue(key, "AppsUseLightTheme", 1), 0);
            bool transparent = Equals(Registry.GetValue(key, "EnableTransparency", 1), 1);
            object color = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\DWM", "AccentColor", null);
            int abgr = color is int ? (int)color : unchecked((int)0xffd77800);
            ApplyPalette(dark, transparent, SystemInformation.HighContrast,
                Color.FromArgb(abgr & 255, (abgr >> 8) & 255, (abgr >> 16) & 255));
        }

        public static Color Mix(Color from, Color to, int percent)
        {
            int rest = 100 - percent;
            return Color.FromArgb((from.R * rest + to.R * percent) / 100,
                (from.G * rest + to.G * percent) / 100, (from.B * rest + to.B * percent) / 100);
        }

        internal static void ApplyPalette(bool dark, bool transparent, bool contrast, Color accent)
        {
            Contrast = contrast;
            Dark = contrast ? SystemColors.Window.GetBrightness() < 0.5f : dark;
            Transparent = transparent && !contrast;
            Canvas = contrast ? SystemColors.Window : Mix(dark ? Color.FromArgb(12,13,17) : Color.FromArgb(246,247,250), accent, 3);
            TextPrimary = contrast ? SystemColors.WindowText : dark ? Color.FromArgb(248,249,252) : Color.FromArgb(21,26,36);
            Accent = contrast ? SystemColors.Highlight : Mix(accent, dark ? Color.White : Color.Black, dark ? 43 : 40);
            ChromeFill = contrast ? Canvas : Mix(Canvas, dark ? Color.White : Color.WhiteSmoke, dark ? 7 : 52);
            TextSecondaryHover = contrast ? TextPrimary : Mix(TextPrimary, ChromeFill, 9);
            TextSecondary = contrast ? TextPrimary : Mix(TextPrimary, ChromeFill, 20);
            TextTertiary = contrast ? TextPrimary : Mix(TextPrimary, ChromeFill, 31);
            Border = contrast ? TextPrimary : Mix(ChromeFill, TextPrimary, dark ? 20 : 15);
            Selection = contrast ? SystemColors.Highlight : Mix(ChromeFill, Accent, dark ? 29 : 16);
            SelectedText = contrast ? SystemColors.HighlightText : TextPrimary;
            ChromeFillHover = contrast ? Selection : Mix(ChromeFill, Accent, 12);
            ChromeFillPressed = contrast ? Selection : Mix(ChromeFill, Accent, 20);
            Veil = contrast ? Canvas : Mix(Canvas, accent, dark ? 14 : 10);
            Active = contrast ? TextPrimary : dark ? Color.FromArgb(84,216,157) : Color.FromArgb(0,116,76);
            Paused = contrast ? TextPrimary : dark ? Color.FromArgb(255,190,89) : Color.FromArgb(143,79,0);
            Takeover = contrast ? TextPrimary : dark ? Color.FromArgb(255,121,117) : Color.FromArgb(186,38,50);
        }

        public static void PaintMaterial(Graphics g, Rectangle bounds, bool mica)
        {
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            g.CompositingMode = CompositingMode.SourceCopy;
            g.Clear(mica ? Color.Transparent : ChromeFill);
            g.CompositingMode = CompositingMode.SourceOver;
        }

        // One chrome system for the overlay, takeover pill and dock. Sizes are
        // 96-dpi pixels, scaled by each form's S(); spacing steps by Unit.
        public const float Unit = 4f;
        public const float ChromeH = 9 * Unit;      // every capsule: top pill, Take control, notice, takeover pill
        public const float ChromeInset = Unit;      // top pill around its segments
        public const float ChromePadX = 5 * Unit;   // capsule edge to text
        public const float InlineGap = 2 * Unit;    // dot to text, text to separator
        public const float FrameGap = 3 * Unit;     // chrome to the frame edge
        public const float Edge = 4 * Unit;         // floor to the screen / work-area edge
        public const float StatusDot = 6f;
        public const float ChromePt = 10f;          // capsule labels
        public const float CaptionPt = 9f;          // dock captions
        // Cards (capsules, dock, takeover pill) are Mica with DWMWCP_ROUND's
        // 8px corners; screens (frame, dock tiles) are square, like the DWM
        // thumbnails drawn on them. The fills below paint cards only where
        // DWM has no system backdrop.
        public const float CardRadius = 3 * Unit;

        public static readonly string[] TextFamilies = { "Segoe UI Variable Text", "Segoe UI" };
        public static readonly string[] TextSemiboldFamilies = { "Segoe UI Variable Text Semibold", "Segoe UI Variable Text Semibol", "Segoe UI Semibold" };

        public static Font PickFont(string[] families, float points)
        {
            foreach (string name in families)
            {
                try
                {
                    using (FontFamily family = new FontFamily(name))
                    {
                        if (family.IsStyleAvailable(FontStyle.Regular))
                        {
                            return new Font(name, points, FontStyle.Regular, GraphicsUnit.Point);
                        }
                    }
                }
                catch (ArgumentException) { }
            }
            return new Font("Segoe UI", points, FontStyle.Regular, GraphicsUnit.Point);
        }

        static StringFormat MakeFormat(StringAlignment align)
        {
            StringFormat sf = new StringFormat(StringFormat.GenericTypographic);
            sf.Alignment = align;
            sf.LineAlignment = StringAlignment.Center;
            sf.FormatFlags |= StringFormatFlags.NoWrap | StringFormatFlags.MeasureTrailingSpaces;
            sf.Trimming = StringTrimming.EllipsisCharacter;
            return sf;
        }

        public static int MeasureWidth(string text, Font font)
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
            using (StringFormat sf = MakeFormat(StringAlignment.Near))
            {
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                return (int)Math.Ceiling(g.MeasureString(text, font, 100000, sf).Width);
            }
        }

        public static void DrawText(Graphics g, string text, Font font, Color color, Rectangle r, StringAlignment align)
        {
            if (Direct.Draw(g, r, color, 0, text, font, align)) return;
            using (StringFormat sf = MakeFormat(align))
            using (SolidBrush brush = new SolidBrush(color))
            {
                g.DrawString(text, font, brush, new RectangleF(r.X, r.Y, r.Width, r.Height), sf);
            }
        }

        public static GraphicsPath RoundedPath(RectangleF r, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            float d = Math.Min(radius * 2f, Math.Min(r.Width, r.Height));
            if (d <= 0.5f)
            {
                path.AddRectangle(r);
                return path;
            }
            path.AddArc(r.Left, r.Top, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public static void FillSurface(Graphics g, Rectangle r, float radius, Color fill)
        {
            if (!Contrast && Direct.Draw(g, r, fill, radius)) return;
            using (GraphicsPath shape = RoundedPath(r, radius))
            using (SolidBrush brush = new SolidBrush(fill))
            {
                g.FillPath(brush, shape);
                if (Contrast)
                    using (Pen outline = new Pen(Color.FromArgb(fill.A, Border))) g.DrawPath(outline, shape);
            }
        }

        // Pre-scaled, pre-rounded image so each frame is a plain 1:1 blit.
        public static Bitmap RoundedImage(Image src, Size size, float radius)
        {
            if (size.Width <= 0 || size.Height <= 0) return null;
            Bitmap result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(result))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                RectangleF rf = new RectangleF(0f, 0f, size.Width, size.Height);
                using (GraphicsPath path = RoundedPath(rf, radius))
                {
                    if (src != null)
                    {
                        using (TextureBrush tb = new TextureBrush(src, WrapMode.TileFlipXY))
                        {
                            tb.ScaleTransform((float)size.Width / src.Width, (float)size.Height / src.Height);
                            g.FillPath(tb, path);
                        }
                    }
                    else
                    {
                        using (SolidBrush b = new SolidBrush(Glass.Canvas))
                        {
                            g.FillPath(b, path);
                        }
                    }
                }
            }
            return result;
        }
    }

    // The user's desktop wallpaper: frosted for the overlay backdrop, plain for
    // the empty desktop under live thumbnails. Decoded once.
    static class Wallpaper
    {
        const int MaxEdge = 2560;
        static Image source;
        static bool loaded;

        static Image Source()
        {
            if (loaded) return source;
            loaded = true;
            string path = null;
            StringBuilder sb = new StringBuilder(520);
            if (Native.SystemParametersInfo(Native.SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0)) path = sb.ToString();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Windows\Themes\TranscodedWallpaper");
            }
            if (!File.Exists(path))
            {
                Log.Write("wallpaper not found");
                return null;
            }
            try
            {
                using (MemoryStream ms = new MemoryStream(File.ReadAllBytes(path)))
                using (Image img = Image.FromStream(ms))
                {
                    double scale = Math.Min(1.0, (double)MaxEdge / Math.Max(img.Width, img.Height));
                    int w = Math.Max(1, (int)Math.Round(img.Width * scale));
                    int h = Math.Max(1, (int)Math.Round(img.Height * scale));
                    Bitmap copy = new Bitmap(w, h, PixelFormat.Format32bppArgb);
                    using (Graphics g = Graphics.FromImage(copy))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(img, new Rectangle(0, 0, w, h));
                    }
                    source = copy;
                }
            }
            catch (Exception ex)
            {
                Log.Write("wallpaper load failed: " + ex.Message);
                source = null;
            }
            return source;
        }

        public static Bitmap LoadFrosted(Size size)
        {
            if (size.Width <= 0 || size.Height <= 0) return null;
            Image src = Source();
            if (src == null) return null;
            try { return Frost(src, size); }
            catch (Exception ex)
            {
                Log.Write("wallpaper frost failed: " + ex.Message);
                return null;
            }
        }

        // Cover-cropped, unfiltered: what an empty monitor shows.
        public static Bitmap Cover(Size size)
        {
            if (size.Width <= 0 || size.Height <= 0) return null;
            Image src = Source();
            if (src == null) return null;
            int w = size.Width;
            int h = size.Height;
            double cover = Math.Max((double)w / src.Width, (double)h / src.Height);
            float cw = (float)(w / cover);
            float ch = (float)(h / cover);
            float cx = (src.Width - cw) / 2f;
            float cy = (src.Height - ch) / 2f;
            Bitmap result = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (Graphics g = Graphics.FromImage(result))
            using (ImageAttributes ia = new ImageAttributes())
            {
                ia.SetWrapMode(WrapMode.TileFlipXY);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(src, new Rectangle(0, 0, w, h), cx, cy, cw, ch, GraphicsUnit.Pixel, ia);
            }
            return result;
        }

        static Bitmap Frost(Image src, Size size)
        {
            int w = size.Width;
            int h = size.Height;
            double cover = Math.Max((double)w / src.Width, (double)h / src.Height);
            float cw = (float)(w / cover);
            float ch = (float)(h / cover);
            float cx = (src.Width - cw) / 2f;
            float cy = (src.Height - ch) / 2f;

            // Blur at 1/8 scale, then upsample: a wide, smooth Gaussian-like frost.
            int sw = Math.Max(16, w / 8);
            int sh = Math.Max(16, h / 8);
            using (Bitmap small = new Bitmap(sw, sh, PixelFormat.Format32bppArgb))
            using (ImageAttributes ia = new ImageAttributes())
            {
                ia.SetWrapMode(WrapMode.TileFlipXY);
                using (Graphics g = Graphics.FromImage(small))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(src, new Rectangle(0, 0, sw, sh), cx, cy, cw, ch, GraphicsUnit.Pixel, ia);
                }
                BoxBlur(small, Math.Max(2, sw / 64), 3);

                Bitmap result = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                using (Graphics g = Graphics.FromImage(result))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.DrawImage(small, new Rectangle(0, 0, w, h), 0, 0, sw, sh, GraphicsUnit.Pixel, ia);
                    using (SolidBrush wash = new SolidBrush(Color.FromArgb(107, Glass.Veil)))
                    {
                        g.FillRectangle(wash, 0, 0, w, h);
                    }
                }
                return result;
            }
        }

        static void BoxBlur(Bitmap bmp, int radius, int passes)
        {
            int w = bmp.Width;
            int h = bmp.Height;
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            int[] a = new int[w * h];
            int[] b = new int[w * h];
            Marshal.Copy(data.Scan0, a, 0, a.Length);
            for (int i = 0; i < passes; i++)
            {
                BlurPass(a, b, w, h, radius, true);
                BlurPass(b, a, w, h, radius, false);
            }
            Marshal.Copy(a, 0, data.Scan0, a.Length);
            bmp.UnlockBits(data);
        }

        static void BlurPass(int[] src, int[] dst, int w, int h, int radius, bool horizontal)
        {
            int n = radius * 2 + 1;
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int r = 0, g = 0, b = 0;
                    for (int k = -radius; k <= radius; k++)
                    {
                        int sx = horizontal ? Math.Min(w - 1, Math.Max(0, x + k)) : x;
                        int sy = horizontal ? y : Math.Min(h - 1, Math.Max(0, y + k));
                        int c = src[sy * w + sx];
                        r += (c >> 16) & 255;
                        g += (c >> 8) & 255;
                        b += c & 255;
                    }
                    dst[y * w + x] = unchecked((int)0xFF000000) | ((r / n) << 16) | ((g / n) << 8) | (b / n);
                }
            }
        }
    }

    // Dark, quiet tray menu that matches the overlay.
    class GlassMenuRenderer : ToolStripProfessionalRenderer
    {
        public static Color Surface { get { return Glass.ChromeFill; } }
        public static Color TextColor { get { return Glass.TextPrimary; } }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            Glass.PaintMaterial(e.Graphics, e.ToolStrip.ClientRectangle, false);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using (Pen p = new Pen(Glass.Border))
            {
                e.Graphics.DrawRectangle(p, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            }
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            if (!e.Item.Selected || !e.Item.Enabled) return;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath p = Glass.RoundedPath(new RectangleF(4f, 1f, e.Item.Width - 8f, e.Item.Height - 2f), 4f))
            using (SolidBrush b = new SolidBrush(Glass.Selection))
            {
                e.Graphics.FillPath(b, p);
            }
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using (Pen p = new Pen(Glass.Border))
            {
                e.Graphics.DrawLine(p, 10, y, e.Item.Width - 10, y);
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Selected ? Glass.SelectedText : TextColor;
            base.OnRenderItemText(e);
        }
    }
}
