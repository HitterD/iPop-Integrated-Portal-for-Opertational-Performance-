using System.Runtime.InteropServices;
using CaptureSpike.Win32;

namespace CaptureSpike.Benchmark;

/// Lightweight Win32 animated test window placed on the target monitor so WGC/DXGI receives real 60+ fps updates.
internal sealed unsafe class MotionWindow : IDisposable
{
    private const uint WsPopup = 0x80000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsExTopmost = 0x00000008;
    private const uint WsExToolWindow = 0x00000080;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassExW
    {
        public uint cbSize, style;
        public delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint> lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public char* lpszMenuName, lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public int ptX, ptY; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int left, top, right, bottom; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(WndClassExW* lpWndClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern int DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern int PeekMessageW(Msg* lpMsg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern int TranslateMessage(Msg* lpMsg);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(Msg* lpMsg);
    [DllImport("user32.dll")] private static extern nint DefWindowProcW(nint hwnd, uint msg, nint w, nint l);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("user32.dll")] private static extern int FillRect(nint hdc, Rect* rc, nint hbr);
    [DllImport("user32.dll")] private static extern int SetCursorPos(int x, int y);
    [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] private static extern int DeleteObject(nint obj);
    [DllImport("kernel32.dll")] private static extern nint GetModuleHandleW(nint name);

    private readonly Thread _thread;
    private readonly object _lock = new();
    private volatile bool _stop;
    private PixelRect _bounds;
    private volatile bool _moveCursor;
    private readonly ManualResetEventSlim _ready = new();

    public MotionWindow(PixelRect initialBounds, bool moveCursor = false)
    {
        _bounds = initialBounds;
        _moveCursor = moveCursor;
        _thread = new Thread(RunLoop) { IsBackground = true, Name = "MotionWindow" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(3000);
    }

    public void MoveTo(PixelRect bounds, bool moveCursor = false)
    {
        lock (_lock) { _bounds = bounds; }
        _moveCursor = moveCursor;
    }

    private void RunLoop()
    {
        var inst = GetModuleHandleW(0);
        const string clsName = "CaptureSpikeMotionWnd";
        fixed (char* pCls = clsName)
        {
            WndClassExW wc = new()
            {
                cbSize = (uint)sizeof(WndClassExW),
                lpfnWndProc = &WndProc,
                hInstance = inst,
                lpszClassName = pCls,
            };
            _ = RegisterClassExW(&wc);
        }

        var b = _bounds;
        int w = Math.Min(640, b.Width / 2), h = Math.Min(360, b.Height / 2);
        var hwnd = CreateWindowExW(WsExTopmost | WsExToolWindow, clsName, "CaptureSpike Motion", WsPopup | WsVisible,
            b.Left + 80, b.Top + 80, w, h, 0, 0, inst, 0);
        var bgBrush = CreateSolidBrush(0x00221810);
        var barBrush = CreateSolidBrush(0x0044D030);
        _ready.Set();

        int tick = 0;
        var lastBounds = b;
        try
        {
            while (!_stop)
            {
                Msg m = default;
                while (PeekMessageW(&m, 0, 0, 0, 1) != 0)
                {
                    TranslateMessage(&m);
                    DispatchMessageW(&m);
                }

                PixelRect cur;
                lock (_lock) { cur = _bounds; }
                if (cur != lastBounds && hwnd != 0)
                {
                    DestroyWindow(hwnd);
                    w = Math.Min(640, cur.Width / 2); h = Math.Min(360, cur.Height / 2);
                    hwnd = CreateWindowExW(WsExTopmost | WsExToolWindow, clsName, "CaptureSpike Motion", WsPopup | WsVisible,
                        cur.Left + 80, cur.Top + 80, w, h, 0, 0, inst, 0);
                    lastBounds = cur;
                }

                if (hwnd != 0)
                {
                    var hdc = GetDC(hwnd);
                    if (hdc != 0)
                    {
                        Rect full = new() { left = 0, top = 0, right = w, bottom = h };
                        FillRect(hdc, &full, bgBrush);
                        int x = (tick * 11) % Math.Max(1, w - 80);
                        Rect bar = new() { left = x, top = 20, right = x + 80, bottom = h - 20 };
                        FillRect(hdc, &bar, barBrush);
                        ReleaseDC(hwnd, hdc);
                    }
                }
                if (_moveCursor)
                {
                    int cx = cur.Left + 120 + (tick * 7) % Math.Max(1, w - 40);
                    int cy = cur.Top + 120 + (tick * 3) % Math.Max(1, h - 40);
                    SetCursorPos(cx, cy);
                }
                tick++;
                Thread.Sleep(8); // ~120 Hz visual change
            }
        }
        finally
        {
            if (hwnd != 0) DestroyWindow(hwnd);
            DeleteObject(bgBrush);
            DeleteObject(barBrush);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint WndProc(nint hwnd, uint msg, nint w, nint l) => DefWindowProcW(hwnd, msg, w, l);

    public void Dispose()
    {
        _stop = true;
        _thread.Join(2000);
    }
}
