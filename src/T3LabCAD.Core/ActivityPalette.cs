using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Windows.Forms;
using Autodesk.AutoCAD.Windows;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace T3LabCAD.Core
{
    /// <summary>The Agent Cursors bar: a dockable AutoCAD palette with each AI app, its goal and tasks, what runs now and the last steps.</summary>
    internal sealed class ActivityPalette : IDisposable
    {
        static readonly Guid PaletteId = new Guid("8C2E6B71-4D3A-4F0E-9B5A-1E7D2C9F3A60");
        readonly PaletteSet _set;
        readonly ActivityView _view;
        bool _disposed;

        public bool Alive => !_disposed;

        public bool Visible
        {
            get
            {
                try { return !_disposed && _set.Visible; }
                catch (Exception) { return false; }
            }
        }

        public ActivityPalette()
        {
            _view = new ActivityView();
            _set = new PaletteSet(T3Style.Title, PaletteId)
            {
                Style = PaletteSetStyles.ShowCloseButton | PaletteSetStyles.ShowAutoHideButton | PaletteSetStyles.ShowPropertiesMenu,
                MinimumSize = new Size(260, 280),
                DockEnabled = DockSides.Left | DockSides.Right,
            };
            _set.Add("Activity", _view);
            _set.StateChanged += OnStateChanged;
            _set.Visible = true;
        }

        void OnStateChanged(object sender, PaletteSetStateEventArgs e)
        {
            // Hide comes from the X, but also from HIDEPALETTES, clean screen, a workspace switch or no drawing open:
            // the bar just stays closed (T3CURSORS opens it again, or turns Agent Cursors off when it is open).
            if (!_disposed && e.NewState == StateEventIndex.Show) _view.Invalidate(true);   // also after a COLORTHEME switch
        }

        /// <summary>New content; reveal = open the bar if it is closed (refreshes never reopen a bar the user closed).</summary>
        public void Show(AgentCursors.View view, bool reveal)
        {
            if (_disposed) return;
            _view.SetView(view);
            if (reveal && !_set.Visible) _set.Visible = true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                _set.StateChanged -= OnStateChanged;
                _view.Stop();
                _set.Visible = false;
                _set.Dispose();
            }
            catch (Exception) { /* AutoCAD is closing */ }
        }
    }

    /// <summary>
    /// The content of the bar, laid out like T3Lab Revit MCP's bar (same order, words and T3Style colours; COLORTHEME picks
    /// light or dark): a header (how many agents, their state), then per agent a card with its pointer, name, status, counts,
    /// goal, plan with progress and the band of what runs now; RECENT, one line per step (agent chip, time); then Show on
    /// drawing / Follow and Pause / Select / Replay / Clear. One owner-drawn canvas (scrolls when taller) + controls.
    /// </summary>
    internal sealed class ActivityView : UserControl
    {
        const string Host = "AutoCAD", Place = "drawing";

        sealed class Canvas : Panel
        {
            public Canvas()
            {
                DoubleBuffered = true;
                ResizeRedraw = true;
                AutoScroll = true;
            }

            protected override void OnScroll(ScrollEventArgs se)
            {
                base.OnScroll(se);
                Invalidate();
            }

            protected override void OnMouseWheel(MouseEventArgs e)
            {
                base.OnMouseWheel(e);
                Invalidate();
            }
        }

        /// <summary>
        /// Under the canvas: the two check boxes on one line, then the buttons in equal columns: four in a row when they
        /// fit, else two rows of two (one column only when even that would cut a label). Short buttons (text + 6 px at 100 %).
        /// </summary>
        sealed class Footer : Panel
        {
            float K => DeviceDpi / 96f;

            int S(float px) => (int)Math.Round(px * K);

            protected override void OnResize(EventArgs e)
            {
                base.OnResize(e);
                PerformLayout();
            }

            protected override void OnLayout(LayoutEventArgs e)
            {
                base.OnLayout(e);
                int pad = S(8), gap = S(4), width = ClientSize.Width - 2 * pad;
                if (width <= 0) return;
                int x = pad, y = S(6), line = 0;
                var buttons = new List<Button>();
                foreach (Control c in Controls)
                {
                    if (c is Button b) { buttons.Add(b); continue; }
                    Size size = c.GetPreferredSize(Size.Empty);
                    if (x > pad && x + size.Width > pad + width)
                    {
                        x = pad;
                        y += line + gap;
                        line = 0;
                    }
                    c.SetBounds(x, y, size.Width, size.Height);
                    x += size.Width + S(14);
                    line = Math.Max(line, size.Height);
                }
                y += line + S(6);

                if (buttons.Count > 0)
                {
                    int widest = buttons.Max(b => TextRenderer.MeasureText(b.Text, b.Font).Width) + S(14);
                    // the most equal columns in which every label shows whole: 4, else 2, else 1 (a very narrow bar)
                    int cols = buttons.Count;
                    while (cols > 1 && cols * widest + (cols - 1) * gap > width) cols = cols > 2 ? 2 : 1;
                    int w = (width - (cols - 1) * gap) / cols, h = TextRenderer.MeasureText("Ag", Font).Height + S(6);
                    for (int i = 0; i < buttons.Count; i++)
                    {
                        int col = i % cols, row = i / cols;
                        // the last column takes the pixels the division left over, so the right edges line up
                        int bw = col == cols - 1 ? pad + width - (pad + col * (w + gap)) : w;
                        buttons[i].SetBounds(pad + col * (w + gap), y + row * (h + gap), bw, h);
                    }
                    int rows = (buttons.Count + cols - 1) / cols;
                    y += rows * h + (rows - 1) * gap;
                }
                int height = y + S(8);
                if (Height != height) Height = height;
            }
        }

        readonly Canvas _canvas = new Canvas { Dock = DockStyle.Fill };
        readonly Footer _buttons = new Footer { Dock = DockStyle.Bottom };
        readonly Button _pause, _select, _replay, _clear;
        readonly CheckBox _onDrawing, _follow;
        readonly ToolTip _tips = new ToolTip();
        readonly Timer _tick = new Timer { Interval = 500 };
        AgentCursors.View _model = new AgentCursors.View();
        DateTime _modelAt = DateTime.Now;
        string _feedTop;      // the newest step drawn
        int _feedShift;       // new steps on top since the last paint: the rows the person scrolled to stay in view
        bool _updating;
        T3Style.Palette _p = T3Style.Dark;

        readonly Font _font = new Font("Segoe UI", 9f), _bold = new Font("Segoe UI", 9f, FontStyle.Bold), _small = new Font("Segoe UI", 8f),
            _italic = new Font("Segoe UI", 8f, FontStyle.Italic);
        // GDI+ objects are cached per colour (a handful) and disposed with the control: no allocation per repaint
        readonly Dictionary<int, SolidBrush> _brushes = new Dictionary<int, SolidBrush>();
        readonly Dictionary<int, Pen> _pens = new Dictionary<int, Pen>();

        static Color C(uint argb) => AgentCursors.C(argb);

        SolidBrush B(Color c)
        {
            if (!_brushes.TryGetValue(c.ToArgb(), out SolidBrush b)) _brushes[c.ToArgb()] = b = new SolidBrush(c);
            return b;
        }

        SolidBrush B(uint argb) => B(C(argb));

        Pen P(Color c)
        {
            if (!_pens.TryGetValue(c.ToArgb(), out Pen p)) _pens[c.ToArgb()] = p = new Pen(c, 1f);
            return p;
        }

        /// <summary>The action's colour (T3Style, the same in T3Lab Revit MCP).</summary>
        public static Color ActionColor(ActionKind kind) => C(T3Style.Action(kind.ToString()));

        public ActivityView()
        {
            Font = _font;
            _onDrawing = MakeCheck(T3Style.ShowOn(Place), "show_on_drawing", T3Style.ShowOnTip(Place));
            _follow = MakeCheck(T3Style.Follow, "zoom_to_work", T3Style.FollowTip(Host));
            _pause = MakeButton(T3Style.Pause, T3Style.PauseTip, (s, e) => AgentCursors.SetPaused(!_model.Paused));
            _select = MakeButton(T3Style.Select, T3Style.SelectTip("entity"), (s, e) => AgentCursors.SelectTouched());
            _replay = MakeButton(T3Style.Replay, T3Style.ReplayTip, (s, e) => AgentCursors.Replay());
            _clear = MakeButton(T3Style.Clear, T3Style.ClearTip, (s, e) => AgentCursors.ClearFeed());
            Controls.Add(_canvas);
            Controls.Add(_buttons);
            _canvas.Paint += PaintCanvas;
            _tick.Tick += (s, e) =>
            {
                try
                {
                    // the seconds count, "in line" -> "waiting for AutoCAD", thinking -> idle: a fresh snapshot (main thread)
                    if (_model.Agents.Any(a => a.Working || a.State == AgentCursors.AgentState.Thinking)) SetView(AgentCursors.Snapshot());
                    else if ((_model.Feed.Count > 0 || _model.Files.Count > 0) && DateTime.Now.Second % 5 == 0) _canvas.Invalidate();   // "3 min ago"
                }
                catch (Exception ex) { Log.Error("agent cursors bar tick: " + ex.Message); }
            };
            _tick.Start();
            ApplyTheme();
        }

        Button MakeButton(string text, string tip, EventHandler click)
        {
            var b = new Button { Text = text, FlatStyle = FlatStyle.Flat, Margin = Padding.Empty, Padding = Padding.Empty, TextAlign = ContentAlignment.MiddleCenter };
            _tips.SetToolTip(b, tip);
            b.Click += (s, e) =>
            {
                try { click(s, e); }
                catch (Exception ex) { Log.Error("agent cursors button: " + ex.Message); }
            };
            _buttons.Controls.Add(b);
            return b;
        }

        CheckBox MakeCheck(string text, string option, string tip)
        {
            var c = new CheckBox { Text = text, AutoSize = true, Margin = Padding.Empty };
            _tips.SetToolTip(c, tip);
            c.CheckedChanged += (s, e) => { if (!_updating) AgentCursors.SetOption(option, c.Checked); };
            _buttons.Controls.Add(c);
            return c;
        }

        static bool Dark()
        {
            try { return Convert.ToInt32(AcApp.GetSystemVariable("COLORTHEME")) == 0; }
            catch (Exception) { return true; }
        }

        void ApplyTheme()
        {
            _p = T3Style.For(Dark());
            BackColor = _canvas.BackColor = _buttons.BackColor = C(_p.Bg);
            foreach (Control c in _buttons.Controls)
            {
                c.ForeColor = C(_p.Text);
                c.BackColor = c is Button ? C(_p.Card) : C(_p.Bg);
                if (c is Button b) b.FlatAppearance.BorderColor = C(_p.Line);
            }
            if (_model.Paused)
            {
                _pause.BackColor = Color.FromArgb(0x33, C(_p.Warn));
                _pause.FlatAppearance.BorderColor = C(_p.Warn);
            }
        }

        static string Key(AgentCursors.StepView s) => s == null ? null : s.Agent + "|" + s.Caption + "|" + s.When.Ticks;

        public void SetView(AgentCursors.View view)
        {
            if (_feedTop != null)
            {
                int at = view.Feed.FindIndex(x => Key(x) == _feedTop);
                if (at > 0) _feedShift += at;
            }
            _feedTop = Key(view.Feed.FirstOrDefault());
            _model = view;
            _modelAt = DateTime.Now;
            _updating = true;
            try
            {
                _pause.Text = view.Paused ? T3Style.Resume : T3Style.Pause;
                _onDrawing.Checked = view.ShowOnDrawing;
                _follow.Checked = view.ZoomToWork;
                _follow.Enabled = view.ShowOnDrawing;
                _select.Text = T3Style.SelectLabel(view.Touched);
                _select.Enabled = view.Touched > 0;
                _buttons.PerformLayout();
                ApplyTheme();
            }
            finally { _updating = false; }
            _canvas.Invalidate();
        }

        public void Stop()
        {
            _tick.Stop();
            _tick.Dispose();
        }

        // ---------------------------------------------------------------- drawing
        // Every size comes from the fonts and the screen's DPI (S = 96-dpi pixels scaled): at 125 % or 150 % the rows grow
        // with the text instead of overlapping. Text goes through TextRenderer (GDI, like the buttons): Vietnamese marks and
        // ellipsis are drawn the same as in the rest of AutoCAD.

        const TextFormatFlags Flags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        const TextFormatFlags OneLine = Flags | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter;
        const TextFormatFlags Wrapped = Flags | TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.EndEllipsis;
        static readonly Size Unbounded = new Size(int.MaxValue, int.MaxValue);
        float _k = 1f;
        int _hFont, _hBold, _hSmall;

        int S(float px) => (int)Math.Round(px * _k);

        static int LineHeight(Graphics g, Font f) => TextRenderer.MeasureText(g, "ẤỹgÁ", f, Unbounded, Flags).Height;

        static int TextWidth(Graphics g, string text, Font f) =>
            string.IsNullOrEmpty(text) ? 0 : TextRenderer.MeasureText(g, text, f, Unbounded, Flags | TextFormatFlags.SingleLine).Width;

        static void Draw(Graphics g, string text, Font f, Color c, int x, int y, int w, int h, TextFormatFlags extra = 0)
        {
            if (w > 0 && !string.IsNullOrEmpty(text)) TextRenderer.DrawText(g, text, f, new Rectangle(x, y, w, h), c, OneLine | extra);
        }

        /// <summary>Wrapped text, at most maxLines lines: its height (drawn only when draw).</summary>
        int Block(Graphics g, bool draw, string text, Font f, Color c, int x, int y, int w, int line, int maxLines)
        {
            if (w <= 0 || string.IsNullOrEmpty(text)) return 0;
            int h = Math.Min(Math.Max(line, TextRenderer.MeasureText(g, text, f, new Size(w, int.MaxValue), Wrapped).Height), line * maxLines);
            if (draw) TextRenderer.DrawText(g, text, f, new Rectangle(x, y, w, h), c, Wrapped);
            return h;
        }

        static void Round(Graphics g, Brush b, RectangleF r, float radius)
        {
            float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
            if (d < 1) { g.FillRectangle(b, r); return; }
            using (var path = new GraphicsPath())
            {
                path.AddArc(r.X, r.Y, d, d, 180, 90);
                path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                path.CloseFigure();
                g.FillPath(b, path);
            }
        }

        /// <summary>A small pill: tinted wash and coloured text (the overall state) or pastel wash and dark ink (an agent).</summary>
        void Chip(Graphics g, string text, Color back, Color ink, int x, int y, int w, int h)
        {
            Round(g, B(back), new RectangleF(x, y, w, h), h / 2f);
            Draw(g, text, _small, ink, x, y, w, h, TextFormatFlags.HorizontalCenter);
        }

        void PaintCanvas(object sender, PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            _k = g.DpiY / 96f;
            _hFont = LineHeight(g, _font);
            _hBold = LineHeight(g, _bold);
            _hSmall = LineHeight(g, _small);
            int pad = S(10), x = pad, inner = Math.Max(S(120), _canvas.ClientSize.Width - 2 * pad);
            int top = _canvas.AutoScrollPosition.Y, y = top + S(8);
            double since = (DateTime.Now - _modelAt).TotalSeconds;
            var agents = _model.Agents.Take(T3Style.AgentRows).ToList();

            if (agents.Count == 0)
            {
                Draw(g, T3Style.Empty, _bold, C(_p.Text), x, y, inner, _hBold);
                y += _hBold + S(2);
                y += Block(g, true, T3Style.EmptyHint(Host), _font, C(_p.Muted), x, y, inner, _hFont, 4) + S(10);
            }
            else
            {
                y = Header(g, x, y, inner) + S(6);
                foreach (AgentCursors.AgentView agent in agents)
                {
                    int h = Agent(g, false, agent, x, y, inner, since);
                    Round(g, B(_p.Card), new RectangleF(x, y, inner, h), S(6));
                    Agent(g, true, agent, x, y, inner, since);
                    y += h + S(6);
                }
            }

            if (_model.Paused) y += Block(g, true, T3Style.PausedNote, _small, C(_p.Warn), x, y, inner, _hSmall, 3) + S(6);

            // RECENT: every step kept (FeedSize) and FILES: every drawing (FilesMax); the bar scrolls as a whole
            y = SectionHead(g, T3Style.Recent, _model.Feed.Count > T3Style.FeedShown ? T3Style.MoreSteps(_model.Feed.Count) : "", x, y, inner);
            if (_model.Feed.Count == 0)
            {
                y += S(4);
                Draw(g, T3Style.NoSteps, _font, C(_p.Muted), x, y, inner, _hFont);
                y += _hFont;
            }
            int shift = Math.Min(_feedShift, _model.Feed.Count), shiftPx = 0, i = 0;
            foreach (AgentCursors.StepView step in _model.Feed)
            {
                int before = y;
                y = FeedRow(g, step, x, y, inner);
                if (i++ < shift) shiftPx += y - before;
            }
            _feedShift = 0;
            if (shiftPx > 0 && top < 0 && _canvas.IsHandleCreated)   // scrolled back: new rows on top push the view down with them
                _canvas.BeginInvoke((Action)(() => _canvas.AutoScrollPosition = new Point(0, -_canvas.AutoScrollPosition.Y + shiftPx)));

            y = SectionHead(g, T3Style.FilesTitle, _model.Files.Count > T3Style.FilesShown ? T3Style.MoreFiles(_model.Files.Count) : "", x, y + S(6), inner);
            if (_model.Files.Count == 0)
            {
                y += S(4);
                Draw(g, T3Style.NoFiles, _font, C(_p.Muted), x, y, inner, _hFont);
                y += _hFont;
            }
            foreach (AgentCursors.FileView file in _model.Files) y = FileRow(g, file, x, y, inner);

            // scroll when the agents and the list are taller than the bar (never a horizontal bar)
            int content = y - top + pad;
            if (Math.Abs(_canvas.AutoScrollMinSize.Height - content) > 2 && _canvas.IsHandleCreated)
                _canvas.BeginInvoke((Action)(() => _canvas.AutoScrollMinSize = new Size(0, content)));
        }

        /// <summary>"● 2 agents ............ [Working]": returns the y below it.</summary>
        int Header(Graphics g, int x, int y, int w)
        {
            List<AgentCursors.AgentView> all = _model.Agents;
            bool working = all.Any(a => a.State == AgentCursors.AgentState.Working);
            bool waiting = all.Any(a => a.State == AgentCursors.AgentState.Queued || a.State == AgentCursors.AgentState.Blocked);
            bool thinking = all.Any(a => a.State == AgentCursors.AgentState.Thinking);
            string state = T3Style.Overall(_model.Paused, working, waiting, thinking);
            Color sc = C(_model.Paused || (!working && waiting) ? _p.Warn : working || thinking ? _p.Info : _p.Muted);
            int rowH = Math.Max(_hBold, _hSmall + S(4)), dot = S(8);
            g.FillEllipse(B(T3Style.Signal), x, y + (rowH - dot) / 2f, dot, dot);
            int cw = TextWidth(g, state, _small) + S(14), ch = _hSmall + S(4);
            Draw(g, T3Style.AgentsSummary(all.Count), _bold, C(_p.Text), x + dot + S(6), y, w - dot - S(12) - cw, rowH);
            Chip(g, state, Color.FromArgb(48, sc), sc, x + w - cw, y + (rowH - ch) / 2, cw, ch);
            return y + rowH;
        }

        /// <summary>The agent's status at the right of its name, and its colour.</summary>
        string Status(AgentCursors.AgentView agent, double since, out Color color)
        {
            int secs = (int)(agent.NowSeconds + since);
            switch (agent.State)
            {
                case AgentCursors.AgentState.Working: color = ActionColor(agent.NowAction); return $"Working {secs} s";
                case AgentCursors.AgentState.Blocked: color = C(_p.Warn); return $"Waiting for {Host} {secs} s";
                case AgentCursors.AgentState.Queued:
                case AgentCursors.AgentState.Paused: color = C(_p.Warn); return agent.Status;
                case AgentCursors.AgentState.Thinking: color = C(_p.Info); return "Thinking" + T3Style.Dots();
                default:
                    color = C(_p.Muted);
                    return agent.LastEnd.HasValue ? "Idle · " + T3Style.Ago(agent.LastEnd.Value) : "Idle";
            }
        }

        /// <summary>One agent's card: name and status, counts, goal, steps with progress, the band of what runs now. Its height.</summary>
        int Agent(Graphics g, bool draw, AgentCursors.AgentView agent, int x0, int y0, int width, double since)
        {
            int x = x0 + S(10), w = width - S(20), y = y0 + S(8), indent = S(18);

            // name row: pointer, name (cut with … before it reaches the status), status
            string status = Status(agent, since, out Color sc);
            int sw = Math.Min(TextWidth(g, status, _small), w / 2), rowH = Math.Max(_hBold, S(15));
            if (draw)
            {
                Pointer(g, agent.Color, x, y + (rowH - S(15)) / 2f);
                Draw(g, agent.Name, _bold, C(_p.Text), x + indent, y, w - indent - sw - S(8), rowH);
                Draw(g, status, _small, sc, x + w - sw, y, sw, rowH, TextFormatFlags.Right);
            }
            y += rowH;
            if (draw) Draw(g, T3Style.Counts(agent.Calls, agent.Changes), _small, C(_p.Muted), x + indent, y, w - indent, _hSmall);
            y += _hSmall + S(4);

            if (!string.IsNullOrEmpty(agent.Goal))
                y += Block(g, draw, agent.Goal, _font, C(_p.Text), x + indent, y, w - indent, _hFont, 3) + S(6);

            if (agent.Tasks != null && agent.Tasks.Count > 0)
            {
                int done = agent.PlanDone ? agent.Tasks.Count : Math.Max(0, Math.Min(agent.Tasks.Count, agent.Step - 1));
                string label = T3Style.StepOf(agent.Step, agent.Tasks.Count, agent.PlanDone);
                int lw = TextWidth(g, label, _small), barX = x + indent + lw + S(8), barW = x + w - barX, barH = Math.Max(3, S(4));
                if (draw)
                {
                    Draw(g, label, _small, C(_p.Muted), x + indent, y, lw + S(2), _hSmall);
                    if (barW > S(16))
                    {
                        float by = y + (_hSmall - barH) / 2f;
                        Round(g, B(_p.Track), new RectangleF(barX, by, barW, barH), barH / 2f);
                        if (done > 0) Round(g, B(agent.Color), new RectangleF(barX, by, barW * (float)done / agent.Tasks.Count, barH), barH / 2f);
                    }
                }
                y += _hSmall + S(6);

                int markW = new[] { "✓", "▸", "○" }.Max(m => TextWidth(g, m, _font)) + S(6);
                int numW = TextWidth(g, agent.Tasks.Count + ".", _font) + S(5), taskH = Math.Max(_hFont, _hBold) + S(3);
                for (int i = 0; i < agent.Tasks.Count; i++)
                {
                    bool isDone = agent.PlanDone || i < agent.Step - 1, now = !agent.PlanDone && i == agent.Step - 1;
                    if (draw)
                    {
                        Color mark = isDone ? C(_p.Ok) : now ? agent.Color : C(_p.Faint), ink = now ? C(_p.Text) : isDone ? C(_p.Muted) : C(_p.Text2);
                        Font f = now ? _bold : _font;
                        Draw(g, T3Style.TaskMark(isDone, now), _font, mark, x + indent, y, markW, taskH);
                        Draw(g, (i + 1) + ".", f, ink, x + indent + markW, y, numW, taskH);
                        Draw(g, agent.Tasks[i], f, ink, x + indent + markW + numW, y, w - indent - markW - numW, taskH);
                    }
                    y += taskH;
                }
                y += S(2);
            }

            if (agent.Working && agent.Now != null)
            {
                // the band: the action's colour while it runs; amber while it waits its turn or for AutoCAD
                bool waits = agent.State == AgentCursors.AgentState.Queued || agent.State == AgentCursors.AgentState.Blocked;
                Color ac = waits ? C(_p.Warn) : ActionColor(agent.NowAction);
                string head = agent.State == AgentCursors.AgentState.Queued
                    ? "IN LINE · " + (agent.Behind != null ? "after " + agent.Behind : "waiting its turn") + (agent.Ahead > 0 ? $", {agent.Ahead} more ahead" : "")
                    : agent.State == AgentCursors.AgentState.Blocked ? $"WAITING · {Host} is busy (a dialog or a long operation)"
                    : agent.NowAction.ToString().ToUpperInvariant();
                y += S(4);
                int bp = S(6), bandH = (waits ? _hSmall + S(2) : 0) + _hBold + 2 * bp;
                if (draw)
                {
                    Round(g, B(Color.FromArgb(44, ac)), new RectangleF(x, y, w, bandH), S(4));
                    g.FillRectangle(B(ac), x, y + S(2), Math.Max(2, S(3)), bandH - S(4));
                    int tx = x + S(10), tw = w - S(16);
                    if (waits)
                    {
                        Draw(g, head, _small, ac, tx, y + bp, tw, _hSmall);
                        Draw(g, agent.Now, _bold, C(_p.Text), tx, y + bp + _hSmall + S(2), tw, _hBold);
                    }
                    else
                    {
                        int hw = TextWidth(g, head, _small);
                        Draw(g, agent.Now, _bold, C(_p.Text), tx, y + bp, tw - hw - S(8), _hBold);
                        Draw(g, head, _small, ac, tx + tw - hw, y + bp, hw, _hBold, TextFormatFlags.Right);
                    }
                }
                y += bandH;
            }
            else if (agent.State == AgentCursors.AgentState.Thinking)
            {
                if (draw) Draw(g, T3Style.Thinking + " " + T3Style.Dots(), _italic, C(_p.Muted), x + indent, y, w - indent, _hSmall + S(2));
                y += _hSmall + S(2);
            }
            return y - y0 + S(8);
        }

        /// <summary>"RECENT" … "30 steps · scroll for more", then a line: the y below it.</summary>
        int SectionHead(Graphics g, string title, string more, int x, int y, int w)
        {
            y += S(4);
            int mw = TextWidth(g, more, _small);
            Draw(g, title, _small, C(_p.Muted), x, y, w - mw - S(6), _hSmall);
            Draw(g, more, _small, C(_p.Muted), x + w - mw, y, mw, _hSmall, TextFormatFlags.Right);
            y += _hSmall + S(4);
            g.FillRectangle(B(_p.Line), x, y - S(2), w, Math.Max(1, S(1)));
            return y;
        }

        /// <summary>One drawing of FILES: name (bold when active) … background tag, "3 calls · 12 s", a dot per agent.</summary>
        int FileRow(Graphics g, AgentCursors.FileView f, int x, int y, int w)
        {
            int rowH = _hFont + S(6), right = x + w, dot = Math.Max(6, S(8));
            for (int i = Math.Min(f.Agents.Count, 4) - 1; i >= 0; i--)
            {
                right -= dot;
                g.FillEllipse(B(f.Agents[i]), right, y + (rowH - dot) / 2f, dot, dot);
                right -= S(3);
            }
            string meta = T3Style.FileMeta(f.Calls, f.When);
            int mw = TextWidth(g, meta, _small);
            right -= mw + S(4);
            Draw(g, meta, _small, C(_p.Muted), right, y, mw, rowH);
            if (f.Background)
            {
                int tw = TextWidth(g, T3Style.BackgroundTag, _small) + S(8), th = _hSmall + S(2);
                right -= tw + S(6);
                g.DrawRectangle(P(C(_p.Line)), right, y + (rowH - th) / 2, tw, th);
                Draw(g, T3Style.BackgroundTag, _small, C(_p.Muted), right, y + (rowH - th) / 2, tw, th, TextFormatFlags.HorizontalCenter);
            }
            Draw(g, f.Name, f.Active ? _bold : _font, C(_p.Text), x, y, right - x - S(6), rowH);
            return y + rowH;
        }

        /// <summary>One step of RECENT: action stripe, mark, caption … agent chip, time; a second line for an error or changes.</summary>
        int FeedRow(Graphics g, AgentCursors.StepView step, int x, int y, int w)
        {
            string state = step.State.ToString();
            int rowH = _hFont + S(6), markW = TextWidth(g, "✕", _small) + S(8), cx = x + S(8) + markW;
            g.FillRectangle(B(ActionColor(step.Action)), x, y + S(4), Math.Max(2, S(3)), rowH - S(8));
            Draw(g, T3Style.Mark(state), _small, C(T3Style.MarkColor(state, _p)), x + S(8), y, markW, rowH);

            string time = T3Style.AgoShort(step.When);
            int tw = TextWidth(g, time, _small), right = x + w - tw;
            Draw(g, time, _small, C(_p.Muted), right, y, tw, rowH, TextFormatFlags.Right);
            right -= S(6);
            int chipW = TextWidth(g, step.Agent, _small) + S(12), chipH = _hSmall + S(3);
            if (!string.IsNullOrEmpty(step.Agent) && right - chipW - cx > S(70))
            {
                right -= chipW;
                Chip(g, step.Agent, C(T3Style.Wash((uint)step.Color.ToArgb(), 0.28)), C(T3Style.TagInk), right, y + (rowH - chipH) / 2, chipW, chipH);
                right -= S(6);
            }
            Draw(g, step.Caption, _font, C(_p.Text), cx, y, right - cx, rowH);
            y += rowH;

            string detail = step.State == StepState.Ok
                ? (step.Changed > 0 ? T3Style.Detail(state, step.Changed, step.Seconds, step.Error) : "")
                : T3Style.Detail(state, step.Changed, step.Seconds, step.Error);
            if (detail.Length > 0)
            {
                Color dc = step.State == StepState.Ok ? C(_p.Muted) : C(T3Style.MarkColor(state, _p));
                y += Block(g, true, detail, _small, dc, cx, y - S(2), x + w - cx, _hSmall, 2);
            }
            return y;
        }

        /// <summary>The agent's avatar on the bar: the pointer it moves over the drawing (15 px tall at 100 %).</summary>
        void Pointer(Graphics g, Color color, float x, float y)
        {
            float k = _k;
            var pts = new[] { new PointF(x, y), new PointF(x, y + 13 * k), new PointF(x + 3.6f * k, y + 9.6f * k), new PointF(x + 6.2f * k, y + 14.5f * k),
                              new PointF(x + 8.2f * k, y + 13.6f * k), new PointF(x + 5.8f * k, y + 8.8f * k), new PointF(x + 10.5f * k, y + 8.8f * k) };
            g.FillPolygon(B(color), pts);
            g.DrawPolygon(P(Color.White), pts);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _font.Dispose();
                _bold.Dispose();
                _small.Dispose();
                _italic.Dispose();
                _tips.Dispose();
                foreach (SolidBrush b in _brushes.Values) b.Dispose();
                foreach (Pen p in _pens.Values) p.Dispose();
                _brushes.Clear();
                _pens.Clear();
            }
            base.Dispose(disposing);
        }
    }
}
