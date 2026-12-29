using System.Data;
using System.Diagnostics;

using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;

#pragma warning disable CS0618 // Скрываем предупреждение о WasapiLoopbackCapture в свежем NAudio

namespace MiniPlayerHUD
{
    public partial class OverlayForm
    {
        private const int CompactH = 66;
        private bool _compact;
        private readonly Rectangle _compactPlayRect = new(298, 17, 32, 32);

        private float _marquee;
        private bool _marqueeOn;
        private string _marqueeText = "";
        private int _marqueePause;

        private float _appear = 1f;
        private int _homeTop;
        private int _volTicks, _volPercent;

        private WasapiLoopbackCapture? _capture;
        private readonly NAudio.Dsp.Complex[] _fft = new NAudio.Dsp.Complex[1024];
        private int _fftPos;
        private System.Windows.Forms.Timer? _fxTimer;

        private static string IconFontName() =>
            FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";

        private void InitExtras()
        {
            MouseWheel += (s, e) => ChangeVolume(e.Delta > 0 ? 0.04f : -0.04f);
            MouseDoubleClick += (s, e) =>
            {
                bool onButton = _compact
                    ? _compactPlayRect.Contains(e.Location)
                    : new[] { _pinRect, _gearRect, _playRect, _prevRect, _nextRect, _barRect }.Any(r => r.Contains(e.Location));
                if (e.Button == MouseButtons.Left && !onButton) ToggleCompact();
            };
            VisibleChanged += (s, e) =>
            {
                if (!Visible) return;
                if (_appear >= 1f) _homeTop = Top;
                _appear = 0f;
                Opacity = 0;
            };

            _fxTimer = new System.Windows.Forms.Timer { Interval = 33 };
            _fxTimer.Tick += (s, e) => FxTick();
            _fxTimer.Start();

            try
            {
                _capture = new WasapiLoopbackCapture();
                _capture.DataAvailable += OnAudio;
                _capture.StartRecording();
            }
            catch { } // без аудиоустройства виджет всё равно работает

            FormClosed += (s, e) =>
            {
                _fxTimer?.Stop();
                _fxTimer?.Dispose();
                try { _capture?.StopRecording(); } catch { }
                _capture?.Dispose();
            };
        }

        private void FxTick()
        {
            if (!Visible) return;

            if (_appear < 1f)
            {
                _appear = Math.Min(1f, _appear + 0.1f);
                Top = _homeTop + (int)((1 - _appear) * (1 - _appear) * 24);
            }

            bool hover = Bounds.Contains(Cursor.Position);
            double target = (hover ? 0.97 : 0.84) * _appear;
            if (Math.Abs(Opacity - target) > 0.01) Opacity += (target - Opacity) * 0.35;

            bool redraw = false;
            if (_marqueeOn)
            {
                if (_marqueePause > 0) _marqueePause--;
                else { _marquee += 1f; redraw = true; }
            }
            if (_volTicks > 0) { _volTicks--; redraw = true; }
            if (redraw) Invalidate();
        }

        private void DrawMarquee(Graphics g)
        {
            var area = new RectangleF(16, 14, _compact ? 272 : 248, 26);
            if (_marqueeText != _trackTitle) { _marqueeText = _trackTitle; _marquee = 0; _marqueePause = 60; }

            float w = g.MeasureString(_trackTitle, _titleFont).Width;
            _marqueeOn = w > area.Width;
            if (!_marqueeOn) { g.DrawString(_trackTitle, _titleFont, Brushes.White, area.X, area.Y); return; }

            float loop = w + 40;
            if (_marquee >= loop) { _marquee = 0; _marqueePause = 60; }
            var state = g.Save();
            g.SetClip(area);
            g.DrawString(_trackTitle, _titleFont, Brushes.White, area.X - _marquee, area.Y);
            g.DrawString(_trackTitle, _titleFont, Brushes.White, area.X - _marquee + loop, area.Y);
            g.Restore(state);
        }

        private void DrawCompact(Graphics g)
        {
            DrawMarquee(g);
            g.DrawString(_trackArtist, _artistFont, _mutedBrush, new RectangleF(16, 37, 272, 18), _sfEllipsis);

            g.FillEllipse(Brushes.White, _compactPlayRect);
            var textRect = new RectangleF(_compactPlayRect.X + (_isPlaying ? 0.5f : 1.5f), _compactPlayRect.Y + 0.5f, _compactPlayRect.Width, _compactPlayRect.Height);
            g.DrawString(_isPlaying ? "\uE769" : "\uE768", _iconFont, _darkBrush, textRect, _sfCenter);

            g.FillRectangle(_trackBgBrush, 16, CompactH - 7, Width - 32, 3);
            using var fill = new SolidBrush(_glowColor);
            g.FillRectangle(fill, 16, CompactH - 7, (Width - 32) * _displayRatio, 3);
        }

        private void CompactClick(MouseEventArgs e)
        {
            if (_compactPlayRect.Contains(e.Location)) _ = DoActionAsync("play");
            else if (!_isPinned)
            {
                _dragging = true;
                _dragCursorPoint = Cursor.Position;
                _dragFormPoint = Location;
            }
        }

        private void ToggleCompact()
        {
            _compact = !_compact;
            _dragging = false;
            int shift = Height - CompactH;
            Top += _compact ? shift : -shift;
            _homeTop = Top;

            IntPtr rgn = CreateRoundRectRgn(0, 0, Width, _compact ? CompactH : Height, 22, 22);
            var old = Region;
            Region = Region.FromHrgn(rgn);
            old?.Dispose();
            DeleteObject(rgn);
            Invalidate();
        }

        // Подсказка времени при наведении на полоску и индикатор громкости плеера
        private void DrawOverlayExtras(Graphics g)
        {
            var mouse = PointToClient(Cursor.Position);
            if (!_compact && _barRect.Contains(mouse) && _end.TotalSeconds > 0)
            {
                double ratio = Math.Clamp((double)(mouse.X - _barRect.X) / _barRect.Width, 0, 1);
                var t = TimeSpan.FromTicks((long)(_end.Ticks * ratio));
                DrawBubble(g, t.ToString(@"m\:ss"), Math.Clamp(mouse.X - 24, 8, Width - 56), _barRect.Y - 22, 48);
            }
            if (_volTicks > 0) DrawBubble(g, $"Музыка: {_volPercent}%", (Width - 114) / 2, 6, 114);
        }

        private void DrawBubble(Graphics g, string text, int x, int y, int w)
        {
            var r = new RectangleF(x, y, w, 20);
            using var path = CreateRoundedPath(r, 9);
            using var bg = new SolidBrush(Color.FromArgb(225, 20, 18, 28));
            g.FillPath(bg, path);
            g.DrawString(text, _timeFont, Brushes.White, r, _sfCenter);
        }

        // Меняет громкость ТОЛЬКО у Яндекс Музыки / активного плеера, не трогая звук Windows и игр
        private void ChangeVolume(float delta)
        {
            try
            {
                using var en = new MMDeviceEnumerator();
                using var dev = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var sessions = dev.AudioSessionManager.Sessions;
                bool changed = false;

                for (int i = 0; i < sessions.Count; i++)
                {
                    var s = sessions[i];
                    int pid = (int)s.GetProcessID;
                    if (pid <= 0) continue;

                    string procName;
                    try
                    {
                        using var proc = Process.GetProcessById(pid);
                        procName = proc.ProcessName;
                    }
                    catch { continue; }

                    bool isTarget =
                        procName.Contains("Yandex", StringComparison.OrdinalIgnoreCase) ||
                        procName.Contains("Музыка", StringComparison.OrdinalIgnoreCase) ||
                        procName.Contains("Яндекс", StringComparison.OrdinalIgnoreCase) ||
                        (procName.Length >= 3 && !string.IsNullOrEmpty(_activeAppId) &&
                         _activeAppId.Contains(procName, StringComparison.OrdinalIgnoreCase));

                    if (isTarget)
                    {
                        var vol = s.SimpleAudioVolume;
                        vol.Volume = Math.Clamp(vol.Volume + delta, 0f, 1f);
                        _volPercent = (int)Math.Round(vol.Volume * 100);
                        _volTicks = 45;
                        changed = true;
                    }
                }

                if (changed) Invalidate();
            }
            catch { }
        }

        private void OnAudio(object? sender, WaveInEventArgs e)
        {
            if (_capture == null) return;
            int ch = _capture.WaveFormat.Channels;
            int step = 4 * ch;
            for (int i = 0; i + step <= e.BytesRecorded; i += step)
            {
                _fft[_fftPos].X = BitConverter.ToSingle(e.Buffer, i)
                    * (float)FastFourierTransform.HannWindow(_fftPos, _fft.Length);
                _fft[_fftPos].Y = 0;
                if (++_fftPos < _fft.Length) continue;

                _fftPos = 0;
                FastFourierTransform.FFT(true, 10, _fft);
                int half = _fft.Length / 2;

                for (int b = 0; b < EqCount; b++)
                {
                    int from = Math.Clamp((int)Math.Pow(2, b * 8.0 / EqCount) + b, 1, half - 1);
                    int to = Math.Clamp((int)Math.Pow(2, (b + 1) * 8.0 / EqCount) + b + 1, from + 1, half);
                    float max = 0;
                    for (int k = from; k < to; k++)
                    {
                        float mag = MathF.Sqrt(_fft[k].X * _fft[k].X + _fft[k].Y * _fft[k].Y);
                        if (mag > max) max = mag;
                    }
                    float db = 20f * MathF.Log10(max + 1e-6f);
                    // Повышенная чувствительность, чтобы полоски живо двигались даже на средней громкости
                    float level = Math.Clamp((db + 74f) / 42f, 0.10f, 1f);
                    if (level > _eqTargets[b]) _eqTargets[b] = level;
                }
            }
        }

        private void UpdateEq(ref bool active)
        {
            for (int i = 0; i < EqCount; i++)
            {
                float target = _isPlaying ? _eqTargets[i] : 0.08f;
                float diff = target - _eqBars[i];
                if (Math.Abs(diff) > 0.005f) active = true;
                _eqBars[i] += diff * 0.42f;
                _eqTargets[i] *= 0.88f;
            }
        }
    }
}
