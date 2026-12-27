// Colors the chats in the sidebar of the Claude app. An experiment, started by the switch in the window: LimitPause.exe --rows
// The left half of a row is green while the chat is warm and red once it has cooled down. The right half is a scale from
// green to red that fills up with the size of the chat, a million tokens is full. Pointing at a row shows the numbers.
//
// The app itself is not touched. A see-through window lies right above it and lets every click through. Where the rows are
// it learns through accessibility, the way screen readers do. What is in the chats comes from rows.mjs.
// To check the looks: --rows-shot picture.png [light|dark] [en|ru] draws a made-up sidebar.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

partial class Panel
{
    // --- The switch in the window ---

    const string RowsStop = "LimitPauseRowsStop"; // exists while the colors are on, setting it ends them

    static void SwitchRows(bool on)
    {
        EventWaitHandle stop;
        bool isRunning = EventWaitHandle.TryOpenExisting(RowsStop, out stop);
        try
        {
            if (on && !isRunning) Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--rows") { UseShellExecute = false });
            if (!on && isRunning) stop.Set();
        }
        catch { }
        finally { if (stop != null) stop.Dispose(); }
    }

    // --- The colors ---

    class Rows
    {
        const double Million = 1e6;
        const string Sidebar = "dframe-nav-scroll"; // the class of the part of the sidebar that scrolls

        class Chat { public string Title; public double Tokens, UsedAt, ColdAt; public bool IsReady; public double? Cold, Warm; }

        // One row on the screen, in screen pixels.
        class Row { public string Key; public Rect Place; }

        // What the sidebar showed at one moment.
        class Look { public IntPtr Window; public Native.RECT Frame; public Rect View; public List<Row> Rows = new List<Row>(); }

        readonly Window cover = Overlay(), tip = Overlay();
        readonly Paint paint = new Paint();
        readonly StackPanel tipText = new StackPanel();
        readonly object gate = new object();
        Dictionary<string, Chat> chats = new Dictionary<string, Chat>();
        StreamWriter ask;                 // to rows.mjs
        string asked = "[]";              // the rows that were asked about last
        volatile bool isOver;
        Look look;                        // null: nothing to color
        long secondShown;
        string pointed;                   // the row under the mouse
        DateTime pointedAt;

        static double Clock() { return (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }

        public static void Run(string theme)
        {
            bool isOnly;
            using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, RowsStop, out isOnly))
            {
                if (!isOnly) return;
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var rows = new Rows();
                rows.Start(theme);
                new Thread(delegate() { stop.WaitOne(); app.Dispatcher.BeginInvoke((Action)app.Shutdown); }) { IsBackground = true }.Start();
                app.Run();
                rows.isOver = true;
                lock (rows.gate) if (rows.ask != null) try { rows.ask.Close(); } catch { } // rows.mjs ends with its input
            }
        }

        void Start(string theme)
        {
            cover.Content = paint;
            tip.Content = TipBox(tipText, theme == "light" || theme == null && IsSystemLight());
            tip.SizeToContent = SizeToContent.WidthAndHeight;
            tip.Topmost = true;
            cover.Show();
            tip.Show();
            Native.ShowWindow(Handle(cover), 0);
            Native.ShowWindow(Handle(tip), 0);
            var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += delegate { Tick(); };
            timer.Start();
            new Thread(Watch) { IsBackground = true }.Start();
            new Thread(Feed) { IsBackground = true }.Start();
        }

        // A window without a frame that nobody can click, focus or see in the taskbar.
        static Window Overlay()
        {
            var w = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false, ShowActivated = false, Focusable = false, IsHitTestVisible = false, Left = -32000, Top = -32000, Width = 10, Height = 10 };
            w.SourceInitialized += delegate { Native.SetWindowLong(Handle(w), -20, Native.GetWindowLong(Handle(w), -20) | 0x20 | 0x80 | 0x08000000); }; // see-through for the mouse, a tool window, never active
            return w;
        }

        static IntPtr Handle(Window w) { return new WindowInteropHelper(w).Handle; }

        // --- Reading the sidebar, in its own thread: the app can take its time to answer ---

        static readonly System.Windows.Automation.Condition Links = new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));

        class Reading { public Look Look = new Look(); public string Ask; public AutomationElement First, Last; }

        void Watch()
        {
            IntPtr window = IntPtr.Zero;
            AutomationElement page = null, sidebar = null;
            Reading still = null;   // what is shown now
            Reading before = null;  // while the rows are moving: the reading before this one
            int readAt = 0, pressedAt = Environment.TickCount - 60000;
            while (!isOver)
            {
                int pause = 1000;
                try
                {
                    if (!Native.IsOnScreen(window)) { window = Native.FindClaude(); sidebar = null; }
                    if (window == IntPtr.Zero || !Native.IsOnScreen(window)) { still = before = null; Show(null); Thread.Sleep(pause); continue; }
                    if (sidebar == null)
                    {
                        // The first question only makes the app prepare the answers, so an empty one is normal.
                        page = AutomationElement.FromHandle(window);
                        sidebar = page.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, Sidebar));
                        if (sidebar == null) { still = before = null; Show(null); Thread.Sleep(pause); continue; }
                    }

                    // A click in the sidebar can open a menu, so for a moment it is watched more closely.
                    bool isPointed = IsPointed(still ?? before);
                    if (isPointed && Native.IsMouseDown()) pressedAt = Environment.TickCount;
                    bool isPressed = Environment.TickCount - pressedAt < 1500;
                    if (still != null && !HasMoved(still))
                    {
                        pause = isPointed ? 40 : 120;
                        if (Environment.TickCount - readAt < (isPressed ? 150 : 1000)) { Thread.Sleep(pause); continue; }
                    }
                    else if (still != null) { still = null; Show(null); } // the list is being scrolled: colors in the wrong place are worse than none

                    var now = Read(window, sidebar);
                    readAt = Environment.TickCount;
                    Tell(now.Ask);
                    if (still == null && (before == null || !IsSame(before.Look, now.Look))) { before = now; pause = 40; } // not standing still yet
                    else if (IsCovered(now) || (isPressed || still == null) && HasMenu(page, now)) { still = null; before = now; Show(null); pause = 200; }
                    else
                    {
                        if (still == null || !IsSame(still.Look, now.Look)) Show(now.Look);
                        still = now;
                        before = null;
                    }
                }
                catch (Exception) { sidebar = null; still = before = null; Show(null); } // the page has been rebuilt or the app was closed
                Thread.Sleep(pause);
            }
        }

        static bool IsPointed(Reading r)
        {
            Native.POINT p;
            return r != null && Native.GetCursorPos(out p) && r.Look.View.Contains(p.X, p.Y);
        }

        // A cheap question: are the first and the last row where they were?
        static bool HasMoved(Reading r)
        {
            Native.RECT frame;
            if (!Native.GetWindowRect(r.Look.Window, out frame) || !frame.Equals(r.Look.Frame)) return true;
            if (r.First == null) return false;
            var rows = r.Look.Rows;
            return r.First.Current.BoundingRectangle != rows[0].Place || r.Last.Current.BoundingRectangle != rows[rows.Count - 1].Place;
        }

        static bool IsSame(Look a, Look b)
        {
            if (a.View != b.View || !a.Frame.Equals(b.Frame) || a.Rows.Count != b.Rows.Count) return false;
            for (int i = 0; i < a.Rows.Count; i++) if (a.Rows[i].Key != b.Rows[i].Key || a.Rows[i].Place != b.Rows[i].Place) return false;
            return true;
        }

        static Reading Read(IntPtr window, AutomationElement sidebar)
        {
            var r = new Reading();
            r.Look.Window = window;
            Native.GetWindowRect(window, out r.Look.Frame);
            r.Look.View = sidebar.Current.BoundingRectangle;
            var request = new CacheRequest();
            request.Add(AutomationElement.NameProperty);
            request.Add(AutomationElement.ControlTypeProperty);
            request.Add(AutomationElement.BoundingRectangleProperty);
            AutomationElementCollection all;
            using (request.Activate()) all = sidebar.FindAll(TreeScope.Descendants, Links);

            var names = new List<string>();
            var titles = new List<string>();
            var links = new List<AutomationElement>();
            foreach (AutomationElement e in all)
            {
                Rect place = e.Cached.BoundingRectangle;
                if (e.Cached.ControlType == ControlType.Hyperlink) { links.Add(e); names.Add(e.Cached.Name ?? ""); titles.Add(null); }
                else if (links.Count > 0 && !place.IsEmpty && links[links.Count - 1].Cached.BoundingRectangle.Contains(new Point(place.X + place.Width / 2, place.Y + place.Height / 2)))
                {
                    // Buttons follow the row they belong to.
                    string title = TitleOf(names[names.Count - 1], e.Cached.Name ?? "");
                    if (title != null && (titles[titles.Count - 1] ?? "").Length < title.Length) titles[titles.Count - 1] = title;
                }
            }
            var ask = new List<object>();
            var count = new Dictionary<string, int>();
            for (int i = 0; i < links.Count; i++)
            {
                string name = titles[i] ?? names[i];
                int nth;
                count.TryGetValue(name, out nth);
                count[name] = nth + 1;
                string key = nth + " " + name;
                ask.Add(new Dictionary<string, object> { { "key", key }, { "name", name }, { "isTitle", titles[i] != null } });
                Rect place = links[i].Cached.BoundingRectangle;
                if (place.IsEmpty || !place.IntersectsWith(r.Look.View)) continue;
                r.Look.Rows.Add(new Row { Key = key, Place = place });
                r.First = r.First ?? links[i];
                r.Last = links[i];
            }
            r.Ask = new JavaScriptSerializer().Serialize(ask);
            return r;
        }

        // The text of a row is the title, sometimes with a status after it. The buttons in the row are called something like
        // "More options for" and the title. So, in any language, the title is the longest beginning of the one that the other ends with.
        static string TitleOf(string text, string button)
        {
            for (int n = text.Length; n > 0; n--)
            {
                if (n < text.Length && text[n] != ' ') continue;
                string title = text.Substring(0, n);
                if (button.EndsWith(title, StringComparison.Ordinal) && (button.Length == n || button[button.Length - n - 1] == ' ')) return title;
            }
            return null;
        }

        static bool HasMenu(AutomationElement page, Reading r)
        {
            var menu = page.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Menu));
            return menu != null && menu.Current.BoundingRectangle.IntersectsWith(r.Look.View);
        }

        // Something of the app itself, like a dialog, lies above the rows. Other programs do not matter: they cover the colors as well.
        static bool IsCovered(Reading r)
        {
            var rows = r.Look.Rows;
            if (rows.Count == 0) return false;
            int own;
            Native.GetWindowThreadProcessId(r.Look.Window, out own);
            foreach (int i in new[] { 0, rows.Count / 2, rows.Count - 1 })
            {
                Rect place = Rect.Intersect(rows[i].Place, r.Look.View);
                if (place.IsEmpty || place.Height < 4) continue;
                var found = AutomationElement.FromPoint(new Point(place.X + place.Width / 2, place.Y + place.Height / 2)).Current;
                Rect around = rows[i].Place;
                around.Inflate(8, 8);
                if (found.ProcessId == own && !around.Contains(found.BoundingRectangle)) return true;
            }
            return false;
        }

        // --- What is in the chats: rows.mjs answers, in its own thread ---

        void Tell(string rows)
        {
            lock (gate)
            {
                if (rows == asked) return;
                asked = rows;
                if (ask != null) try { ask.WriteLine(rows); } catch { }
            }
        }

        void Feed()
        {
            while (!isOver)
            {
                try
                {
                    var start = new ProcessStartInfo(Node(), "\"" + Path.Combine(Home, "rows.mjs") + "\"")
                    {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                        StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = Home
                    };
                    using (var p = Process.Start(start))
                    {
                        lock (gate)
                        {
                            ask = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
                            ask.WriteLine(asked);
                        }
                        string line;
                        while ((line = p.StandardOutput.ReadLine()) != null)
                        {
                            var fresh = ReadChats(line);
                            cover.Dispatcher.BeginInvoke((Action)delegate { chats = fresh; paint.Update(look, chats); });
                        }
                    }
                }
                catch { }
                lock (gate) ask = null;
                if (!isOver) Thread.Sleep(10000); // it does not end by itself, so do not start it over and over
            }
        }

        static Dictionary<string, Chat> ReadChats(string json)
        {
            var known = new Dictionary<string, Chat>();
            foreach (var x in Parse(json))
            {
                var c = Obj(x.Value);
                known[x.Key] = new Chat { Title = Convert.ToString(Get(c, "title")), Tokens = NumOr(Get(c, "tokens"), 0), UsedAt = NumOr(Get(c, "usedAt"), 0), ColdAt = NumOr(Get(c, "coldAt"), 0), IsReady = Is(c, "isReady"), Cold = Num(Get(c, "cold")), Warm = Num(Get(c, "warm")) };
            }
            return known;
        }

        // --- The windows ---

        void Show(Look next)
        {
            cover.Dispatcher.BeginInvoke((Action)delegate
            {
                if (next == null && look == null) return;
                bool isNew = look == null;
                look = next;
                if (next == null) { Hide(); return; }
                paint.Update(look, chats);
                Place();
                if (isNew) paint.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
            });
        }

        void Hide()
        {
            Native.ShowWindow(Handle(cover), 0);
            Point(null, new Rect());
        }

        // Keeps the colors exactly on the sidebar and right above the app, so that whatever covers the app covers them too.
        void Place()
        {
            IntPtr mine = Handle(cover), above = Native.GetWindow(look.Window, 3);
            Native.RECT now;
            Native.GetWindowRect(mine, out now);
            var want = new Native.RECT { Left = (int)look.View.Left, Top = (int)look.View.Top, Right = (int)look.View.Right, Bottom = (int)look.View.Bottom };
            if (above == mine && now.Equals(want) && Native.IsWindowVisible(mine)) return;
            Native.SetWindowPos(mine, above == mine ? IntPtr.Zero : above, want.Left, want.Top, want.Right - want.Left, want.Bottom - want.Top, 0x10 | 0x40 | (above == mine ? 4 : 0));
        }

        void Tick()
        {
            if (look == null) return;
            Native.RECT frame;
            if (!Native.IsOnScreen(look.Window) || !Native.GetWindowRect(look.Window, out frame) || !frame.Equals(look.Frame)) { Hide(); return; } // the other thread will notice as well
            Place();
            long second = (long)(Clock() / 1000);
            if (second != secondShown) { secondShown = second; paint.InvalidateVisual(); }

            Native.POINT p;
            Row under = null;
            if (Native.GetCursorPos(out p) && look.View.Contains(p.X, p.Y) && Native.GetAncestor(Native.WindowFromPoint(p), 2) == look.Window)
                under = look.Rows.Find(r => r.Place.Contains(p.X, p.Y));
            if (under == null || !chats.ContainsKey(under.Key)) { Point(null, new Rect()); return; }
            if (pointed != under.Key) { Point(null, new Rect()); pointed = under.Key; pointedAt = DateTime.Now; }
            else if (DateTime.Now - pointedAt > TimeSpan.FromMilliseconds(400)) Point(chats[under.Key], under.Place);
        }

        // Shows the numbers under a row, or above it at the end of the screen. null: hides them.
        void Point(Chat c, Rect row)
        {
            IntPtr mine = Handle(tip);
            if (c == null)
            {
                pointed = null;
                if (Native.IsWindowVisible(mine)) Native.ShowWindow(mine, 0);
                return;
            }
            Explain(tipText, c, Clock());
            tip.UpdateLayout();
            Native.RECT size;
            Native.GetWindowRect(mine, out size);
            int height = size.Bottom - size.Top, top = (int)row.Bottom + 2;
            if (top + height > look.Frame.Bottom - 16) top = (int)row.Top - height - 2; // a maximized window reaches a little beyond the screen
            Native.SetWindowPos(mine, IntPtr.Zero, (int)row.Left + 6, top, 0, 0, 0x1 | 0x4 | 0x10 | 0x40);
        }

        static Border TipBox(UIElement text, bool isLight)
        {
            return new Border
            {
                Child = text, Padding = new Thickness(12, 8, 12, 9), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(isLight ? Color.FromRgb(255, 255, 255) : Color.FromRgb(38, 36, 34)),
                BorderBrush = new SolidColorBrush(isLight ? Color.FromRgb(216, 212, 202) : Color.FromRgb(74, 70, 66)),
                Tag = isLight
            };
        }

        static void Explain(StackPanel box, Chat c, double now)
        {
            bool isLight = (bool)((Border)box.Parent).Tag, isLate = now >= c.ColdAt;
            double? share = isLate && !c.IsReady ? c.Cold : c.Warm;
            var lines = new List<string>
            {
                Count(c.Tokens) + T(" tokens, ", " токенов, ") + Whole(c.Tokens / Million * 100) + T(" of a million", " от миллиона"),
                !isLate ? T("Warm until ", "Тёплый до ") + Time(Local(c.ColdAt)) : c.IsReady ? T("Claude has a summary ready, coming back is cheap", "Claude уже подготовил пересказ, вернуться дёшево") : T("Cooled down ", "Остыл ") + Ago(c.ColdAt)
            };
            if (share.HasValue && !(isLate && c.IsReady)) lines.Add(T("Next message: ", "Следующее сообщение: ") + Fine(share.Value) + T(" of the 5-hour limit", " лимита за 5 часов"));
            box.Children.Clear();
            foreach (string s in lines)
                box.Children.Add(new TextBlock
                {
                    Text = s, FontFamily = new FontFamily("Segoe UI"), FontSize = 13, Margin = new Thickness(0, box.Children.Count > 0 ? 2 : 0, 0, 0),
                    FontWeight = box.Children.Count == 0 ? FontWeights.SemiBold : FontWeights.Normal,
                    Foreground = new SolidColorBrush(isLight ? Color.FromRgb(35, 33, 30) : Color.FromRgb(241, 238, 232))
                });
        }

        // --- Drawing ---

        static readonly Color Green = Color.FromRgb(46, 168, 104), Yellow = Color.FromRgb(230, 178, 48), Red = Color.FromRgb(226, 72, 52);

        class Paint : FrameworkElement
        {
            Look look;
            Dictionary<string, Chat> chats = new Dictionary<string, Chat>();

            public void Update(Look now, Dictionary<string, Chat> known) { look = now; chats = known; InvalidateVisual(); }

            protected override void OnRender(DrawingContext dc)
            {
                if (look == null) return;
                double scale = VisualTreeHelper.GetDpi(this).DpiScaleX, now = Clock();
                foreach (var row in look.Rows)
                {
                    Chat c;
                    if (chats.TryGetValue(row.Key, out c)) Draw(dc, new Rect((row.Place.X - look.View.X) / scale, (row.Place.Y - look.View.Y) / scale, row.Place.Width / scale, row.Place.Height / scale), c, now);
                }
            }
        }

        static void Draw(DrawingContext dc, Rect row, Chat c, double now)
        {
            const double Gap = 2, Corner = 8;
            double half = (row.Width - Gap) / 2, fill = Math.Max(0.02, Math.Min(1, c.Tokens / Million)) * half, middle = row.X + half + Gap;
            bool isCold = now >= c.ColdAt && !c.IsReady;
            dc.PushClip(new RectangleGeometry(row, Corner, Corner));
            dc.DrawRectangle(new SolidColorBrush(isCold ? Red : Green) { Opacity = 0.3 }, null, new Rect(row.X, row.Y, half, row.Height));
            dc.DrawRectangle(new SolidColorBrush(Colors.Gray) { Opacity = 0.14 }, null, new Rect(middle, row.Y, half, row.Height));
            // The colors belong to the scale and not to the filled part: a small chat only gets to its green end.
            var scale = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(middle, 0), EndPoint = new Point(middle + half, 0), Opacity = 0.42 };
            scale.GradientStops.Add(new GradientStop(Green, 0));
            scale.GradientStops.Add(new GradientStop(Yellow, 0.5));
            scale.GradientStops.Add(new GradientStop(Red, 1));
            dc.DrawRectangle(scale, null, new Rect(middle, row.Y, fill, row.Height));
            dc.Pop();
        }

        // A made-up sidebar for the README and for checking the looks without the app.
        public static void TakeShot(string file, string theme)
        {
            bool isLight = theme == "light" || theme == null && IsSystemLight();
            double now = Clock(), minute = 60e3;
            var list = new[]
            {
                new Chat { Title = "Refactor the billing module", Tokens = 312e3, ColdAt = now + 56 * minute, Cold = 0.6, Warm = 0.02 },
                new Chat { Title = "Fix flaky integration tests", Tokens = 542e3, ColdAt = now + 38 * minute, Cold = 1.0, Warm = 0.03 },
                new Chat { Title = "Migrate the data pipeline", Tokens = 958e3, ColdAt = now + 13 * minute, Cold = 1.8, Warm = 0.05 },
                new Chat { Title = "Landing page copy", Tokens = 722e3, ColdAt = now - 95 * minute, Cold = 1.4, Warm = 0.03 },
                new Chat { Title = "Write the API docs", Tokens = 64e3, ColdAt = now - 200 * minute, Cold = 0.1, Warm = 0.01 },
                new Chat { Title = "Explore the new codebase", Tokens = 415e3, ColdAt = now - 1500 * minute, Cold = 0.8, Warm = 0.02 }
            };
            const double Wide = 350, Tall = 34, Edge = 10, Scale = 2;
            var box = new StackPanel();
            var frame = TipBox(box, isLight);
            Explain(box, list[3], now);
            frame.Measure(new Size(400, 400));
            frame.Arrange(new Rect(frame.DesiredSize));
            double high = Edge * 2 + list.Length * Tall, all = Math.Max(high, Edge + 4 * Tall + frame.DesiredSize.Height + Edge);
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(isLight ? Color.FromRgb(245, 244, 240) : Color.FromRgb(28, 27, 26)), null, new Rect(0, 0, Wide, all));
                for (int i = 0; i < list.Length; i++)
                {
                    var row = new Rect(Edge, Edge + i * Tall, Wide - Edge * 2, Tall - 2);
                    dc.DrawText(new FormattedText(list[i].Title, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 14, new SolidColorBrush(isLight ? Color.FromRgb(35, 33, 30) : Color.FromRgb(241, 238, 232)), Scale), new Point(row.X + 10, row.Y + 6));
                    Draw(dc, row, list[i], now);
                }
                dc.DrawRectangle(new VisualBrush(frame) { Stretch = Stretch.None }, null, new Rect(new Point(Edge + 4, Edge + 4 * Tall), frame.DesiredSize));
            }
            var image = new RenderTargetBitmap((int)(Wide * Scale), (int)(all * Scale), 96 * Scale, 96 * Scale, PixelFormats.Pbgra32);
            image.Render(v);
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using (var s = File.Create(file)) png.Save(s);
        }
    }

    // --- Windows itself ---

    static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X, Y; }
        delegate bool EnumProc(IntPtr window, IntPtr unused);

        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc each, IntPtr unused);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out RECT place);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr window, int which);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, int flags);
        [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr window, int how);
        [DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr window, int which);
        [DllImport("user32.dll")] public static extern int SetWindowLong(IntPtr window, int which, int value);
        [DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr window, out int process);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr window, StringBuilder name, int max);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr window, int which);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int id);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

        // Not closed, not minimized and not on another virtual desktop.
        public static bool IsOnScreen(IntPtr window)
        {
            int cloaked;
            return window != IntPtr.Zero && IsWindowVisible(window) && !IsIconic(window) && (DwmGetWindowAttribute(window, 14, out cloaked, 4) != 0 || cloaked == 0);
        }

        // Either button, now or since the last time this was asked.
        public static bool IsMouseDown() { return (GetAsyncKeyState(1) | GetAsyncKeyState(2)) != 0; }

        // The biggest window of the Claude app. The small ones are for quick questions and the like.
        public static IntPtr FindClaude()
        {
            IntPtr found = IntPtr.Zero;
            long best = 0;
            EnumWindows(delegate(IntPtr w, IntPtr unused)
            {
                RECT r;
                var kind = new StringBuilder(64);
                if (!IsOnScreen(w) || GetClassName(w, kind, 64) == 0 || kind.ToString() != "Chrome_WidgetWin_1" || !GetWindowRect(w, out r) || !IsClaude(w)) return true;
                long size = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
                if (size > best) { best = size; found = w; }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        static bool IsClaude(IntPtr window)
        {
            int id, size = 1024;
            GetWindowThreadProcessId(window, out id);
            IntPtr process = OpenProcess(0x1000, false, id);
            if (process == IntPtr.Zero) return false;
            var name = new StringBuilder(size);
            bool isRead = QueryFullProcessImageName(process, 0, name, ref size);
            CloseHandle(process);
            return isRead && string.Equals(Path.GetFileName(name.ToString()), "claude.exe", StringComparison.OrdinalIgnoreCase);
        }
    }
}
