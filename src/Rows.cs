// Shows the state of the chats in the sidebar of the Claude app. An experiment, started by the switch in the window: --rows
// Two looks. "lights": a square before the title and a scale of the context under it. While the chat is warm, the square is
// green: a bright one runs down and leaves a dark one. Once the bright one is gone, the chat has cooled down and the square
// turns red. "fill": the same over the whole row. In both a white light blinks while the chat is working, a chat that a limit
// has cut off is orange, and pointing at a row tells everything about it.
//
// The app itself is not touched. A see-through window lies right above it and lets every click through.
//  - Where the rows are it learns through accessibility, the way screen readers do (Watch).
//  - That comes a sixth of a second late. So while the list is scrolled, it takes pictures of the sidebar, finds out how far
//    the titles have moved, and shows these pictures with the lights on them (Follow). They cannot come apart that way.
//  - What is in the chats comes from rows.mjs (Feed).
// An icon near the clock hides all of it with one click.
// To check the looks: --rows-shot picture.png [fill] [light|dark] [en|ru] draws a made-up sidebar.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

partial class Panel
{
    // --- The switch in the window ---

    const string RowsStop = "LimitPauseRowsStop"; // exists while the lights are on, setting it ends them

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

    // --- The lights ---

    class Rows
    {
        const double Million = 1e6;
        const string Sidebar = "dframe-nav-scroll"; // the class of the part of the sidebar that scrolls

        class Chat
        {
            public double Tokens, UsedAt, ColdAt, Lives, Cut; // Cut: when Claude stopped in the middle, 0: it did not
            public bool IsReady, IsBusy, IsLimit;
            public double? Cold, Warm;
            public bool IsCold(double now) { return now >= ColdAt && !IsReady; }
            // From 1 right after an answer down to 0. With a summary ready it does not matter any more, coming back is cheap.
            public double Warmth(double now) { return IsReady ? 1 : Lives > 0 ? Math.Max(0, Math.Min(1, (ColdAt - now) / Lives)) : 0; }
        }

        // What a chat has spent since it began.
        class Spent { public string Key; public double Requests, Messages, Tokens, Cost, Kwh; }

        // What the light at the end of a row says. Error is known from the logs: Claude stopped in the middle, at a limit or because of an error.
        enum Sign { None, Running, Unread, Waiting, Error }

        // The app has a small dot there and writes its meaning behind the title for screen readers. These are its words, in all of its languages.
        static readonly Dictionary<string, Sign> Signs = SignWords();
        static Dictionary<string, Sign> SignWords()
        {
            var all = new Dictionary<string, Sign>();
            Action<Sign, string> add = delegate(Sign sign, string words) { foreach (string w in words.Split('|')) all[w] = sign; };
            add(Sign.Running, "Running|Em execução|चल रहा है|실행 중|Läuft|En ejecución|In esecuzione|En cours|Berjalan|実行中");
            add(Sign.Running, "Using the browser|Usando o navegador|ब्राउज़र का उपयोग कर रहे हैं|브라우저 사용|Browser wird verwendet|Usando el navegador|Utilizzo del browser|Utilisation du navigateur|Menggunakan browser|ブラウザを使用中");
            add(Sign.Unread, "Unread response|Resposta não lida|बिना पढ़ा जवाब|읽지 않은 응답|Ungelesene Antwort|Respuesta no leída|Risposta non letta|Réponse non lue|Respons yang belum dibaca|未読の返答");
            add(Sign.Waiting, "Awaiting input|Aguardando entrada|इनपुट की प्रतीक्षा में|입력 대기 중|Warte auf Eingabe|Esperando entrada|In attesa di input|En attente de saisie|Menunggu input|入力待ち");
            add(Sign.Waiting, "Awaiting answer|Aguardando resposta|उत्तर की प्रतीक्षा है|답변 대기 중|Warte auf Antwort|Esperando respuesta|In attesa di risposta|En attente de réponse|Menunggu jawaban|回答待ち");
            return all;
        }

        // One row, in screen pixels. Text: where the title begins. Sign: what the app says.
        class Row
        {
            public string Key;
            public Rect Place;
            public double Text;
            public Sign Sign;

            // The app's word counts, but a chat that a limit has cut off is only unread for the app.
            public Sign SignWith(Chat c)
            {
                Sign told = Sign != Sign.None ? Sign : c != null && c.IsBusy ? Sign.Running : Sign.None;
                return told != Sign.Running && c != null && c.Cut > 0 ? Sign.Error : told;
            }
        }

        // The sidebar at a moment when it stood still, with the rows that are out of sight.
        class Look
        {
            public IntPtr Window;
            public Native.RECT Frame;
            public Rect View;
            public readonly List<Row> Rows = new List<Row>();
            public string Ask;                      // the question for rows.mjs
            public AutomationElement First, Last;   // of the rows on the screen
            public Rect FirstPlace, LastPlace;
            public float[] Outline;                 // what the camera has seen then

            public bool IsSame(Look b)
            {
                if (View != b.View || !Frame.Equals(b.Frame) || Rows.Count != b.Rows.Count) return false;
                for (int i = 0; i < Rows.Count; i++) if (Rows[i].Key != b.Rows[i].Key || Rows[i].Place != b.Rows[i].Place || Rows[i].Sign != b.Rows[i].Sign) return false;
                return true;
            }
        }

        readonly Glass glass = new Glass();
        readonly Window tip = TipWindow();
        readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        readonly object gate = new object();
        readonly AutoResetEvent wakeWatch = new AutoResetEvent(false), wakeFollow = new AutoResetEvent(false);
        Dictionary<string, Chat> chats = new Dictionary<string, Chat>();
        Spent spent;
        StreamWriter ask;               // to rows.mjs
        string asked = "[]";            // the rows that were asked about last
        volatile bool isOver, isPointed, isHidden, isFill;
        volatile int pressedAt = Environment.TickCount - 60000; // a reason to look closely: a click in the sidebar, or a chat has begun to work or ended
        volatile int wokenAt = Environment.TickCount - 60000;   // a reason to follow the list
        volatile int movedAt = Environment.TickCount - 60000;   // the list has moved
        volatile int pointerAt = Environment.TickCount - 60000; // the mouse has moved over the sidebar
        Native.POINT pointer;
        volatile Look look;             // what the glass is painted for. null: nothing to show
        readonly Dictionary<string, Sprite> sprites = new Dictionary<string, Sprite>(); // the rows as they were painted last
        string pointed, tipShown = "";  // the row under the mouse, and what the tip depends on
        DateTime pointedAt, configAt;
        double? kwhPrice;
        Currency currency = Currencies[0];
        bool isLight;

        static readonly Stopwatch Since = Stopwatch.StartNew();
        static double Clock() { return (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }

        public static void Run(string theme)
        {
            bool isOnly;
            using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, RowsStop, out isOnly))
            {
                if (!isOnly) return;
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var rows = new Rows { isLight = theme == "light" || theme == null && IsSystemLight() };
                using (var icon = rows.TrayIcon())
                {
                    rows.Start();
                    new Thread(delegate() { stop.WaitOne(); app.Dispatcher.BeginInvoke((Action)app.Shutdown); }) { IsBackground = true }.Start();
                    app.Run();
                    icon.Visible = false;
                }
                rows.isOver = true;
                lock (rows.gate) if (rows.ask != null) try { rows.ask.Close(); } catch { } // rows.mjs ends with its input
            }
        }

        void Start()
        {
            ReadConfig();
            glass.IsLight = isLight;
            tip.Show();
            Native.ShowWindow(Handle(tip), 0);
            var timer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(50) };
            timer.Tick += delegate { Tick(); };
            timer.Start();
            foreach (ThreadStart work in new ThreadStart[] { Watch, Follow, Feed }) new Thread(work) { IsBackground = true }.Start();
        }

        // One click hides everything or brings it back. The switch in the window ends this program.
        Forms.NotifyIcon TrayIcon()
        {
            string exe = Assembly.GetExecutingAssembly().Location;
            var icon = new Forms.NotifyIcon { Icon = System.Drawing.Icon.ExtractAssociatedIcon(exe), Visible = true };
            var show = new Forms.ToolStripMenuItem(T("Lights in the list of chats", "Огоньки в списке чатов"));
            Action tell = delegate
            {
                show.Checked = !isHidden;
                icon.Text = T("Claude Manager: ", "Менеджер Claude: ") + (isHidden ? T("click to show the lights", "нажми, чтобы показать огоньки") : T("click to hide the lights", "нажми, чтобы скрыть огоньки"));
            };
            Action toggle = delegate
            {
                isHidden = !isHidden;
                if (isHidden) Show(null);
                wakeWatch.Set();
                tell();
            };
            tell();
            show.Click += delegate { toggle(); };
            icon.MouseClick += (s, e) => { if (e.Button == Forms.MouseButtons.Left) toggle(); };
            icon.ContextMenuStrip = new Forms.ContextMenuStrip();
            icon.ContextMenuStrip.Items.Add(show);
            icon.ContextMenuStrip.Items.Add(T("Open the window", "Открыть окно"), null, delegate { try { Process.Start(exe); } catch { } });
            return icon;
        }

        // The window saves the look and the price of a kilowatt-hour there.
        void ReadConfig()
        {
            try
            {
                var time = File.GetLastWriteTimeUtc(ConfigPath);
                if (time == configAt) return;
                string text = File.ReadAllText(ConfigPath, Encoding.UTF8);
                configAt = time;
                var config = Parse(text);
                var prices = new Dictionary<string, object>();
                isFill = Get(config, "rows") as string == "fill";
                currency = ReadPrices(config, prices);
                kwhPrice = PriceOf(prices, currency);
            }
            catch { }
        }

        static IntPtr Handle(Window w) { return new WindowInteropHelper(w).Handle; }

        // --- Where the rows are. In its own thread: the app can take its time to answer ---

        static readonly System.Windows.Automation.Condition Links = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink);
        static readonly System.Windows.Automation.Condition LinksAndTexts = new OrCondition(Links, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));

        // The title of a row, how far from the edge it begins, and what the app's dot says. By the whole text of the row.
        class Title { public string Text; public double Left; public Sign Sign; }
        readonly Dictionary<string, Title> titles = new Dictionary<string, Title>();

        void Watch()
        {
            var camera = new Camera();
            IntPtr window = IntPtr.Zero;
            AutomationElement page = null, sidebar = null;
            int readAt = 0, badSince = 0; // since when there has been nothing to show the lights on, 0: all is well
            // A single failed answer is not a reason to take the lights away.
            Action<int> fail = delegate(int wait)
            {
                if (badSince == 0) badSince = Environment.TickCount | 1;
                if (Environment.TickCount - badSince > 400) Show(null);
                wakeWatch.WaitOne(look == null ? wait : 120);
            };
            while (!isOver)
            {
                try
                {
                    if (isHidden) { wakeWatch.WaitOne(1000); continue; }
                    if (!Native.IsOnScreen(window)) { window = Native.FindClaude(); sidebar = null; }
                    if (sidebar == null && Native.IsOnScreen(window))
                    {
                        // The first question only makes the app prepare the answers, so an empty one is normal.
                        page = AutomationElement.FromHandle(window);
                        sidebar = page.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, Sidebar));
                    }
                    if (sidebar == null) { fail(1000); continue; }

                    // Each question takes time from the app itself, so nothing is asked while the list moves.
                    int still = Environment.TickCount - movedAt;
                    if (still < 250) { wakeWatch.WaitOne(250 - still); continue; }

                    // A click in the sidebar can open a menu or a group of chats, so for a moment it is watched more closely.
                    var now = look;
                    bool isPressed = Environment.TickCount - pressedAt < 1500;
                    bool isCalm = now != null && !glass.IsAway && !HasMoved(now);
                    if (isCalm && Environment.TickCount - readAt < (isPressed ? 200 : 1200)) { wakeWatch.WaitOne(isPressed ? 60 : 120); continue; }
                    if (now != null && !isCalm) { wokenAt = Environment.TickCount; wakeFollow.Set(); } // until the new places are known

                    var next = Read(window, sidebar);
                    readAt = Environment.TickCount;
                    if (next.Rows.Count == 0) { sidebar = null; fail(300); continue; } // the app has built the sidebar anew, this one is gone
                    if (IsCovered(next)) { fail(200); continue; }
                    if ((isPressed || now == null) && HasMenu(page, next)) { Show(null); wakeWatch.WaitOne(200); continue; }
                    badSince = 0;
                    Tell(next.Ask);
                    if (isCalm && now.IsSame(next)) continue;

                    // Something is different. The app is late to tell about movement, so new places count only when they are
                    // the same twice and the picture has not moved in between.
                    float[] before = camera.Take(next);
                    Thread.Sleep(170);
                    if (Environment.TickCount - movedAt < 200) continue;
                    var again = Read(window, sidebar);
                    again.Outline = camera.Take(again);
                    double match;
                    if (!isHidden && next.IsSame(again) && Shift(before, again.Outline, 0, 60, out match) == 0) { Show(again); readAt = Environment.TickCount; }
                }
                catch (Exception) { sidebar = null; fail(500); } // the page has been rebuilt or the app was closed
            }
        }

        // A cheap question: are the first and the last row where they were?
        static bool HasMoved(Look r)
        {
            Native.RECT frame;
            if (!Native.GetWindowRect(r.Window, out frame) || !frame.Equals(r.Frame)) return true;
            return r.First != null && (r.First.Current.BoundingRectangle != r.FirstPlace || r.Last.Current.BoundingRectangle != r.LastPlace);
        }

        static AutomationElementCollection Ask(AutomationElement sidebar, System.Windows.Automation.Condition what, bool isDeep)
        {
            var request = new CacheRequest();
            if (isDeep) request.TreeFilter = Automation.RawViewCondition;
            request.Add(AutomationElement.NameProperty);
            request.Add(AutomationElement.ControlTypeProperty);
            request.Add(AutomationElement.BoundingRectangleProperty);
            using (request.Activate()) return sidebar.FindAll(TreeScope.Descendants, what);
        }

        Look Read(IntPtr window, AutomationElement sidebar)
        {
            var r = new Look { Window = window, View = sidebar.Current.BoundingRectangle };
            Native.GetWindowRect(window, out r.Frame);
            var links = Ask(sidebar, Links, false);
            foreach (AutomationElement e in links) if (!titles.ContainsKey(e.Cached.Name ?? "")) { LearnTitles(sidebar); break; }

            var question = new List<object>();
            var count = new Dictionary<string, int>();
            foreach (AutomationElement e in links)
            {
                Rect place = e.Cached.BoundingRectangle;
                string name = e.Cached.Name ?? "";
                Title title;
                if (!titles.TryGetValue(name, out title)) title = new Title { Left = 15 };
                int nth;
                count.TryGetValue(title.Text ?? name, out nth);
                count[title.Text ?? name] = nth + 1;
                string key = nth + " " + (title.Text ?? name);
                question.Add(new Dictionary<string, object> { { "key", key }, { "name", title.Text ?? name }, { "isTitle", title.Text != null } });
                if (place.IsEmpty) continue;
                r.Rows.Add(new Row { Key = key, Place = place, Text = place.X + title.Left, Sign = title.Sign });
                if (!place.IntersectsWith(r.View)) continue;
                if (r.First == null) { r.First = e; r.FirstPlace = place; }
                r.Last = e;
                r.LastPlace = place;
            }
            r.Ask = new JavaScriptSerializer().Serialize(question);
            return r;
        }

        // The first text inside a row is its title. A status can follow. The texts are deep in the page and take longer to
        // get, so that is only done for rows that have not been seen yet.
        void LearnTitles(AutomationElement sidebar)
        {
            if (titles.Count > 2000) titles.Clear();
            string name = "";
            Rect around = new Rect();
            Title title = null; // of the row that the texts belong to
            foreach (AutomationElement e in Ask(sidebar, LinksAndTexts, true))
            {
                Rect place = e.Cached.BoundingRectangle;
                string words = e.Cached.Name ?? "";
                if (e.Cached.ControlType == ControlType.Hyperlink)
                {
                    name = words;
                    around = place;
                    titles[name] = title = new Title { Left = 15 };
                    continue;
                }
                if (title == null || string.IsNullOrWhiteSpace(words)) continue;
                if (title.Text != null)
                {
                    Sign sign;
                    if (Signs.TryGetValue(words, out sign) && name.IndexOf(words, title.Text.Length, StringComparison.Ordinal) > 0) title.Sign = sign;
                    continue;
                }
                if (place.IsEmpty || place.X < around.X || place.X > around.Right || place.Y < around.Y || place.Y > around.Bottom) { title = null; continue; }
                if (!name.StartsWith(words, StringComparison.Ordinal)) continue;
                title.Text = words;
                title.Left = place.X - around.X;
            }
        }

        static bool HasMenu(AutomationElement page, Look r)
        {
            var menu = page.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Menu));
            return menu != null && menu.Current.BoundingRectangle.IntersectsWith(r.View);
        }

        // Something of the app itself, like a dialog, lies above the rows. Other programs do not matter: they cover the lights as well.
        static bool IsCovered(Look r)
        {
            var seen = r.Rows.FindAll(x => x.Place.IntersectsWith(r.View));
            if (seen.Count == 0) return false;
            int own;
            Native.GetWindowThreadProcessId(r.Window, out own);
            Rect place = Rect.Intersect(seen[seen.Count / 2].Place, r.View);
            if (place.Height < 4) return false;
            var found = AutomationElement.FromPoint(new Point(place.X + place.Width / 2, place.Y + place.Height / 2)).Current;
            return found.ProcessId == own && found.BoundingRectangle.Width > r.View.Width + 40;
        }

        // --- Keeping up with the list while it moves, in its own thread ---

        const int Coast = 200; // for so long after the last movement it can go on

        void Follow()
        {
            var camera = new Camera();
            Look of = null;
            float[] anchor = null, seen = null;         // the outline that later ones are compared with, and the last one
            int anchorAt = 0, place = 0, misses = 0;    // place: how far the list has moved since its rows were read
            while (!isOver)
            {
                try
                {
                    var now = look;
                    if (now == null || now.Outline == null || !isPointed && Environment.TickCount - wokenAt > 700)
                    {
                        glass.Refresh();
                        wakeFollow.WaitOne(glass.IsLively ? 25 : 400);
                        continue;
                    }
                    if (now != of) { of = now; anchor = now.Outline; seen = null; anchorAt = place = misses = 0; }

                    // The list is watched all the time while it moves, and closely while the mouse is about to scroll it.
                    bool isMoving = Environment.TickCount - movedAt < Coast;
                    if (!isMoving) glass.Refresh();
                    if (Environment.TickCount - Math.Max(movedAt, wokenAt) > 700) wakeFollow.WaitOne(Environment.TickCount - Math.Max(pointerAt, movedAt) < 5000 ? 1 : glass.IsLively ? 25 : 60);
                    float[] outline = camera.Take(now, isMoving);
                    int was = place;
                    double match = 1;
                    if (seen == null || !IsEqual(seen, outline))
                    {
                        place = anchorAt + Shift(anchor, outline, was - anchorAt, 140, out match);
                        if (match < 0.7) place = anchorAt + Shift(anchor, outline, 0, outline.Length - 250, out match); // it has jumped
                    }
                    if (match < 0.55)
                    {
                        // The list has been changed and not only moved. Reading the rows again will tell.
                        place = was;
                        seen = null;
                        if (isMoving) glass.Show(now, place, camera.Picture, false);
                        movedAt = Environment.TickCount - 150;
                        if (++misses == 12) { glass.Lose(now); wakeWatch.Set(); }
                        continue;
                    }
                    misses = 0;
                    seen = outline;
                    if (place != was) wokenAt = movedAt = Environment.TickCount;
                    if (Math.Abs(place - anchorAt) > outline.Length / 2) { anchor = outline; anchorAt = place; }
                    if (isMoving) glass.Show(now, place, camera.Picture, true);
                    else if (place != was) glass.Move(now, place);
                }
                catch (Exception) { Thread.Sleep(100); }
            }
        }

        static bool IsEqual(float[] a, float[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        // How far b is from a: the shift where the two outlines fit best. match: 1 is a perfect fit.
        static int Shift(float[] a, float[] b, int near, int reach, out double match)
        {
            int best = 0, n = Math.Min(a.Length, b.Length);
            match = 0;
            double top = 0;
            for (int d = near - reach; d <= near + reach; d++)
            {
                double ab = 0, aa = 0, bb = 0;
                int from = Math.Max(0, -d), to = Math.Min(n, n - d);
                if (to - from < 200) continue;
                for (int y = from; y < to; y += 2)
                {
                    double u = a[y], v = b[y + d];
                    ab += u * v; aa += u * u; bb += v * v;
                }
                if (aa == 0 || bb == 0) continue;
                double fit = ab / Math.Sqrt(aa * bb), score = fit - Math.Abs(d - near) * 1e-5; // of equal ones the nearest
                if (score > top) { top = score; match = fit; best = d; }
            }
            return best;
        }

        // Takes pictures of the sidebar on the screen, and an outline of them: how much is going on in each line of pixels, where
        // the titles begin. Only changes from left to right count, so colors that lie evenly over a row do not disturb.
        class Camera
        {
            const int Strip = 64;       // so wide is the part that the outline is made of
            public readonly IntPtr Picture;
            readonly IntPtr screen = Native.GetDC(IntPtr.Zero);
            readonly int[] line = new int[Strip];
            IntPtr bitmap, bits;
            int width, height;

            public Camera() { Picture = Native.CreateCompatibleDC(screen); }

            // isWhole: a picture of all of it. Otherwise only of the part for the outline.
            public float[] Take(Look r, bool isWhole = false)
            {
                int wide = (int)r.View.Width, high = (int)r.View.Height, x = (int)r.View.X, y = (int)r.View.Y;
                if (wide != width || high != height)
                {
                    IntPtr old = bitmap;
                    Native.SelectObject(Picture, bitmap = Native.CreateBitmap(screen, width = wide, height = high, out bits));
                    if (old != IntPtr.Zero) Native.DeleteObject(old);
                }
                double text = double.MaxValue;
                foreach (var row in r.Rows) text = Math.Min(text, row.Text);
                int left = Math.Max(0, Math.Min(wide - Strip, (int)text + 3 - x));
                if (isWhole) Native.BitBlt(Picture, 0, 0, wide, high, screen, x, y, 0x00CC0020);
                else Native.BitBlt(Picture, left, 0, Strip, high, screen, x + left, y, 0x00CC0020);
                Native.GdiFlush();

                var outline = new float[high];
                for (int i = 0; i < high; i++)
                {
                    Marshal.Copy(IntPtr.Add(bits, (i * wide + left) * 4), line, 0, Strip);
                    int sum = 0, before = line[0] >> 8 & 255;
                    for (int k = 1; k < Strip; k++)
                    {
                        int here = line[k] >> 8 & 255;
                        sum += Math.Abs(here - before);
                        before = here;
                    }
                    outline[i] = sum;
                }
                return outline;
            }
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

        void AskAbout(string key)
        {
            lock (gate) if (ask != null) try { ask.WriteLine(new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "about", key } })); } catch { }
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
                            var given = Parse(line);
                            dispatcher.BeginInvoke((Action)delegate { Learn(given); });
                        }
                    }
                }
                catch { }
                lock (gate) ask = null;
                if (!isOver) Thread.Sleep(10000); // it does not end by itself, so do not start it over and over
            }
        }

        void Learn(Dictionary<string, object> given)
        {
            if (given.ContainsKey("rows"))
            {
                var had = chats;
                chats = new Dictionary<string, Chat>();
                foreach (var x in Obj(Get(given, "rows")))
                {
                    var c = Obj(x.Value);
                    chats[x.Key] = new Chat { Tokens = NumOr(Get(c, "tokens"), 0), UsedAt = NumOr(Get(c, "usedAt"), 0), ColdAt = NumOr(Get(c, "coldAt"), 0), Lives = NumOr(Get(c, "lives"), 3600e3), IsReady = Is(c, "isReady"), IsBusy = Is(c, "isBusy"), Cut = NumOr(Get(c, "cut"), 0), IsLimit = Is(c, "isLimit"), Cold = Num(Get(c, "cold")), Warm = Num(Get(c, "warm")) };
                    Chat was;
                    if (had.TryGetValue(x.Key, out was) && was.IsBusy != chats[x.Key].IsBusy) { pressedAt = Environment.TickCount; wakeWatch.Set(); } // the app's own dot changes too
                }
                tipShown = "";
                Paint(false);
            }
            var about = Obj(Get(given, "about"));
            if (about.Count == 0) return;
            spent = new Spent { Key = Convert.ToString(Get(about, "key")), Requests = NumOr(Get(about, "requests"), 0), Messages = NumOr(Get(about, "messages"), 0), Tokens = NumOr(Get(about, "tokens"), 0), Cost = NumOr(Get(about, "cost"), 0), Kwh = NumOr(Get(about, "kwh"), 0) };
            tipShown = "";
        }

        // --- Showing it ---

        // Called from any thread. Comes back when it is done, so that the other threads see what is on the screen.
        void Show(Look next)
        {
            if (!dispatcher.CheckAccess()) { if (next != null || look != null) dispatcher.Invoke((Action)delegate { Show(next); }); return; }
            if (next != null && isHidden) return;
            look = next;
            if (next != null) { Paint(true); wakeFollow.Set(); return; }
            glass.Hide();
            PointAt(null, new Rect());
        }

        void Tick()
        {
            var now = look;
            if (now == null) return;
            Native.RECT frame;
            if (!Native.IsOnScreen(now.Window) || !Native.GetWindowRect(now.Window, out frame) || !frame.Equals(now.Frame)) { Show(null); wakeWatch.Set(); return; }
            glass.StayAbove(now.Window);
            if (Environment.TickCount - movedAt > 1000) glass.Refresh(); // Follow does that too, but a picture of the list must never stay
            ReadConfig();
            Paint(false);

            Native.POINT p;
            bool isInside = Native.GetCursorPos(out p) && now.View.Contains(p.X, p.Y) && Native.GetAncestor(Native.WindowFromPoint(p), 2) == now.Window;
            if (isInside && (p.X != pointer.X || p.Y != pointer.Y)) { pointer = p; pointerAt = Environment.TickCount; }
            if (isInside && Native.IsMouseDown()) { pressedAt = Environment.TickCount; wakeWatch.Set(); }
            if (isInside != isPointed) { isPointed = isInside; wakeFollow.Set(); }
            Row under = isInside ? now.Rows.Find(r => r.Place.Contains(p.X, p.Y - glass.Moved)) : null;
            glass.SetPointed(under == null ? null : under.Key);
            if (under == null || !chats.ContainsKey(under.Key) || Environment.TickCount - movedAt < 300) PointAt(null, new Rect());
            else if (pointed != under.Key) { PointAt(null, new Rect()); pointed = under.Key; pointedAt = DateTime.Now; AskAbout(pointed); }
            else if (DateTime.Now - pointedAt > TimeSpan.FromMilliseconds(350)) PointAt(under.Key, new Rect(under.Place.X, under.Place.Y + glass.Moved, under.Place.Width, under.Place.Height));
        }

        // Draws the rows whose chats have changed and gives all of them to the glass. isNew: the rows have just been read.
        void Paint(bool isNew)
        {
            var now = look;
            if (now == null) return;
            double time = Clock(), scale = Native.GetDpiForWindow(now.Window) / 96.0;
            int edge = (int)Math.Ceiling(4 * scale); // the square begins a little before the row
            bool isChanged = isNew;
            var shown = new List<Sprite>();
            foreach (var row in now.Rows)
            {
                Chat c;
                chats.TryGetValue(row.Key, out c); // nothing is known about a chat in the cloud, but its light is shown too
                Sign sign = row.SignWith(c);
                if (c == null && sign == Sign.None) continue;
                int wide = (int)row.Place.Width + edge, high = (int)row.Place.Height;
                string state = isFill + " " + scale + " " + wide + "x" + high + " " + (row.Text - row.Place.X) + sign + (c == null ? "" : c.IsCold(time) + " " + Math.Ceiling(c.Warmth(time) * 60) + " " + Math.Round(c.Tokens / Million * 300));
                Sprite sprite;
                if (!sprites.TryGetValue(row.Key, out sprite) || sprite.State != state)
                {
                    var visual = new DrawingVisual();
                    using (var dc = visual.RenderOpen()) Draw(dc, new Rect(edge / scale, 0, row.Place.Width / scale, high / scale), (row.Text - row.Place.X + edge) / scale, c, sign, time, isFill);
                    var image = new RenderTargetBitmap(wide, high, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                    image.Render(visual);
                    var pixels = new int[wide * high];
                    image.CopyPixels(pixels, wide * 4, 0);
                    isChanged = true;
                    sprite = new Sprite { State = state, Pixels = pixels };
                    if (sprites.Count > 1000) sprites.Clear();
                    sprites[row.Key] = sprite;
                }
                shown.Add(new Sprite { Key = row.Key, Wide = wide, High = high, Pixels = sprite.Pixels, Sign = sign, X = (int)(row.Place.X - now.View.X) - edge, Y = (int)(row.Place.Y - now.View.Y) });
            }
            if (isChanged || shown.Count != glass.Count) { glass.Put(now, shown, scale, isNew); wakeFollow.Set(); }
        }

        // --- The see-through window ---

        // The picture of one row. X, Y: from the corner of the window. State: what the picture depends on.
        class Sprite { public string Key, State; public int X, Y, Wide, High; public int[] Pixels; public Sign Sign; }

        // Windows gets each frame as a finished picture, put together from the pictures of the rows. That takes about a millisecond.
        class Glass : Forms.NativeWindow
        {
            public bool IsLight;        // the theme: a white light would not be seen on a white sidebar
            readonly object gate = new object();
            readonly IntPtr screen = Native.GetDC(IntPtr.Zero), memory;
            IntPtr bitmap, bits;
            Look look;
            Rect placed;                // where the window is
            int width, height, moved, busy;
            int[] frame;
            float[] glow;               // how bright a lamp is around its middle
            int glowSize, lampX;        // lampX: from the right edge of a row to the middle of its lamp
            int[] mark;                 // the exclamation mark for a chat that stopped in the middle, in the same place
            List<Sprite> rows = new List<Sprite>();
            string pointed;
            bool isShown, isLost;
            bool isApart, isCopy;       // left out of pictures of the screen; shows such a picture with the lights on it
            double shownAt, brightness = -1;
            byte alpha;                 // appears softly

            public Glass()
            {
                // See-through for the mouse, a tool window, never active.
                CreateHandle(new Forms.CreateParams { Style = unchecked((int)0x80000000), ExStyle = 0x80000 | 0x20 | 0x80 | 0x08000000, X = -32000, Y = -32000, Width = 1, Height = 1 });
                memory = Native.CreateCompatibleDC(screen);
            }

            // How far the list has moved since its rows were read.
            public int Moved { get { return moved; } }
            public int Count { get { return rows.Count; } }
            public bool IsAway { get { return moved != 0 || isLost || !isShown; } }
            public bool IsLively { get { return isShown && (busy > 0 || alpha < 255); } } // blinking or appearing

            // isNew: the rows have just been read, movement counts from here. Only for the thread of the window: Windows tells it about a new place.
            public void Put(Look of, List<Sprite> sprites, double scale, bool isNew)
            {
                lock (gate)
                {
                    if (width != (int)of.View.Width || height != (int)of.View.Height)
                    {
                        width = (int)of.View.Width;
                        height = (int)of.View.Height;
                        IntPtr old = bitmap;
                        Native.SelectObject(memory, bitmap = Native.CreateBitmap(screen, width, height, out bits));
                        if (old != IntPtr.Zero) Native.DeleteObject(old);
                        frame = new int[width * height];
                    }
                    look = of;
                    rows = sprites;
                    busy = sprites.FindAll(s => s.Sign == Sign.Running).Count;
                    lampX = (int)(16 * scale);
                    MakeGlow(scale);
                    if (isNew)
                    {
                        EndCopy();
                        moved = 0;
                        isLost = false;
                        if (!isShown) shownAt = Since.Elapsed.TotalMilliseconds;
                        isShown = true;
                    }
                    if (isShown) Present(true);
                    StayAbove(of.Window);
                }
            }

            public void Move(Look of, int to)
            {
                lock (gate)
                {
                    if (of != look || !isShown) return;
                    moved = to;
                    Present(true);
                }
            }

            // While the list moves: shows this picture of the sidebar with the lights on it. The lights must not be in the
            // picture themselves, so Windows is told to leave this window out from the next one on. isKnown: the place is.
            public void Show(Look of, int to, IntPtr picture, bool isKnown)
            {
                lock (gate)
                {
                    if (of != look || !isShown) return;
                    moved = to;
                    if (!isApart) { isApart = Native.SetWindowDisplayAffinity(Handle, 0x11); Present(true); return; }
                    isCopy = true;
                    Present(true, picture, isKnown);
                }
            }

            // It is see-through again.
            void EndCopy()
            {
                isCopy = false;
                if (isApart) Native.SetWindowDisplayAffinity(Handle, 0);
                isApart = false;
            }

            public void Refresh() { lock (gate) if (isShown) { bool isChanged = isCopy; EndCopy(); Present(isChanged); } }
            public void SetPointed(string key) { if (key != pointed) lock (gate) { pointed = key; if (isShown) Present(true); } }
            public void Lose(Look of) { lock (gate) if (of == look && isShown) { EndCopy(); isLost = true; isShown = false; Present(true); } }
            public void Hide() { lock (gate) if (isShown) { EndCopy(); isShown = false; Present(true); } }

            // Right above the app, so that whatever covers the app covers the lights too.
            public void StayAbove(IntPtr app)
            {
                IntPtr above = Native.GetWindow(app, 3);
                if (above == Handle && Native.IsWindowVisible(Handle)) return;
                Native.SetWindowPos(Handle, above == Handle ? IntPtr.Zero : above, 0, 0, 0, 0, 0x1 | 0x2 | 0x10 | 0x40 | (above == Handle ? 4 : 0));
            }

            void Present(bool isChanged, IntPtr picture = default(IntPtr), bool hasLights = true)
            {
                if (isCopy && picture == IntPtr.Zero) return; // the next picture comes in a moment
                double now = Since.Elapsed.TotalMilliseconds, light = busy > 0 ? Blink(now) : 0;
                byte next = (byte)Math.Max(1, Math.Min(255, (now - shownAt) / 120 * 255));
                if (!isChanged && light == brightness && next == alpha) return;
                brightness = light;
                alpha = next;
                Array.Clear(frame, 0, frame.Length);
                if (isShown && hasLights)
                    foreach (var s in rows)
                    {
                        int y = s.Y + moved, from = Math.Max(0, -s.X), wide = Math.Min(s.Wide, width - s.X) - from;
                        if (y + s.High <= 0 || y >= height || wide <= 0) continue;
                        for (int line = Math.Max(0, -y); line < Math.Min(s.High, height - y); line++) Array.Copy(s.Pixels, line * s.Wide + from, frame, (y + line) * width + s.X + from, wide);
                        if (s.Sign == Sign.None || s.Key == pointed) continue; // under the mouse the app shows its menu button there
                        if (s.Sign == Sign.Error) Stamp(s.X + s.Wide - lampX, y + s.High / 2);
                        else Shine(s.X + s.Wide - lampX, y + s.High / 2, s.Sign == Sign.Running ? 0.12 + 0.88 * light : 1, LampColor(s.Sign, IsLight)); // never quite dark, so that it can be found
                    }
                Marshal.Copy(frame, 0, bits, frame.Length);
                var zero = new Native.POINT();
                var blend = new Native.BLEND { Alpha = alpha, Format = 1 };
                var size = new Native.POINT { X = width, Y = height }; // without the size Windows takes no new picture
                if (isCopy)
                {
                    Native.GdiAlphaBlend(picture, 0, 0, width, height, memory, 0, 0, width, height, blend);
                    Native.UpdateLayeredWindow(Handle, screen, IntPtr.Zero, ref size, picture, ref zero, 0, ref blend, 4); // 4: not see-through
                    return;
                }
                if (placed == look.View) { Native.UpdateLayeredWindow(Handle, screen, IntPtr.Zero, ref size, memory, ref zero, 0, ref blend, 2); return; }
                placed = look.View;
                var at = new Native.POINT { X = (int)placed.X, Y = (int)placed.Y };
                Native.UpdateLayeredWindow(Handle, screen, ref at, ref size, memory, ref zero, 0, ref blend, 2);
            }

            // Twice a second, with soft edges.
            static double Blink(double now)
            {
                const double Period = 500, On = 270, Edge = 60;
                double t = now % Period, level = t < Edge ? t / Edge : t < On ? 1 : t < On + Edge ? 1 - (t - On) / Edge : 0;
                return Math.Round(level * 8) / 8;
            }

            // A square with round corners and a glow around it.
            void MakeGlow(double scale)
            {
                int half = (int)Math.Round(5.5 * scale), around = (int)Math.Round(5 * scale), size = (half + around) * 2 + 1;
                if (glow != null && glowSize == size) return;
                double corner = 2.5 * scale;
                var made = new float[size * size];
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++)
                    {
                        double dx = Math.Max(0, Math.Abs(x - size / 2) - half + corner), dy = Math.Max(0, Math.Abs(y - size / 2) - half + corner);
                        double far = Math.Sqrt(dx * dx + dy * dy) - corner; // from the edge, inside it is below zero
                        made[y * size + x] = (float)(far <= 0 ? 1 : far < 1 ? 1 - far * 0.6 : 0.4 * Math.Pow(Math.Max(0, 1 - far / around), 2));
                    }
                glow = made;
                glowSize = size;
                var visual = new DrawingVisual();
                using (var dc = visual.RenderOpen()) DrawMark(dc, size / 2 / scale + 0.5 / scale, size / 2 / scale + 0.5 / scale);
                var image = new RenderTargetBitmap(size, size, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                image.Render(visual);
                mark = new int[size * size];
                image.CopyPixels(mark, size * 4, 0);
            }

            void Stamp(int middleX, int middleY)
            {
                for (int y = 0; y < glowSize; y++)
                {
                    int row = middleY - glowSize / 2 + y;
                    if (row < 0 || row >= height) continue;
                    for (int x = 0; x < glowSize; x++)
                    {
                        int column = middleX - glowSize / 2 + x;
                        uint over = (uint)mark[y * glowSize + x], alpha = over >> 24, made = 0;
                        if (alpha == 0 || column < 0 || column >= width) continue;
                        uint under = (uint)frame[row * width + column];
                        for (int k = 0; k < 32; k += 8) made |= Math.Min(255, (over >> k & 255) + (under >> k & 255) * (255 - alpha) / 255) << k;
                        frame[row * width + column] = (int)made;
                    }
                }
            }

            void Shine(int middleX, int middleY, double level, Color color)
            {
                for (int y = 0; y < glowSize; y++)
                {
                    int row = middleY - glowSize / 2 + y;
                    if (row < 0 || row >= height) continue;
                    for (int x = 0; x < glowSize; x++)
                    {
                        int column = middleX - glowSize / 2 + x;
                        double a = glow[y * glowSize + x] * level;
                        if (a <= 0 || column < 0 || column >= width) continue;
                        uint under = (uint)frame[row * width + column], made = 0;
                        for (int k = 0; k < 32; k += 8) made |= (uint)Math.Min(255, a * (k == 0 ? color.B : k == 8 ? color.G : k == 16 ? color.R : 255) + (under >> k & 255) * (1 - a)) << k;
                        frame[row * width + column] = (int)made;
                    }
                }
            }
        }

        // --- Everything about the chat under the mouse ---

        static Window TipWindow()
        {
            var w = new Window { WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, AllowsTransparency = true, Background = Brushes.Transparent, ShowInTaskbar = false, ShowActivated = false, Focusable = false, IsHitTestVisible = false, Topmost = true, Left = -32000, Top = -32000, SizeToContent = SizeToContent.WidthAndHeight };
            w.SourceInitialized += delegate { Native.SetWindowLong(Handle(w), -20, Native.GetWindowLong(Handle(w), -20) | 0x20 | 0x80 | 0x08000000); };
            return w;
        }

        const double Inset = 7; // from the left edge of a row to the card, so that the squares can be seen

        // Shows it under a row, or above it at the end of the screen. null: hides it.
        void PointAt(string key, Rect row)
        {
            IntPtr mine = Handle(tip);
            Chat c;
            if (key == null || !chats.TryGetValue(key, out c))
            {
                if (pointed != null) AskAbout(null);
                pointed = null;
                tipShown = "";
                if (Native.IsWindowVisible(mine)) Native.ShowWindow(mine, 0);
                return;
            }
            double now = Clock();
            string state = key + row + Math.Floor(now / 5000) + c.IsCold(now);
            if (state == tipShown) return;
            tipShown = state;
            double scale = Native.GetDpiForWindow(look.Window) / 96.0, wide = Math.Max(262, Math.Min(330, row.Width / scale - Inset)); // no wider than the row: to the right of it the app shows a tip of its own
            tip.Content = Card(c, look.Rows.Find(r => r.Key == key).SignWith(c), spent != null && spent.Key == key ? spent : null, now, kwhPrice, currency, isLight, wide);
            tip.UpdateLayout();
            Native.RECT size;
            Native.GetWindowRect(mine, out size);
            int height = size.Bottom - size.Top, top = (int)row.Bottom + 4;
            if (top + height > look.Frame.Bottom - 16) top = (int)row.Top - height - 4; // a maximized window reaches a little beyond the screen
            Native.SetWindowPos(mine, IntPtr.Zero, (int)(row.Left + Inset * scale), top, 0, 0, 0x1 | 0x4 | 0x10 | 0x40);
        }

        static string Lasting(double ms)
        {
            int minutes = (int)Math.Ceiling(ms / 60e3);
            return minutes < 60 ? minutes + T(" min", " мин") : minutes / 60 + T(" h", " ч") + (minutes % 60 > 0 ? " " + minutes % 60 + T(" min", " мин") : "");
        }

        static Border Card(Chat c, Sign sign, Spent s, double now, double? kwhPrice, Currency currency, bool isLight, double wide)
        {
            wide -= 2 * 12 + 2; // the padding and the frame
            var ink = new SolidColorBrush(isLight ? Color.FromRgb(25, 25, 25) : Color.FromRgb(239, 239, 239));
            var muted = new SolidColorBrush(isLight ? Color.FromRgb(107, 107, 107) : Color.FromRgb(164, 164, 164));
            var track = new SolidColorBrush(isLight ? Color.FromRgb(233, 233, 233) : Color.FromRgb(68, 68, 68));
            var box = new StackPanel { Width = wide };
            Func<string, bool, TextBlock> words = (text, isMain) => new TextBlock { Text = text, FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"), FontSize = 13, Foreground = isMain ? ink : muted, FontWeight = isMain ? FontWeights.SemiBold : FontWeights.Normal };
            Action<string, string, bool, double> line = delegate(string left, string right, bool isMain, double gap)
            {
                var row = new DockPanel { Margin = new Thickness(0, gap, 0, 0) };
                var value = words(right, false);
                if (isMain) value.Foreground = ink;
                DockPanel.SetDock(value, Dock.Right);
                row.Children.Add(value);
                row.Children.Add(words(left, isMain));
                box.Children.Add(row);
            };
            Action<double, Brush, Brush> bar = delegate(double part, Brush fill, Brush empty)
            {
                var row = new Grid { Height = 6, Margin = new Thickness(0, 5, 0, 0) };
                row.Children.Add(new Border { Background = empty, CornerRadius = new CornerRadius(3) });
                if (part > 0) row.Children.Add(new Border { Background = fill, CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left, Width = Math.Max(6, wide * Math.Min(1, part)) });
                box.Children.Add(row);
            };

            double remains = Math.Max(0, c.ColdAt - now), warmth = remains > 0 && c.Lives > 0 ? Math.Min(1, remains / c.Lives) : 0, share = c.Tokens / Million;
            if (sign == Sign.Running) line(T("Working now", "Сейчас работает"), "", true, 0);
            if (sign == Sign.Waiting) line(T("Waiting for you", "Ждёт тебя"), "", true, 0);
            if (sign == Sign.Unread) line(T("Has an unread answer", "Есть непрочитанный ответ"), "", true, 0);
            if (sign == Sign.Error) line(c.IsLimit ? T("Stopped at a limit", "Оборвался на лимите") : T("Stopped by an error", "Оборвался на ошибке"), Ago(c.Cut), true, 0);
            // Cold, but with a summary ready: it stays green, so the first words say why.
            bool isSpare = remains <= 0 && c.IsReady;
            line(isSpare ? T("Summary ready", "Пересказ готов") : remains > 0 ? T("Warm", "Тёплый") : T("Cooled down", "Остыл"),
                isSpare ? T("cooled ", "остыл ") + Ago(c.ColdAt) : remains > 0 ? T("cools down in ", "остынет через ") + Lasting(remains) : Ago(c.ColdAt), true, box.Children.Count > 0 ? 9 : 0);
            bar(remains > 0 ? warmth : 1, new SolidColorBrush(remains > 0 || c.IsReady ? Green : Red), new SolidColorBrush(Green) { Opacity = Drained });
            line(T("Context", "Контекст"), T(Count(c.Tokens) + " of 1M, ", Count(c.Tokens) + " из 1 млн, ") + Whole(share * 100), true, 11);
            bar(share, Scale(0, wide, 1), track);
            double? next = c.IsCold(now) ? c.Cold : c.Warm;
            if (isSpare) line(T("Next answer", "Цена ответа"), T("cheap", "низкая"), false, 9);
            else if (next.HasValue) line(T("Next answer", "Цена ответа"), Fine(next.Value) + T(" of the 5 h limit", " лимита за 5 ч"), false, 9);

            line(T("Spent in this chat", "Потрачено в чате"), s == null ? T("counting…", "считаю…") : Count(s.Tokens) + T(" tokens", " токенов"), true, 12);
            line(T("At API prices", "По ценам API"), s == null ? "" : "≈ " + Money(s.Cost), false, 3);
            line(T("Electricity", "Электричество"), s == null ? "" : "≈ " + Amount(s.Kwh) + T(" kWh", " кВт·ч") + (kwhPrice.HasValue ? ", " + Cash(s.Kwh * kwhPrice.Value, currency) : ""), false, 3);
            line(T("Your messages", "Твоих сообщений"), s == null ? "" : Count(s.Messages), false, 3);
            line(T("Requests to Claude", "Запросов к Claude"), s == null ? "" : Count(s.Requests), false, 3);
            return new Border
            {
                Child = box, Padding = new Thickness(12, 9, 12, 11), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(isLight ? Color.FromRgb(255, 255, 255) : Color.FromRgb(44, 44, 44)),
                BorderBrush = new SolidColorBrush(isLight ? Color.FromRgb(224, 224, 224) : Color.FromRgb(68, 68, 68))
            };
        }

        // --- Drawing ---

        static readonly Color Green = Color.FromRgb(52, 199, 110), Yellow = Color.FromRgb(240, 190, 50), Red = Color.FromRgb(240, 76, 56), Orange = Color.FromRgb(255, 140, 0);

        const double Drained = 0.36; // how much of the green is left where the time is over: dark green in a dark app, pale in a light one

        static Color LampColor(Sign sign, bool isLight)
        {
            if (sign == Sign.Unread) return Color.FromRgb(58, 134, 255);
            if (sign == Sign.Waiting) return Color.FromRgb(255, 200, 40);
            return isLight ? Color.FromRgb(40, 40, 40) : Colors.White;
        }

        // x, y: the middle.
        static void DrawMark(DrawingContext dc, double x, double y)
        {
            dc.DrawRoundedRectangle(new SolidColorBrush(Orange), null, new Rect(x - 7.5, y - 7.5, 15, 15), 4, 4);
            dc.DrawRoundedRectangle(Brushes.White, null, new Rect(x - 1.1, y - 4.6, 2.2, 5.6), 1, 1);
            dc.DrawRoundedRectangle(Brushes.White, null, new Rect(x - 1.2, y + 2.4, 2.4, 2.4), 1.2, 1.2);
        }

        // From green to red between two places. The colors belong to the scale and not to the filled part: a small chat only gets to its green end.
        static Brush Scale(double from, double to, double opacity)
        {
            var b = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(from, 0), EndPoint = new Point(to, 0), Opacity = opacity };
            b.GradientStops.Add(new GradientStop(Green, 0));
            b.GradientStops.Add(new GradientStop(Yellow, 0.5));
            b.GradientStops.Add(new GradientStop(Red, 1));
            return b;
        }

        // text: where the title begins.
        // c is null if nothing is known about the chat.
        static void Draw(DrawingContext dc, Rect row, double text, Chat c, Sign sign, double now, bool isFill)
        {
            const double Corner = 8;
            if (sign == Sign.Running) dc.DrawRoundedRectangle(new SolidColorBrush(Colors.Gray) { Opacity = 0.2 }, null, row, Corner, Corner);
            if (sign == Sign.Error) dc.DrawRoundedRectangle(new SolidColorBrush(Orange) { Opacity = 0.3 }, new Pen(new SolidColorBrush(Orange) { Opacity = 0.75 }, 1), new Rect(row.X + 0.5, row.Y + 0.5, row.Width - 1, row.Height - 1), Corner, Corner);
            if (c == null) return;
            // A warm chat is green as far as there is time left, a cold one is all red.
            double part = Math.Max(0.02, Math.Min(1, c.Tokens / Million)), left = c.IsCold(now) ? 1 : Math.Max(0.12, c.Warmth(now));
            Color heat = c.IsCold(now) ? Red : Green;
            if (isFill)
            {
                const double Gap = 2;
                double half = (row.Width - Gap) / 2, middle = row.X + half + Gap;
                dc.PushClip(new RectangleGeometry(row, Corner, Corner));
                dc.DrawRectangle(new SolidColorBrush(heat) { Opacity = 0.14 }, null, new Rect(row.X, row.Y, half, row.Height));
                dc.DrawRectangle(new SolidColorBrush(heat) { Opacity = 0.27 }, null, new Rect(row.X, row.Y, half * left, row.Height));
                dc.DrawRectangle(new SolidColorBrush(Colors.Gray) { Opacity = 0.14 }, null, new Rect(middle, row.Y, half, row.Height));
                dc.DrawRectangle(Scale(middle, middle + half, 0.38), null, new Rect(middle, row.Y, part * half, row.Height));
                dc.Pop();
                return;
            }
            const double Side = 9, Thick = 3;
            var square = new Rect(row.X - 3, row.Y + (row.Height - Side) / 2, Side, Side);
            dc.PushClip(new RectangleGeometry(square, 2, 2));
            dc.DrawRectangle(new SolidColorBrush(heat) { Opacity = Drained }, null, square);
            dc.DrawRectangle(new SolidColorBrush(heat), null, new Rect(square.X, square.Bottom - Side * left, Side, Side * left));
            dc.Pop();
            double wide = row.Right - 10 - text, y = row.Bottom - Thick - 2;
            if (wide < 20) return;
            dc.DrawRoundedRectangle(new SolidColorBrush(Colors.Gray) { Opacity = 0.3 }, null, new Rect(text, y, wide, Thick), Thick / 2, Thick / 2);
            dc.DrawRoundedRectangle(Scale(text, text + wide, 1), null, new Rect(text, y, Math.Max(Thick, part * wide), Thick), Thick / 2, Thick / 2);
        }

        // A made-up sidebar for the README and for checking the looks without the app.
        public static void TakeShot(string file, string theme, bool isFill)
        {
            bool isLight = theme == "light" || theme == null && IsSystemLight();
            double now = Clock(), minute = 60e3;
            var titles = new[] { "Refactor the billing module", "Fix flaky integration tests", "Migrate the data pipeline", "Landing page copy", "Write the API docs", "Explore the new codebase" };
            var list = new[]
            {
                new Chat { Tokens = 312e3, ColdAt = now + 56 * minute, Lives = 3600e3, Cold = 0.6, Warm = 0.02 },
                new Chat { Tokens = 542e3, ColdAt = now + 37.5 * minute, Lives = 3600e3, Cold = 1.0, Warm = 0.03 },
                new Chat { Tokens = 958e3, ColdAt = now + 13 * minute, Lives = 3600e3, Cold = 1.8, Warm = 0.05 },
                new Chat { Tokens = 722e3, ColdAt = now - 95 * minute, Lives = 3600e3, Cold = 1.4, Warm = 0.03, Cut = now - 155 * minute, IsLimit = true },
                new Chat { Tokens = 64e3, ColdAt = now - 200 * minute, Lives = 3600e3, Cold = 0.1, Warm = 0.01 },
                new Chat { Tokens = 415e3, ColdAt = now - 1500 * minute, Lives = 3600e3, Cold = 0.8, Warm = 0.02 }
            };
            var signs = new[] { Sign.Running, Sign.None, Sign.Waiting, Sign.Error, Sign.Unread, Sign.None };
            const double Wide = 372, Tall = 34, Edge = 14, Zoom = 2;
            var card = Card(list[1], signs[1], new Spent { Requests = 1840, Messages = 96, Tokens = 612e6, Cost = 214, Kwh = 38 }, now, Currencies[0].Usual, Currencies[0], isLight, 330);
            card.Measure(new Size(600, 600));
            card.Arrange(new Rect(card.DesiredSize));
            double under = card.DesiredSize.Height + 10, all = Edge * 2 + list.Length * Tall + under;
            var ink = new SolidColorBrush(isLight ? Color.FromRgb(25, 25, 25) : Color.FromRgb(239, 239, 239));
            var v = new DrawingVisual();
            using (var dc = v.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(isLight ? Color.FromRgb(250, 250, 250) : Color.FromRgb(31, 31, 31)), null, new Rect(0, 0, Wide, all));
                for (int i = 0; i < list.Length; i++)
                {
                    var row = new Rect(Edge, Edge + i * Tall + (i > 1 ? under : 0), Wide - Edge * 2, Tall - 2);
                    dc.DrawText(new FormattedText(titles[i], CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI Variable Text, Segoe UI"), 14, ink, Zoom), new Point(row.X + 11, row.Y + 5));
                    Draw(dc, row, row.X + 11, list[i], signs[i], now, isFill);
                    if (signs[i] == Sign.Error) DrawMark(dc, row.Right - 16, row.Y + row.Height / 2);
                    if (signs[i] == Sign.Error || signs[i] == Sign.None) continue;
                    var lamp = LampColor(signs[i], isLight);
                    dc.DrawRoundedRectangle(new SolidColorBrush(lamp) { Opacity = 0.2 }, null, new Rect(row.Right - 25, row.Y + 7, 18, 18), 6, 6);
                    dc.DrawRoundedRectangle(new SolidColorBrush(lamp), null, new Rect(row.Right - 21.5, row.Y + 10.5, 11, 11), 2.5, 2.5);
                }
                dc.DrawRectangle(new VisualBrush(card) { Stretch = Stretch.None }, null, new Rect(new Point(Edge + 6, Edge + 2 * Tall + 3), card.DesiredSize));
            }
            var image = new RenderTargetBitmap((int)(Wide * Zoom), (int)(all * Zoom), 96 * Zoom, 96 * Zoom, PixelFormats.Pbgra32);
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
        [StructLayout(LayoutKind.Sequential)]
        public struct BLEND { public byte Op, Flags, Alpha, Format; }
        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFO { public int Size, Width, Height; public short Planes, Bits; public int Compression, ImageSize, X, Y, Used, Important, Color; }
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
        [DllImport("user32.dll")] public static extern int GetDpiForWindow(IntPtr window);
        [StructLayout(LayoutKind.Sequential)] struct MONITORINFO { public int Size; public RECT Screen, Work; public int Flags; }
        [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, int otherwise);
        [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr screen, ref MONITORINFO info);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr window, int which);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen, ref POINT at, ref POINT size, IntPtr from, ref POINT corner, int key, ref BLEND blend, int flags);
        [DllImport("user32.dll")] public static extern bool UpdateLayeredWindow(IntPtr window, IntPtr screen, IntPtr at, ref POINT size, IntPtr from, ref POINT corner, int key, ref BLEND blend, int flags);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr what);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr what);
        [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr to, int x, int y, int width, int height, IntPtr from, int fromX, int fromY, int how);
        [DllImport("gdi32.dll")] public static extern bool GdiFlush();
        [DllImport("gdi32.dll")] public static extern bool GdiAlphaBlend(IntPtr to, int x, int y, int width, int height, IntPtr from, int fromX, int fromY, int fromWidth, int fromHeight, BLEND blend);
        [DllImport("user32.dll")] public static extern bool SetWindowDisplayAffinity(IntPtr window, int how);
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BITMAPINFO info, int usage, out IntPtr bits, IntPtr section, int offset);
        [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int id);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);

        // The part of the screen that the taskbar leaves free, on the screen where the window is.
        public static RECT WorkArea(IntPtr window)
        {
            var info = new MONITORINFO { Size = Marshal.SizeOf(typeof(MONITORINFO)) };
            GetMonitorInfo(MonitorFromWindow(window, 2), ref info);
            return info.Work;
        }

        // A picture in memory, its lines from top to bottom.
        public static IntPtr CreateBitmap(IntPtr dc, int width, int height, out IntPtr bits)
        {
            var info = new BITMAPINFO { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
            return CreateDIBSection(dc, ref info, 0, out bits, IntPtr.Zero, 0);
        }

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
