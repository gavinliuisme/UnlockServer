using System;
using System.Drawing;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;

namespace UnlockServer.Views
{
    /// <summary>
    /// 嵌在任务栏通知区左侧的电量窗口。背景用颜色键挖空，文字和电池用 GDI 绘制。
    /// </summary>
    internal sealed class TaskbarStatusWindow : IDisposable
    {
        private const int TimerId = 1;
        private const int ColorKey = 0x00FF00FF;
        private const int WsPopup = unchecked((int)0x80000000);
        private const int WsClipSiblings = 0x04000000;
        private const int WsExTopMost = 0x00000008;
        private const int WsExToolWindow = 0x00000080;
        private const int WsExNoActivate = 0x08000000;
        private const int WsExLayered = 0x00080000;
        private const uint GaParent = 1;
        private const int GwlExStyle = -20;
        private const int LwaColorKey = 0x1;
        private const int SwHide = 0;
        private const int SwShowNoActivate = 4;
        private const int SwpNoSize = 0x0001;
        private const int SwpNoMove = 0x0002;
        private const int SwpNoZOrder = 0x0004;
        private const int SwpNoActivate = 0x0010;
        private const uint MsgfltAdd = 1;
        private const uint SrcCopy = 0x00CC0020;
        private const int SwpShowWindow = 0x0040;
        private const uint WmDestroy = 0x0002;
        private const uint WmTimer = 0x0113;
        private const uint WmPaint = 0x000F;
        private const uint WmEraseBkgnd = 0x0014;
        private const uint WmLButtonDown = 0x0201;
        private const uint WmRButtonDown = 0x0204;
        private const uint WmMButtonDown = 0x0207;
        private const uint WmLButtonUp = 0x0202;
        private const uint WmRButtonUp = 0x0205;
        private const uint WmMouseActivate = 0x0021;
        private const int MaNoActivate = 3;
        private static readonly WndProc DelegateProc = Dispatch;
        private static readonly System.Collections.Generic.Dictionary<IntPtr, TaskbarStatusWindow> Live =
            new System.Collections.Generic.Dictionary<IntPtr, TaskbarStatusWindow>();
        private static readonly System.Collections.Generic.HashSet<string> ShellChrome =
            new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)
            {
                "TrayNotifyWnd",
                "TrayClockWClass",
                "SysPager",
                "ToolbarWindow32",
                "Button",
                "Start",
                "TrayButton",
                "TrayDummySearchControl",
                "ReBarWindow32",
                "MSTaskSwWClass",
                "MSTaskListWClass",
                "Windows.UI.Composition.DesktopWindowContentBridge",
                "Windows.UI.Input.InputSite.WindowClass",
                "Windows.UI.Core.CoreWindow",
                "WorkerW"
            };
        private static bool _classReady;
        private static IntPtr _classModule;
        private static IntPtr _colorBrush;
        private static string _textFamily = "Microsoft YaHei UI";
        private static FontStyle _textStyle = FontStyle.Regular;
        private static bool _textFontReady;

        private readonly Action _open;
        private readonly Action<Point> _menu;
        private readonly Func<bool> _closeMenu;
        private readonly uint _taskbarCreated;
        private IntPtr _host;
        private IntPtr _hwnd;
        private IntPtr _parent;
        private TaskbarStatusText.Model _model = new TaskbarStatusText.Model { Line1 = "", Line2 = "" };
        private string _placeNote;
        private bool _lightTheme;
        private bool _themeKnown;
        private bool _shown;
        private int _shownX;
        private int _shownWidth;
        private int _shownHeight;
        private int _cachedWidth;
        private int _cachedHeight;
        private string _cachedWidthKey;
        private bool _disposed;

        public bool IsShown => _shown && Alive(_hwnd);
        private TaskbarStatusText.Model _reported = new TaskbarStatusText.Model { Line1 = "", Line2 = "" };
        private bool _holdBattery;
        private int _holdPercent;
        private bool _holdBolt;
        private TaskbarStatusText.BatteryColor _holdColor;
        private DateTime _holdUntilUtc;

        private bool _suppressClick;

        public TaskbarStatusWindow(Action open, Action<Point> menu, Func<bool> closeMenu)
        {
            _open = open;
            _menu = menu;
            _closeMenu = closeMenu;
            EnsureClass();
            _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
            if (_taskbarCreated != 0)
                ChangeWindowMessageFilter(_taskbarCreated, MsgfltAdd);
            CreateHost();
            CreateWidget();
        }

        public void Apply(TaskbarStatusText.Model model)
        {
            if (_disposed) return;
            _reported = model ?? new TaskbarStatusText.Model { Line1 = "", Line2 = "" };
            if (_reported.Line1 == null) _reported.Line1 = "";
            if (_reported.Line2 == null) _reported.Line2 = "";
            var previous = _model;
            if (_reported.ShowBattery)
            {
                _holdBattery = true;
                _holdPercent = _reported.Percent;
                _holdBolt = _reported.ShowBolt;
                _holdColor = _reported.Color;
                _holdUntilUtc = DateTime.UtcNow.AddSeconds(3);
            }
            Compose();
            Place(!Same(previous, _model));
        }

        private static bool Same(TaskbarStatusText.Model left, TaskbarStatusText.Model right)
        {
            if (left == null || right == null) return left == right;
            return left.Visible == right.Visible
                && left.ShowBattery == right.ShowBattery
                && left.ShowBolt == right.ShowBolt
                && left.Percent == right.Percent
                && left.Color == right.Color
                && left.Line1 == right.Line1
                && left.Line2 == right.Line2;
        }

        private void Compose()
        {
            var source = _reported ?? new TaskbarStatusText.Model();
            var shown = new TaskbarStatusText.Model
            {
                Visible = source.Visible,
                ShowBattery = source.ShowBattery,
                ShowBolt = source.ShowBolt,
                Percent = source.Percent,
                Color = source.Color,
                Line1 = source.Line1 ?? "",
                Line2 = source.Line2 ?? ""
            };
            if (!shown.Visible)
                _holdBattery = false;
            else if (!shown.ShowBattery && _holdBattery && DateTime.UtcNow < _holdUntilUtc)
            {
                shown.ShowBattery = true;
                shown.ShowBolt = _holdBolt;
                shown.Percent = _holdPercent;
                shown.Color = _holdColor;
            }
            else if (!shown.ShowBattery)
                _holdBattery = false;
            _model = shown;
        }

        private static bool Alive(IntPtr hwnd)
        {
            return hwnd != IntPtr.Zero && IsWindow(hwnd);
        }

        private void CreateHost()
        {
            _host = CreateWindowEx(
                WsExToolWindow | WsExNoActivate,
                "UnlockServerTaskbarStatus",
                "UnlockServerTaskbarHost",
                WsPopup,
                0, 0, 0, 0,
                IntPtr.Zero, IntPtr.Zero, _classModule, IntPtr.Zero);
            if (_host == IntPtr.Zero)
            {
                LogHelper.WriteLine("任务栏窗口：宿主窗口创建失败");
                return;
            }
            Live[_host] = this;
            SetTimer(_host, new IntPtr(TimerId), 1000, IntPtr.Zero);
        }

        private void CreateWidget()
        {
            _hwnd = CreateWindowEx(
                WsExToolWindow | WsExNoActivate | WsExLayered,
                "UnlockServerTaskbarStatus",
                "UnlockServerTaskbarStatus",
                WsPopup | WsClipSiblings,
                0, 0, 1, 1,
                IntPtr.Zero, IntPtr.Zero, _classModule, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) return;
            Live[_hwnd] = this;
            ApplyColorKey();
            if (_host == IntPtr.Zero)
                SetTimer(_hwnd, new IntPtr(TimerId), 1000, IntPtr.Zero);
        }

        private void ForgetWidget()
        {
            if (_hwnd != IntPtr.Zero)
                Live.Remove(_hwnd);
            _hwnd = IntPtr.Zero;
            _parent = IntPtr.Zero;
            _shown = false;
        }

        private bool EnsureWidget()
        {
            if (_disposed) return false;
            if (Alive(_hwnd)) return true;
            ForgetWidget();
            CreateWidget();
            if (_hwnd == IntPtr.Zero) return false;
            Note("已重新创建任务栏窗口");
            return true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_host != IntPtr.Zero)
            {
                KillTimer(_host, new IntPtr(TimerId));
                Live.Remove(_host);
                DestroyWindow(_host);
                _host = IntPtr.Zero;
            }
            if (_hwnd == IntPtr.Zero) return;
            KillTimer(_hwnd, new IntPtr(TimerId));
            Live.Remove(_hwnd);
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }

        private void Place(bool forcePaint)
        {
            if (_disposed) return;
            if (_model == null || !_model.Visible)
            {
                if (_shown && Alive(_hwnd)) ShowWindow(_hwnd, SwHide);
                _shown = false;
                return;
            }
            if (!EnsureWidget()) return;

            var taskbar = FindWindow("Shell_TrayWnd", null);
            if (taskbar == IntPtr.Zero || !IsWindow(taskbar))
            {
                if (_shown) ShowWindow(_hwnd, SwHide);
                _shown = false;
                Note("找不到任务栏");
                _parent = IntPtr.Zero;
                return;
            }

            RECT bar;
            if (!GetWindowRect(taskbar, out bar) || bar.Right - bar.Left <= bar.Bottom - bar.Top)
            {
                if (_shown) ShowWindow(_hwnd, SwHide);
                _shown = false;
                Note("任务栏在屏幕左右两侧");
                return;
            }

            if (_parent != taskbar)
            {
                SetLastError(0);
                SetParent(_hwnd, taskbar);
                if (GetAncestor(_hwnd, GaParent) != taskbar)
                {
                    if (_shown) ShowWindow(_hwnd, SwHide);
                    _shown = false;
                    Note("未能嵌入任务栏，错误 " + Marshal.GetLastWin32Error());
                    _parent = IntPtr.Zero;
                    return;
                }
                _parent = taskbar;
                _shown = false;
                ApplyColorKey();
                Note("已嵌入任务栏");
            }

            var tray = FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
            RECT trayRect;
            RECT client;
            if (tray == IntPtr.Zero || !GetWindowRect(tray, out trayRect) || trayRect.Right <= trayRect.Left ||
                !GetClientRect(taskbar, out client) || client.Bottom - client.Top < 16)
            {
                if (_shown) ShowWindow(_hwnd, SwHide);
                _shown = false;
                Note("通知区位置尚未就绪");
                return;
            }

            var light = SystemUsesLightTheme();
            if (!_themeKnown || light != _lightTheme)
            {
                _themeKnown = true;
                _lightTheme = light;
                forcePaint = true;
            }
            int height = client.Bottom - client.Top;
            int width = WidthFor(height);

            var origin = new POINT();
            ClientToScreen(taskbar, ref origin);
            int gap = Math.Max(2, height / 16);
            int x = PlaceX(taskbar, bar, trayRect, width, gap, origin.X);

            var geometrySame = _shown && _shownX == x && _shownWidth == width && _shownHeight == height;
            var flags = (uint)SwpNoActivate;
            if (geometrySame)
                flags |= (uint)(SwpNoMove | SwpNoSize);
            else if (!_shown)
                flags |= SwpShowWindow;
            // Windows 11 任务栏有一层铺满的合成窗口。不提到它上面，窗口还在但看不见。
            SetWindowPos(_hwnd, IntPtr.Zero, geometrySame ? 0 : x, 0, geometrySame ? 0 : width, geometrySame ? 0 : height, flags);
            if (forcePaint || !geometrySame)
                InvalidateRect(_hwnd, IntPtr.Zero, false);
            _shown = true;
            _shownX = x;
            _shownWidth = width;
            _shownHeight = height;
        }

        // 通知区左边可能还有别的任务栏窗口。从通知区左缘往左排，碰到就再往左让开。
        private int PlaceX(IntPtr taskbar, RECT bar, RECT trayRect, int width, int gap, int originX)
        {
            int right = trayRect.Left - gap;
            var blockers = new System.Collections.Generic.List<RECT>();
            EnumChildProc collect = (child, param) =>
            {
                RECT rect;
                if (child == _hwnd || !IsWindowVisible(child) || IsShellChrome(child))
                    return true;
                if (!GetWindowRect(child, out rect))
                    return true;
                int span = rect.Right - rect.Left;
                int tall = rect.Bottom - rect.Top;
                int barWidth = bar.Right - bar.Left;
                if (span < 8 || tall < 8)
                    return true;
                if (barWidth > 0 && span * 4 >= barWidth * 3)
                    return true;
                if (rect.Bottom <= bar.Top || rect.Top >= bar.Bottom)
                    return true;
                if (rect.Left >= trayRect.Left || rect.Right <= bar.Left)
                    return true;
                blockers.Add(rect);
                return true;
            };
            EnumChildWindows(taskbar, collect, IntPtr.Zero);

            for (int pass = 0; pass < 16; pass++)
            {
                bool moved = false;
                int left = right - width;
                for (int i = 0; i < blockers.Count; i++)
                {
                    var rect = blockers[i];
                    if (rect.Right <= left || rect.Left >= right)
                        continue;
                    int next = rect.Left - gap;
                    if (next < right)
                    {
                        right = next;
                        left = right - width;
                        moved = true;
                    }
                }
                if (!moved)
                    break;
            }

            int x = right - width - originX;
            if (x < 0) x = 0;
            return x;
        }

        private static bool IsShellChrome(IntPtr hwnd)
        {
            var name = new StringBuilder(256);
            if (GetClassName(hwnd, name, name.Capacity) <= 0)
                return false;
            return ShellChrome.Contains(name.ToString());
        }

        private int WidthFor(int height)
        {
            var key = (_model.Line1 ?? "") + "\n" + (_model.ShowBattery ? "1" : "0") + (_model.ShowBolt ? "1" : "0");
            if (_cachedWidth > 0 && _cachedHeight == height && _cachedWidthKey == key)
                return _cachedWidth;
            int width;
            using (var bitmap = new Bitmap(1, 1))
            using (var graphics = Graphics.FromImage(bitmap))
                width = MeasureWidth(graphics, height);
            if (width < 1) width = 1;
            _cachedWidth = width;
            _cachedHeight = height;
            _cachedWidthKey = key;
            return width;
        }

        private void Paint(IntPtr hdc)
        {
            RECT rect;
            GetClientRect(_hwnd, out rect);
            int width = Math.Max(1, rect.Right - rect.Left);
            int height = Math.Max(1, rect.Bottom - rect.Top);
            var memory = CreateCompatibleDC(hdc);
            var bitmap = CreateCompatibleBitmap(hdc, width, height);
            var previous = SelectObject(memory, bitmap);
            try
            {
                using (var graphics = Graphics.FromHdc(memory))
                {
                    graphics.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
                    graphics.Clear(Color.FromArgb(255, 0, 255));
                    Draw(graphics, width, height, _themeKnown && _lightTheme);
                }
                BitBlt(hdc, 0, 0, width, height, memory, 0, 0, SrcCopy);
            }
            finally
            {
                if (previous != IntPtr.Zero) SelectObject(memory, previous);
                DeleteObject(bitmap);
                DeleteDC(memory);
            }
        }

        private int MeasureWidth(Graphics graphics, int height)
        {
            return BuildLayout(graphics, height).Width;
        }

        private void Draw(Graphics graphics, int width, int height, bool light)
        {
            var layout = BuildLayout(graphics, height);
            var outline = light ? Color.FromArgb(32, 32, 32) : Color.White;
            var text = StatusFill(_model);
            var textEdge = light ? Color.White : Color.FromArgb(20, 20, 20);
            using (var font = CreateTextFont(layout.TextFont, true))
            using (var format = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Near })
            {
                if (layout.Line1 != null)
                    DrawOutlined(graphics, layout.Line1, font, layout.Line1Rect, format, text, textEdge);
            }
            if (layout.ShowBattery)
            {
                var fill = FillColor(_model.Color);
                DrawFrame(graphics, layout.Nub, layout.Pen, outline);
                DrawFrame(graphics, layout.Body, layout.Pen, outline);
                if (layout.FillSpan > 0)
                {
                    using (var fillBrush = new SolidBrush(fill))
                    {
                        graphics.FillRectangle(
                            fillBrush,
                            layout.Inner.X,
                            layout.Inner.Y,
                            layout.FillSpan,
                            layout.Inner.Height);
                    }
                }
                var percentText = _model.Percent.ToString();
                using (var digitFont = new Font("Segoe UI", FitDigitFont(graphics, layout.Inner, percentText) + 2, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var digitFormat = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                    DrawOutlined(graphics, percentText, digitFont, layout.Inner, digitFormat, Color.White, Color.FromArgb(20, 20, 20));
            }
            if (layout.ShowBolt)
                DrawBolt(graphics, layout.Bolt, FillColor(_model.Color));
        }

        private Layout BuildLayout(Graphics graphics, int height)
        {
            var layout = new Layout();
            int pad = Math.Max(4, height / 12);
            int content = Math.Max(12, height - pad * 2);
            layout.Pen = 1;
            layout.TextFont = Math.Max(11f, content * 0.34f);
            var line1 = _model == null ? "" : (_model.Line1 ?? "");
            float line1Width = 0;
            float lineHeight = layout.TextFont;
            using (var font = CreateTextFont(layout.TextFont, true))
            {
                if (line1.Length > 0)
                {
                    var measured = graphics.MeasureString(line1, font);
                    line1Width = measured.Width;
                    lineHeight = measured.Height;
                }
            }
            int textWidth = (int)Math.Ceiling(line1Width) + 2;
            int textHeight = line1.Length > 0 ? (int)Math.Ceiling(lineHeight) : 0;
            int gap = Math.Max(2, pad / 3);

            bool showBattery = _model != null && _model.ShowBattery;
            layout.ShowBattery = showBattery;
            layout.ShowBolt = showBattery && _model.ShowBolt;
            int batteryW = 0;
            int batteryH = 0;
            int boltW = 0;
            int boltGap = 0;
            int nubW = 0;
            int bodyW = 0;
            int bodyH = 0;
            if (showBattery)
            {
                int room = content - textHeight - (textHeight > 0 ? gap : 0);
                bodyH = Math.Max(10, Math.Min(room, content * 46 / 100));
                float digitSize = Math.Max(8f, (bodyH - 2) * 0.9f);
                int digitW;
                using (var font = new Font("Segoe UI", digitSize, FontStyle.Bold, GraphicsUnit.Pixel))
                using (var format = new StringFormat(StringFormat.GenericTypographic))
                    digitW = Math.Max(8, (int)Math.Ceiling(graphics.MeasureString("100", font, int.MaxValue, format).Width));
                bodyW = Math.Max(digitW + 6, bodyH * 22 / 10);
                nubW = Math.Max(2, bodyH / 6);
                if (layout.ShowBolt)
                {
                    boltW = Math.Max(7, bodyH * 7 / 10);
                    boltGap = Math.Max(2, pad / 3);
                }
                batteryW = boltW + boltGap + bodyW + nubW;
                batteryH = bodyH;
            }

            int column = Math.Max(textWidth, batteryW);
            int stack = batteryH + (batteryH > 0 && textHeight > 0 ? gap : 0) + textHeight;
            int top = (height - stack) / 2;
            if (showBattery)
            {
                int rowX = pad + Math.Max(0, column - batteryW);
                int batteryX = rowX + boltW + boltGap;
                int nubH = Math.Max(3, bodyH / 3);
                layout.Body = new Rectangle(batteryX, top, bodyW, bodyH);
                layout.Nub = new Rectangle(layout.Body.Right, top + (bodyH - nubH) / 2, nubW, nubH);
                if (layout.ShowBolt)
                    layout.Bolt = new Rectangle(rowX, top, boltW, bodyH);
                int inset = layout.Pen;
                layout.Inner = new Rectangle(
                    layout.Body.X + inset,
                    layout.Body.Y + inset,
                    Math.Max(1, layout.Body.Width - inset * 2),
                    Math.Max(1, layout.Body.Height - inset * 2));
                int fill = _model.Percent <= 0 ? 0 : (int)Math.Round(layout.Inner.Width * (_model.Percent / 100.0));
                if (_model.Percent > 0 && fill < 1) fill = 1;
                if (fill > layout.Inner.Width) fill = layout.Inner.Width;
                layout.FillSpan = fill;
                top += batteryH + gap;
            }
            if (line1.Length > 0)
            {
                layout.Line1 = line1;
                layout.Line1Rect = new RectangleF(pad, top, Math.Max(1, column), lineHeight);
            }
            layout.Width = pad + Math.Max(column, 1) + pad;
            return layout;
        }

        private static void DrawFrame(Graphics graphics, Rectangle bounds, int thickness, Color color)
        {
            if (bounds.Width < 1 || bounds.Height < 1) return;
            int edge = Math.Max(1, thickness);
            if (edge * 2 >= bounds.Width || edge * 2 >= bounds.Height) edge = 1;
            using (var brush = new SolidBrush(color))
            {
                graphics.FillRectangle(brush, bounds.X, bounds.Y, bounds.Width, edge);
                graphics.FillRectangle(brush, bounds.X, bounds.Bottom - edge, bounds.Width, edge);
                graphics.FillRectangle(brush, bounds.X, bounds.Y, edge, bounds.Height);
                graphics.FillRectangle(brush, bounds.Right - edge, bounds.Y, edge, bounds.Height);
            }
        }

        private static void DrawBolt(Graphics graphics, Rectangle body, Color color)
        {
            int midX = body.X + body.Width / 2;
            int top = body.Y + Math.Max(2, body.Height / 8);
            int bottom = body.Bottom - Math.Max(2, body.Height / 8);
            int midY = body.Y + body.Height / 2;
            int half = Math.Max(3, (body.Width - 1) / 2);
            Point[] bolt =
            {
                new Point(midX + half / 3, top),
                new Point(midX - half, midY),
                new Point(midX - half / 5, midY),
                new Point(midX - half / 3, bottom),
                new Point(midX + half, midY),
                new Point(midX + half / 5, midY)
            };
            using (var face = new SolidBrush(color))
                graphics.FillPolygon(face, bolt);
        }

        private static float FitDigitFont(Graphics graphics, Rectangle inner, string text)
        {
            float best = 6f;
            float low = 6f;
            float high = Math.Max(8f, inner.Height);
            using (var format = new StringFormat(StringFormat.GenericTypographic))
            {
                for (var i = 0; i < 10; i++)
                {
                    float mid = (low + high) * 0.5f;
                    using (var font = new Font("Segoe UI", mid, FontStyle.Bold, GraphicsUnit.Pixel))
                    {
                        var measured = graphics.MeasureString(text, font, int.MaxValue, format);
                        if (measured.Width <= inner.Width - 2 && measured.Height <= inner.Height - 2)
                        {
                            best = mid;
                            low = mid;
                        }
                        else
                        {
                            high = mid;
                        }
                    }
                }
            }
            return best;
        }

        private static void DrawOutlined(Graphics graphics, string text, Font font, RectangleF bounds, StringFormat format, Color fill, Color outline)
        {
            using (var edge = new SolidBrush(outline))
            using (var face = new SolidBrush(fill))
            {
                for (var dy = -1; dy <= 1; dy++)
                {
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        if (dx == 0 && dy == 0) continue;
                        graphics.DrawString(text, font, edge, new RectangleF(bounds.X + dx, bounds.Y + dy, bounds.Width, bounds.Height), format);
                    }
                }
                graphics.DrawString(text, font, face, bounds, format);
            }
        }

        private static Font CreateTextFont(float pixelSize, bool bold)
        {
            EnsureTextFont();
            var style = bold ? _textStyle | FontStyle.Bold : _textStyle;
            try
            {
                return new Font(_textFamily, pixelSize, style, GraphicsUnit.Pixel);
            }
            catch (ArgumentException)
            {
                try
                {
                    return new Font(_textFamily, pixelSize, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
                }
                catch (ArgumentException)
                {
                    return new Font(_textFamily, pixelSize, FontStyle.Regular, GraphicsUnit.Pixel);
                }
            }
        }

        private static void EnsureTextFont()
        {
            if (_textFontReady) return;
            _textFontReady = true;
            try
            {
                using (var system = SystemFonts.MessageBoxFont)
                {
                    var style = system.Style;
                    var name = system.FontFamily.Name;
                    if (!string.IsNullOrEmpty(name) && SupportsChinese(name, style))
                    {
                        _textFamily = name;
                        _textStyle = style;
                        return;
                    }
                    if (SupportsChinese(_textFamily, style))
                        _textStyle = style;
                }
            }
            catch (ArgumentException)
            {
            }
        }

        private static bool SupportsChinese(string family, FontStyle style)
        {
            try
            {
                using (var font = new Font(family, 12f, style, GraphicsUnit.Pixel))
                using (var bitmap = new Bitmap(1, 1))
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    var hdc = graphics.GetHdc();
                    var created = font.ToHfont();
                    var previous = IntPtr.Zero;
                    try
                    {
                        previous = SelectObject(hdc, created);
                        var indices = new ushort[2];
                        GetGlyphIndices(hdc, "在附", 2, indices, 1);
                        return indices[0] != 0xFFFF && indices[1] != 0xFFFF;
                    }
                    finally
                    {
                        if (previous != IntPtr.Zero) SelectObject(hdc, previous);
                        DeleteObject(created);
                        graphics.ReleaseHdc(hdc);
                    }
                }
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        private static Color StatusFill(TaskbarStatusText.Model model)
        {
            var line = model == null ? "" : (model.Line1 ?? "");
            if (line.IndexOf("寻找", StringComparison.Ordinal) >= 0)
                return FillColor(TaskbarStatusText.BatteryColor.Charging);
            if (line.IndexOf("离开", StringComparison.Ordinal) >= 0)
                return FillColor(TaskbarStatusText.BatteryColor.Low);
            if (line.IndexOf("已锁定", StringComparison.Ordinal) >= 0)
                return FillColor(TaskbarStatusText.BatteryColor.Full);
            return FillColor(TaskbarStatusText.BatteryColor.Normal);
        }

        private static Color FillColor(TaskbarStatusText.BatteryColor color)
        {
            if (color == TaskbarStatusText.BatteryColor.Low) return Color.FromArgb(239, 68, 68);
            if (color == TaskbarStatusText.BatteryColor.Charging) return Color.FromArgb(245, 158, 11);
            if (color == TaskbarStatusText.BatteryColor.Full) return Color.FromArgb(59, 130, 246);
            return Color.FromArgb(34, 197, 94);
        }

        private void ApplyColorKey()
        {
            var style = GetWindowLong(_hwnd, GwlExStyle);
            SetWindowLong(_hwnd, GwlExStyle, style | WsExLayered | WsExTopMost | WsExToolWindow | WsExNoActivate);
            SetLayeredWindowAttributes(_hwnd, ColorKey, 0, LwaColorKey);
        }

        private void Note(string text)
        {
            if (text == _placeNote) return;
            _placeNote = text;
            LogHelper.WriteLine("任务栏窗口：" + text);
        }

        private static bool SystemUsesLightTheme()
        {
            var value = Microsoft.Win32.Registry.GetValue(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
                "SystemUsesLightTheme",
                0);
            return value is int && (int)value != 0;
        }

        private static void EnsureClass()
        {
            if (_classReady) return;
            _classModule = GetModuleHandle(null);
            if (_colorBrush == IntPtr.Zero)
                _colorBrush = CreateSolidBrush(ColorKey);
            var info = new WNDCLASS
            {
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(DelegateProc),
                hInstance = _classModule,
                hCursor = LoadCursor(IntPtr.Zero, new IntPtr(32512)),
                hbrBackground = _colorBrush,
                lpszClassName = "UnlockServerTaskbarStatus"
            };
            if (RegisterClass(ref info) == 0 && Marshal.GetLastWin32Error() != 1410)
                LogHelper.WriteLine("任务栏窗口：窗口类注册失败");
            _classReady = true;
        }

        private static IntPtr Dispatch(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            TaskbarStatusWindow window;
            if (!Live.TryGetValue(hwnd, out window))
                return DefWindowProc(hwnd, msg, wParam, lParam);
            try
            {
                return window.OnMessage(hwnd, msg, wParam, lParam);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLine("任务栏窗口：" + ex.Message);
                return DefWindowProc(hwnd, msg, wParam, lParam);
            }
        }

        private IntPtr OnMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (hwnd == _host)
                return OnHostMessage(hwnd, msg, wParam, lParam);
            if (msg == WmEraseBkgnd) return new IntPtr(1);
            if (msg == WmMouseActivate) return new IntPtr(MaNoActivate);
            if (msg == WmTimer)
            {
                var previous = _model;
                Compose();
                Place(!Same(previous, _model));
                return IntPtr.Zero;
            }
            if (msg == WmPaint)
            {
                PAINTSTRUCT paint;
                var hdc = BeginPaint(hwnd, out paint);
                try { Paint(hdc); }
                finally { EndPaint(hwnd, ref paint); }
                return IntPtr.Zero;
            }
            if (msg == WmLButtonDown || msg == WmRButtonDown || msg == WmMButtonDown)
            {
                if (_closeMenu != null && _closeMenu())
                    _suppressClick = true;
                return IntPtr.Zero;
            }
            if (msg == WmLButtonUp)
            {
                if (_suppressClick)
                {
                    _suppressClick = false;
                    return IntPtr.Zero;
                }
                if (_open != null) _open();
                return IntPtr.Zero;
            }
            if (msg == WmRButtonUp)
            {
                if (_suppressClick)
                {
                    _suppressClick = false;
                    return IntPtr.Zero;
                }
                if (_menu != null)
                {
                    var point = new POINT
                    {
                        X = unchecked((short)((long)lParam & 0xFFFF)),
                        Y = unchecked((short)(((long)lParam >> 16) & 0xFFFF))
                    };
                    ClientToScreen(hwnd, ref point);
                    _menu(new Point(point.X, point.Y));
                }
                return IntPtr.Zero;
            }
            if (msg == WmDestroy)
            {
                Live.Remove(hwnd);
                if (!_disposed && hwnd == _hwnd)
                    ForgetWidget();
                return IntPtr.Zero;
            }
            return DefWindowProc(hwnd, msg, wParam, lParam);
        }

        private IntPtr OnHostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            if (_taskbarCreated != 0 && msg == _taskbarCreated)
            {
                Note("任务栏已重建");
                _parent = IntPtr.Zero;
                _shown = false;
                Compose();
                Place(true);
                return IntPtr.Zero;
            }
            if (msg == WmTimer)
            {
                var previous = _model;
                Compose();
                Place(!Same(previous, _model));
                return IntPtr.Zero;
            }
            if (msg == WmDestroy)
            {
                Live.Remove(hwnd);
                return IntPtr.Zero;
            }
            return DefWindowProc(hwnd, msg, wParam, lParam);
        }

        private struct Layout
        {
            public int Width;
            public int Pen;
            public int FillSpan;
            public float TextFont;
            public bool ShowBattery;
            public bool ShowBolt;
            public Rectangle Bolt;
            public string Line1;
            public RectangleF Line1Rect;
            public Rectangle Nub;
            public Rectangle Body;
            public Rectangle Inner;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASS
        {
            public uint style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra;
            public int cbWndExtra;
            public IntPtr hInstance;
            public IntPtr hIcon;
            public IntPtr hCursor;
            public IntPtr hbrBackground;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpszMenuName;
            [MarshalAs(UnmanagedType.LPWStr)]
            public string lpszClassName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PAINTSTRUCT
        {
            public IntPtr hdc;
            public bool fErase;
            public RECT rcPaint;
            public bool fRestore;
            public bool fIncUpdate;
            public int reserved1;
            public int reserved2;
            public int reserved3;
            public int reserved4;
            public int reserved5;
            public int reserved6;
            public int reserved7;
            public int reserved8;
        }

        private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        private delegate bool EnumChildProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern ushort RegisterClass(ref WNDCLASS lpWndClass);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateWindowEx(int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
            int x, int y, int nWidth, int nHeight, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ChangeWindowMessageFilter(uint message, uint dwFlag);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string windowName);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, EnumChildProc callback, IntPtr param);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int count);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

        [DllImport("user32.dll")]
        private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

        [DllImport("user32.dll")]
        private static extern IntPtr SetParent(IntPtr hWndChild, IntPtr hWndNewParent);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

        [DllImport("kernel32.dll")]
        private static extern void SetLastError(uint dwErrCode);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool DestroyWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, int crKey, byte bAlpha, int dwFlags);

        [DllImport("user32.dll")]
        private static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT lpPaint);

        [DllImport("user32.dll")]
        private static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT lpPaint);

        [DllImport("user32.dll")]
        private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);

        [DllImport("user32.dll")]
        private static extern IntPtr SetTimer(IntPtr hWnd, IntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

        [DllImport("user32.dll")]
        private static extern bool KillTimer(IntPtr hWnd, IntPtr uIDEvent);

        [DllImport("user32.dll")]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, uint rop);

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(int color);

        [DllImport("gdi32.dll")]
        private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr ho);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetGlyphIndices(IntPtr hdc, string text, int count, ushort[] indices, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string lpModuleName);
    }
}
