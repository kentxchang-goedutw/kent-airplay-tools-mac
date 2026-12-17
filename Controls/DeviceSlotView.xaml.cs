using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TouShangLaiAirPlay.Video;

namespace TouShangLaiAirPlay.Controls
{
    public partial class DeviceSlotView : UserControl
    {
        // 4 Macaron Pastel Themes: Sky Blue, Lavender, Mint, Peach
        private static readonly Color[] SlotBorderColors =
        {
            Color.FromRgb(137, 207, 240), // Macaron Sky
            Color.FromRgb(195, 166, 255), // Macaron Lavender
            Color.FromRgb(128, 222, 196), // Macaron Mint
            Color.FromRgb(255, 182, 149)  // Macaron Peach
        };

        private static readonly Color[] SlotBadgeBgColors =
        {
            Color.FromRgb(234, 246, 253), // Soft Sky
            Color.FromRgb(243, 238, 255), // Soft Lavender
            Color.FromRgb(233, 250, 244), // Soft Mint
            Color.FromRgb(255, 241, 234)  // Soft Peach
        };

        private static readonly Color[] SlotTextColors =
        {
            Color.FromRgb(42, 111, 151),  // Deep Sky
            Color.FromRgb(94, 67, 150),   // Deep Lavender
            Color.FromRgb(30, 117, 94),   // Deep Mint
            Color.FromRgb(158, 75, 36)    // Deep Peach
        };

        private MediaFoundationH264Decoder? _decoder;
        private WriteableBitmap? _bitmap;
        private readonly object _decoderLock = new();
        private int _slotIndex;
        private bool _isConnected;
        private bool _isMaximized;
        private bool _isFullscreen;
        private bool _stretchFill;
        private bool _isMuted;
        private int _rotationAngle;
        private string _deviceName = string.Empty;

        private int _fpsFrameCount;
        private readonly Stopwatch _fpsWatch = Stopwatch.StartNew();
        private double _currentFps;

        public event EventHandler<int>? MaximizeRequested;
        public event EventHandler<int>? DisconnectRequested;
        public event EventHandler<(int SlotIndex, bool Muted)>? MuteToggled;
        public event EventHandler? StretchToggleRequested;
        public event EventHandler? FullscreenToggleRequested;

        public int SlotIndex
        {
            get => _slotIndex;
            set
            {
                _slotIndex = value;
                int idx = Math.Clamp(value, 0, 3);
                var borderBrush = new SolidColorBrush(SlotBorderColors[idx]);
                var badgeBg = new SolidColorBrush(SlotBadgeBgColors[idx]);
                var textBrush = new SolidColorBrush(SlotTextColors[idx]);

                IdleBadgeCircle.Background = badgeBg;
                IdleBadgeCircle.BorderBrush = borderBrush;
                IdleSlotNumberText.Text = (value + 1).ToString();
                IdleSlotNumberText.Foreground = textBrush;
                IdleTitleText.Text = $"等待裝置 {value + 1} 連線";

                SlotBadge.Background = badgeBg;
                SlotLabelText.Text = $"裝置 {value + 1}";
                SlotLabelText.Foreground = textBrush;
            }
        }

        public bool IsConnected => _isConnected;

        public DeviceSlotView()
        {
            InitializeComponent();
        }

        public void SetStretchFill(bool stretchFill)
        {
            _stretchFill = stretchFill;
            VideoImage.Stretch = stretchFill ? Stretch.Fill : Stretch.Uniform;
            VideoImage.HorizontalAlignment = stretchFill ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
            VideoImage.VerticalAlignment = stretchFill ? VerticalAlignment.Stretch : VerticalAlignment.Center;
        }

        public void SetFullscreenMode(bool isFullscreen)
        {
            _isFullscreen = isFullscreen;
            TopOverlay.Visibility = isFullscreen ? Visibility.Collapsed : Visibility.Visible;
            RootBorder.CornerRadius = isFullscreen ? new CornerRadius(0) : new CornerRadius(16);
            RootBorder.BorderThickness = isFullscreen ? new Thickness(0) : new Thickness(2);
            RootBorder.Background = isFullscreen
                ? Brushes.Black
                : (_isConnected && VideoImage.Visibility == Visibility.Visible
                    ? new SolidColorBrush(Color.FromRgb(24, 22, 30))
                    : new SolidColorBrush(Color.FromRgb(255, 253, 251)));
            Background = isFullscreen ? Brushes.Black : Brushes.Transparent;
        }

        public void SetMaximizedState(bool isMaximized)
        {
            _isMaximized = isMaximized;
            MaximizeBtn.Content = isMaximized ? "⊞ 四分割" : "⛶ 最大化";
            MaximizeBtn.ToolTip = isMaximized ? "返回四分割檢視（或雙擊畫面）" : "最大化此裝置畫面（或雙擊畫面）";
        }

        public void SetConnected(string deviceName, string clientIp)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _isConnected = true;
                _deviceName = string.IsNullOrWhiteSpace(deviceName) ? clientIp : deviceName;
                int idx = Math.Clamp(_slotIndex, 0, 3);
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(77, 201, 162));
                if (!_isFullscreen)
                {
                    RootBorder.BorderBrush = new SolidColorBrush(SlotBorderColors[idx]);
                }
                DeviceNameText.Text = _deviceName;
                StatsText.Text = "連線中…";
                DisconnectBtn.Visibility = Visibility.Visible;
                IdleTitleText.Text = $"{_deviceName} 已連線，等待畫面…";

                // Restore remembered rotation for this device (e.g. old iPad iOS 16)
                ApplyRotation(AppSettings.Current.GetRotation(_deviceName), save: false);
            });
        }

        public void SetStatus(string status)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!_isConnected) return;
                if (VideoImage.Visibility != Visibility.Visible)
                {
                    StatsText.Text = status;
                    IdleTitleText.Text = $"{_deviceName}：{status}";
                }
            });
        }

        public void SetDisconnected()
        {
            lock (_decoderLock)
            {
                _decoder?.Dispose();
                _decoder = null;
            }

            Dispatcher.BeginInvoke(() =>
            {
                _isConnected = false;
                _deviceName = string.Empty;
                _bitmap = null;
                VideoImage.Source = null;
                VideoImage.Visibility = Visibility.Collapsed;
                IdlePanel.Visibility = Visibility.Visible;
                IdleTitleText.Text = $"等待裝置 {_slotIndex + 1} 連線";
                StatusDot.Fill = new SolidColorBrush(Color.FromRgb(208, 196, 216));
                if (!_isFullscreen)
                {
                    RootBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(234, 220, 232));
                    RootBorder.Background = new SolidColorBrush(Color.FromRgb(255, 253, 251));
                }
                DeviceNameText.Text = "尚未連線";
                StatsText.Text = string.Empty;
                DisconnectBtn.Visibility = Visibility.Collapsed;
                ApplyRotation(0, save: false);
            });
        }

        public void ApplyRotation(int degrees, bool save = true)
        {
            _rotationAngle = ((degrees % 360) + 360) % 360;
            VideoRotate.Angle = _rotationAngle;
            RotateBtn.Content = _rotationAngle == 0 ? "⟳ 旋轉" : $"⟳ {_rotationAngle}°";
            if (save && _isConnected && !string.IsNullOrWhiteSpace(_deviceName))
            {
                AppSettings.Current.SetRotation(_deviceName, _rotationAngle);
            }
        }

        public void PushH264Frame(byte[] annexBData, bool spsPpsChanged, int width = 0, int height = 0)
        {
            DecodedVideoFrame? decoded;
            lock (_decoderLock)
            {
                if (_decoder == null || spsPpsChanged)
                {
                    // Recreate MFT decoder on SPS/PPS change (e.g. iPad rotated 90° between portrait/landscape)
                    // so Windows Media Foundation cleanly adapts to the new frame dimensions immediately.
                    try { _decoder?.Dispose(); } catch { }
                    _decoder = new MediaFoundationH264Decoder(
                        width > 16 ? width : 1920,
                        height > 16 ? height : 1080);
                }

                try
                {
                    decoded = _decoder.Decode(annexBData);
                }
                catch
                {
                    try { _decoder.Dispose(); } catch { }
                    _decoder = new MediaFoundationH264Decoder(
                        width > 16 ? width : 1920,
                        height > 16 ? height : 1080);
                    try { decoded = _decoder.Decode(annexBData); }
                    catch { decoded = null; }
                }
            }

            if (decoded == null) return;

            _fpsFrameCount++;
            if (_fpsWatch.ElapsedMilliseconds >= 1000)
            {
                _currentFps = _fpsFrameCount * 1000.0 / _fpsWatch.ElapsedMilliseconds;
                _fpsFrameCount = 0;
                _fpsWatch.Restart();
            }

            double fpsSnapshot = _currentFps;
            Dispatcher.BeginInvoke(() => RenderDecodedFrame(decoded, fpsSnapshot));
        }

        private void RenderDecodedFrame(DecodedVideoFrame frame, double fps)
        {
            if (!_isConnected) return;

            if (_bitmap == null || _bitmap.PixelWidth != frame.Width || _bitmap.PixelHeight != frame.Height)
            {
                _bitmap = new WriteableBitmap(frame.Width, frame.Height, 96, 96, PixelFormats.Bgra32, null);
                VideoImage.Source = _bitmap;
            }

            _bitmap.WritePixels(
                new Int32Rect(0, 0, frame.Width, frame.Height),
                frame.BgraPixels,
                frame.Stride,
                0);

            if (VideoImage.Visibility != Visibility.Visible)
            {
                VideoImage.Visibility = Visibility.Visible;
                IdlePanel.Visibility = Visibility.Collapsed;
                if (!_isFullscreen)
                {
                    RootBorder.Background = new SolidColorBrush(Color.FromRgb(24, 22, 30));
                }
            }

            StatsText.Text = fps > 0
                ? $"{frame.Width}×{frame.Height} · {fps:F0} FPS"
                : $"{frame.Width}×{frame.Height}";
        }

        private void MuteBtn_Click(object sender, RoutedEventArgs e)
        {
            _isMuted = !_isMuted;
            MuteBtn.Content = _isMuted ? "🔇" : "🔊";
            MuteBtn.ToolTip = _isMuted ? "已靜音（點此恢復聲音）" : "開啟或靜音此裝置的聲音";
            MuteToggled?.Invoke(this, (_slotIndex, _isMuted));
        }

        private void RotateBtn_Click(object sender, RoutedEventArgs e)
        {
            ApplyRotation(_rotationAngle + 90, save: true);
        }

        private void MenuRotateReset_Click(object sender, RoutedEventArgs e)
        {
            ApplyRotation(0, save: true);
        }

        private void MaximizeBtn_Click(object sender, RoutedEventArgs e)
        {
            MaximizeRequested?.Invoke(this, _slotIndex);
        }

        private void DisconnectBtn_Click(object sender, RoutedEventArgs e)
        {
            DisconnectRequested?.Invoke(this, _slotIndex);
        }

        private void MenuStretch_Click(object sender, RoutedEventArgs e)
        {
            StretchToggleRequested?.Invoke(this, EventArgs.Empty);
        }

        private void MenuFullscreen_Click(object sender, RoutedEventArgs e)
        {
            FullscreenToggleRequested?.Invoke(this, EventArgs.Empty);
        }

        private void SlotMenu_Opened(object sender, RoutedEventArgs e)
        {
            MenuMaximize.Header = _isMaximized ? "⊞ 返回四分割" : "⛶ 最大化此畫面";
            MenuRotate.Header = _rotationAngle == 0
                ? "⟳ 順時針旋轉 90°"
                : $"⟳ 順時針旋轉 90°（目前 {_rotationAngle}°）";
            MenuRotateReset.IsEnabled = _rotationAngle != 0;
            MenuStretch.IsChecked = _stretchFill;
            MenuMute.IsChecked = _isMuted;
            MenuFullscreen.Header = _isFullscreen ? "❐ 退出全螢幕 (Esc)" : "⛶ 全螢幕 (F11)";
            MenuDisconnect.IsEnabled = _isConnected;
        }

        private void RootBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                MaximizeRequested?.Invoke(this, _slotIndex);
            }
        }

        public void DisposeDecoder()
        {
            lock (_decoderLock)
            {
                _decoder?.Dispose();
                _decoder = null;
            }
        }
    }
}
