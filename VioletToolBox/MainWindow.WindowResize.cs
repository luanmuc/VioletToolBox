using System;
using System.Windows;
using System.Windows.Interop;

namespace WpfApp1
{
    /// <summary>
    /// 无边框窗口在 AllowsTransparency=True 时，透明圆角处的鼠标事件可能被系统穿透，
    /// 导致仅靠 WPF Thumb 无法从窗口边缘拖动缩放。这里通过 WM_NCHITTEST 把边缘/四角
    /// 交给 Windows 原生缩放循环，确保鼠标移到窗口边缘就能看到缩放光标并拖动。
    /// </summary>
    public partial class MainWindow
    {
        private const int WmNcHitTest = 0x0084;
        private const int HtLeft = 10;
        private const int HtRight = 11;
        private const int HtTop = 12;
        private const int HtTopLeft = 13;
        private const int HtTopRight = 14;
        private const int HtBottom = 15;
        private const int HtBottomLeft = 16;
        private const int HtBottomRight = 17;
        private const double NativeResizeEdge = 8.0;
        private const double NativeResizeCorner = 18.0;

        private HwndSource? _resizeHwndSource;

        private void InitializeNativeWindowResize()
        {
            this.SourceInitialized += MainWindow_SourceInitialized;
            this.Closed += MainWindow_ClosedForNativeResize;
        }

        private void MainWindow_SourceInitialized(object? sender, EventArgs e)
        {
            _resizeHwndSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            _resizeHwndSource?.AddHook(MainWindow_WndProc);
        }

        private void MainWindow_ClosedForNativeResize(object? sender, EventArgs e)
        {
            _resizeHwndSource?.RemoveHook(MainWindow_WndProc);
            _resizeHwndSource = null;
        }

        private IntPtr MainWindow_WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg != WmNcHitTest)
            {
                return IntPtr.Zero;
            }

            // 自定义全屏填充状态或系统最大化时不从边缘缩放，先还原窗口再拖。
            if (_isFillMaximized || WindowState != WindowState.Normal)
            {
                return IntPtr.Zero;
            }

            long lp = lParam.ToInt64();
            int screenX = unchecked((short)(lp & 0xFFFF));
            int screenY = unchecked((short)((lp >> 16) & 0xFFFF));

            System.Windows.Point clientPoint;
            try
            {
                clientPoint = PointFromScreen(new System.Windows.Point(screenX, screenY));
            }
            catch
            {
                return IntPtr.Zero;
            }

            double width = ActualWidth;
            double height = ActualHeight;
            if (width <= 0 || height <= 0)
            {
                return IntPtr.Zero;
            }

            // 只处理窗口范围内或紧邻边缘的位置，内部继续交给 WPF 控件。
            if (clientPoint.X < -NativeResizeEdge || clientPoint.X > width + NativeResizeEdge ||
                clientPoint.Y < -NativeResizeEdge || clientPoint.Y > height + NativeResizeEdge)
            {
                return IntPtr.Zero;
            }

            bool nearLeft = clientPoint.X <= NativeResizeEdge;
            bool nearRight = clientPoint.X >= width - NativeResizeEdge;
            bool nearTop = clientPoint.Y <= NativeResizeEdge;
            bool nearBottom = clientPoint.Y >= height - NativeResizeEdge;

            // 四角给更大的热区，避免圆角位置不好拖。
            bool inLeftCornerX = clientPoint.X <= NativeResizeCorner;
            bool inRightCornerX = clientPoint.X >= width - NativeResizeCorner;
            bool inTopCornerY = clientPoint.Y <= NativeResizeCorner;
            bool inBottomCornerY = clientPoint.Y >= height - NativeResizeCorner;

            int hit = 0;

            if ((inLeftCornerX && inTopCornerY) || (nearLeft && nearTop))
            {
                hit = HtTopLeft;
            }
            else if ((inRightCornerX && inTopCornerY) || (nearRight && nearTop))
            {
                hit = HtTopRight;
            }
            else if ((inLeftCornerX && inBottomCornerY) || (nearLeft && nearBottom))
            {
                hit = HtBottomLeft;
            }
            else if ((inRightCornerX && inBottomCornerY) || (nearRight && nearBottom))
            {
                hit = HtBottomRight;
            }
            else if (nearLeft)
            {
                hit = HtLeft;
            }
            else if (nearRight)
            {
                hit = HtRight;
            }
            else if (nearTop)
            {
                hit = HtTop;
            }
            else if (nearBottom)
            {
                hit = HtBottom;
            }

            if (hit == 0)
            {
                return IntPtr.Zero;
            }

            handled = true;
            return new IntPtr(hit);
        }
    }
}