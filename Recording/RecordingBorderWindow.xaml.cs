using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace TouShangLaiAirPlay.Recording
{
    /// <summary>
    /// Click-through topmost overlay that draws a red dashed frame around the active recording region.
    /// Excluded from screen capture (WDA_EXCLUDEFROMCAPTURE) so it guides the user without appearing in the MP4.
    /// </summary>
    public partial class RecordingBorderWindow : Window
    {
        private const int GWL_EXSTYLE = -20;
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

        private readonly CaptureRect _physicalRect;

        public RecordingBorderWindow(CaptureRect physicalRect)
        {
            InitializeComponent();
            _physicalRect = physicalRect;
            SourceInitialized += RecordingBorderWindow_SourceInitialized;
        }

        private void RecordingBorderWindow_SourceInitialized(object? sender, EventArgs e)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
                SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
                try { SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE); } catch { }
            }

            // Convert physical pixels to WPF DIPs using current DPI transform
            var source = PresentationSource.FromVisual(this);
            double scaleX = source?.CompositionTarget?.TransformFromDevice.M11 ?? 1.0;
            double scaleY = source?.CompositionTarget?.TransformFromDevice.M22 ?? 1.0;

            // Place the dashed border slightly outside the capture rect (4px pad)
            const int pad = 4;
            Left = (_physicalRect.X - pad) * scaleX;
            Top = (_physicalRect.Y - pad) * scaleY;
            Width = Math.Max(40, (_physicalRect.Width + pad * 2) * scaleX);
            Height = Math.Max(40, (_physicalRect.Height + pad * 2) * scaleY);
        }

        public void UpdateTimer(string elapsedText)
        {
            RecBadgeText.Text = $"● REC {elapsedText}";
        }
    }
}
