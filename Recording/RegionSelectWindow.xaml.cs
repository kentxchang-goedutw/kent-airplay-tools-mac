using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace TouShangLaiAirPlay.Recording
{
    public partial class RegionSelectWindow : Window
    {
        private bool _dragging;
        private Point _startDip;

        public CaptureRect? SelectedPhysicalRect { get; private set; }

        public RegionSelectWindow()
        {
            InitializeComponent();
            Left = SystemParameters.VirtualScreenLeft;
            Top = SystemParameters.VirtualScreenTop;
            Width = SystemParameters.VirtualScreenWidth;
            Height = SystemParameters.VirtualScreenHeight;
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            Activate();
            OverlayCanvas.Focus();
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                CancelAndClose();
            }
        }

        private void OverlayCanvas_MouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            CancelAndClose();
        }

        private void CancelAndClose()
        {
            if (_dragging)
            {
                _dragging = false;
                OverlayCanvas.ReleaseMouseCapture();
            }
            SelectedPhysicalRect = null;
            DialogResult = false;
            Close();
        }

        private void OverlayCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _dragging = true;
            _startDip = e.GetPosition(OverlayCanvas);
            Canvas.SetLeft(SelectionBox, _startDip.X);
            Canvas.SetTop(SelectionBox, _startDip.Y);
            SelectionBox.Width = 0;
            SelectionBox.Height = 0;
            SelectionBox.Visibility = Visibility.Visible;
            SizeBadge.Visibility = Visibility.Visible;
            OverlayCanvas.CaptureMouse();
            e.Handled = true;
        }

        private void OverlayCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_dragging) return;
            Point cur = e.GetPosition(OverlayCanvas);
            double x = Math.Min(_startDip.X, cur.X);
            double y = Math.Min(_startDip.Y, cur.Y);
            double w = Math.Abs(cur.X - _startDip.X);
            double h = Math.Abs(cur.Y - _startDip.Y);

            Canvas.SetLeft(SelectionBox, x);
            Canvas.SetTop(SelectionBox, y);
            SelectionBox.Width = w;
            SelectionBox.Height = h;

            var p1 = OverlayCanvas.PointToScreen(new Point(x, y));
            var p2 = OverlayCanvas.PointToScreen(new Point(x + w, y + h));
            int pw = Math.Max(0, (int)Math.Round(p2.X - p1.X));
            int ph = Math.Max(0, (int)Math.Round(p2.Y - p1.Y));

            SizeBadgeText.Text = $"{pw} × {ph}";
            Canvas.SetLeft(SizeBadge, x);
            Canvas.SetTop(SizeBadge, Math.Max(4, y - 28));
            e.Handled = true;
        }

        private void OverlayCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_dragging) return;
            _dragging = false;
            OverlayCanvas.ReleaseMouseCapture();

            Point cur = e.GetPosition(OverlayCanvas);
            double x = Math.Min(_startDip.X, cur.X);
            double y = Math.Min(_startDip.Y, cur.Y);
            double w = Math.Abs(cur.X - _startDip.X);
            double h = Math.Abs(cur.Y - _startDip.Y);

            var p1 = OverlayCanvas.PointToScreen(new Point(x, y));
            var p2 = OverlayCanvas.PointToScreen(new Point(x + w, y + h));
            int pw = (int)Math.Round(p2.X - p1.X);
            int ph = (int)Math.Round(p2.Y - p1.Y);

            if (pw >= 64 && ph >= 64)
            {
                SelectedPhysicalRect = new CaptureRect
                {
                    X = (int)Math.Round(p1.X),
                    Y = (int)Math.Round(p1.Y),
                    Width = pw,
                    Height = ph
                };
                DialogResult = true;
            }
            else
            {
                SelectedPhysicalRect = null;
                DialogResult = false;
            }
            Close();
        }
    }
}
