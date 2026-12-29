using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.Media.Control;

namespace MiniPlayerHUD
{
    public class BindConfig
    {
        public string KeyName { get; set; } = "";
        public int VkCode { get; set; } // -1 Mouse4, -2 Mouse5, -3 MButton
        public bool Ctrl { get; set; }
        public bool Alt { get; set; }
        public bool Shift { get; set; }
        public bool IsEmpty => VkCode == 0;
        public override string ToString() => IsEmpty ? "Не задано" :
            (Ctrl ? "Ctrl + " : "") + (Alt ? "Alt + " : "") + (Shift ? "Shift + " : "") +
            (string.IsNullOrEmpty(KeyName) ? $"VK_{VkCode}" : KeyName);
    }

    public class AllBinds
    {
        static BindConfig B(Keys k) => new() { VkCode = (int)k, KeyName = k.ToString(), Ctrl = true };
        public BindConfig PlayPause { get; set; } = B(Keys.Space);
        public BindConfig Next { get; set; } = B(Keys.Right);
        public BindConfig Prev { get; set; } = B(Keys.Left);
        public BindConfig VolUp { get; set; } = B(Keys.Up);
        public BindConfig VolDown { get; set; } = B(Keys.Down);
    }

    public partial class OverlayForm : Form
    {
        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr hMod, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int nCode, IntPtr wParam, IntPtr lParam);
        [DllImport("kernel32.dll", CharSet = CharSet.Auto)] static extern IntPtr GetModuleHandle(string? name);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vKey);
        [DllImport("gdi32.dll")] static extern IntPtr CreateRoundRectRgn(int l, int t, int r, int b, int w, int h);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("user32.dll", SetLastError = true)]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        private static readonly IntPtr HWND_TOPMOST = new(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new(-2);
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;

        private IntPtr _kbdHook, _mouseHook;
        private HookProc? _kbdProc, _mouseProc;
        private readonly string _configPath = Path.Combine(AppContext.BaseDirectory, "binds.json");
        private AllBinds _binds = new();
        private Action<BindConfig>? _capturing;
        private GlobalSystemMediaTransportControlsSessionManager? _manager;

        private Bitmap? _bg, _prevBg;
        private float _coverFade = 1f;
        private string _trackTitle = "Ожидание трека...", _trackArtist = "", _lastTitle = "";
        private string _activeAppId = "";
        private bool _isPlaying, _updating, _reallyExit, _dragging, _isPinned = true;
        private TimeSpan _pos, _end;
        private TimeSpan _lastSmPos = TimeSpan.Zero;
        private DateTimeOffset _lastSmSyncUtc = DateTimeOffset.UtcNow;
        private Point _dragCursorPoint, _dragFormPoint;

        private readonly NotifyIcon _tray;
        private readonly System.Windows.Forms.Timer _uiTimer = new() { Interval = 1000 };
        private readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 33 };

        // Переиспользуемые GDI+ ресурсы (без утечек памяти)
        private readonly Font _titleFont = new("Segoe UI", 12f, FontStyle.Bold);
        private readonly Font _artistFont = new("Segoe UI", 9.5f);
        private readonly Font _timeFont = new("Segoe UI", 8f);
        private readonly Font _iconFont = new(IconFontName(), 11f);
        private readonly Font _playIconFont = new(IconFontName(), 13f);
        private readonly StringFormat _sfEllipsis = new() { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
        private readonly StringFormat _sfCenter = new() { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        private readonly StringFormat _sfRight = new() { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
        private readonly StringFormat _sfLeft = new() { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };
        private readonly SolidBrush _mutedBrush = new(Color.FromArgb(205, 205, 220));
        private readonly SolidBrush _darkBrush = new(Color.FromArgb(20, 18, 28));
        private readonly SolidBrush _trackBgBrush = new(Color.FromArgb(70, 255, 255, 255));

        // Строго симметричные координаты относительно центра формы (Width = 346, центр = 173)
        private readonly Rectangle _pinRect = new(274, 12, 26, 26);
        private readonly Rectangle _gearRect = new(304, 12, 26, 26);
        private readonly Rectangle _prevRect = new(109, 64, 32, 32);
        private readonly Rectangle _playRect = new(151, 58, 44, 44);
        private readonly Rectangle _nextRect = new(205, 64, 32, 32);
        private readonly Rectangle _barRect = new(56, 120, 234, 16);

        private string _hover = "", _pressed = "";
        private float _pressAnim, _displayRatio, _targetRatio, _ripple;
        private float _glowPhase;
        private PointF _rippleCenter;
        private Color _glowColor = Color.FromArgb(140, 125, 220), _targetGlowColor = Color.FromArgb(140, 125, 220);
        private const int EqCount = 16;
        private readonly float[] _eqBars = new float[EqCount], _eqTargets = new float[EqCount];

        public OverlayForm()
        {
            LoadBinds();
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            TopMost = DoubleBuffered = true;
            ShowInTaskbar = false;
            Size = new Size(346, 166);

            var appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
            Icon = appIcon;

            var wa = Screen.PrimaryScreen!.WorkingArea;
            Location = new Point(wa.Right - Width - 20, wa.Bottom - Height - 20);
            IntPtr rgn = CreateRoundRectRgn(0, 0, Width, Height, 22, 22);
            Region = Region.FromHrgn(rgn);
            DeleteObject(rgn);
            _bg = BuildBackground(null);

            var menu = new ContextMenuStrip();
            menu.Items.Add("Показать / Скрыть", null, (s, e) => ToggleVisible());
            menu.Items.Add("Настройки биндов", null, (s, e) => OpenSettings());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Выход", null, (s, e) => { _reallyExit = true; _tray.Visible = false; Application.Exit(); });
            _tray = new NotifyIcon { Icon = appIcon, Text = "MiniPlayerHUD", Visible = true, ContextMenuStrip = menu };
            _tray.DoubleClick += (s, e) => ToggleVisible();

            _uiTimer.Tick += async (s, e) => await UpdateMediaAsync();
            _animTimer.Tick += (s, e) => AnimTick();
            _uiTimer.Start();
            _animTimer.Start();

            Load += async (s, e) =>
            {
                InstallHooks();
                try { _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync(); } catch { }
                await UpdateMediaAsync();
                ApplyTopMost();
            };

            FormClosing += (s, e) =>
            {
                if (!_reallyExit && e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); return; }
                _animTimer.Stop();
                _uiTimer.Stop();
                _animTimer.Dispose();
                _uiTimer.Dispose();
                if (_kbdHook != IntPtr.Zero) UnhookWindowsHookEx(_kbdHook);
                if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);

                _bg?.Dispose();
                _prevBg?.Dispose();
                _titleFont.Dispose();
                _artistFont.Dispose();
                _timeFont.Dispose();
                _iconFont.Dispose();
                _playIconFont.Dispose();
                _sfEllipsis.Dispose();
                _sfCenter.Dispose();
                _sfRight.Dispose();
                _sfLeft.Dispose();
                _mutedBrush.Dispose();
                _darkBrush.Dispose();
                _trackBgBrush.Dispose();
                _tray.ContextMenuStrip?.Dispose();
                _tray.Dispose();
            };

            InitExtras();
        }

        private void ApplyTopMost()
        {
            TopMost = _isPinned;
            SetWindowPos(
                Handle,
                _isPinned ? HWND_TOPMOST : HWND_NOTOPMOST,
                0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | (Visible ? SWP_SHOWWINDOW : 0));
        }

        private void ToggleVisible()
        {
            if (Visible)
            {
                Hide();
            }
            else
            {
                Show();
                Activate();
                ApplyTopMost();
                KickAnim();
            }
        }

        private void KickAnim()
        {
            if (!_animTimer.Enabled) _animTimer.Start();
        }

        private void Press(string id, Rectangle r)
        {
            _pressed = id;
            _pressAnim = 1f;
            _rippleCenter = new PointF(r.X + r.Width / 2f, r.Y + r.Height / 2f);
            _ripple = 1f;
            KickAnim();
        }

        private static Color Lerp(Color a, Color b, float t) => Color.FromArgb(
            Math.Clamp((int)(a.R + (b.R - a.R) * t), 0, 255),
            Math.Clamp((int)(a.G + (b.G - a.G) * t), 0, 255),
            Math.Clamp((int)(a.B + (b.B - a.B) * t), 0, 255));

        private static Color ExtractChillColor(Image img)
        {
            using var thumb = new Bitmap(img, 16, 16);
            int r = 0, g = 0, b = 0, n = 0;
            for (int y = 0; y < 16; y++)
                for (int x = 0; x < 16; x++)
                {
                    var c = thumb.GetPixel(x, y);
                    if (c.GetBrightness() is > 0.15f and < 0.88f) { r += c.R; g += c.G; b += c.B; n++; }
                }
            if (n == 0) return Color.FromArgb(145, 130, 215);
            return Color.FromArgb(
                Math.Clamp((int)(r / n * 0.72 + 60), 85, 240),
                Math.Clamp((int)(g / n * 0.72 + 60), 85, 240),
                Math.Clamp((int)(b / n * 0.72 + 64), 85, 245));
        }

        private Bitmap BuildBackground(Image? cover)
        {
            var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
            using var g = Graphics.FromImage(bmp);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            var full = new Rectangle(0, 0, Width, Height);
            if (cover != null)
            {
                float k = Math.Max((float)Width / cover.Width, (float)Height / cover.Height);
                float w = cover.Width * k, h = cover.Height * k;
                g.DrawImage(cover, (Width - w) / 2f, (Height - h) / 2f, w, h);
            }
            else
            {
                using var b = new LinearGradientBrush(full, Color.FromArgb(40, 26, 62), Color.FromArgb(14, 14, 22), 25f);
                g.FillRectangle(b, full);
            }
            using (var left = new LinearGradientBrush(full, Color.FromArgb(205, 16, 15, 25), Color.FromArgb(85, 16, 15, 25), 0f))
                g.FillRectangle(left, full);
            var low = new Rectangle(0, Height - 84, Width, 84);
            using (var down = new LinearGradientBrush(low, Color.FromArgb(0, 12, 12, 18), Color.FromArgb(232, 12, 12, 18), 90f))
                g.FillRectangle(down, low);
            return bmp;
        }

        private void AnimTick()
        {
            if (!Visible) { _animTimer.Stop(); return; }
            _glowPhase += 0.06f;

            bool active = _isPlaying || _pressAnim > 0.01f || _ripple > 0.02f || _coverFade < 1f
                || _glowColor != _targetGlowColor || Math.Abs(_targetRatio - _displayRatio) > 0.002f;

            _pressAnim *= 0.75f;
            _ripple *= 0.82f;
            _displayRatio += (_targetRatio - _displayRatio) * 0.24f;
            _glowColor = Lerp(_glowColor, _targetGlowColor, 0.14f);
            if (Math.Abs(_glowColor.R - _targetGlowColor.R) + Math.Abs(_glowColor.G - _targetGlowColor.G)
                + Math.Abs(_glowColor.B - _targetGlowColor.B) < 12) _glowColor = _targetGlowColor;

            if (_coverFade < 1f && (_coverFade += 0.10f) >= 1f)
            {
                _coverFade = 1f;
                _prevBg?.Dispose();
                _prevBg = null;
            }

            UpdateEq(ref active);
            Invalidate();
            if (!active) _animTimer.Stop();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            int curH = _compact ? CompactH : Height;

            // 1. Фон с плавным crossfade
            if (_prevBg != null) g.DrawImage(_prevBg, 0, 0, Width, Height);
            if (_bg != null)
            {
                if (_coverFade >= 0.99f)
                {
                    g.DrawImage(_bg, 0, 0, Width, Height);
                }
                else
                {
                    using var attr = new ImageAttributes();
                    attr.SetColorMatrix(new ColorMatrix { Matrix33 = _coverFade });
                    g.DrawImage(_bg, new Rectangle(0, 0, Width, Height), 0, 0, _bg.Width, _bg.Height, GraphicsUnit.Pixel, attr);
                }
            }

            // 2. Мягкий дышащий ambient-глоу по периметру карточки (под цвет трека)
            float pulse = _isPlaying ? (0.72f + 0.28f * MathF.Sin(_glowPhase)) : 0.45f;
            for (int i = 3; i >= 1; i--)
            {
                float inset = i * 1.4f;
                using var glowPath = CreateRoundedPath(new RectangleF(inset, inset, Width - inset * 2f, curH - inset * 2f), 11);
                int alpha = Math.Clamp((int)((62 - i * 14) * pulse), 8, 120);
                using var glowPen = new Pen(Color.FromArgb(alpha, _glowColor), 2.4f);
                g.DrawPath(glowPen, glowPath);
            }
            using (var borderPath = CreateRoundedPath(new RectangleF(0.8f, 0.8f, Width - 1.6f, curH - 1.6f), 11))
            using (var borderPen = new Pen(Color.FromArgb((int)(145 * pulse), _glowColor), 1.4f))
                g.DrawPath(borderPen, borderPath);

            if (_compact) { DrawCompact(g); DrawOverlayExtras(g); return; }

            // 3. Мягкое сияние за центральной кнопкой Play/Pause
            using (var playGlowPath = new GraphicsPath())
            {
                float pad = 16f + 4f * pulse;
                playGlowPath.AddEllipse(_playRect.X - pad, _playRect.Y - pad, _playRect.Width + pad * 2, _playRect.Height + pad * 2);
                using var pgb = new PathGradientBrush(playGlowPath)
                {
                    CenterColor = Color.FromArgb((int)(105 * pulse), _glowColor),
                    SurroundColors = new[] { Color.FromArgb(0, _glowColor) }
                };
                g.FillPath(pgb, playGlowPath);
            }

            // 4. Волна (ripple) при нажатии
            if (_ripple > 0.02f)
            {
                float r = 6 + (1 - _ripple) * 40;
                using var pen = new Pen(Color.FromArgb((int)(_ripple * 150), _glowColor), 2f);
                g.DrawEllipse(pen, _rippleCenter.X - r, _rippleCenter.Y - r, r * 2, r * 2);
            }

            // 5. Название трека (бегущая строка) и исполнитель
            DrawMarquee(g);
            g.DrawString(_trackArtist, _artistFont, _mutedBrush, new RectangleF(16, 38, 248, 20), _sfEllipsis);

            // 6. Кнопки управления
            Button(g, "pin", _pinRect, () =>
            {
                using var b = new SolidBrush(Color.FromArgb(_isPinned ? 95 : 28, _isPinned ? _glowColor : Color.White));
                g.FillEllipse(b, _pinRect);
                g.DrawString("\uE718", _iconFont, Brushes.White, _pinRect, _sfCenter);
            });
            Button(g, "gear", _gearRect, () =>
            {
                if (_hover == "gear")
                {
                    using var gb = new SolidBrush(Color.FromArgb(45, 255, 255, 255));
                    g.FillEllipse(gb, _gearRect);
                }
                g.DrawString("\uE713", _iconFont, Brushes.White, _gearRect, _sfCenter);
            });
            Button(g, "play", _playRect, () =>
            {
                g.FillEllipse(Brushes.White, _playRect);
                var textRect = new RectangleF(_playRect.X + (_isPlaying ? 0.5f : 2f), _playRect.Y + 0.5f, _playRect.Width, _playRect.Height);
                g.DrawString(_isPlaying ? "\uE769" : "\uE768", _playIconFont, _darkBrush, textRect, _sfCenter);
            });
            Button(g, "prev", _prevRect, () => g.DrawString("\uE892", _iconFont, Brushes.White, _prevRect, _sfCenter));
            Button(g, "next", _nextRect, () => g.DrawString("\uE893", _iconFont, Brushes.White, _nextRect, _sfCenter));

            // 7. Время и кликабельная полоска прогресса (выровнены по одной оси Y)
            g.DrawString($"{_pos:m\\:ss}", _timeFont, _mutedBrush, new RectangleF(14, _barRect.Y, 38, _barRect.Height), _sfLeft);
            g.DrawString($"{_end:m\\:ss}", _timeFont, _mutedBrush, new RectangleF(Width - 52, _barRect.Y, 38, _barRect.Height), _sfRight);

            float h = _hover == "bar" ? 6f : 4f;
            float y = _barRect.Y + (_barRect.Height - h) / 2f;
            using (var back = CreateRoundedPath(new RectangleF(_barRect.X, y, _barRect.Width, h), h / 2f))
                g.FillPath(_trackBgBrush, back);

            if (_end.TotalSeconds > 0)
            {
                float fillW = Math.Max(h, _barRect.Width * _displayRatio);
                using (var fill = CreateRoundedPath(new RectangleF(_barRect.X, y, fillW, h), h / 2f))
                using (var b = new SolidBrush(Lerp(Color.White, _glowColor, 0.25f)))
                    g.FillPath(b, fill);

                if (_hover == "bar")
                {
                    float knob = 9f;
                    g.FillEllipse(Brushes.White, _barRect.X + fillW - knob / 2f, y + h / 2f - knob / 2f, knob, knob);
                }
            }

            // 8. Мини-эквалайзер снизу (скруглённые полосочки по центру)
            float eqAreaW = 192f;
            float eqStartX = (Width - eqAreaW) / 2f;
            float eqBaseY = Height - 9f;
            float barW = 6f;
            float gap = (eqAreaW - EqCount * barW) / (EqCount - 1);
            var eqBaseColor = Lerp(_glowColor, Color.White, 0.30f);

            for (int i = 0; i < EqCount; i++)
            {
                float bh = Math.Max(2.8f, _eqBars[i] * 18f);
                float bx = eqStartX + i * (barW + gap);
                float by = eqBaseY - bh;
                int alpha = _isPlaying ? Math.Clamp((int)(120 + _eqBars[i] * 125), 90, 245) : 70;
                using var eqPath = CreateRoundedPath(new RectangleF(bx, by, barW, bh), barW / 2f);
                using var eqBrush = new SolidBrush(Color.FromArgb(alpha, eqBaseColor));
                g.FillPath(eqBrush, eqPath);
            }

            DrawOverlayExtras(g);
        }

        private void Button(Graphics g, string id, Rectangle r, Action draw)
        {
            float k = (_hover == id ? 1.1f : 1f) - (_pressed == id ? 0.2f * _pressAnim : 0f);
            var state = g.Save();
            float cx = r.X + r.Width / 2f, cy = r.Y + r.Height / 2f;
            g.TranslateTransform(cx, cy);
            g.ScaleTransform(k, k);
            g.TranslateTransform(-cx, -cy);
            draw();
            g.Restore(state);
        }

        private static GraphicsPath CreateRoundedPath(RectangleF r, float radius)
        {
            var p = new GraphicsPath();
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        private string HitTest(Point p) =>
            _pinRect.Contains(p) ? "pin" : _gearRect.Contains(p) ? "gear" : _playRect.Contains(p) ? "play" :
            _prevRect.Contains(p) ? "prev" : _nextRect.Contains(p) ? "next" : _barRect.Contains(p) ? "bar" : "";

        protected override async void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            if (_compact) { CompactClick(e); return; }
            switch (HitTest(e.Location))
            {
                case "pin": Press("pin", _pinRect); _isPinned = !_isPinned; ApplyTopMost(); break;
                case "gear": Press("gear", _gearRect); OpenSettings(); break;
                case "play": Press("play", _playRect); await DoActionAsync("play"); break;
                case "prev": Press("prev", _prevRect); await DoActionAsync("prev"); break;
                case "next": Press("next", _nextRect); await DoActionAsync("next"); break;
                case "bar": await SeekAsync(e.X - _barRect.X); break;
                default:
                    if (_isPinned) break;
                    _dragging = true;
                    _dragCursorPoint = Cursor.Position;
                    _dragFormPoint = Location;
                    break;
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            _hover = _compact ? "" : HitTest(e.Location);
            Cursor = _hover != "" ? Cursors.Hand : Cursors.Default;
            if (_dragging)
            {
                Location = new Point(_dragFormPoint.X + Cursor.Position.X - _dragCursorPoint.X,
                    _dragFormPoint.Y + Cursor.Position.Y - _dragCursorPoint.Y);
                _homeTop = Top;
            }
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = ""; Invalidate(); }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _dragging = false; }

        private void InstallHooks()
        {
            _kbdProc = KeyboardHook;
            _mouseProc = MouseHook;
            using var process = Process.GetCurrentProcess();
            IntPtr mod = GetModuleHandle(process.MainModule!.ModuleName);
            _kbdHook = SetWindowsHookEx(13, _kbdProc, mod, 0);
            _mouseHook = SetWindowsHookEx(14, _mouseProc, mod, 0);
        }

        private static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

        private IntPtr KeyboardHook(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0 && (wParam == 0x100 || wParam == 0x104))
            {
                int vk = Marshal.ReadInt32(lParam);
                if (vk is not (16 or 17 or 18 or >= 160 and <= 165) && HandleKey(vk, ((Keys)vk).ToString()))
                    return 1;
            }
            return CallNextHookEx(_kbdHook, code, wParam, lParam);
        }

        private IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code >= 0 && (wParam == 0x207 || wParam == 0x20B))
            {
                int x = (Marshal.ReadInt32(lParam, 8) >> 16) & 0xFFFF;
                bool eaten = wParam == 0x207 ? HandleKey(-3, "MButton") : HandleKey(x == 1 ? -1 : -2, x == 1 ? "Mouse4" : "Mouse5");
                if (eaten) return 1;
            }
            return CallNextHookEx(_mouseHook, code, wParam, lParam);
        }

        private bool HandleKey(int vk, string name)
        {
            var key = new BindConfig { VkCode = vk, KeyName = name, Ctrl = Down(0x11), Alt = Down(0x12), Shift = Down(0x10) };
            if (_capturing is { } done)
            {
                _capturing = null;
                BeginInvoke(() => done(key));
                return true;
            }
            bool Is(BindConfig b) => !b.IsEmpty && b.VkCode == key.VkCode && b.Ctrl == key.Ctrl && b.Alt == key.Alt && b.Shift == key.Shift;
            if (Is(_binds.PlayPause)) BeginInvoke(async () => { Press("play", _playRect); await DoActionAsync("play"); });
            else if (Is(_binds.Next)) BeginInvoke(async () => { Press("next", _nextRect); await DoActionAsync("next"); });
            else if (Is(_binds.Prev)) BeginInvoke(async () => { Press("prev", _prevRect); await DoActionAsync("prev"); });
            else if (Is(_binds.VolUp)) BeginInvoke(() => ChangeVolume(0.05f));
            else if (Is(_binds.VolDown)) BeginInvoke(() => ChangeVolume(-0.05f));
            return false;
        }

        private async Task DoActionAsync(string action)
        {
            try
            {
                var s = _manager?.GetCurrentSession();
                if (s == null) return;
                if (action == "next") await s.TrySkipNextAsync();
                else if (action == "prev") await s.TrySkipPreviousAsync();
                else await s.TryTogglePlayPauseAsync();
                await Task.Delay(120);
                await UpdateMediaAsync();
            }
            catch { }
        }

        private async Task SeekAsync(int x)
        {
            try
            {
                var s = _manager?.GetCurrentSession();
                if (s == null || _end.TotalSeconds <= 0) return;
                double ratio = Math.Clamp((double)x / _barRect.Width, 0, 1);
                var targetTime = TimeSpan.FromTicks((long)(_end.Ticks * ratio));
                _pos = targetTime;
                _lastSmPos = targetTime;
                _lastSmSyncUtc = DateTimeOffset.UtcNow;
                _targetRatio = (float)ratio;
                KickAnim();
                await s.TryChangePlaybackPositionAsync(targetTime.Ticks);
                await UpdateMediaAsync();
            }
            catch { }
        }

        private async Task UpdateMediaAsync()
        {
            if (!Visible || _updating) return;
            _updating = true;
            try
            {
                var s = _manager?.GetCurrentSession();
                if (s == null) return;

                _activeAppId = s.SourceAppUserModelId ?? "";
                var info = await s.TryGetMediaPropertiesAsync();
                var line = s.GetTimelineProperties();
                string newTitle = string.IsNullOrWhiteSpace(info.Title) ? "Без названия" : info.Title;
                bool titleChanged = newTitle != _lastTitle;

                _trackTitle = newTitle;
                _trackArtist = info.Artist ?? "";
                _end = line.EndTime;
                _isPlaying = s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                // Плавный локальный расчёт позиции (чинит зависание времени на 0:00 в Яндекс Музыке)
                if (titleChanged)
                {
                    _lastSmPos = line.Position;
                    _lastSmSyncUtc = (line.LastUpdatedTime.Year > 2000) ? line.LastUpdatedTime : DateTimeOffset.UtcNow;
                }
                else if (line.Position != _lastSmPos)
                {
                    _lastSmPos = line.Position;
                    _lastSmSyncUtc = (line.LastUpdatedTime.Year > 2000) ? line.LastUpdatedTime : DateTimeOffset.UtcNow;
                }

                if (_isPlaying)
                {
                    var anchor = (line.LastUpdatedTime.Year > 2000 && line.LastUpdatedTime >= _lastSmSyncUtc)
                        ? line.LastUpdatedTime
                        : _lastSmSyncUtc;
                    var elapsed = DateTimeOffset.UtcNow - anchor;
                    _pos = _lastSmPos + (elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero);
                    if (_end > TimeSpan.Zero && _pos > _end) _pos = _end;
                }
                else
                {
                    _pos = line.Position;
                    _lastSmPos = line.Position;
                    _lastSmSyncUtc = DateTimeOffset.UtcNow;
                }

                _targetRatio = _end.TotalSeconds > 0 ? (float)Math.Clamp(_pos.TotalSeconds / _end.TotalSeconds, 0, 1) : 0;

                if (titleChanged && info.Thumbnail != null)
                {
                    using var stream = await info.Thumbnail.OpenReadAsync();
                    using var ms = new MemoryStream();
                    await stream.AsStreamForRead().CopyToAsync(ms);
                    ms.Position = 0;
                    using var cover = Image.FromStream(ms);
                    _targetGlowColor = ExtractChillColor(cover);
                    _prevBg?.Dispose();
                    _prevBg = _bg;
                    _bg = BuildBackground(cover);
                    _coverFade = 0f;
                    _lastTitle = newTitle;
                }
                else if (titleChanged)
                {
                    _lastTitle = newTitle;
                }

                KickAnim();
                Invalidate();
            }
            catch { }
            finally { _updating = false; }
        }

        private void OpenSettings()
        {
            using var dlg = new Form
            {
                Text = "Настройка биндов",
                ClientSize = new Size(310, 224),
                FormBorderStyle = FormBorderStyle.FixedToolWindow,
                StartPosition = FormStartPosition.CenterScreen,
                TopMost = true,
                BackColor = Color.FromArgb(26, 24, 34),
                ForeColor = Color.White
            };
            int y = 12;
            void Row(string text, BindConfig current, Action<BindConfig> set)
            {
                var btn = new Button
                {
                    Text = current.ToString(),
                    Location = new Point(144, y),
                    Size = new Size(152, 28),
                    FlatStyle = FlatStyle.Flat,
                    BackColor = Color.FromArgb(46, 44, 58),
                    ForeColor = Color.White
                };
                btn.Click += (s, e) =>
                {
                    btn.Text = "Нажми клавишу / мышь...";
                    _capturing = bind => { set(bind); btn.Text = bind.ToString(); SaveBinds(); };
                };
                dlg.Controls.Add(new Label { Text = text, Location = new Point(12, y + 6), AutoSize = true });
                dlg.Controls.Add(btn);
                y += 36;
            }
            Row("Пауза / Плей:", _binds.PlayPause, b => _binds.PlayPause = b);
            Row("Следующий трек:", _binds.Next, b => _binds.Next = b);
            Row("Прошлый трек:", _binds.Prev, b => _binds.Prev = b);
            Row("Громкость +:", _binds.VolUp, b => _binds.VolUp = b);
            Row("Громкость -:", _binds.VolDown, b => _binds.VolDown = b);

            dlg.Controls.Add(new Label
            {
                Text = "Работают NumPad, стрелки, буквы и Mouse4/Mouse5.",
                Location = new Point(12, y + 4),
                AutoSize = true,
                ForeColor = Color.FromArgb(165, 165, 185),
                Font = new Font("Segoe UI", 7.5f)
            });

            dlg.ShowDialog(this);
            _capturing = null;
        }

        private void LoadBinds()
        {
            try { _binds = JsonSerializer.Deserialize<AllBinds>(File.ReadAllText(_configPath)) ?? new(); }
            catch { _binds = new(); }
        }

        private void SaveBinds()
        {
            try { File.WriteAllText(_configPath, JsonSerializer.Serialize(_binds, new JsonSerializerOptions { WriteIndented = true })); }
            catch { }
        }
    }
}
