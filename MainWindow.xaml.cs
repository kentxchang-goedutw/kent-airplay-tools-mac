using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;
using System.Windows.Shapes;
using System.Windows.Threading;
using TouShangLaiAirPlay.AirPlay;
using TouShangLaiAirPlay.Controls;
using TouShangLaiAirPlay.Recording;

namespace TouShangLaiAirPlay
{
    public partial class MainWindow : Window
    {
        private enum LayoutMode { Auto, Quad, Single }
        private enum DrawToolMode { Pointer, Pen, Highlighter, Eraser }
        private enum RecordTargetMode { App, Slot, Region }

        private readonly AirPlayServer _server;
        private readonly DeviceSlotView[] _slotViews;
        private readonly Button[] _slotButtons;
        private readonly Button[] _colorButtons;
        private readonly Button[] _sizeButtons;
        private readonly Button[] _recSlotButtons;
        private readonly Stack<Stroke> _undoStack = new();
        private LayoutMode _layoutMode = LayoutMode.Auto;
        private DrawToolMode _drawMode = DrawToolMode.Pointer;
        private RecordTargetMode _recMode = RecordTargetMode.App;
        private int _recSlotIndex;
        private bool _recIncludeAudio = true;
        private Mp4ScreenRecorder? _recorder;
        private RecordingBorderWindow? _recBorderWindow;
        private readonly DispatcherTimer _recTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
        private static readonly string RecordingsDir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            "投上來AirPlay錄影");
        private Color _drawColor = Color.FromRgb(255, 77, 109); // Strawberry Red default
        private double _drawThickness = 6.0;
        private int _maximizedSlot = -1; // valid when _layoutMode == LayoutMode.Single
        private bool _isFullscreen;
        private bool _stretchFill;
        private WindowState _prevWindowState;
        private WindowStyle _prevWindowStyle;

        public MainWindow()
        {
            InitializeComponent();

            _slotViews = new[] { Slot0, Slot1, Slot2, Slot3 };
            _slotButtons = new[] { Slot1Btn, Slot2Btn, Slot3Btn, Slot4Btn };
            _colorButtons = new[] { ColorRedBtn, ColorOrangeBtn, ColorYellowBtn, ColorGreenBtn, ColorBlueBtn, ColorWhiteBtn };
            _sizeButtons = new[] { SizeThinBtn, SizeMedBtn, SizeThickBtn };
            _recSlotButtons = new[] { RecSlot1Btn, RecSlot2Btn, RecSlot3Btn, RecSlot4Btn };
            _recTimer.Tick += RecTimer_Tick;
            ApplyDrawingAttributes();
            UpdateDrawingToolbarUi();
            UpdateRecordingToolbarUi();

            for (int i = 0; i < _slotViews.Length; i++)
            {
                _slotViews[i].SlotIndex = i;
                _slotViews[i].MaximizeRequested += SlotView_MaximizeRequested;
                _slotViews[i].DisconnectRequested += SlotView_DisconnectRequested;
                _slotViews[i].MuteToggled += (_, e) => _server.SetSlotMuted(e.SlotIndex, e.Muted);
                _slotViews[i].StretchToggleRequested += (_, _) => ToggleStretchFill();
                _slotViews[i].FullscreenToggleRequested += (_, _) => ToggleFullscreen();
            }

            _stretchFill = AppSettings.Current.StretchFill;
            ApplyStretchFill();

            string defaultName = $"投上來-{Environment.MachineName}";
            if (defaultName.Length > 24) defaultName = "投上來 AirPlay";
            ServerNameBox.Text = defaultName;

            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(LogFilePath)!);
                System.IO.File.WriteAllText(LogFilePath, $"=== 投上來 AirPlay 記錄 {DateTime.Now} ==={Environment.NewLine}");
            }
            catch { }

            _server = new AirPlayServer(defaultName);
            _server.SlotConnected += Server_SlotConnected;
            _server.SlotDisconnected += Server_SlotDisconnected;
            _server.SlotStatusChanged += Server_SlotStatusChanged;
            _server.H264FrameReceived += Server_H264FrameReceived;
            _server.LogMessage += Server_LogMessage;

            StartAirPlayServer();
            ApplyLayout();
            UpdateConnectedSummary();
        }

        private void StartAirPlayServer()
        {
            try
            {
                _server.Start();
                var ips = AirPlayServer.GetLocalIPv4Addresses();
                string ipText = ips.Count > 0 ? string.Join(" / ", ips.Take(2)) : "未偵測到區網 IP";
                NetworkInfoText.Text = $"運作中 · 區網 IP：{ipText}";
                ServiceDot.Fill = new SolidColorBrush(Color.FromRgb(34, 197, 94));
            }
            catch (Exception ex)
            {
                ServiceDot.Fill = new SolidColorBrush(Color.FromRgb(239, 68, 68));
                NetworkInfoText.Text = $"啟動失敗：{ex.Message}";
                MessageBox.Show(
                    $"無法啟動 AirPlay 接收服務（請確認連接埠 5000 / 7000 未被其他程式佔用）：\n\n{ex.Message}",
                    "投上來 AirPlay",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
        }

        private void Server_SlotConnected(object? sender, SlotConnectedEventArgs e)
        {
            if (e.SlotIndex < 0 || e.SlotIndex >= _slotViews.Length) return;
            _slotViews[e.SlotIndex].SetConnected(e.DeviceName, e.ClientIp);
            Dispatcher.BeginInvoke(() =>
            {
                UpdateConnectedSummary();
                if (_layoutMode == LayoutMode.Auto)
                {
                    ApplyLayout();
                }
            });
        }

        private void Server_SlotDisconnected(object? sender, int slotIndex)
        {
            if (slotIndex < 0 || slotIndex >= _slotViews.Length) return;
            _slotViews[slotIndex].SetDisconnected();
            Dispatcher.BeginInvoke(() =>
            {
                if (_layoutMode == LayoutMode.Single && _maximizedSlot == slotIndex)
                {
                    _layoutMode = LayoutMode.Auto;
                    _maximizedSlot = -1;
                }
                UpdateConnectedSummary();
                ApplyLayout();
            });
        }

        private void Server_SlotStatusChanged(object? sender, (int SlotIndex, string Status) e)
        {
            if (e.SlotIndex < 0 || e.SlotIndex >= _slotViews.Length) return;
            _slotViews[e.SlotIndex].SetStatus(e.Status);
        }

        private void Server_H264FrameReceived(object? sender, H264FrameEventArgs e)
        {
            if (e.SlotIndex < 0 || e.SlotIndex >= _slotViews.Length) return;
            _slotViews[e.SlotIndex].PushH264Frame(e.AnnexBData, e.IsSpsPpsChanged, e.Width, e.Height);
        }

        private void Server_LogMessage(object? sender, string msg)
        {
            Debug.WriteLine($"[AirPlay] {msg}");
            try
            {
                lock (_logLock)
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(LogFilePath)!);
                    System.IO.File.AppendAllText(LogFilePath, $"{DateTime.Now:HH:mm:ss.fff} {msg}{Environment.NewLine}");
                }
            }
            catch { }
        }

        private static readonly object _logLock = new();
        public static readonly string LogFilePath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TouShangLaiAirPlay", "airplay.log");

        private void OpenLogBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!System.IO.File.Exists(LogFilePath))
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(LogFilePath)!);
                    System.IO.File.WriteAllText(LogFilePath, "");
                }
                Process.Start(new ProcessStartInfo("notepad.exe", $"\"{LogFilePath}\"") { UseShellExecute = true });
            }
            catch { }
        }

        private void UpdateConnectedSummary()
        {
            int count = 0;
            for (int i = 0; i < _slotViews.Length; i++)
            {
                bool active = _slotViews[i].IsConnected;
                if (active) count++;
                _slotButtons[i].Foreground = active
                    ? new SolidColorBrush(Color.FromRgb(30, 128, 102))
                    : new SolidColorBrush(Color.FromRgb(125, 112, 138));
                _slotButtons[i].Content = active ? $"● {i + 1}" : $"○ {i + 1}";
            }
            StatusFooterText.Text = $"已連線：{count} / 4";
        }

        private void ApplyLayout()
        {
            var normalStyle = (Style)FindResource("ToolbarButton");
            var accentStyle = (Style)FindResource("AccentButton");

            AutoViewBtn.Style = _layoutMode == LayoutMode.Auto ? accentStyle : normalStyle;
            QuadViewBtn.Style = _layoutMode == LayoutMode.Quad ? accentStyle : normalStyle;
            for (int i = 0; i < _slotButtons.Length; i++)
            {
                bool isSelected = _layoutMode == LayoutMode.Single && _maximizedSlot == i;
                _slotButtons[i].Style = isSelected ? accentStyle : normalStyle;
                if (isSelected)
                {
                    _slotButtons[i].Foreground = Brushes.White;
                }
                else
                {
                    _slotButtons[i].Foreground = _slotViews[i].IsConnected
                        ? new SolidColorBrush(Color.FromRgb(30, 128, 102))
                        : new SolidColorBrush(Color.FromRgb(125, 112, 138));
                }
            }

            if (_layoutMode == LayoutMode.Single && _maximizedSlot >= 0 && _maximizedSlot < 4)
            {
                ShowSingleSlot(_maximizedSlot, isExplicitMaximize: true);
                return;
            }

            if (_layoutMode == LayoutMode.Quad)
            {
                ShowQuadSlots();
                return;
            }

            // LayoutMode.Auto:
            // 0 connected -> 1 full waiting screen (slot 0)
            // 1 connected -> 1 full screen (that connected device)
            // 2 connected -> 2 side-by-side (left / right)
            // 3 or 4 connected -> 2x2 quad grid
            var activeIndices = Enumerable.Range(0, 4).Where(i => _slotViews[i].IsConnected).ToList();
            if (activeIndices.Count == 0)
            {
                ShowSingleSlot(0, isExplicitMaximize: false);
            }
            else if (activeIndices.Count == 1)
            {
                ShowSingleSlot(activeIndices[0], isExplicitMaximize: false);
            }
            else if (activeIndices.Count == 2)
            {
                ShowSideBySideSlots(activeIndices[0], activeIndices[1]);
            }
            else
            {
                ShowQuadSlots();
            }
        }

        private void ShowSingleSlot(int index, bool isExplicitMaximize)
        {
            for (int i = 0; i < 4; i++)
            {
                var v = _slotViews[i];
                if (i == index)
                {
                    Grid.SetRow(v, 0);
                    Grid.SetColumn(v, 0);
                    Grid.SetRowSpan(v, 2);
                    Grid.SetColumnSpan(v, 2);
                    v.Visibility = Visibility.Visible;
                    v.SetMaximizedState(isExplicitMaximize);
                }
                else
                {
                    v.Visibility = Visibility.Collapsed;
                    v.SetMaximizedState(false);
                }
            }
        }

        private void ShowSideBySideSlots(int leftIndex, int rightIndex)
        {
            for (int i = 0; i < 4; i++)
            {
                var v = _slotViews[i];
                if (i == leftIndex)
                {
                    Grid.SetRow(v, 0);
                    Grid.SetColumn(v, 0);
                    Grid.SetRowSpan(v, 2);
                    Grid.SetColumnSpan(v, 1);
                    v.Visibility = Visibility.Visible;
                    v.SetMaximizedState(false);
                }
                else if (i == rightIndex)
                {
                    Grid.SetRow(v, 0);
                    Grid.SetColumn(v, 1);
                    Grid.SetRowSpan(v, 2);
                    Grid.SetColumnSpan(v, 1);
                    v.Visibility = Visibility.Visible;
                    v.SetMaximizedState(false);
                }
                else
                {
                    v.Visibility = Visibility.Collapsed;
                    v.SetMaximizedState(false);
                }
            }
        }

        private void ShowQuadSlots()
        {
            for (int i = 0; i < 4; i++)
            {
                var v = _slotViews[i];
                Grid.SetRow(v, i / 2);
                Grid.SetColumn(v, i % 2);
                Grid.SetRowSpan(v, 1);
                Grid.SetColumnSpan(v, 1);
                v.Visibility = Visibility.Visible;
                v.SetMaximizedState(false);
            }
        }

        private void SlotView_MaximizeRequested(object? sender, int slotIndex)
        {
            if (_layoutMode == LayoutMode.Single && _maximizedSlot == slotIndex)
            {
                _layoutMode = LayoutMode.Auto;
                _maximizedSlot = -1;
            }
            else
            {
                _layoutMode = LayoutMode.Single;
                _maximizedSlot = slotIndex;
            }
            ApplyLayout();
        }

        private void SlotView_DisconnectRequested(object? sender, int slotIndex)
        {
            _server.DisconnectSlot(slotIndex);
        }

        private void AutoViewBtn_Click(object sender, RoutedEventArgs e)
        {
            _layoutMode = LayoutMode.Auto;
            _maximizedSlot = -1;
            ApplyLayout();
        }

        private void QuadViewBtn_Click(object sender, RoutedEventArgs e)
        {
            _layoutMode = LayoutMode.Quad;
            _maximizedSlot = -1;
            ApplyLayout();
        }

        private void SlotSelectBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int slotIdx))
            {
                _layoutMode = LayoutMode.Single;
                _maximizedSlot = slotIdx;
                ApplyLayout();
            }
        }

        private void ApplyNameBtn_Click(object sender, RoutedEventArgs e)
        {
            string newName = ServerNameBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(newName))
            {
                MessageBox.Show("請輸入有效的接收名稱。", "投上來 AirPlay", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            try
            {
                _server.RestartWithName(newName);
                var ips = AirPlayServer.GetLocalIPv4Addresses();
                string ipText = ips.Count > 0 ? string.Join(" / ", ips.Take(2)) : "未偵測到區網 IP";
                NetworkInfoText.Text = $"運作中 · 區網 IP：{ipText}";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"重新套用名稱失敗：{ex.Message}", "投上來 AirPlay", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void FirewallBtn_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "";
                string args = $"/c netsh advfirewall firewall delete rule name=\"TouShangLaiAirPlay\" >nul 2>&1 & " +
                              $"netsh advfirewall firewall add rule name=\"TouShangLaiAirPlay\" dir=in action=allow program=\"{exePath}\" enable=yes profile=any & " +
                              $"netsh advfirewall firewall add rule name=\"TouShangLaiAirPlay\" dir=in action=allow protocol=UDP localport=5353,7011,7201-7204,7211-7214 enable=yes profile=any & " +
                              $"netsh advfirewall firewall add rule name=\"TouShangLaiAirPlay\" dir=in action=allow protocol=TCP localport=5000,7000,7101-7104 enable=yes profile=any";

                var psi = new ProcessStartInfo("cmd.exe", args)
                {
                    Verb = "runas",
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                var proc = Process.Start(psi);
                proc?.WaitForExit(5000);
                MessageBox.Show(
                    "已新增 Windows 防火牆放行規則！\n請確認電腦與 iPhone/iPad 連線至同一個 Wi-Fi 區網。",
                    "防火牆設定完成",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"未能自動套用防火牆規則（可能已取消管理員授權）：\n{ex.Message}",
                    "投上來 AirPlay",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }

        private void StretchBtn_Click(object sender, RoutedEventArgs e)
        {
            ToggleStretchFill();
        }

        private void ToggleStretchFill()
        {
            _stretchFill = !_stretchFill;
            AppSettings.Current.StretchFill = _stretchFill;
            AppSettings.Current.Save();
            ApplyStretchFill();
        }

        private void ApplyStretchFill()
        {
            var normalStyle = (Style)FindResource("ToolbarButton");
            var accentStyle = (Style)FindResource("AccentButton");
            StretchBtn.Style = _stretchFill ? accentStyle : normalStyle;
            StretchBtn.Content = _stretchFill ? "↔ 已拉伸" : "↔ 拉伸";
            foreach (var v in _slotViews)
            {
                v.SetStretchFill(_stretchFill);
            }
        }

        private void FullscreenBtn_Click(object sender, RoutedEventArgs e)
        {
            ToggleFullscreen();
        }

        private void ToggleFullscreen()
        {
            if (!_isFullscreen)
            {
                _prevWindowState = WindowState;
                _prevWindowStyle = WindowStyle;
                TopBar.Visibility = Visibility.Collapsed;
                FooterBar.Visibility = Visibility.Collapsed;
                StageGrid.Margin = new Thickness(0);
                Background = Brushes.Black;
                foreach (var v in _slotViews)
                {
                    v.Margin = new Thickness(0);
                    v.SetFullscreenMode(true);
                }
                WindowStyle = WindowStyle.None;
                WindowState = WindowState.Normal;
                WindowState = WindowState.Maximized;
                ExitFullscreenFloatingBtn.Visibility = Visibility.Visible;
                FullscreenBtn.Content = "❐ 退出全螢幕";
                _isFullscreen = true;
            }
            else
            {
                ExitFullscreenFloatingBtn.Visibility = Visibility.Collapsed;
                WindowStyle = _prevWindowStyle;
                WindowState = _prevWindowState;
                TopBar.Visibility = Visibility.Visible;
                FooterBar.Visibility = Visibility.Visible;
                StageGrid.Margin = new Thickness(12);
                Background = new SolidColorBrush(Color.FromRgb(255, 249, 245));
                foreach (var v in _slotViews)
                {
                    v.Margin = new Thickness(6);
                    v.SetFullscreenMode(false);
                }
                FullscreenBtn.Content = "⛶ 全螢幕";
                _isFullscreen = false;
            }
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.F11)
            {
                ToggleFullscreen();
            }
            else if (e.Key == Key.Escape && _isFullscreen)
            {
                ToggleFullscreen();
            }
            else if (e.Key == Key.Z && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                UndoLastStroke();
            }
        }

        #region Right-Center Collapsible Drawing / Annotation Toolbar

        private void DrawExpandBtn_Click(object sender, RoutedEventArgs e)
        {
            DrawExpandBtn.Visibility = Visibility.Collapsed;
            DrawToolbarPanel.Visibility = Visibility.Visible;
            if (_drawMode == DrawToolMode.Pointer)
            {
                SetDrawMode(DrawToolMode.Pen);
            }
        }

        private void DrawCollapseBtn_Click(object sender, RoutedEventArgs e)
        {
            DrawToolbarPanel.Visibility = Visibility.Collapsed;
            DrawExpandBtn.Visibility = Visibility.Visible;
            // Return to pointer pass-through when collapsed so user can click projected screens freely
            SetDrawMode(DrawToolMode.Pointer);
        }

        private void DrawModeBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string tag && Enum.TryParse<DrawToolMode>(tag, out var mode))
            {
                SetDrawMode(mode);
            }
        }

        private void SetDrawMode(DrawToolMode mode)
        {
            _drawMode = mode;
            switch (mode)
            {
                case DrawToolMode.Pointer:
                    AnnotationCanvas.IsHitTestVisible = false;
                    AnnotationCanvas.EditingMode = InkCanvasEditingMode.None;
                    break;
                case DrawToolMode.Pen:
                case DrawToolMode.Highlighter:
                    AnnotationCanvas.IsHitTestVisible = true;
                    AnnotationCanvas.EditingMode = InkCanvasEditingMode.Ink;
                    AnnotationCanvas.Cursor = Cursors.Pen;
                    ApplyDrawingAttributes();
                    break;
                case DrawToolMode.Eraser:
                    AnnotationCanvas.IsHitTestVisible = true;
                    AnnotationCanvas.EditingMode = InkCanvasEditingMode.EraseByStroke;
                    AnnotationCanvas.Cursor = Cursors.Hand;
                    break;
            }
            UpdateDrawingToolbarUi();
        }

        private void DrawColorBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string hex)
            {
                _drawColor = (Color)ColorConverter.ConvertFromString(hex);
                if (_drawMode == DrawToolMode.Pointer || _drawMode == DrawToolMode.Eraser)
                {
                    SetDrawMode(DrawToolMode.Pen);
                }
                else
                {
                    ApplyDrawingAttributes();
                    UpdateDrawingToolbarUi();
                }
            }
        }

        private void DrawSizeBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && double.TryParse(btn.Tag?.ToString(), out double thickness))
            {
                _drawThickness = thickness;
                if (_drawMode == DrawToolMode.Pointer || _drawMode == DrawToolMode.Eraser)
                {
                    SetDrawMode(DrawToolMode.Pen);
                }
                else
                {
                    ApplyDrawingAttributes();
                    UpdateDrawingToolbarUi();
                }
            }
        }

        private void ApplyDrawingAttributes()
        {
            bool isHighlighter = _drawMode == DrawToolMode.Highlighter;
            var attrs = new DrawingAttributes
            {
                Color = _drawColor,
                Width = isHighlighter ? _drawThickness * 2.6 : _drawThickness,
                Height = isHighlighter ? _drawThickness * 2.6 : _drawThickness,
                IsHighlighter = isHighlighter,
                FitToCurve = true,
                StylusTip = isHighlighter ? StylusTip.Rectangle : StylusTip.Ellipse
            };
            AnnotationCanvas.DefaultDrawingAttributes = attrs;
        }

        private void UpdateDrawingToolbarUi()
        {
            var normalStyle = (Style)FindResource("ToolbarButton");
            var accentStyle = (Style)FindResource("AccentButton");

            DrawPointerBtn.Style = _drawMode == DrawToolMode.Pointer ? accentStyle : normalStyle;
            DrawPenBtn.Style = _drawMode == DrawToolMode.Pen ? accentStyle : normalStyle;
            DrawHighlighterBtn.Style = _drawMode == DrawToolMode.Highlighter ? accentStyle : normalStyle;
            DrawEraserBtn.Style = _drawMode == DrawToolMode.Eraser ? accentStyle : normalStyle;

            foreach (var cb in _colorButtons)
            {
                if (cb.Tag is string hex)
                {
                    var c = (Color)ColorConverter.ConvertFromString(hex);
                    bool selected = c == _drawColor;
                    cb.BorderBrush = selected
                        ? new SolidColorBrush(Color.FromRgb(67, 56, 77))
                        : Brushes.Transparent;
                    cb.BorderThickness = selected ? new Thickness(2) : new Thickness(0);
                }
            }

            foreach (var sb in _sizeButtons)
            {
                bool selected = double.TryParse(sb.Tag?.ToString(), out double t) && Math.Abs(t - _drawThickness) < 0.1;
                sb.Style = selected ? accentStyle : normalStyle;
                if (sb.Content is Ellipse dot)
                {
                    dot.Fill = selected ? Brushes.White : new SolidColorBrush(Color.FromRgb(74, 63, 85));
                }
            }
        }

        private void AnnotationCanvas_StrokeCollected(object sender, InkCanvasStrokeCollectedEventArgs e)
        {
            _undoStack.Push(e.Stroke);
        }

        private void DrawUndoBtn_Click(object sender, RoutedEventArgs e)
        {
            UndoLastStroke();
        }

        private void UndoLastStroke()
        {
            while (_undoStack.Count > 0)
            {
                var stroke = _undoStack.Pop();
                if (AnnotationCanvas.Strokes.Contains(stroke))
                {
                    AnnotationCanvas.Strokes.Remove(stroke);
                    break;
                }
            }
        }

        private void DrawClearBtn_Click(object sender, RoutedEventArgs e)
        {
            AnnotationCanvas.Strokes.Clear();
            _undoStack.Clear();
        }

        #endregion

        private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri)
                {
                    UseShellExecute = true
                });
            }
            catch { }
            e.Handled = true;
        }

        private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            StopRecordingIfActive(showNotification: false);
            _server.Dispose();
            foreach (var v in _slotViews)
            {
                v.DisposeDecoder();
            }
        }

        #region Left-Center Collapsible Screen + Audio Recorder

        private void RecExpandBtn_Click(object sender, RoutedEventArgs e)
        {
            RecExpandBtn.Visibility = Visibility.Collapsed;
            RecToolbarPanel.Visibility = Visibility.Visible;
        }

        private void RecCollapseBtn_Click(object sender, RoutedEventArgs e)
        {
            RecToolbarPanel.Visibility = Visibility.Collapsed;
            RecExpandBtn.Visibility = Visibility.Visible;
        }

        private void RecModeBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_recorder?.IsRecording == true) return;
            if (sender is Button btn && btn.Tag is string tag && Enum.TryParse<RecordTargetMode>(tag, out var mode))
            {
                _recMode = mode;
                UpdateRecordingToolbarUi();
                if (mode == RecordTargetMode.Region)
                {
                    // Immediately open crosshair region selector when user clicks "框選區域"
                    RecStartStopBtn_Click(RecStartStopBtn, new RoutedEventArgs());
                }
            }
        }

        private void RecSlotPickBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_recorder?.IsRecording == true) return;
            if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int idx))
            {
                _recSlotIndex = Math.Clamp(idx, 0, 3);
                UpdateRecordingToolbarUi();
            }
        }

        private void RecAudioToggleBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_recorder?.IsRecording == true) return;
            _recIncludeAudio = !_recIncludeAudio;
            UpdateRecordingToolbarUi();
        }

        private void RecStartStopBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_recorder?.IsRecording == true)
            {
                StopRecordingIfActive(showNotification: true);
                return;
            }

            CaptureRect captureRect;
            string modeLabel;

            if (_recMode == RecordTargetMode.App)
            {
                modeLabel = "全程式";
                captureRect = GetElementPhysicalRect(this);
            }
            else if (_recMode == RecordTargetMode.Slot)
            {
                var targetSlot = _slotViews[_recSlotIndex];
                if (targetSlot.Visibility != Visibility.Visible)
                {
                    MessageBox.Show(
                        $"裝置 {_recSlotIndex + 1} 目前未顯示在畫面上，請先切換到該裝置或改選「全程式 / 框選區域」。",
                        "投上來 AirPlay 錄影",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                    return;
                }
                modeLabel = $"裝置{_recSlotIndex + 1}";
                captureRect = GetElementPhysicalRect(targetSlot);
            }
            else
            {
                // Interactive drag-to-select region
                modeLabel = "框選區域";
                RecToolbarPanel.Visibility = Visibility.Collapsed;
                var selector = new RegionSelectWindow { Owner = this };
                bool? ok = selector.ShowDialog();
                if (ok != true || !selector.SelectedPhysicalRect.HasValue)
                {
                    RecToolbarPanel.Visibility = Visibility.Visible;
                    return;
                }
                captureRect = selector.SelectedPhysicalRect.Value;
            }

            try
            {
                System.IO.Directory.CreateDirectory(RecordingsDir);
                string fileName = $"AirPlay錄影_{modeLabel}_{DateTime.Now:yyyyMMdd_HHmmss}.mp4";
                string outputPath = System.IO.Path.Combine(RecordingsDir, fileName);

                _recorder = new Mp4ScreenRecorder(outputPath, captureRect, recordAudio: _recIncludeAudio, fps: 25, log: msg => Server_LogMessage(this, msg));
                _recorder.Start();
                _recTimer.Start();

                // Show red dashed click-through border around the active recording region
                _recBorderWindow?.Close();
                _recBorderWindow = new RecordingBorderWindow(captureRect);
                _recBorderWindow.Show();

                // Auto-collapse toolbar so it doesn't obstruct the recording area
                RecToolbarPanel.Visibility = Visibility.Collapsed;
                RecExpandBtn.Visibility = Visibility.Visible;
                UpdateRecordingToolbarUi();
            }
            catch (Exception ex)
            {
                _recorder?.Dispose();
                _recorder = null;
                RecToolbarPanel.Visibility = Visibility.Visible;
                UpdateRecordingToolbarUi();
                MessageBox.Show($"無法啟動錄影：{ex.Message}", "投上來 AirPlay 錄影", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void StopRecordingIfActive(bool showNotification)
        {
            if (_recorder == null) return;
            _recTimer.Stop();
            try { _recBorderWindow?.Close(); } catch { }
            _recBorderWindow = null;

            string savedPath = _recorder.OutputPath;
            string? recErr = null;
            long frames = 0;
            try
            {
                _recorder.Stop();
                recErr = _recorder.LastError;
                frames = _recorder.VideoFramesWritten;
                _recorder.Dispose();
            }
            catch (Exception ex)
            {
                recErr = ex.Message;
            }
            _recorder = null;
            UpdateRecordingToolbarUi();

            if (showNotification)
            {
                var fi = System.IO.File.Exists(savedPath) ? new System.IO.FileInfo(savedPath) : null;
                if (fi != null && fi.Length > 4096 && string.IsNullOrEmpty(recErr))
                {
                    var res = MessageBox.Show(
                        $"錄影已完成並儲存！（共 {frames} 幀，{fi.Length / 1024.0:F0} KB）\n\n檔案位置：\n{savedPath}\n\n要立即開啟資料夾查看嗎？",
                        "錄影完成",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Information);
                    if (res == MessageBoxResult.Yes)
                    {
                        OpenRecordingsFolder(savedPath);
                    }
                }
                else
                {
                    MessageBox.Show(
                        $"錄影存檔異常（檔案大小：{fi?.Length ?? 0} bytes，已擷取 {frames} 幀）：\n{recErr ?? "未知錯誤"}\n\n可點選上方「📄 記錄」查看詳細資訊。",
                        "錄影失敗",
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }
        }

        private void RecTimer_Tick(object? sender, EventArgs e)
        {
            if (_recorder?.IsRecording != true) return;
            var ts = _recorder.Elapsed;
            string text = ts.TotalHours >= 1 ? ts.ToString(@"hh\:mm\:ss") : ts.ToString(@"mm\:ss");
            RecTimerText.Text = $"🔴 {text}";
            RecExpandBtn.ToolTip = $"錄影中 ({text}) — 點此展開停止錄影";
            _recBorderWindow?.UpdateTimer(text);
        }

        private void RecOpenFolderBtn_Click(object sender, RoutedEventArgs e)
        {
            OpenRecordingsFolder(null);
        }

        private static void OpenRecordingsFolder(string? selectFile)
        {
            try
            {
                System.IO.Directory.CreateDirectory(RecordingsDir);
                if (!string.IsNullOrEmpty(selectFile) && System.IO.File.Exists(selectFile))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{selectFile}\"") { UseShellExecute = true });
                }
                else
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{RecordingsDir}\"") { UseShellExecute = true });
                }
            }
            catch { }
        }

        private CaptureRect GetElementPhysicalRect(FrameworkElement element)
        {
            CaptureRect rect = default;
            Dispatcher.Invoke(() =>
            {
                Point tl = element.PointToScreen(new Point(0, 0));
                Point br = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));

                // Clamp negative coordinates when a WPF window is maximized (Windows adds an 8px invisible border)
                int x1 = Math.Max(0, (int)Math.Round(tl.X));
                int y1 = Math.Max(0, (int)Math.Round(tl.Y));
                int x2 = (int)Math.Round(br.X);
                int y2 = (int)Math.Round(br.Y);

                rect = new CaptureRect
                {
                    X = x1,
                    Y = y1,
                    Width = Math.Max(64, x2 - x1),
                    Height = Math.Max(64, y2 - y1)
                };
            });
            return rect;
        }

        private void UpdateRecordingToolbarUi()
        {
            var normalStyle = (Style)FindResource("ToolbarButton");
            var accentStyle = (Style)FindResource("AccentButton");
            var mintStyle = (Style)FindResource("MintButton");

            bool recording = _recorder?.IsRecording == true;

            RecModeAppBtn.Style = _recMode == RecordTargetMode.App ? accentStyle : normalStyle;
            RecModeSlotBtn.Style = _recMode == RecordTargetMode.Slot ? accentStyle : normalStyle;
            RecModeRegionBtn.Style = _recMode == RecordTargetMode.Region ? accentStyle : normalStyle;
            RecSlotPicker.Visibility = _recMode == RecordTargetMode.Slot ? Visibility.Visible : Visibility.Collapsed;

            for (int i = 0; i < _recSlotButtons.Length; i++)
            {
                _recSlotButtons[i].Style = _recSlotIndex == i ? accentStyle : normalStyle;
                _recSlotButtons[i].IsEnabled = !recording;
            }

            RecModeAppBtn.IsEnabled = !recording;
            RecModeSlotBtn.IsEnabled = !recording;
            RecModeRegionBtn.IsEnabled = !recording;
            RecAudioToggleBtn.IsEnabled = !recording;

            RecAudioToggleBtn.Style = _recIncludeAudio ? mintStyle : normalStyle;
            RecAudioToggleBtn.Content = _recIncludeAudio ? "🔊 含聲音" : "🔇 無聲音";

            RecStartStopBtn.Content = recording ? "⏹ 停止錄影" : "⏺ 開始錄影";
            RecTimerText.Visibility = recording ? Visibility.Visible : Visibility.Collapsed;
            if (!recording)
            {
                RecTimerText.Text = "00:00";
                RecExpandBtn.ToolTip = "展開畫面錄影工具（支援指定畫面、全程式、框選區域與聲音錄製）";
            }
        }

        #endregion
    }
}
