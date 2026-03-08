using System;
using System.IO;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;
using Win32 = Microsoft.Win32;

namespace UltraCapture
{
    // 修復：自定義 SafeHandle 以正確釋放游標句柄
    internal class SafeIconHandle : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public SafeIconHandle(IntPtr handle) : base(true)
        {
            SetHandle(handle);
        }

        protected override bool ReleaseHandle()
        {
            return DestroyIcon(handle);
        }
    }

    public partial class MainWindow : Window
    {
        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        // --- 生成游標所需的 Win32 API ---
        [StructLayout(LayoutKind.Sequential)]
        private struct IconInfo { public bool fIcon; public int xHotspot; public int yHotspot; public IntPtr hbmMask; public IntPtr hbmColor; }

        [DllImport("user32.dll")]
        private static extern IntPtr CreateIconIndirect(ref IconInfo icon);

        [DllImport("user32.dll")]
        private static extern bool GetIconInfo(IntPtr hIcon, ref IconInfo pIconInfo);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        private const int HOTKEY_ID = 9000;
        private WinForms.NotifyIcon? _notifyIcon;
        private System.Windows.Point _startPoint;
        private Drawing.Bitmap? _fullScreenshot;

        private bool _isDrawingMode, _isArrowMode, _isTextMode;
        private bool _isResizing = false;
        private HitType _mouseHitType = HitType.None;
        private List<UIElement> _annotations = new List<UIElement>();
        private FrameworkElement? _currentElement;

        private System.Windows.Input.Cursor? _rectCursor;

        private enum HitType { None, Body, UL, UR, LL, LR, L, R, T, B };

        public MainWindow()
        {
            InitializeComponent();
            InitializeTrayIcon();

            this.Left = 0;
            this.Top = 0;
            this.Width = SystemParameters.PrimaryScreenWidth;
            this.Height = SystemParameters.PrimaryScreenHeight;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            IntPtr handle = new WindowInteropHelper(this).Handle;
            HwndSource? source = HwndSource.FromHwnd(handle);
            source?.AddHook(HwndHook);
            RegisterHotKey(handle, HOTKEY_ID, 0x0004, 0x43); // Shift+C
            this.Visibility = Visibility.Collapsed;
        }

        protected override void OnClosed(EventArgs e)
        {
            IntPtr handle = new WindowInteropHelper(this).Handle;
            UnregisterHotKey(handle, HOTKEY_ID);
            _notifyIcon?.Dispose();
            base.OnClosed(e);
        }

        private IntPtr HwndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == 0x0312 && wParam.ToInt32() == HOTKEY_ID) { StartCapture(); handled = true; }
            return IntPtr.Zero;
        }

        private void InitializeTrayIcon()
        {
            _notifyIcon = new WinForms.NotifyIcon { Icon = Drawing.SystemIcons.Application, Visible = true, Text = "UltraCapture" };
            var menu = new WinForms.ContextMenuStrip();
            menu.Items.Add("開始截圖 (Shift+C)", null, (s, e) => StartCapture());
            menu.Items.Add("退出", null, (s, e) => System.Windows.Application.Current.Shutdown());
            _notifyIcon.ContextMenuStrip = menu;
        }

        private void StartCapture()
        {
            this.Visibility = Visibility.Collapsed;
            System.Threading.Thread.Sleep(250);

            double scaleX = 1.0, scaleY = 1.0;
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null)
            {
                scaleX = source.CompositionTarget.TransformToDevice.M11;
                scaleY = source.CompositionTarget.TransformToDevice.M22;
            }

            int screenWidthPx = (int)(SystemParameters.PrimaryScreenWidth * scaleX);
            int screenHeightPx = (int)(SystemParameters.PrimaryScreenHeight * scaleY);

            _fullScreenshot?.Dispose();
            _fullScreenshot = new Drawing.Bitmap(screenWidthPx, screenHeightPx);
            using (var g = Drawing.Graphics.FromImage(_fullScreenshot))
                g.CopyFromScreen(0, 0, 0, 0, _fullScreenshot.Size);

            BackgroundImage.Source = ToBitmapSource(_fullScreenshot);
            BackgroundImage.Width = SystemParameters.PrimaryScreenWidth;
            BackgroundImage.Height = SystemParameters.PrimaryScreenHeight;

            ResetCanvas();
            this.Visibility = Visibility.Visible;
            this.Activate();
        }

        private void ResetCanvas()
        {
            foreach (var item in _annotations) MainCanvas.Children.Remove(item);
            _annotations.Clear();
            SelectionGeometry.Rect = new Rect(0, 0, 0, 0);
            SelectionRect.Visibility = Visibility.Collapsed;
            // 修復：改為 CaptureToolBar
            CaptureToolBar.Visibility = Visibility.Collapsed;
            _isDrawingMode = _isArrowMode = _isTextMode = _isResizing = false;
            UpdateCursor();
        }

        private System.Windows.Input.Cursor CreateRectangleCursor()
        {
            int size = 20;
            using (var bmp = new Drawing.Bitmap(size, size))
            {
                using (var g = Drawing.Graphics.FromImage(bmp))
                {
                    g.Clear(Drawing.Color.Transparent);
                    using (var pWhite = new Drawing.Pen(Drawing.Color.White, 2))
                    using (var pBlack = new Drawing.Pen(Drawing.Color.Black, 1))
                    {
                        g.DrawRectangle(pWhite, 1, 1, size - 3, size - 3);
                        g.DrawRectangle(pBlack, 1, 1, size - 3, size - 3);
                    }
                }

                IntPtr hIcon = bmp.GetHicon();
                IconInfo info = new IconInfo();
                GetIconInfo(hIcon, ref info);

                info.xHotspot = size / 2;
                info.yHotspot = size / 2;
                info.fIcon = false;

                IntPtr hCursor = CreateIconIndirect(ref info);
                DestroyIcon(hIcon);

                if (info.hbmColor != IntPtr.Zero) DeleteObject(info.hbmColor);
                if (info.hbmMask != IntPtr.Zero) DeleteObject(info.hbmMask);

                return CursorInteropHelper.Create(new SafeIconHandle(hCursor));
            }
        }

        private void UpdateCursor()
        {
            if (_isTextMode)
                this.Cursor = System.Windows.Input.Cursors.IBeam;
            else if (_isDrawingMode)
            {
                _rectCursor ??= CreateRectangleCursor();
                this.Cursor = _rectCursor;
            }
            else if (_isArrowMode)
                this.Cursor = System.Windows.Input.Cursors.Cross;
            else if (SelectionRect.Visibility != Visibility.Visible)
                this.Cursor = System.Windows.Input.Cursors.Cross;
            else
                this.Cursor = System.Windows.Input.Cursors.Arrow;
        }

        private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == Key.Z && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                UndoLastAnnotation();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                CloseCapture();
            }
        }

        private void UndoLastAnnotation()
        {
            if (_annotations.Count > 0)
            {
                var last = _annotations[_annotations.Count - 1];
                MainCanvas.Children.Remove(last);
                _annotations.RemoveAt(_annotations.Count - 1);
            }
        }

        private HitType GetHitType(System.Windows.Point pos)
        {
            if (SelectionRect.Visibility != Visibility.Visible) return HitType.None;
            double left = Canvas.GetLeft(SelectionRect), top = Canvas.GetTop(SelectionRect);
            double right = left + SelectionRect.Width, bottom = top + SelectionRect.Height;
            const double gap = 10;

            if (Math.Abs(pos.X - left) < gap && Math.Abs(pos.Y - top) < gap) return HitType.UL;
            if (Math.Abs(pos.X - right) < gap && Math.Abs(pos.Y - top) < gap) return HitType.UR;
            if (Math.Abs(pos.X - left) < gap && Math.Abs(pos.Y - bottom) < gap) return HitType.LL;
            if (Math.Abs(pos.X - right) < gap && Math.Abs(pos.Y - bottom) < gap) return HitType.LR;
            if (Math.Abs(pos.X - left) < gap && pos.Y > top && pos.Y < bottom) return HitType.L;
            if (Math.Abs(pos.X - right) < gap && pos.Y > top && pos.Y < bottom) return HitType.R;
            if (Math.Abs(pos.Y - top) < gap && pos.X > left && pos.X < right) return HitType.T;
            if (Math.Abs(pos.Y - bottom) < gap && pos.X > left && pos.X < right) return HitType.B;
            if (pos.X > left && pos.X < right && pos.Y > top && pos.Y < bottom) return HitType.Body;
            return HitType.None;
        }

        private void MainCanvas_MouseDown(object sender, MouseButtonEventArgs e)
        {
            // 修復：改為 CaptureToolBar
            if (IsClickInsideControl(e.OriginalSource as DependencyObject, CaptureToolBar)) return;
            System.Windows.Point pos = e.GetPosition(MainCanvas);

            if (!_isDrawingMode && !_isArrowMode && !_isTextMode && SelectionRect.Visibility == Visibility.Visible)
            {
                _mouseHitType = GetHitType(pos);
                if (_mouseHitType != HitType.None)
                {
                    _isResizing = true; _startPoint = pos; e.Handled = true; return;
                }
            }

            _startPoint = pos;
            _isResizing = false;
            System.Windows.Media.Brush colorBrush = GetCurrentColor();

            if (_isTextMode)
            {
                var txt = new System.Windows.Controls.TextBox
                {
                    Background = System.Windows.Media.Brushes.Transparent,
                    Foreground = colorBrush,
                    BorderBrush = colorBrush,
                    FontSize = 16 + SliderThickness.Value,
                    MinWidth = 50,
                    AcceptsReturn = true,
                    BorderThickness = new Thickness(1)
                };
                txt.LostFocus += (s, ev) => { txt.BorderThickness = new Thickness(0); };
                Canvas.SetLeft(txt, pos.X); Canvas.SetTop(txt, pos.Y);
                MainCanvas.Children.Add(txt); _annotations.Add(txt);
                Dispatcher.BeginInvoke(new Action(() => txt.Focus()));
            }
            else if (_isDrawingMode)
            {
                var rect = new System.Windows.Shapes.Rectangle { Stroke = colorBrush, StrokeThickness = SliderThickness.Value };
                MainCanvas.Children.Add(rect); _annotations.Add(rect); _currentElement = rect;
            }
            else if (_isArrowMode)
            {
                var path = new System.Windows.Shapes.Path { Stroke = colorBrush, StrokeThickness = SliderThickness.Value, Fill = colorBrush };
                MainCanvas.Children.Add(path); _annotations.Add(path); _currentElement = path;
            }
            else
            {
                SelectionRect.Visibility = Visibility.Visible;
                SelectionRect.Width = 0; SelectionRect.Height = 0;
            }
        }

        private void MainCanvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
        {
            System.Windows.Point pos = e.GetPosition(MainCanvas);
            // 修復：改為 CaptureToolBar
            if (IsClickInsideControl(e.OriginalSource as DependencyObject, CaptureToolBar))
            {
                this.Cursor = System.Windows.Input.Cursors.Arrow;
                return;
            }

            if (e.LeftButton == MouseButtonState.Pressed)
            {
                if (_isResizing) UpdateSelectionResize(pos);
                else UpdateNewElement(pos);
            }
            else
            {
                if (!_isDrawingMode && !_isArrowMode && !_isTextMode && SelectionRect.Visibility == Visibility.Visible)
                {
                    HitType hit = GetHitType(pos);
                    switch (hit)
                    {
                        case HitType.UL: case HitType.LR: this.Cursor = System.Windows.Input.Cursors.SizeNWSE; break;
                        case HitType.UR: case HitType.LL: this.Cursor = System.Windows.Input.Cursors.SizeNESW; break;
                        case HitType.L: case HitType.R: this.Cursor = System.Windows.Input.Cursors.SizeWE; break;
                        case HitType.T: case HitType.B: this.Cursor = System.Windows.Input.Cursors.SizeNS; break;
                        case HitType.Body: this.Cursor = System.Windows.Input.Cursors.SizeAll; break;
                        default: UpdateCursor(); break;
                    }
                }
                else
                {
                    UpdateCursor();
                }
            }
        }

        private void UpdateSelectionResize(System.Windows.Point pos)
        {
            double left = Canvas.GetLeft(SelectionRect), top = Canvas.GetTop(SelectionRect);
            double width = SelectionRect.Width, height = SelectionRect.Height;
            double dx = pos.X - _startPoint.X, dy = pos.Y - _startPoint.Y;

            switch (_mouseHitType)
            {
                case HitType.Body: left += dx; top += dy; break;
                case HitType.R: width = Math.Max(10, width + dx); break;
                case HitType.B: height = Math.Max(10, height + dy); break;
                case HitType.L: if (width - dx > 10) { left += dx; width -= dx; } break;
                case HitType.T: if (height - dy > 10) { top += dy; height -= dy; } break;
                case HitType.UL: if (width - dx > 10 && height - dy > 10) { left += dx; width -= dx; top += dy; height -= dy; } break;
                case HitType.UR: if (height - dy > 10) { width = Math.Max(10, width + dx); top += dy; height -= dy; } break;
                case HitType.LL: if (width - dx > 10) { left += dx; width -= dx; height = Math.Max(10, height + dy); } break;
                case HitType.LR: width = Math.Max(10, width + dx); height = Math.Max(10, height + dy); break;
            }

            Canvas.SetLeft(SelectionRect, left); Canvas.SetTop(SelectionRect, top);
            SelectionRect.Width = width; SelectionRect.Height = height;
            SelectionGeometry.Rect = new Rect(left, top, width, height);
            UpdateToolBarPosition(left, top, width, height);
            _startPoint = pos;
        }

        private void UpdateNewElement(System.Windows.Point pos)
        {
            var rect = new Rect(_startPoint, pos);
            if (_isDrawingMode && _currentElement is System.Windows.Shapes.Rectangle r)
            {
                Canvas.SetLeft(r, rect.X); Canvas.SetTop(r, rect.Y); r.Width = rect.Width; r.Height = rect.Height;
            }
            else if (_isArrowMode && _currentElement is System.Windows.Shapes.Path p)
            {
                p.Data = CreateArrowGeometry(_startPoint, pos);
            }
            else if (!_isTextMode && !_isDrawingMode && !_isArrowMode)
            {
                SelectionGeometry.Rect = rect;
                Canvas.SetLeft(SelectionRect, rect.X); Canvas.SetTop(SelectionRect, rect.Y);
                SelectionRect.Width = rect.Width; SelectionRect.Height = rect.Height;
                // 修復：改為 CaptureToolBar
                CaptureToolBar.Visibility = Visibility.Visible;
                UpdateToolBarPosition(rect.X, rect.Y, rect.Width, rect.Height);
            }
        }

        private void UpdateToolBarPosition(double x, double y, double w, double h)
        {
            // 修復：改為 CaptureToolBar
            double left = x + w - CaptureToolBar.ActualWidth;
            double top = (y + h + 5 + 60 > MainCanvas.Height) ? y - 60 : y + h + 5;
            Canvas.SetLeft(CaptureToolBar, Math.Max(0, left));
            Canvas.SetTop(CaptureToolBar, Math.Max(0, top));
        }

        private void ToolBar_MouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;
        private void MainCanvas_MouseUp(object sender, MouseButtonEventArgs e) { _currentElement = null; _isResizing = false; }

        private Geometry CreateArrowGeometry(System.Windows.Point start, System.Windows.Point end)
        {
            var geometry = new StreamGeometry();
            using (StreamGeometryContext ctx = geometry.Open())
            {
                ctx.BeginFigure(start, false, false);
                ctx.LineTo(end, true, true);
                double angle = Math.Atan2(start.Y - end.Y, start.X - end.X);
                double headLength = 15 + SliderThickness.Value;
                double theta = 0.45;
                System.Windows.Point p1 = new System.Windows.Point(end.X + headLength * Math.Cos(angle + theta), end.Y + headLength * Math.Sin(angle + theta));
                System.Windows.Point p2 = new System.Windows.Point(end.X + headLength * Math.Cos(angle - theta), end.Y + headLength * Math.Sin(angle - theta));
                ctx.BeginFigure(end, true, true);
                ctx.LineTo(p1, true, true); ctx.LineTo(p2, true, true); ctx.LineTo(end, true, true);
            }
            geometry.Freeze();
            return geometry;
        }

        private void BtnRect_Click(object sender, RoutedEventArgs e) { _isDrawingMode = true; _isTextMode = _isArrowMode = false; UpdateCursor(); }
        private void BtnArrow_Click(object sender, RoutedEventArgs e) { _isArrowMode = true; _isDrawingMode = _isTextMode = false; UpdateCursor(); }
        private void BtnText_Click(object sender, RoutedEventArgs e) { _isTextMode = true; _isDrawingMode = _isArrowMode = false; UpdateCursor(); }
        private void BtnUndo_Click(object sender, RoutedEventArgs e) => UndoLastAnnotation();

        private void BtnCopy_Click(object sender, RoutedEventArgs e)
        {
            var crop = GetCroppedImage();
            if (crop != null) { System.Windows.Clipboard.SetImage(crop); CloseCapture(); }
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            var crop = GetCroppedImage();
            if (crop == null) return;
            string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            var sfd = new Win32.SaveFileDialog { Filter = "PNG Image|*.png", FileName = $"Capture_{timestamp}.png" };
            if (sfd.ShowDialog() == true)
            {
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(crop));
                using (var fs = File.Create(sfd.FileName)) { encoder.Save(fs); }
                CloseCapture();
            }
        }

        private BitmapSource? GetCroppedImage()
        {
            if (SelectionRect.Width <= 2 || SelectionRect.Height <= 2 || _fullScreenshot == null) return null;
            double left = Canvas.GetLeft(SelectionRect), top = Canvas.GetTop(SelectionRect);
            double width = SelectionRect.Width, height = SelectionRect.Height;

            // 修復：改為 CaptureToolBar
            CaptureToolBar.Visibility = SelectionRect.Visibility = MaskPath.Visibility = Visibility.Collapsed;
            try
            {
                double scaleX = 1.0, scaleY = 1.0;
                var source = PresentationSource.FromVisual(this);
                if (source?.CompositionTarget != null) { scaleX = source.CompositionTarget.TransformToDevice.M11; scaleY = source.CompositionTarget.TransformToDevice.M22; }
                int rtbWidth = (int)Math.Ceiling(MainCanvas.ActualWidth * scaleX);
                int rtbHeight = (int)Math.Ceiling(MainCanvas.ActualHeight * scaleY);
                RenderTargetBitmap rtb = new RenderTargetBitmap(rtbWidth, rtbHeight, 96 * scaleX, 96 * scaleY, PixelFormats.Pbgra32);
                rtb.Render(MainCanvas);
                int cropX = (int)Math.Round(left * scaleX), cropY = (int)Math.Round(top * scaleY), cropW = (int)Math.Round(width * scaleX), cropH = (int)Math.Round(height * scaleY);
                cropX = Math.Max(0, cropX); cropY = Math.Max(0, cropY);
                if (cropX + cropW > rtb.PixelWidth) cropW = rtb.PixelWidth - cropX;
                if (cropY + cropH > rtb.PixelHeight) cropH = rtb.PixelHeight - cropY;
                if (cropW <= 0 || cropH <= 0) return null;
                return new CroppedBitmap(rtb, new Int32Rect(cropX, cropY, cropW, cropH));
            }
            finally { CaptureToolBar.Visibility = SelectionRect.Visibility = MaskPath.Visibility = Visibility.Visible; }
        }

        private void CloseCapture() { this.Visibility = Visibility.Collapsed; _fullScreenshot?.Dispose(); _fullScreenshot = null; }
        private void BtnClose_Click(object sender, RoutedEventArgs e) => CloseCapture();

        private System.Windows.Media.Brush GetCurrentColor()
        {
            if (ComboColor?.SelectedItem is ComboBoxItem item && item.Tag != null)
                return new System.Windows.Media.BrushConverter().ConvertFromString(item.Tag.ToString()!) as System.Windows.Media.Brush ?? System.Windows.Media.Brushes.Red;
            return System.Windows.Media.Brushes.Red;
        }

        private BitmapSource ToBitmapSource(Drawing.Bitmap bitmap)
        {
            using (var ms = new MemoryStream())
            {
                bitmap.Save(ms, Drawing.Imaging.ImageFormat.Png);
                ms.Position = 0;
                var bi = new BitmapImage();
                bi.BeginInit(); bi.StreamSource = ms; bi.CacheOption = BitmapCacheOption.OnLoad; bi.EndInit(); bi.Freeze();
                return bi;
            }
        }

        private bool IsClickInsideControl(DependencyObject? clickedElement, DependencyObject parentControl)
        {
            while (clickedElement != null) { if (clickedElement == parentControl) return true; clickedElement = VisualTreeHelper.GetParent(clickedElement); }
            return false;
        }
    }
}