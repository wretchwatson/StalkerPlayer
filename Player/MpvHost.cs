using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace StalkerPlayer.Player;

/// <summary>
/// WPF içine gömülü native child pencere. libmpv bu HWND'yi `wid` olarak kullanır.
/// Dikkat (airspace): Bu pencere her zaman XAML kontrollerinin ÜSTÜNDE durur;
/// videonun üstüne XAML OSD/buton konamaz.
/// </summary>
public sealed class MpvHost : HwndHost
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const uint CsDblClks = 0x0008;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmLButtonDown = 0x0201;
    private const string HostClassName = "StalkerPlayerMpvHost";

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private static readonly WndProcDelegate StaticWndProc = WndProc;
    private static readonly object ClassLock = new();
    private static bool _classRegistered;

    private IntPtr _childHwnd;
    private DispatcherTimer? _clickTimer;

    /// <summary>Child HWND oluşturulduğunda bir kez ateşlenir.</summary>
    public event Action<IntPtr>? HwndCreated;

    /// <summary>Video alanına çift tıklandığında ateşlenir.</summary>
    public event Action? DoubleClicked;

    /// <summary>Video alanına tek tıklandığında ateşlenir (çift tık değilse, sistem süresi kadar gecikmeyle).</summary>
    public event Action? Clicked;

    public IntPtr ChildHwnd => _childHwnd;

    protected override HandleRef BuildWindowCore(HandleRef handle)
    {
        EnsureWindowClass();

        _childHwnd = CreateWindowEx(
            0, HostClassName, null, WsChild | WsVisible,
            0, 0, 1, 1, handle.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        if (_childHwnd == IntPtr.Zero)
            throw new InvalidOperationException($"Child pencere oluşturulamadı (hata: {Marshal.GetLastWin32Error()}).");

        lock (Instances)
            Instances[_childHwnd] = new WeakReference<MpvHost>(this);

        HwndCreated?.Invoke(_childHwnd);
        return new HandleRef(this, _childHwnd);
    }

    protected override void DestroyWindowCore(HandleRef handle)
    {
        if (_clickTimer is not null)
        {
            _clickTimer.Stop();
            _clickTimer.Tick -= OnClickTimerTick;
            _clickTimer = null;
        }
        if (handle.Handle != IntPtr.Zero)
        {
            lock (Instances)
                Instances.Remove(handle.Handle);
            DestroyWindow(handle.Handle);
        }
        _childHwnd = IntPtr.Zero;
    }

    private static void EnsureWindowClass()
    {
        lock (ClassLock)
        {
            if (_classRegistered)
                return;

            var wc = new WndClassEx
            {
                cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
                style = CsDblClks,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticWndProc),
                hbrBackground = GetStockObject(4 /* BLACK_BRUSH */),
                lpszClassName = HostClassName,
            };

            if (RegisterClassEx(ref wc) == 0)
            {
                var error = Marshal.GetLastWin32Error();
                if (error != 1410 /* ERROR_CLASS_ALREADY_EXISTS */)
                    throw new InvalidOperationException($"Pencere sınıfı kaydedilemedi (hata: {error}).");
            }
            _classRegistered = true;
        }
    }

    private static IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmLButtonDblClk)
        {
            if (HwndSource.FromHwnd(GetParent(hwnd))?.RootVisual is not null)
                FindHost(hwnd)?.OnDoubleClicked();
            return IntPtr.Zero;
        }

        if (msg == WmLButtonDown)
        {
            // Tek tık olayı gecikmeli ateşlenir ki çift tıklama (WM_LBUTTONDBLCLK) onu iptal edebilsin.
            FindHost(hwnd)?.OnSingleClickPending();
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void OnSingleClickPending()
    {
        _clickTimer ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Math.Max(50, GetDoubleClickTime())),
        };
        _clickTimer.Tick -= OnClickTimerTick;
        _clickTimer.Tick += OnClickTimerTick;
        _clickTimer.Stop();
        _clickTimer.Start();
    }

    private void OnClickTimerTick(object? sender, EventArgs e)
    {
        _clickTimer?.Stop();
        Clicked?.Invoke();
    }

    private void OnDoubleClicked()
    {
        _clickTimer?.Stop();
        Dispatcher.BeginInvoke(() => DoubleClicked?.Invoke());
    }

    private static readonly Dictionary<IntPtr, WeakReference<MpvHost>> Instances = new();

    private static MpvHost? FindHost(IntPtr hwnd)
    {
        lock (Instances)
        {
            return Instances.TryGetValue(hwnd, out var wr) && wr.TryGetTarget(out var host)
                ? host
                : null;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx(ref WndClassEx lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(
        int exStyle, string className, string? windowName, int style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int objectType);
}
