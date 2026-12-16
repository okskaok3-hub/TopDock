using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace TopDock;

/// <summary>
/// Locates the window handles of the active VDI viewer so that input can be injected
/// in the background with <c>PostMessage</c> (WM_KEYDOWN / WM_KEYUP / WM_CHAR /
/// WM_LBUTTONDOWN / WM_LBUTTONUP). Supports both Citrix Workspace and Microsoft
/// Remote Desktop Connection.
/// </summary>
/// <remarks>
/// <para>
/// Citrix Workspace (wfica32.exe, verified against Citrix Workspace 2610) window
/// hierarchy:
/// </para>
/// <code>
/// wMFService      top-level viewer window          -> FindViewerHandle()
///  ├─ CtxICADisp  ActiveX ICA control (input target) -> FindIcaDisplayHandle()
///  ├─ GfxRender1  graphics surface
///  └─ ...
/// CtxHDXWnd       separate top-level HDX engine     -> FindHdxHandle()
/// </code>
/// <para>
/// Microsoft Remote Desktop (mstsc.exe) window hierarchy:
/// </para>
/// <code>
/// TscShellContainerClass  top-level viewer window         -> FindViewerHandle()
///  └─ TscShellAxHostClass ActiveX host (fallback target)
///      └─ ATL:* 
///          └─ UIMainClass
///              └─ UIContainerClass
///                  └─ IHWindowClass (input capture window) -> FindIcaDisplayHandle()
/// </code>
/// <para>
/// Handles are cached. Every accessor validates the cached HWND with <c>IsWindow</c>
/// and re-checks its window class, so a closed viewer (or a recycled HWND) is detected
/// automatically and the search is re-run. When several viewers are open, the
/// foreground viewer is preferred, then visible viewers, then Citrix over RDP.
/// All members are thread-safe.
/// </para>
/// </remarks>
public static class IcaEngineLocator
{
    // --- Citrix window classes (verified with Spy++ against Citrix Workspace 2610) ---
    // The viewer's window class is "wMFService" plus a numeric suffix
    // (e.g. "wMFService00020332998"), so it must be matched by prefix.
    private const string CitrixViewerClass = "wMFService";
    private const string CitrixDisplayClass = "CtxICADisp";
    private const string CitrixHdxClass = "CtxHDXWnd";

    // --- Microsoft Remote Desktop (mstsc.exe) window classes ---
    private const string RdpViewerClass = "TscShellContainerClass";
    private const string RdpAxHostClass = "TscShellAxHostClass";
    private const string RdpInputClass = "IHWindowClass";

    private const int MaxClassNameLength = 256;
    private const uint GaRoot = 2;

    private static readonly object Sync = new();
    private static IntPtr _cachedViewer;
    private static IntPtr _cachedDisplay;
    private static IntPtr _cachedHdx;

    /// <summary>
    /// Returns the HWND of the window that receives injected input for the active
    /// viewer: <c>CtxICADisp</c> inside Citrix Workspace, or <c>IHWindowClass</c>
    /// inside Remote Desktop (<c>TscShellContainerClass</c>). Falls back to
    /// <c>TscShellAxHostClass</c> or the RDP top-level window if the input capture
    /// window is not present.
    /// </summary>
    /// <returns>
    /// The target HWND, or <see cref="IntPtr.Zero"/> if no supported viewer is open.
    /// </returns>
    public static IntPtr FindIcaDisplayHandle()
    {
        lock (Sync)
        {
            if (IsValidCachedDisplay(_cachedDisplay))
                return _cachedDisplay;

            _cachedDisplay = DetectDisplayHandle();
            return _cachedDisplay;
        }
    }

    /// <summary>
    /// Returns the HWND of the top-level viewer window: <c>wMFService</c> for Citrix
    /// Workspace or <c>TscShellContainerClass</c> for Remote Desktop.
    /// </summary>
    /// <returns>
    /// The top-level viewer HWND, or <see cref="IntPtr.Zero"/> if no supported viewer
    /// is open.
    /// </returns>
    public static IntPtr FindViewerHandle()
    {
        lock (Sync)
        {
            if (IsValidCachedViewer(_cachedViewer))
                return _cachedViewer;

            // Fast path: the root of a known display handle is the viewer window.
            if (IsValidCachedDisplay(_cachedDisplay))
            {
                var root = GetAncestor(_cachedDisplay, GaRoot);
                if (IsValidCachedViewer(root))
                {
                    _cachedViewer = root;
                    return _cachedViewer;
                }
            }

            _cachedViewer = DetectViewerHandle();
            return _cachedViewer;
        }
    }

    /// <summary>
    /// Returns the HWND of the Citrix HDX engine window (top-level class
    /// <c>CtxHDXWnd</c>).
    /// </summary>
    /// <returns>
    /// The <c>CtxHDXWnd</c> HWND, or <see cref="IntPtr.Zero"/> if no Citrix viewer is
    /// open or the HDX window is not present.
    /// </returns>
    public static IntPtr FindHdxHandle()
    {
        lock (Sync)
        {
            if (IsValidCachedHdx(_cachedHdx))
                return _cachedHdx;

            _cachedHdx = DetectHdxHandle();
            return _cachedHdx;
        }
    }

    /// <summary>
    /// Clears all cached handles so the next lookup performs a fresh enumeration.
    /// </summary>
    public static void InvalidateCache()
    {
        lock (Sync)
        {
            _cachedViewer = IntPtr.Zero;
            _cachedDisplay = IntPtr.Zero;
            _cachedHdx = IntPtr.Zero;
        }
    }

    /// <summary>
    /// Converts absolute screen coordinates (physical pixels) to client-area
    /// coordinates relative to <paramref name="icaHandle"/>, using <c>ScreenToClient</c>.
    /// The result is suitable for building the <c>lParam</c> of posted mouse messages:
    /// <c>(clientPoint.Y &lt;&lt; 16) | (clientPoint.X &amp; 0xFFFF)</c>.
    /// </summary>
    /// <param name="icaHandle">Target HWND, typically from <see cref="FindIcaDisplayHandle"/>.</param>
    /// <param name="screenX">X coordinate in screen space.</param>
    /// <param name="screenY">Y coordinate in screen space.</param>
    /// <returns>
    /// The client-area point, or <see cref="System.Drawing.Point.Empty"/> if
    /// <paramref name="icaHandle"/> is not a valid window or the conversion fails.
    /// </returns>
    public static System.Drawing.Point ScreenToIcaClient(IntPtr icaHandle, int screenX, int screenY)
    {
        return TryScreenToIcaClient(icaHandle, screenX, screenY, out var clientPoint)
            ? clientPoint
            : System.Drawing.Point.Empty;
    }

    /// <summary>
    /// Converts absolute screen coordinates to client-area coordinates relative to the
    /// viewer found by <see cref="FindIcaDisplayHandle"/>.
    /// </summary>
    /// <param name="screenX">X coordinate in screen space.</param>
    /// <param name="screenY">Y coordinate in screen space.</param>
    /// <returns>
    /// The client-area point, or <see cref="System.Drawing.Point.Empty"/> if no viewer
    /// is open or the conversion fails.
    /// </returns>
    public static System.Drawing.Point ScreenToIcaClient(int screenX, int screenY)
    {
        var handle = FindIcaDisplayHandle();
        return handle == IntPtr.Zero
            ? System.Drawing.Point.Empty
            : ScreenToIcaClient(handle, screenX, screenY);
    }

    /// <summary>
    /// Attempts to convert absolute screen coordinates to client-area coordinates
    /// relative to <paramref name="icaHandle"/>.
    /// </summary>
    /// <param name="icaHandle">Target HWND, typically from <see cref="FindIcaDisplayHandle"/>.</param>
    /// <param name="screenX">X coordinate in screen space.</param>
    /// <param name="screenY">Y coordinate in screen space.</param>
    /// <param name="clientPoint">Receives the converted point on success.</param>
    /// <returns><c>true</c> if the conversion succeeded; otherwise <c>false</c>.</returns>
    public static bool TryScreenToIcaClient(IntPtr icaHandle, int screenX, int screenY, out System.Drawing.Point clientPoint)
    {
        clientPoint = System.Drawing.Point.Empty;
        if (icaHandle == IntPtr.Zero || !IsWindow(icaHandle))
            return false;

        var nativePoint = new NativePoint { X = screenX, Y = screenY };
        if (!ScreenToClient(icaHandle, ref nativePoint))
            return false;

        clientPoint = new System.Drawing.Point(nativePoint.X, nativePoint.Y);
        return true;
    }

    // ---------------------------------------------------------------------
    // Detection
    // ---------------------------------------------------------------------

    private static IntPtr DetectDisplayHandle()
    {
        var foreground = GetForegroundWindow();
        var best = IntPtr.Zero;
        var bestScore = int.MinValue;

        EnumWindows((top, _) =>
        {
            var topClass = GetClassNameString(top);
            int classWeight;
            IntPtr candidate;

            if (IsCitrixViewerClass(topClass))
            {
                candidate = FindDescendantByClass(top, CitrixDisplayClass);
                classWeight = 2;
            }
            else if (topClass == RdpViewerClass)
            {
                // IHWindowClass is the RDP input capture window; fall back to the
                // ActiveX host or the container itself on builds that differ.
                candidate = FindDescendantByClass(top, RdpInputClass);
                if (candidate == IntPtr.Zero)
                    candidate = FindDescendantByClass(top, RdpAxHostClass);
                if (candidate == IntPtr.Zero)
                    candidate = top;
                classWeight = 1;
            }
            else
            {
                return true;
            }

            if (candidate == IntPtr.Zero)
                return true;

            var score = ScoreWindow(top, foreground, classWeight);
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }

            return true;
        }, IntPtr.Zero);

        if (best != IntPtr.Zero)
            return best;

        // Fallback: the display/input class may itself be a top-level window.
        return FindTopLevelByClasses(foreground, CitrixDisplayClass, RdpInputClass);
    }

    private static IntPtr DetectViewerHandle()
    {
        var foreground = GetForegroundWindow();
        var best = IntPtr.Zero;
        var bestScore = int.MinValue;

        EnumWindows((top, _) =>
        {
            var cls = GetClassNameString(top);
            int classWeight;
            if (IsCitrixViewerClass(cls))
                classWeight = 2;
            else if (cls == RdpViewerClass)
                classWeight = 1;
            else
                return true;

            var score = ScoreWindow(top, foreground, classWeight);
            if (score > bestScore)
            {
                bestScore = score;
                best = top;
            }

            return true;
        }, IntPtr.Zero);

        return best;
    }

    private static IntPtr DetectHdxHandle()
    {
        var foreground = GetForegroundWindow();
        var best = IntPtr.Zero;
        var bestScore = int.MinValue;

        EnumWindows((top, _) =>
        {
            if (GetClassNameString(top) != CitrixHdxClass)
                return true;

            var score = ScoreWindow(top, foreground, 1);
            if (score > bestScore)
            {
                bestScore = score;
                best = top;
            }

            return true;
        }, IntPtr.Zero);

        if (best != IntPtr.Zero)
            return best;

        // Some configurations host the HDX window inside the Citrix viewer.
        if (IsValidCachedViewer(_cachedViewer))
            return FindDescendantByClass(_cachedViewer, CitrixHdxClass);

        return IntPtr.Zero;
    }

    // ---------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------

    private static IntPtr FindTopLevelByClasses(IntPtr foreground, params string[] classNames)
    {
        var best = IntPtr.Zero;
        var bestScore = int.MinValue;

        EnumWindows((top, _) =>
        {
            var cls = GetClassNameString(top);
            if (Array.IndexOf(classNames, cls) < 0)
                return true;

            var score = ScoreWindow(top, foreground, 1);
            if (score > bestScore)
            {
                bestScore = score;
                best = top;
            }

            return true;
        }, IntPtr.Zero);

        return best;
    }

    private static IntPtr FindDescendantByClass(IntPtr parent, string className)
    {
        var found = IntPtr.Zero;
        EnumChildWindows(parent, (child, _) =>
        {
            if (GetClassNameString(child) == className)
            {
                found = child;
                return false;
            }

            return true;
        }, IntPtr.Zero);

        return found;
    }

    private static int ScoreWindow(IntPtr hWnd, IntPtr foreground, int classWeight)
    {
        var score = classWeight;
        if (IsWindowVisible(hWnd))
            score += 10;
        if (hWnd == foreground)
            score += 100;
        return score;
    }

    private static bool IsValidCachedDisplay(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !IsWindow(hWnd))
            return false;

        var cls = GetClassNameString(hWnd);
        return cls == CitrixDisplayClass
            || cls == RdpInputClass
            || cls == RdpAxHostClass
            || cls == RdpViewerClass;
    }

    private static bool IsValidCachedViewer(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero || !IsWindow(hWnd))
            return false;

        var cls = GetClassNameString(hWnd);
        return IsCitrixViewerClass(cls) || cls == RdpViewerClass;
    }

    private static bool IsCitrixViewerClass(string className)
        => className.StartsWith(CitrixViewerClass, StringComparison.Ordinal);

    private static bool IsValidCachedHdx(IntPtr hWnd)
    {
        return hWnd != IntPtr.Zero
            && IsWindow(hWnd)
            && GetClassNameString(hWnd) == CitrixHdxClass;
    }

    private static string GetClassNameString(IntPtr hWnd)
    {
        var builder = new StringBuilder(MaxClassNameLength);
        var length = GetClassName(hWnd, builder, builder.Capacity);
        return length > 0 ? builder.ToString() : string.Empty;
    }

    // ---------------------------------------------------------------------
    // Native interop
    // ---------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder className, int maxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint point);
}
