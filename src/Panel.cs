// The Claude Manager window: shows limits and spending, saves the pause settings.
// It does not stop anything itself. Chats are held by the mod inside Claude Code, so the window can be closed.
// The data comes from collect.mjs. To check the looks: --view data.json --shot picture.png [light|dark] [en|ru]
// plus what to show: --tab period, --history weeks or months, --back weeks ago, --bar column number, --speed limit, --hour column number, --chats all, --device name,
// --sharing folder for the window about the devices,
// and --size 1920x1000 for the inside of a window of that size.
using System;
using System.Collections;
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
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

[assembly: AssemblyTitle("Claude Manager")]
[assembly: AssemblyProduct("Claude Manager")]
[assembly: AssemblyVersion("2.8.0.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

class LimitRow
{
    public string Key;
    public FrameworkElement Root;
    public TextBlock Title, Used, Reset, Split, OnText;
    public Grid Parts;             // the bar: who has used how much
    public Slider Limit;
    public CheckBox On;
    public RadioButton Pick;       // its row in the speed card, chooses the limit for the charts
    public TextBlock Rate, Ahead;
    public double? Now;    // how much is used now
    public double? Until;  // when the limit resets
    public double? Speed;  // percent per hour
    public double At;      // when it was measured
    public string Name;
}

partial class Panel
{
    const string Fable = "seven_day_fable";
    static readonly string Home = AppDomain.CurrentDomain.BaseDirectory;
    static readonly string ConfigPath = Path.Combine(Home, "config.json");

    // English or Russian. The choice in config.json wins, otherwise Windows decides.
    static bool isRussian = PickRussian();
    static bool PickRussian()
    {
        try
        {
            var saved = Regex.Match(File.ReadAllText(ConfigPath, Encoding.UTF8), "\"lang\"\\s*:\\s*\"(\\w+)\"");
            if (saved.Success) return saved.Groups[1].Value == "ru";
        }
        catch { }
        return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ru" || CultureInfo.CurrentCulture.TwoLetterISOLanguageName == "ru";
    }
    static CultureInfo Culture { get { return CultureInfo.GetCultureInfo(isRussian ? "ru-RU" : "en-US"); } }
    static string T(string english, string russian) { return isRussian ? russian : english; }

    readonly Window window;
    readonly List<LimitRow> rows = new List<LimitRow>();
    readonly Dictionary<string, RadioButton> tabs = new Dictionary<string, RadioButton>();
    readonly DispatcherTimer saveSoon = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
    Dictionary<string, object> view;
    bool isLoading = true, hasConfig, isEveryChat, isShot;
    readonly Dictionary<string, DateTime> drawnAt = new Dictionary<string, DateTime>(); // the parts that wait while the mouse is on them
    readonly HashSet<string> old = new HashSet<string>();                               // those that have been waiting
    int shift;                  // how many weeks back the history shows
    string picked, pickedName;  // the chosen column: "day:start", "week:start" or "pace:limit"
    double pickedAt;            // the middle of a chosen column of the speed charts, which move with time
    Dictionary<string, object> pickedStats;
    bool isBeside, isSettled;   // the cards stand to the right of the chats; the first data has been shown
    Size given;                 // the size that the window has given itself
    bool isSized;               // it has another one, so somebody has sized it
    string deviceName, shared;  // the settings of the journal: how this PC is called there, the folder that the devices share
    string whose;               // the device whose spending the card on the right shows. null: this PC
    Currency currency = Currencies[0];
    readonly Dictionary<string, object> prices = new Dictionary<string, object>(); // of a kilowatt-hour as they were entered, by currency

    TElement Find<TElement>(string name) where TElement : class { return (TElement)window.FindName(name); }

    static object LoadXaml(string name)
    {
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) return XamlReader.Load(s);
    }

    Panel(string theme)
    {
        window = (Window)LoadXaml("panel.xaml");
        window.Title = T("Claude Manager", "Менеджер Claude");
        window.Resources["Zoom"] = new ScaleTransform(1, 1);
        ApplyTheme(theme);
        ApplyTexts();
        AddLimit("five_hour", T("5 hours", "5 часов"), new Thickness(0, 0, 0, 20));
        AddLimit("seven_day", T("Week", "Неделя"), new Thickness(0, 0, 0, 20));
        AddLimit(Fable, T("Week, Fable", "Неделя, Fable"), new Thickness(0));
        ShowDevices();
        tabs["five_hour"] = Find<RadioButton>("TabFive");
        tabs["today"] = Find<RadioButton>("TabToday");
        tabs["seven_day"] = Find<RadioButton>("TabWeek");
        tabs["month"] = Find<RadioButton>("TabMonth");
        foreach (var t in tabs.Values) t.Checked += delegate { picked = null; if (view != null) ShowHistory(); ShowPace(); ShowPeriod(); };
        Find<Button>("Journal").Click += delegate { OpenJournal(); };
        Find<Button>("Devices").Click += delegate { AskDevices(); };
        foreach (string name in new[] { "TabDays", "TabWeeks", "TabMonths" }) Find<RadioButton>(name).Checked += delegate { if (view != null) ShowHistory(); };
        Find<Button>("Earlier").Click += delegate { shift++; ShowHistory(); };
        Find<Button>("Later").Click += delegate { shift--; ShowHistory(); };
        Find<Canvas>("Pace").SizeChanged += delegate { ShowPace(); };
        foreach (string name in new[] { "Pace", "Bars", "BigChats", "Chats" })
        {
            string part = name;
            Find<FrameworkElement>(part).MouseLeave += delegate { if (old.Contains(part)) Renew(part); };
        }
        Find<Button>("MoreChats").Click += delegate { isEveryChat = !isEveryChat; ShowBigChats(); };
        Find<TextBox>("KwhPrice").TextChanged += delegate { if (isLoading) return; prices[currency.Code] = KwhPrice(); ShowPeriod(); saveSoon.Stop(); saveSoon.Start(); };
        foreach (var each in Currencies)
        {
            var c = each;
            var pick = new RadioButton { GroupName = "Currency", Tag = c, Content = c.Sign, Style = (Style)window.Resources["Tab"], Padding = new Thickness(7, 2, 7, 3) };
            AutomationProperties.SetName(pick, c.Code);
            pick.Checked += delegate { currency = c; ShowKwhPrice(); if (isLoading) return; ShowPeriod(); Save(); };
            Find<StackPanel>("Currencies").Children.Add(pick);
        }
        OnToggle(Find<CheckBox>("RowsOn"), delegate { ShowRowsLook(); if (!isLoading) SwitchRows(Find<CheckBox>("RowsOn").IsChecked == true); });
        foreach (string name in new[] { "RowsLights", "RowsFill" }) Find<RadioButton>(name).Checked += delegate { if (!isLoading) Save(); }; // the lights notice by themselves
        OnToggle(Find<CheckBox>("On"), delegate { });
        saveSoon.Tick += delegate { saveSoon.Stop(); Save(); };
        given = new Size(window.Width, window.Height = Math.Min(1110, SystemParameters.WorkArea.Height));
        window.SizeChanged += delegate { if (window.WindowState == WindowState.Normal && (Math.Abs(window.ActualWidth - given.Width) > 2 || Math.Abs(window.ActualHeight - given.Height) > 2)) isSized = true; };
        window.StateChanged += delegate { Grow(); };
        Find<ScrollViewer>("Scroll").SizeChanged += delegate { Fit(); };
        Find<Grid>("Page").SizeChanged += delegate { Grow(); };
        ShowState();
    }

    void ApplyTexts()
    {
        var texts = new[]
        {
            "S_Name", T("Claude Manager", "Менеджер Claude"), "S_Pause", T("Pause", "Пауза"), "S_Switch", T("Pause is on", "Пауза включена"),
            "S_Limits", T("Account limits", "Лимиты аккаунта"),
            "S_History", T("History of the weekly limit", "История недельного лимита"),
            "S_Journal", T("Journal", "Журнал"), "S_JournalNote", T("Opens the folder with the tables: hour by hour, who spent how much, how fast and on what, and the totals of each month. They open in Excel.\nThe journal writes itself while this window or at least one chat is open, and nothing in it is ever deleted.",
                "Открывает папку с таблицами: по часам, кто сколько потратил, с какой скоростью и на что, и итоги по месяцам. Открываются в Excel.\nЖурнал пишется сам, пока открыто это окно или хотя бы один чат, и ничего из него не удаляется."),
            "S_Devices", T("Devices…", "Устройства…"), "S_DevicesNote", T("Tell the other computers of this account apart: who spent how much.", "Различать другие компьютеры этого аккаунта: кто сколько потратил."),
            "S_BigChats", T("Big chats of the last week", "Большие чаты за неделю"),
            "S_Rows", T("Show in Claude", "Показывать в Claude"), "S_RowsLights", T("Lights", "Огоньки"), "S_RowsFill", T("Fill", "Заливка"),
            "S_RowsNote", T("Shows the state of each chat in the sidebar of the Claude app.\nGreen: still warm. Red: cooled down. The scale is the context, a million tokens is full. A white light blinks while the chat is working.\nPoint at a chat to see everything about it. To hide it for a while, click the icon near the clock.\nAn experiment: an update of the app can break it.",
                "Показывает состояние каждого чата в левой панели Claude.\nЗелёный — ещё тёплый, красный — остыл. Полоска — контекст, полная — это миллион токенов. Белый огонёк мигает, пока чат работает.\nНаведи мышку на чат, чтобы увидеть о нём всё. Чтобы скрыть на время, нажми на значок у часов.\nЭто проба: обновление Claude может её сломать."),
            "S_Speed", T("Speed", "Скорость расхода"),
            "S_ByDay", T("Days", "Дни"), "S_ByWeek", T("Weeks", "Недели"), "S_ByMonth", T("Months", "Месяцы"),
            "S_Earlier", T("One week earlier", "Неделей раньше"), "S_Later", T("One week later", "Неделей позже"),
            "S_Five", T("5 hours", "5 часов"), "S_Today", T("Today", "Сегодня"), "S_Week", T("Week", "Неделя"), "S_Month", T("30 days", "30 дней"),
            "S_Messages", T("messages", "сообщений"), "S_MessagesNote", T("Messages that you sent.", "Сообщения, которые отправил ты."),
            "S_Requests", T("requests", "запросов"), "S_RequestsNote", T("Requests to Claude. Each step of its work is a separate request.", "Запросы к Claude. Каждый шаг его работы — отдельный запрос."),
            "S_Tokens", T("tokens", "токенов"),
            "S_KwhPrice", T("1 kWh =", "1 кВт·ч ="), "S_KwhPriceName", T("Price of a kilowatt-hour", "Цена киловатт-часа"),
            "S_PowerNote", T("Electricity that data centers spent on your requests. It is not on your bill.\nA rough estimate from the tokens: Anthropic publishes no figures, the real one can be two to three times lower or two times higher.\nThe price of a kilowatt-hour is a usual one for the chosen currency. Enter your own to see what it would cost at home.",
                "Электричество, которое дата-центры потратили на твои запросы. В твой счёт за свет оно не входит.\nГрубая оценка по токенам: Anthropic таких данных не публикует, на деле может быть в 2–3 раза меньше или вдвое больше.\nЦена киловатт-часа — обычная для выбранной валюты. Впиши свою, чтобы увидеть, сколько это стоило бы дома."),
            "S_Prices", T("at API prices", "по ценам API"), "S_PricesNote", T("What this would cost at API prices. Your subscription is not charged for it.", "Столько это стоило бы по ценам API. С подписки эти деньги не списываются.")
        };
        for (int i = 0; i < texts.Length; i += 2) window.Resources[texts[i]] = texts[i + 1];
    }

    void AddLimit(string key, string title, Thickness margin)
    {
        var root = (Grid)LoadXaml("limit.xaml");
        root.Margin = margin;
        var r = new LimitRow
        {
            Key = key, Root = root, Name = title,
            Title = (TextBlock)root.FindName("Title"), Used = (TextBlock)root.FindName("Used"),
            Reset = (TextBlock)root.FindName("Reset"), Split = (TextBlock)root.FindName("Split"), OnText = (TextBlock)root.FindName("OnText"),
            Parts = (Grid)root.FindName("Parts"),
            Limit = (Slider)root.FindName("Limit"), On = (CheckBox)root.FindName("On")
        };
        r.Title.Text = title;
        r.Used.Text = "…";
        AutomationProperties.SetName(r.Limit, title + T(": pause threshold in percent", ": порог паузы в процентах"));
        r.Limit.ValueChanged += delegate
        {
            if (r.Limit.Value < 1) { r.Limit.Value = 1; return; }
            ShowThreshold(r);
            if (!isLoading) { ShowState(); ShowSpeed(); saveSoon.Stop(); saveSoon.Start(); }
        };
        OnToggle(r.On, delegate { ShowThreshold(r); });
        rows.Add(r);
        Find<StackPanel>("Limits").Children.Add(root);
        AddSpeed(r);
    }

    void AddSpeed(LimitRow r)
    {
        var line = new Grid();
        foreach (double width in new[] { 1.0, 1.05, 1.6 }) line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
        var name = new TextBlock { Text = r.Name };
        r.Rate = new TextBlock();
        r.Ahead = Note("");
        r.Ahead.TextWrapping = TextWrapping.NoWrap;
        r.Ahead.TextAlignment = TextAlignment.Right;
        name.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        Grid.SetColumn(r.Rate, 1);
        Grid.SetColumn(r.Ahead, 2);
        line.Children.Add(name); line.Children.Add(r.Rate); line.Children.Add(r.Ahead);
        r.Pick = new RadioButton { GroupName = "Speed", Style = (Style)window.Resources["Tab"], Padding = new Thickness(12, 3, 12, 3), Content = line, IsChecked = rows.Count == 1 };
        r.Pick.Checked += delegate { ShowPace(); };
        r.Pick.ToolTip = T("The 5-hour speed is measured over the last hour, the weekly ones over the last day. On the right is where that leads: whether the limit lasts until the reset, and if not, when it runs out or the pause begins.\nClick to see the charts for this limit.",
            "Скорость за 5 часов считается по последнему часу, за неделю — по последним суткам. Справа — к чему это ведёт: хватит ли лимита до сброса, а если нет, когда он кончится или начнётся пауза.\nНажми, чтобы увидеть графики этого лимита.");
        Find<StackPanel>("Speeds").Children.Add(r.Pick);
    }

    void ShowRowsLook() { Find<StackPanel>("RowsLook").Visibility = Find<CheckBox>("RowsOn").IsChecked == true ? Visibility.Visible : Visibility.Collapsed; }

    // Checked and Unchecked rather than Click: that way the mouse, the keyboard and accessibility tools all work.
    void OnToggle(CheckBox box, Action also)
    {
        RoutedEventHandler changed = delegate { also(); if (isLoading) return; ShowState(); ShowSpeed(); Save(); };
        box.Checked += changed;
        box.Unchecked += changed;
    }

    static void ShowThreshold(LimitRow r)
    {
        bool on = r.On.IsChecked == true;
        string percent = (int)r.Limit.Value + "%";
        r.OnText.Text = !on ? T("Never pause", "Не ставить на паузу")
            : r.Key == Fable ? T("Pause Fable chats at ", "Ставить чаты на Fable на паузу от ") + percent
            : T("Pause at ", "Ставить на паузу от ") + percent;
        r.Limit.Opacity = on ? 1 : 0.3;
        r.Limit.IsEnabled = on;
    }

    // --- Looks ---

    static bool IsSystemLight()
    {
        try
        {
            var v = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1);
            return !(v is int) || (int)v != 0;
        }
        catch { return true; }
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    void ApplyTheme(string theme)
    {
        bool light = theme == "light" || theme == null && IsSystemLight();
        // The grays, the clay and the blue of the Claude desktop app, so that the two look like one family.
        var colors = light
            ? new[] { "Bg", "#F9F9F9", "Card", "#FFFFFF", "Edge", "#E6E6E6", "Ink", "#191919", "Muted", "#6B6B6B", "Track", "#E9E9E9", "Hover", "#F3F3F3", "Line", "#C2C2C2", "Mine", "#D97757", "Other", "#A4A4A4", "Change", "#338CED", "On", "#257DE0", "Off", "#C2C2C2", "Warm", "#FEF6E3", "Alert", "#895902", "Fresh", "#0AAC23", "Stale", "#DC3C3D", "Device0", "#785EE8", "Device1", "#00A888", "Device2", "#D28E05", "Device3", "#CE447D", "Device4", "#257DE0" }
            : new[] { "Bg", "#191919", "Card", "#202020", "Edge", "#303030", "Ink", "#EFEFEF", "Muted", "#A4A4A4", "Track", "#363636", "Hover", "#2B2B2B", "Line", "#515151", "Mine", "#D97757", "Other", "#797979", "Change", "#519CED", "On", "#257DE0", "Off", "#515151", "Warm", "#3A321F", "Alert", "#FBB315", "Fresh", "#33B93B", "Stale", "#EB6263", "Device0", "#9887EF", "Device1", "#00B894", "Device2", "#E49C06", "Device3", "#DE6A9B", "Device4", "#519CED" };
        for (int i = 0; i < colors.Length; i += 2)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(colors[i + 1]));
            b.Freeze();
            window.Resources[colors[i]] = b;
        }
        isLight = light;
        TitleBar(window);
    }

    // The title bar has the color of the page. Windows 10 does not know that and keeps its own.
    bool isLight;
    void TitleBar(Window of)
    {
        of.SourceInitialized += delegate
        {
            int dark = isLight ? 0 : 1, color = isLight ? 0xF9F9F9 : 0x191919;
            try { DwmSetWindowAttribute(new WindowInteropHelper(of).Handle, 20, ref dark, 4); DwmSetWindowAttribute(new WindowInteropHelper(of).Handle, 35, ref color, 4); } catch { }
        };
    }

    // --- The size of the window ---

    // A big window shows everything at once and as large as it fits: the cards move to the right of the chats, and the page is
    // magnified. In a smaller one they stay below the chats at the usual size, and the page can be scrolled.
    void Fit()
    {
        var scroll = Find<ScrollViewer>("Scroll");
        double wide = scroll.ActualWidth, tall = scroll.ActualHeight;
        double beside = Math.Min(wide / 1530, tall / 790), below = Math.Min(wide / 1060, tall / 1110); // what the page needs both ways
        double zoom = Math.Floor(Math.Max(1, Math.Min(2.5, Math.Max(beside, below))) * 100) / 100;
        if (zoom != ((ScaleTransform)window.Resources["Zoom"]).ScaleX) window.Resources["Zoom"] = new ScaleTransform(zoom, zoom);
        // Afterwards, when the new heights are known.
        window.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)delegate { if (view != null) ShowBigChats(); });
        if (isBeside == (beside >= 1 && beside >= below)) return;
        isBeside = !isBeside;
        var one = new GridLength(1, GridUnitType.Star);
        var cards = Find<Grid>("Cards");
        Find<ColumnDefinition>("Side").Width = isBeside ? new GridLength(1.85, GridUnitType.Star) : new GridLength(0);
        Find<RowDefinition>("ChatsRow").Height = isBeside ? one : GridLength.Auto;
        foreach (var r in cards.RowDefinitions) r.Height = isBeside ? one : GridLength.Auto;
        Grid.SetColumn(cards, isBeside ? 1 : 0);
        Grid.SetRow(cards, isBeside ? 0 : 3);
        Grid.SetRowSpan(cards, isBeside ? 5 : 1);
        cards.Margin = new Thickness(isBeside ? 14 : 0, 0, 0, 0);
        // The switch for the sidebar gets a line of its own there.
        DockPanel.SetDock(Find<StackPanel>("RowsBar"), isBeside ? Dock.Bottom : Dock.Right);
        Find<StackPanel>("RowsBar").Margin = new Thickness(0, isBeside ? 6 : 0, 0, 0);
    }

    // As long as nobody has sized the window, it is as tall as its content, if its screen allows that.
    void Grow()
    {
        IntPtr me = new WindowInteropHelper(window).Handle;
        if (me == IntPtr.Zero || isShot || isSized || window.WindowState != WindowState.Normal) return;
        Native.RECT place, work = Native.WorkArea(me);
        if (!Native.GetWindowRect(me, out place)) return;
        // At the start it may move up to have the whole height of the screen, later it only grows down to the edge.
        double around = window.ActualHeight - Find<ScrollViewer>("Scroll").ActualHeight, most = (work.Bottom - (isSettled ? place.Top : work.Top)) * 96.0 / Native.GetDpiForWindow(me);
        if (isSettled) most = Math.Max(most, window.ActualHeight);
        double tall = Math.Max(window.MinHeight, Math.Min(Find<Grid>("Page").DesiredSize.Height + around, most));
        if (Math.Abs(tall - window.ActualHeight) > 1) window.Height = given.Height = tall;
        if (!isSettled && Native.GetWindowRect(me, out place) && place.Bottom > work.Bottom)
            Native.SetWindowPos(me, IntPtr.Zero, place.Left, Math.Max(work.Top, work.Bottom - (place.Bottom - place.Top)), 0, 0, 0x1 | 0x4 | 0x10);
    }

    // --- Data ---

    static Dictionary<string, object> Obj(object o) { return o as Dictionary<string, object> ?? new Dictionary<string, object>(); }
    static ArrayList List(object o) { return o as ArrayList ?? new ArrayList(); }
    static object Get(Dictionary<string, object> d, string key) { object v; return d.TryGetValue(key, out v) ? v : null; }
    static bool Is(Dictionary<string, object> d, string key) { return Get(d, key) as bool? == true; }
    static double? Num(object o) { return o == null || o is string || o is bool ? (double?)null : Convert.ToDouble(o, CultureInfo.InvariantCulture); }
    static double NumOr(object o, double other) { return Num(o) ?? other; }
    static DateTime Local(double ms) { return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms).ToLocalTime(); }

    static string Time(DateTime d) { return d.ToString("HH:mm", Culture); }

    // "at 18:00", "tomorrow at 00:20" or "Mon, Dec 28 at 18:00"
    static string When(double ms)
    {
        var d = Local(ms);
        string at = T("at ", "в ") + Time(d);
        if (d.Date == DateTime.Now.Date) return at;
        if (d.Date == DateTime.Now.Date.AddDays(1)) return T("tomorrow ", "завтра ") + at;
        return isRussian ? d.ToString("dd.MM", Culture) + " (" + d.ToString("ddd", Culture).ToLower(Culture) + ") " + at : d.ToString("ddd, MMM d", Culture) + " " + at;
    }

    // A forecast is not exact: five minutes within a day, only the date beyond it.
    static string Ahead(double ms)
    {
        ms = Math.Round(ms / 300e3) * 300e3;
        var d = Local(ms);
        if (d - DateTime.Now < TimeSpan.FromHours(24)) return When(ms);
        return isRussian ? d.ToString("dd.MM", Culture) + " (" + d.ToString("ddd", Culture).ToLower(Culture) + ")" : "on " + d.ToString("ddd, MMM d", Culture);
    }

    // The same moment after "until" or "as of", where English needs no "at" for today.
    static string Moment(double ms) { return !isRussian && Local(ms).Date == DateTime.Now.Date ? Time(Local(ms)) : When(ms); }

    static string Dates(double from, double to)
    {
        DateTime a = Local(from), b = Local(to);
        if (isRussian) return a.Month == b.Month ? a.Day + "–" + b.ToString("d MMMM", Culture) : a.ToString("d MMMM", Culture) + " – " + b.ToString("d MMMM", Culture);
        return a.ToString("MMM d", Culture) + (a.Month == b.Month ? "–" + b.Day : " – " + b.ToString("MMM d", Culture));
    }

    static string Count(double n)
    {
        if (n >= 1e9) return (n / 1e9).ToString("0.0", Culture) + T("B", " млрд");
        if (n >= 1e6) return (n / 1e6).ToString(n >= 1e8 ? "0" : "0.0", Culture) + T("M", " млн");
        if (n >= 1e4) return (n / 1e3).ToString("0", Culture) + T("K", " тыс.");
        return n.ToString("#,0", Culture);
    }

    static string Money(double n) { return "$" + n.ToString(n < 100 ? "0.00" : "#,0", Culture); }
    static string Percent(double n) { return n.ToString("0.#", Culture) + "%"; }

    // Usual: what a household pays for a kilowatt-hour in 2026 (EIA, Eurostat, Ofgem, for roubles only roughly).
    class Currency { public string Code, Sign; public double Usual; }
    static readonly Currency[] Currencies =
    {
        new Currency { Code = "USD", Sign = "$", Usual = 0.18 }, new Currency { Code = "EUR", Sign = "€", Usual = 0.28 },
        new Currency { Code = "GBP", Sign = "£", Usual = 0.26 }, new Currency { Code = "RUB", Sign = "₽", Usual = 6 }
    };

    static string Cash(double n, Currency c)
    {
        bool isRouble = c.Code == "RUB";
        string text = isRouble ? Amount(n) : n.ToString(n < 10 ? "0.00" : "#,0", Culture);
        return isRouble || c.Code == "EUR" && isRussian ? text + "\u00A0" + c.Sign : c.Sign + text;
    }

    // Reads the currency and the prices from the settings. Until version 2.7 there was one price, in roubles or dollars by language.
    static Currency ReadPrices(Dictionary<string, object> config, Dictionary<string, object> prices)
    {
        double? old = Num(Get(config, "kwhPrice"));
        string code = Get(config, "currency") as string ?? (old.HasValue && Get(config, "lang") as string == "ru" ? "RUB" : "USD");
        var currency = Array.Find(Currencies, c => c.Code == code) ?? Currencies[0];
        prices.Clear();
        if (old.HasValue) prices[currency.Code] = old;
        foreach (var x in Obj(Get(config, "kwhPrices"))) prices[x.Key] = x.Value;
        return currency;
    }

    // The price that was entered, null if it was deleted, and the usual one as long as nobody has entered anything.
    static double? PriceOf(Dictionary<string, object> prices, Currency c)
    {
        object given;
        return prices.TryGetValue(c.Code, out given) ? Num(given) : c.Usual;
    }
    static string Whole(double n) { return Math.Round(n).ToString(Culture) + "%"; }
    static string About(double n) { return "≈\u00A0" + Whole(n); }

    // Picks the word form: 1 чат, 2 чата, 5 чатов; 1 chat, 2 chats.
    static string Form(int n, string one, string few, string many)
    {
        if (!isRussian) return n == 1 ? one : many;
        int a = n % 10, b = n % 100;
        return a == 1 && b != 11 ? one : a >= 2 && a <= 4 && (b < 12 || b > 14) ? few : many;
    }

    static string Title(object o) { return o == null ? T("Untitled chat", "Чат без названия") : Convert.ToString(o); }

    void Apply(Dictionary<string, object> next)
    {
        view = next;
        if (!hasConfig)
        {
            isLoading = true;
            var config = Obj(Get(view, "config"));
            Find<CheckBox>("On").IsChecked = Is(config, "on");
            string look = Get(config, "rows") as string;
            Find<RadioButton>(look == "fill" ? "RowsFill" : "RowsLights").IsChecked = true;
            Find<CheckBox>("RowsOn").IsChecked = look != null;
            ShowRowsLook();
            if (look != null && !isShot) SwitchRows(true);
            foreach (var r in rows)
            {
                var c = Obj(Get(config, r.Key));
                r.On.IsChecked = Is(c, "on");
                r.Limit.Value = NumOr(Get(c, "limit"), 80);
                ShowThreshold(r);
            }
            var saved = ReadPrices(config, prices);
            foreach (RadioButton pick in Find<StackPanel>("Currencies").Children) if (pick.Tag == saved) pick.IsChecked = true;
            deviceName = Get(config, "device") as string;
            shared = Get(config, "shared") as string;
            isLoading = false;
            hasConfig = true;
        }
        ShowDevices();
        var limits = Obj(Get(view, "limits"));
        double newest = 0;
        foreach (var r in rows)
        {
            var l = Obj(Get(limits, r.Key));
            double? used = Num(Get(l, "used")), local = Num(Get(l, "local")), reset = Num(Get(l, "resetsAt"));
            newest = Math.Max(newest, NumOr(Get(l, "time"), 0));
            bool known = Is(l, "known") && used.HasValue;
            r.Root.Visibility = Is(l, "isAbsent") ? Visibility.Collapsed : Visibility.Visible;
            r.Now = known ? used : null;
            r.Until = reset;
            r.Speed = Num(Get(l, "speed"));
            r.At = NumOr(Get(l, "time"), 0);
            r.Used.Text = known ? Percent(used.Value) : T("no data", "нет данных");
            r.Used.FontSize = known ? 22 : 14;
            r.Reset.Text = !known ? "" : reset.HasValue ? T("resets ", "сброс ") + When(reset.Value) : T("limit was reset", "лимит сброшен");
            double total = known ? Math.Min(100, used.Value) : 0;
            var shares = Shares(l, total);
            r.Parts.Children.Clear();
            r.Parts.ColumnDefinitions.Clear();
            foreach (var s in shares)
            {
                var part = new Border { CornerRadius = new CornerRadius(4) };
                part.SetResourceReference(Border.BackgroundProperty, s.Brush);
                Grid.SetColumn(part, r.Parts.ColumnDefinitions.Count);
                r.Parts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(s.Percent, GridUnitType.Star) });
                r.Parts.Children.Add(part);
            }
            r.Parts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - total, GridUnitType.Star) });
            r.Split.Inlines.Clear();
            if (known && local.HasValue && total > 0)
            {
                AddShares(r.Split, shares);
                r.Split.ToolTip = T("An estimate. Anthropic only reports the total for the account, so the split is worked out from the logs on this PC.\nIt is usually within a quarter of the true value, for Fable less so. \"Other devices\" also covers your phone and claude.ai.",
                    "Оценка. Anthropic показывает только общий процент аккаунта, поэтому доля считается по местным журналам.\nОшибка обычно не больше четверти, у Fable больше. «Другие устройства» — это и телефон, и claude.ai в браузере.");
            }
        }
        ShowState();
        ShowSpeed();
        Renew("Pace");
        Renew("Bars");
        Renew("BigChats");
        ShowPeriod(true);
        window.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, (Action)delegate { Grow(); isSettled |= Is(view, "isFresh"); });
        Find<TextBlock>("Foot").Text = newest > 0
            ? NumOr(Get(view, "connected"), 0) == 0 ? T("Percentages are as of " + Moment(newest) + ".", "Проценты получены " + When(newest) + ".")
            : T("Percentages are as of " + Moment(newest) + ". Chats with the mod keep them up to date. You can close this window, the pause works without it.",
                "Проценты получены " + When(newest) + ", их обновляют чаты с модом. Окно можно закрыть, пауза работает и без него.")
            : T("No percentages yet. They arrive with the first reply in a chat opened after the installation.",
                "Процентов пока нет: они придут с первым ответом чата, открытого после установки.");
    }

    // --- Devices ---

    // One of those who spend: this PC, another device that is known from the journal, or everybody else.
    class Share { public string Id, Brush, Name; public double Percent; }

    ArrayList OtherDevices() { return view == null ? new ArrayList() : List(Get(view, "devices")); }

    // Who has which part of a limit, a day or a month, from the bottom of a column to its top.
    List<Share> Shares(Dictionary<string, object> of, double? total = null)
    {
        var theirs = Obj(Get(of, "devices"));
        var list = new List<Share> { new Share { Brush = "Mine", Name = T("this PC", "этот компьютер"), Percent = NumOr(Get(of, "local"), 0) } };
        foreach (object o in OtherDevices())
        {
            string id = Convert.ToString(Get(Obj(o), "id"));
            list.Add(new Share { Id = id, Brush = "Device" + (list.Count - 1) % 5, Name = Convert.ToString(Get(Obj(o), "name")), Percent = NumOr(Get(theirs, id), 0) });
        }
        double known = 0;
        foreach (var s in list) known += s.Percent;
        double all = total ?? NumOr(Get(of, "total"), 0), rest = of.ContainsKey("others") ? NumOr(Get(of, "others"), 0) : all - known;
        list.Add(new Share { Brush = "Other", Name = list.Count > 1 ? T("others", "остальные") : T("other devices", "другие устройства"), Percent = Math.Max(0, rest) });
        return list;
    }

    // Rounded so that the parts add up to the rounded whole.
    static void AddShares(TextBlock to, List<Share> shares)
    {
        double all = 0, shown = 0;
        foreach (var s in shares) all += s.Percent;
        foreach (var s in shares)
        {
            bool isLast = s == shares[shares.Count - 1];
            double n = isLast ? Math.Max(0, Math.Round(all) - shown) : Math.Round(s.Percent);
            shown += n;
            if (n == 0 && shares.Count > 2 && s != shares[0]) continue; // of several devices only those that spent something
            if (s != shares[0]) to.Inlines.Add(new Run("   "));
            AddLegend(to, s.Brush, About(n));
        }
    }

    static string Tell(List<Share> shares)
    {
        var parts = new List<string>();
        double all = 0, shown = 0;
        foreach (var s in shares) all += s.Percent;
        foreach (var s in shares)
        {
            double n = s == shares[shares.Count - 1] ? Math.Max(0, Math.Round(all) - shown) : Math.Round(s.Percent);
            shown += n;
            parts.Add(s.Name + " " + About(n));
        }
        return string.Join(", ", parts.ToArray());
    }

    // The legend, and the choice of the device for the card on the right.
    string shownDevices;
    void ShowDevices()
    {
        var all = Shares(new Dictionary<string, object>());
        string now = "";
        foreach (var s in all) now += s.Id + "|" + s.Name + "|";
        if (now == shownDevices) return;
        shownDevices = now;
        var legend = Find<TextBlock>("Legend");
        legend.Inlines.Clear();
        foreach (var s in all)
        {
            // With several devices the names have to be short, and a name stays together with its mark.
            string name = all.Count == 2 ? s.Name : s.Brush == "Mine" ? T("this PC", "этот") : s.Name.Length > 16 ? s.Name.Substring(0, 15).Trim() + "…" : s.Name;
            AddLegend(legend, s.Brush, name.Replace(' ', '\u00A0'));
            if (s != all[all.Count - 1]) legend.Inlines.Add(new Run("    "));
        }
        var box = Find<StackPanel>("Whose");
        box.Children.Clear();
        if (all.FindIndex(s => s.Id == whose) < 0) whose = null;
        if (all.Count == 2) return;
        foreach (var s in all)
        {
            if (s.Brush == "Other") continue;
            var share = s;
            var name = new TextBlock { MaxWidth = 110, TextTrimming = TextTrimming.CharacterEllipsis };
            AddLegend(name, s.Brush, s.Id == null ? T("this PC", "этот") : s.Name);
            var pick = new RadioButton { GroupName = "Whose", Content = name, Style = (Style)window.Resources["Tab"], Padding = new Thickness(8, 3, 8, 3), IsChecked = s.Id == whose };
            AutomationProperties.SetName(pick, s.Name);
            pick.Checked += delegate { whose = share.Id; ShowPeriod(); };
            box.Children.Add(pick);
        }
    }

    // The tables for people are in this folder.
    void OpenJournal()
    {
        string folder = Convert.ToString(Get(Obj(Get(view, "journal")), "folder"));
        try { if (Directory.Exists(folder)) Process.Start("explorer.exe", "\"" + folder + "\""); } catch { }
    }

    // How this PC is called and where the devices meet.
    void AskDevices() { DevicesWindow().ShowDialog(); }

    Window DevicesWindow()
    {
        var ask = (Window)LoadXaml("devices.xaml");
        ask.Resources = window.Resources; // the same colors and styles
        if (!isShot) ask.Owner = window;
        ask.Title = T("Devices", "Устройства");
        Func<string, TextBlock> text = name => (TextBlock)ask.FindName(name);
        var box = (TextBox)ask.FindName("DeviceName");
        text("Head").Text = T("Who spends how much", "Кто сколько тратит");
        text("About").Text = T("Install Claude Manager on every computer that uses this account, and choose the same folder on all of them, for example one that you share in OneDrive. Then each of them shows what the others have spent, and the journal keeps it for good.\n\nOnly numbers get there: times, models and tokens. No titles of chats and no texts.",
            "Поставь Менеджер Claude на каждый компьютер с этим аккаунтом и выбери на всех одну и ту же папку, например общую в OneDrive. Тогда каждый покажет, сколько потратили остальные, а журнал сохранит это навсегда.\n\nТуда попадают только числа: время, модели и токены. Ни названий чатов, ни текстов.");
        text("NameHead").Text = T("Name of this computer", "Имя этого компьютера");
        text("FolderHead").Text = T("Shared folder", "Общая папка");
        ((Button)ask.FindName("Choose")).Content = T("Choose…", "Выбрать…");
        ((Button)ask.FindName("Clear")).Content = T("Stop sharing", "Не делиться");
        box.Text = deviceName ?? Convert.ToString(Get(Obj(Get(view, "journal")), "name"));
        Action show = delegate
        {
            text("Folder").Text = shared ?? T("not chosen", "не выбрана");
            text("Folder").ToolTip = shared;
            ((Button)ask.FindName("Clear")).Visibility = shared == null ? Visibility.Collapsed : Visibility.Visible;
            var list = (StackPanel)ask.FindName("Others");
            list.Children.Clear();
            if (shared == null) return;
            if (!Directory.Exists(shared)) { list.Children.Add(Note(T("This folder cannot be reached right now. The journal goes on here and is handed over later.", "Эта папка сейчас недоступна. Журнал пишется здесь и попадёт туда позже."))); return; }
            var all = Shares(new Dictionary<string, object>());
            foreach (object o in OtherDevices())
            {
                var line = Note("");
                var share = all.Find(s => s.Id == Convert.ToString(Get(Obj(o), "id")));
                AddLegend(line, share.Brush, share.Name + T(", last heard from ", ", последние данные ") + Ago(NumOr(Get(Obj(o), "seenAt"), 0)));
                list.Children.Add(line);
            }
            if (list.Children.Count == 0) list.Children.Add(Note(T("Nobody else is there yet. The others appear a few minutes after they have chosen this folder.", "Пока здесь только этот компьютер. Остальные появятся через несколько минут после того, как выберут эту папку.")));
        };
        ((Button)ask.FindName("Choose")).Click += delegate
        {
            using (var pick = new System.Windows.Forms.FolderBrowserDialog { Description = T("The folder that all computers of this account can reach", "Папка, до которой дотягиваются все компьютеры этого аккаунта"), SelectedPath = shared ?? "" })
            {
                if (pick.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                shared = pick.SelectedPath;
            }
            Save();
            show();
        };
        ((Button)ask.FindName("Clear")).Click += delegate { shared = null; Save(); show(); };
        ask.Closed += delegate
        {
            string name = box.Text.Trim();
            if (name == "" || name == (deviceName ?? Convert.ToString(Get(Obj(Get(view, "journal")), "name")))) return;
            deviceName = name;
            Save();
        };
        TitleBar(ask);
        show();
        return ask;
    }

    static void AddLegend(TextBlock to, string brush, string text)
    {
        var mark = new Run("■\u00A0");
        mark.SetResourceReference(TextElement.ForegroundProperty, brush);
        to.Inlines.Add(mark);
        to.Inlines.Add(new Run(text));
    }

    void ShowState()
    {
        bool on = Find<CheckBox>("On").IsChecked == true;
        int active = rows.FindAll(r => r.On.IsChecked == true).Count;
        var full = rows.FindAll(r => r.On.IsChecked == true && r.Now.HasValue && r.Now.Value >= r.Limit.Value && r.Until.HasValue);
        double until = 0;
        foreach (var r in full) until = Math.Max(until, r.Until.Value);
        bool isOnlyFable = full.Count == 1 && full[0].Key == Fable;
        // Without a single chat that reports percentages the pause cannot work, and that must be impossible to miss.
        bool isBlind = on && active > 0 && view != null && NumOr(Get(view, "connected"), 0) == 0;
        var state = Find<TextBlock>("State");
        var name = new Run(isBlind ? T("Pause is on, but cannot work yet.", "Пауза включена, но пока не работает.") : on && active > 0 ? T("Pause is on. ", "Пауза включена. ") : T("Pause is off. ", "Пауза выключена. ")) { FontWeight = FontWeights.SemiBold };
        name.SetResourceReference(TextElement.ForegroundProperty, isBlind ? "Alert" : "Ink");
        state.Inlines.Clear();
        state.Inlines.Add(name);
        if (!isBlind) state.Inlines.Add(new Run(!on ? T("Chats never stop. You can still set the thresholds in advance.", "Чаты не останавливаются. Пороги можно выбрать заранее.")
            : active == 0 ? T("No limit is being watched, so chats never stop.", "Все лимиты сняты с контроля, поэтому чаты не останавливаются.")
            : isOnlyFable ? T("The Fable threshold is reached: Fable chats wait until " + Moment(until) + ", other chats keep working.", "Порог Fable уже достигнут: чаты на Fable стоят до сброса " + When(until) + ", остальные работают.")
            : full.Count > 0 ? T("The threshold is reached: chats wait until " + Moment(until) + ". Raise the threshold to continue sooner.", "Порог уже достигнут: чаты стоят до сброса " + When(until) + ". Чтобы продолжить раньше, подними порог.")
            : T("Any chat stops at the threshold you set and resumes by itself after the reset.", "Любой чат остановится на выбранном пороге и сам продолжит после сброса лимита.")));
        ShowWaiting(isBlind);
    }

    // --- Speed ---

    void ShowSpeed()
    {
        foreach (var r in rows)
        {
            bool isWeek = r.Key != "five_hour";
            // What stops the work first: the pause, if it is on, otherwise the limit itself.
            bool isPausing = Find<CheckBox>("On").IsChecked == true && r.On.IsChecked == true;
            double limit = isPausing ? r.Limit.Value : 100, used = r.Now ?? 0, speed = r.Speed ?? 0;
            string ahead = "";
            if (r.Speed.HasValue && r.Until.HasValue)
            {
                double at = speed > 0.02 ? r.At + (limit - used) / speed * 3600e3 : double.MaxValue, left = Math.Max(0, r.Until.Value - r.At) / 3600e3;
                ahead = used >= limit ? isPausing ? T("threshold reached", "порог достигнут") : T("used up", "лимит кончился")
                    : at >= r.Until.Value ? T("enough, " + About(used + speed * left) + " at the reset", "хватит, к сбросу " + About(used + speed * left))
                    : isPausing ? T("pause ", "пауза ") + Ahead(at) : T("runs out ", "кончится ") + Ahead(at);
            }
            r.Rate.Text = !r.Speed.HasValue ? T("no fresh data", "нет свежих данных") : About(isWeek ? speed * 24 : speed) + (isWeek ? T(" a day", " в день") : T(" an hour", " в час"));
            r.Rate.SetResourceReference(TextBlock.ForegroundProperty, r.Speed.HasValue ? "Ink" : "Muted");
            Grid.SetColumnSpan(r.Rate, r.Speed.HasValue ? 1 : 2);
            r.Ahead.Text = ahead;
            AutomationProperties.SetName(r.Pick, r.Name + ": " + r.Rate.Text + (ahead == "" ? "" : ", " + ahead));
            r.Pick.Visibility = r.Root.Visibility;
            if (r.Pick.Visibility != Visibility.Visible && r.Pick.IsChecked == true) rows[0].Pick.IsChecked = true;
        }
    }

    // Drawing a part again closes the tooltip on it. New data comes every few seconds, so the part under the mouse waits for
    // the mouse to leave, up to a minute.
    void Renew(string part)
    {
        DateTime at;
        if (Find<FrameworkElement>(part).IsMouseOver && drawnAt.TryGetValue(part, out at) && DateTime.Now - at < TimeSpan.FromMinutes(1)) { old.Add(part); return; }
        old.Remove(part);
        drawnAt[part] = DateTime.Now;
        if (part == "Pace") ShowPace();
        else if (part == "Bars") ShowHistory();
        else if (part == "BigChats") ShowBigChats();
        else ShowChats();
    }

    // Two charts on one time axis: how much was spent in each hour or day, and how that differs from the one before.
    void ShowPace()
    {
        const double Left = 44, Top = 26, Tall = 80, Floor = Top + Tall, Half = 27, Zero = Floor + 35 + Half, End = Zero + Half;
        var box = Find<Canvas>("Pace");
        int focused = box.Children.IndexOf(Keyboard.FocusedElement as UIElement);
        box.Children.Clear();
        var r = rows.Find(x => x.Pick.IsChecked == true);
        if (view == null || r == null || box.ActualWidth < 200) return;
        bool isWeek = r.Key != "five_hour";
        var limit = Obj(Get(Obj(Get(view, "limits")), r.Key));
        var bars = List(Get(limit, "bars"));
        if (bars.Count == 0)
        {
            Put(box, Note(isWeek ? T("The charts appear after a day of readings.", "Графики появятся, когда накопятся сутки замеров.") : T("The charts appear after an hour of readings.", "Графики появятся, когда накопится час замеров.")), 0, 0);
            return;
        }
        int count = isWeek ? 14 : 24;
        double size = NumOr(Get(limit, "size"), 0), slot = (box.ActualWidth - Left) / count, wide = Math.Min(20, Math.Round(slot * 0.7));
        double most = 0, sharpest = 0;
        foreach (object o in bars)
        {
            most = Math.Max(most, Total(Obj(o)));
            sharpest = Math.Max(sharpest, Math.Abs(NumOr(Get(Obj(o), "change"), 0)));
        }
        double step = RoundUp(most / 3), top = Math.Max(1, Math.Ceiling(most / step)) * step, bound = RoundUp(Math.Max(sharpest, top / 5));

        // The columns to point at and click go first, so that everything else is drawn above them.
        for (int i = 0; i < bars.Count; i++)
        {
            var d = Obj(bars[i]);
            double from = NumOr(Get(d, "from"), 0), to = NumOr(Get(d, "to"), 0), middle = (from + to) / 2;
            string name = Period(from, to, isWeek);
            var column = new Button { Width = slot, Height = End - Top + 8, Style = (Style)window.Resources["Flat"], Padding = new Thickness(0), ToolTip = About(d, name, isWeek) };
            ToolTipService.SetInitialShowDelay(column, 100);
            ToolTipService.SetShowDuration(column, 60000);
            AutomationProperties.SetName(column, About(d, name, isWeek));
            if (picked == "pace:" + r.Key && from <= pickedAt && pickedAt < to) column.SetResourceReference(Control.BackgroundProperty, "Track");
            column.Click += delegate { pickedAt = middle; Pick("pace:" + r.Key, name, Obj(Get(d, "stats"))); };
            Put(box, column, Left + (count - bars.Count + i) * slot, Top - 4);
            if (i == focused) column.Focus();
        }

        Put(box, Small(isWeek ? T("Speed: percent spent per day", "Скорость: сколько процентов уходило за сутки") : T("Speed: percent spent per hour", "Скорость: сколько процентов уходило за час")), 0, 0);
        Put(box, Small(isWeek ? T("Acceleration: change from the day before", "Ускорение: разница с предыдущими сутками") : T("Acceleration: change from the hour before", "Ускорение: разница с предыдущим часом")), 0, Floor + 9);
        for (double v = step; v <= top * 1.001; v += step) Mark(box, Floor - v / top * Tall, Percent(v), Left);
        Mark(box, Zero - Half, "+" + Percent(bound), Left);
        Mark(box, Zero + Half, "−" + Percent(bound), Left);

        for (int i = 0; i < bars.Count; i++)
        {
            var d = Obj(bars[i]);
            double x = Left + (count - bars.Count + i) * slot + (slot - wide) / 2;
            double change = NumOr(Get(d, "change"), 0) / bound * Half, y = Floor;
            var shares = Shares(d).FindAll(s => s.Percent / top * Tall >= 0.5);
            foreach (var s in shares)
            {
                double tall = s.Percent / top * Tall;
                y -= tall;
                Fill(box, s.Brush, x, y, wide, tall, s == shares[shares.Count - 1] ? 2 : 0, 0).Opacity = s.Brush == "Other" && Is(d, "isRough") ? 0.5 : 1;
            }
            Fill(box, "Change", x, change > 0 ? Zero - change : Zero, wide, Math.Abs(change), change > 0 ? 2 : 0, change > 0 ? 0 : 2);
        }
        Fill(box, "Line", Left, Floor, box.ActualWidth - Left, 1, 0, 0);
        Fill(box, "Line", Left, Zero, box.ActualWidth - Left, 1, 0, 0);

        // Times under the charts. The right end is the last reading.
        double end = NumOr(Get(Obj(bars[bars.Count - 1]), "to"), 0), scale = (box.ActualWidth - Left) / (count * size);
        var now = Small(r.Speed.HasValue ? T("now", "сейчас") : When(end));
        now.Width = 160;
        now.TextAlignment = TextAlignment.Right;
        Put(box, now, box.ActualWidth - 160, End + 3);
        double free = box.ActualWidth - (r.Speed.HasValue ? 70 : 150);
        var last = Local(end);
        for (var t = isWeek ? last.Date.AddHours(12) : last.Date.AddHours(last.Hour / 6 * 6); ; t = isWeek ? t.AddDays(-3) : t.AddHours(-6))
        {
            double x = box.ActualWidth - (last - t).TotalMilliseconds * scale;
            if (x < Left + 10) break;
            if (x > free) continue;
            var text = Small(isWeek ? isRussian ? t.ToString("ddd d", Culture).ToLower(Culture) : t.ToString("ddd d", Culture) : Time(t));
            text.Width = 60;
            text.TextAlignment = TextAlignment.Center;
            Put(box, text, x - 30, End + 3);
        }
    }

    static double Total(Dictionary<string, object> bar)
    {
        double all = NumOr(Get(bar, "local"), 0) + NumOr(Get(bar, "others"), 0);
        foreach (object v in Obj(Get(bar, "devices")).Values) all += NumOr(v, 0);
        return all;
    }

    // The next round number for an axis.
    static double RoundUp(double n)
    {
        foreach (double v in new[] { 1.0, 2, 3, 5, 8, 10, 15, 20, 25, 30, 40, 50, 60, 80, 100, 120, 150, 200, 300, 500 }) if (v >= n) return v;
        return Math.Ceiling(n / 1000) * 1000;
    }

    static string Period(double from, double to, bool isLong)
    {
        DateTime a = Local(from), b = Local(to), today = DateTime.Now.Date;
        string date = T("MMM d", "d.MM");
        if (isLong) return a.ToString(date, Culture) + " " + Time(a) + " – " + b.ToString(date, Culture) + " " + Time(b);
        string day = a.Date == today ? T("today", "сегодня") : a.Date == today.AddDays(-1) ? T("yesterday", "вчера") : a.ToString(date, Culture);
        return day + " " + Time(a) + "–" + Time(b);
    }

    string About(Dictionary<string, object> bar, string name, bool isWeek)
    {
        double total = Total(bar);
        double? mine = Num(Get(bar, "local")), change = Num(Get(bar, "change"));
        string text = name + "\n" + T("Speed ", "Скорость ") + About(total) + (isWeek ? T(" a day", " в день") : T(" an hour", " в час"));
        if (mine.HasValue && total >= 0.5) text += ": " + Tell(Shares(bar));
        if (change.HasValue)
        {
            double n = Math.Round(total) - Math.Round(total - change.Value);
            text += "\n" + T("Acceleration ", "Ускорение ") + (n > 0 ? "+" : n < 0 ? "−" : "") + Whole(Math.Abs(n)) + ": "
                + (n == 0 ? T("the same as ", "так же, как ") : n > 0 ? T("faster than ", "быстрее, чем ") : T("slower than ", "медленнее, чем "))
                + (isWeek ? T("the day before", "сутками раньше") : T("the hour before", "часом раньше"));
        }
        if (Is(bar, "isRough")) text += "\n" + T("There were hardly any readings, so what other devices spent is spread evenly.", "Замеров почти не было, поэтому расход других устройств разложен поровну.");
        return text;
    }

    static TextBlock Small(string text)
    {
        var t = Note(text);
        t.TextWrapping = TextWrapping.NoWrap;
        t.FontSize = 12;
        return t;
    }

    static void Put(Canvas box, FrameworkElement e, double x, double y)
    {
        Canvas.SetLeft(e, x);
        Canvas.SetTop(e, y);
        if (!(e is Button)) e.IsHitTestVisible = false;
        box.Children.Add(e);
    }

    static Border Fill(Canvas box, string brush, double x, double y, double width, double height, double above, double below)
    {
        var b = new Border { Width = width, Height = Math.Max(0, height), CornerRadius = new CornerRadius(above, above, below, below) };
        b.SetResourceReference(Border.BackgroundProperty, brush);
        Put(box, b, x, y);
        return b;
    }

    // A line across a chart with its value on the left.
    static void Mark(Canvas box, double y, string text, double left)
    {
        Fill(box, "Track", left, y, box.ActualWidth - left, 1, 0, 0);
        var t = Small(text);
        t.Width = left - 8;
        t.TextAlignment = TextAlignment.Right;
        Put(box, t, 0, y - 8);
    }

    static TextBlock Heading(string text) { return new TextBlock { Text = text, FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap }; }

    // The card that stands out: the pause cannot work, or it holds some chats right now.
    void ShowWaiting(bool isBlind)
    {
        var list = view == null ? new ArrayList() : List(Get(view, "waiting"));
        var box = Find<StackPanel>("Waiting");
        box.Children.Clear();
        Find<Border>("WaitingCard").Visibility = isBlind || list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (isBlind)
        {
            box.Children.Add(Heading(T("No open chat reports percentages", "Ни один открытый чат не передаёт проценты")));
            box.Children.Add(new TextBlock { Margin = new Thickness(0, 6, 0, list.Count > 0 ? 14 : 0), TextWrapping = TextWrapping.Wrap, Text = T("The pause cannot work without them. Open a new chat, or type /reload-plugins in one that is already open.", "Без них пауза не сработает. Открой новый чат или набери /reload-plugins в любом из открытых.") });
        }
        if (list.Count == 0) return;
        int n = list.Count;
        box.Children.Add(Heading(T(n + Form(n, " chat is waiting", "", " chats are waiting"), Form(n, "Сейчас ждёт ", "Сейчас ждут ", "Сейчас ждут ") + n + Form(n, " чат", " чата", " чатов"))));
        foreach (object item in list)
        {
            var w = Obj(item);
            var t = new TextBlock { Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
            t.Inlines.Add(new Run(Title(Get(w, "title"))) { FontWeight = FontWeights.SemiBold });
            t.Inlines.Add(new Run(": " + Get(w, "text")));
            box.Children.Add(t);
        }
    }

    // --- Chats that have cooled down ---

    static string Fine(double percent) { return percent < 0.05 ? "<\u00A0" + 0.1.ToString("0.0", Culture) + "%" : "≈\u00A0" + percent.ToString(percent < 9.95 ? "0.0" : "0", Culture) + "%"; }

    static string Ago(double ms)
    {
        double minutes = Math.Max(1, (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMinutes - ms / 60e3);
        if (minutes < 60) return (int)minutes + T(" min ago", " мин назад");
        if (minutes < 48 * 60) return (int)(minutes / 60) + T(" h ago", " ч назад");
        int days = (int)(minutes / 1440);
        return days + T(" days ago", Form(days, " день назад", " дня назад", " дней назад"));
    }

    static string Price(Dictionary<string, object> c)
    {
        double? percent = Num(Get(c, "percent"));
        return percent.HasValue ? Fine(percent.Value) : Money(NumOr(Get(c, "cost"), 0));
    }

    // The list only arrives with fresh data. Until then the card keeps what it had.
    // On the left are the chats that are still warm, the next to cool down first. On the right are the cold ones, the latest first.
    void ShowBigChats()
    {
        const int Few = 4, Many = 25;
        var chats = Obj(Get(view, "chats"));
        var note = Find<TextBlock>("BigChatsNote");
        if (chats.Count == 0) { if (note.Text == "") note.Text = T("Counting…", "Считаю…"); return; }
        var warm = new List<Dictionary<string, object>>();
        var cold = new List<Dictionary<string, object>>();
        foreach (object o in List(Get(chats, "list"))) (Is(Obj(o), "isCold") ? cold : warm).Add(Obj(o));
        warm.Sort((a, b) => NumOr(Get(a, "coldAt"), 0).CompareTo(NumOr(Get(b, "coldAt"), 0)));
        // Without big chats the card still stays: the switch for the sidebar is on it.
        bool isNone = warm.Count + cold.Count == 0;
        Find<Grid>("BigChats").Visibility = isNone ? Visibility.Collapsed : Visibility.Visible;
        var start = Obj(Get(chats, "start"));
        note.Text = isNone ? T("None has more than 100K tokens.", "Больше 100 тыс. токенов пока ни в одном.") : T("On the right is how much of the 5-hour limit the first message will take.", "Справа — сколько лимита за 5 часов заберёт первое сообщение.")
            + (start.Count == 0 ? "" : T(" A new chat takes " + Price(start) + " plus explaining everything again.", " Новый чат: " + Price(start) + " плюс объяснения с нуля."));
        int room = isBeside ? RoomForChats() : 0; // for both lists together
        int mostWarm = isBeside ? Math.Max(room / 2, room - cold.Count) : Few, mostCold = isBeside ? Math.Max(room / 2, room - warm.Count) : Few;
        var more = Find<Button>("MoreChats");
        more.Visibility = warm.Count > mostWarm || cold.Count > mostCold ? Visibility.Visible : Visibility.Collapsed;
        more.Content = isEveryChat ? T("Show fewer", "Свернуть") : T("Show all", "Показать все");

        var week = Obj(Get(Obj(Get(view, "periods")), "seven_day"));
        double usual = NumOr(Get(week, "requests"), 0) > 0 ? NumOr(Get(week, "cost"), 0) / NumOr(Get(week, "requests"), 1) : 0;
        var box = Find<Grid>("BigChats");
        box.Children.Clear();
        box.ColumnDefinitions.Clear();
        box.RowDefinitions.Clear();
        foreach (var part in new[] { warm, cold })
        {
            bool isLeft = part == warm;
            var column = new StackPanel { Margin = isBeside ? new Thickness(0, isLeft ? 0 : 14, 0, 0) : new Thickness(isLeft ? 0 : 18, 0, isLeft ? 18 : 0, 0) };
            var name = new TextBlock { Margin = new Thickness(0, 0, 0, 3), FontWeight = FontWeights.SemiBold };
            var mark = new Run("■  ");
            mark.SetResourceReference(TextElement.ForegroundProperty, isLeft ? "Fresh" : "Stale"); // like the squares in the sidebar
            name.Inlines.Add(mark);
            name.Inlines.Add(new Run((isLeft ? T("Still warm: ", "Ещё тёплые: ") : T("Cooled down: ", "Остыли: ")) + part.Count));
            column.Children.Add(name);
            int shown = Math.Min(part.Count, isEveryChat ? Many : isLeft ? mostWarm : mostCold);
            for (int i = 0; i < shown; i++) column.Children.Add(BigChatRow(part[i], usual));
            if (isEveryChat && part.Count > shown) column.Children.Add(Note(T("and " + (part.Count - shown) + " older ones", "и ещё " + (part.Count - shown) + Form(part.Count - shown, " более старый", " более старых", " более старых"))));
            if (isBeside)
            {
                Grid.SetRow(column, box.RowDefinitions.Count);
                box.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            else
            {
                Grid.SetColumn(column, box.ColumnDefinitions.Count);
                box.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            }
            box.Children.Add(column);
        }
    }

    // How many rows fit between the head and the foot of the page.
    int RoomForChats()
    {
        const double Row = 24.7, Around = 200; // everything on that card that is not a chat
        var rows = Find<Grid>("Page").RowDefinitions;
        double zoom = ((ScaleTransform)window.Resources["Zoom"]).ScaleX, free = (Find<ScrollViewer>("Scroll").ActualHeight - 36) / zoom;
        return Math.Max(8, (int)((free - rows[0].ActualHeight - rows[1].ActualHeight - rows[4].ActualHeight - Around) / Row));
    }

    // usual: what one request costs on average.
    static FrameworkElement BigChatRow(Dictionary<string, object> c, double usual)
    {
        bool isCold = Is(c, "isCold");
        double coldAt = NumOr(Get(c, "coldAt"), 0);
        string tokens = Count(NumOr(Get(c, "tokens"), 0));
        var row = new Grid { Margin = new Thickness(0, 3, 0, 3), Background = Brushes.Transparent };
        foreach (double width in new[] { 0.0, 68, 132, 56 }) row.ColumnDefinitions.Add(new ColumnDefinition { Width = width == 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width) });
        var title = new TextBlock { Text = Title(Get(c, "title")), TextTrimming = TextTrimming.CharacterEllipsis };
        var size = Note(tokens);
        var state = Note(isCold ? T("cooled ", "остыл ") + Ago(coldAt) : T("warm until ", "тёплый до ") + Time(Local(coldAt)));
        var price = new TextBlock { Text = Price(c) };
        var cells = new[] { title, size, state, price };
        for (int i = 0; i < cells.Length; i++)
        {
            if (i > 0) { cells[i].TextAlignment = TextAlignment.Right; cells[i].TextWrapping = TextWrapping.NoWrap; }
            Grid.SetColumn(cells[i], i);
            row.Children.Add(cells[i]);
        }
        int steps = usual > 0 ? (int)Math.Round(NumOr(Get(c, "cost"), 0) / usual) : 0;
        string kwh = NumOr(Get(c, "kwh"), 0).ToString("0.00", Culture) + T(" kWh", " кВт·ч");
        row.ToolTip = title.Text + "\n" + (isCold
            ? T("The next message will process " + tokens + " tokens again: " + Price(c) + " of the 5-hour limit, about " + kwh + ".", "Следующее сообщение заново обработает " + tokens + " токенов: " + Price(c) + " лимита за 5 часов, около " + kwh + ".")
            : T("The next message will read " + tokens + " tokens from the cache: " + Price(c) + " of the 5-hour limit, about " + kwh + ".", "Следующее сообщение прочитает " + tokens + " токенов из памяти: " + Price(c) + " лимита за 5 часов, около " + kwh + "."))
            + (isCold && steps >= 2 ? T(" That is as much as " + steps + " usual requests: a new chat is cheaper only if it catches up faster.", " Это как " + steps + Form(steps, " обычный запрос", " обычных запроса", " обычных запросов") + ": новый чат выгоднее, только если войдёт в курс быстрее.") : "")
            + "\n" + T("Last used ", "Последний ответ ") + Ago(NumOr(Get(c, "usedAt"), 0)) + ".";
        ToolTipService.SetShowDuration(row, 60000);
        return row;
    }

    // --- History ---

    void ShowHistory()
    {
        var weeks = List(Get(view, "weeks"));
        var months = List(Get(view, "months"));
        bool byWeeks = Find<RadioButton>("TabWeeks").IsChecked == true, byMonths = Find<RadioButton>("TabMonths").IsChecked == true;
        var box = Find<Grid>("Bars");
        int focused = box.Children.IndexOf(Keyboard.FocusedElement as UIElement);
        box.Children.Clear();
        box.ColumnDefinitions.Clear();
        var arrows = byWeeks || byMonths || weeks.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        Find<Button>("Earlier").Visibility = arrows;
        Find<Button>("Later").Visibility = arrows;
        var weekName = Find<TextBlock>("WeekName");
        weekName.MinWidth = arrows == Visibility.Visible ? 150 : 0;
        weekName.Margin = new Thickness(arrows == Visibility.Visible ? 0 : 10, 0, 0, 0);
        weekName.Text = weeks.Count == 0 ? "" : T(Form(weeks.Count, "last week", "", "last " + weeks.Count + " weeks"), "последние " + weeks.Count + Form(weeks.Count, " неделя", " недели", " недель"));
        if (byMonths) weekName.Text = months.Count == 0 ? "" : T(Form(months.Count, "last month", "", "last " + months.Count + " months"), "последние " + months.Count + Form(months.Count, " месяц", " месяца", " месяцев"));
        var split = Find<TextBlock>("WeekSplit");
        split.Inlines.Clear();
        var note = new List<string>();
        if (byMonths)
        {
            double max = 10;
            foreach (object o in months) max = Math.Max(max, NumOr(Get(Obj(o), "total"), 0));
            foreach (object o in months)
            {
                var m = Obj(o);
                var from = Local(NumOr(Get(m, "from"), 0));
                string name = from.ToString("MMMM yyyy", Culture);
                string label = from.ToString(months.Count > 6 ? "MMM" : "MMMM", Culture);
                AddBar(box, isRussian ? label.ToLower(Culture) : label, isRussian ? name.ToLower(Culture) : name, "month:" + NumOr(Get(m, "from"), 0), m, max, false);
            }
            double? since = Num(Get(Obj(Get(view, "journal")), "since"));
            if (months.Count == 0) note.Add(T("The journal has just begun.", "Журнал только начался."));
            else note.Add(T("100% is one whole weekly limit, a month has more than four of them.", "100% — это один целый недельный лимит, в месяце их больше четырёх.") + (since.HasValue ? T(" The journal goes back to " + Local(since.Value).ToString("MMM d, yyyy", Culture) + ".", " Журнал ведётся с " + Local(since.Value).ToString("d MMMM yyyy", Culture) + ".") : ""));
        }
        else if (weeks.Count == 0) note.Add(T("The history appears after a few readings.", "История появится, когда накопится несколько замеров."));
        else if (byWeeks)
        {
            double max = 10;
            foreach (object o in weeks) max = Math.Max(max, NumOr(Get(Obj(o), "total"), 0));
            foreach (object o in weeks)
            {
                var w = Obj(o);
                double from = NumOr(Get(w, "from"), 0), to = NumOr(Get(w, "to"), 0);
                string start = Local(from).ToString(T("MMM d", "d.MM"), Culture), end = Local(to).ToString(T(Local(from).Month == Local(to).Month ? "%d" : "MMM d", "d.MM"), Culture);
                AddBar(box, weeks.Count > 6 ? start : start + "–" + end, Dates(from, to), "week:" + from, w, max, false);
                if (NumOr(Get(w, "total"), 0) > 100.5 && note.Count == 0) note.Add(T("Above 100% means that the limit was reset in the middle of the week.", "Больше 100% бывает, если лимит обнулился посреди недели."));
            }
        }
        else
        {
            shift = Math.Max(0, Math.Min(shift, weeks.Count - 1));
            var w = Obj(weeks[weeks.Count - 1 - shift]);
            double total = NumOr(Get(w, "total"), 0), max = 10;
            weekName.Text = Dates(NumOr(Get(w, "from"), 0), NumOr(Get(w, "to"), 0));
            Find<Button>("Earlier").IsEnabled = shift < weeks.Count - 1;
            Find<Button>("Later").IsEnabled = shift > 0;
            split.Inlines.Add(new Run(T(Whole(total) + " total", "всего " + Whole(total)) + "   "));
            AddShares(split, Shares(w));

            var days = List(Get(w, "days"));
            bool isRough = false;
            foreach (object o in days) max = Math.Max(max, Total(Obj(o)));
            foreach (object o in days)
            {
                var d = Obj(o);
                double from = NumOr(Get(d, "from"), 0);
                DateTime a = Local(from), b = Local(NumOr(Get(d, "to"), 0));
                isRough |= Is(d, "isRough");
                // The day of the reset is shared by two weeks, so say which part of it this is.
                string part = a.TimeOfDay != TimeSpan.Zero ? T(", after ", " после ") + Time(a) : b.TimeOfDay != TimeSpan.Zero ? T(", before ", " до ") + Time(b) : "";
                string name = isRussian ? a.ToString("d MMMM (ddd)", Culture).ToLower(Culture) : a.ToString("ddd, MMM d", Culture);
                string label = isRussian ? a.ToString("ddd d", Culture).ToLower(Culture) : a.ToString("ddd d", Culture);
                AddBar(box, label, name + part, "day:" + from, d, max, Is(d, "isFuture"));
            }
            var resets = List(Get(w, "resets"));
            if (resets.Count > 0)
            {
                string day = Local(NumOr(resets[0], 0)).ToString(T("MMM d", "d.MM"), Culture);
                note.Add(T("The limit was reset early on " + day + ", so the week can add up to more than 100%.", "Лимит " + day + " обнулился раньше срока, поэтому сумма за неделю может быть больше 100%."));
            }
            double? lastAt = Num(Get(w, "lastAt"));
            if (lastAt.HasValue) note.Add(T("There were no readings after " + Moment(lastAt.Value) + ", other devices may have spent more.", "После " + When(lastAt.Value) + " замеров не было, другие устройства могли потратить больше."));
            if (isRough) note.Add(T("Pale: hardly any readings, so what other devices spent is spread evenly over those days.", "Бледным: замеров почти не было, расход других устройств разложен по дням поровну."));
        }
        if (weeks.Count > 0 && note.Count < 2 && !byMonths) note.Add(T("Click a bar in any chart to see the details on the right.", "Нажми на столбик на любом графике, чтобы увидеть подробности справа."));
        Find<TextBlock>("HistoryNote").Text = string.Join(" ", note.ToArray());
        if (focused >= 0 && focused < box.Children.Count) box.Children[focused].Focus();
    }

    void AddBar(Grid box, string label, string name, string key, Dictionary<string, object> d, double max, bool isFuture)
    {
        const double Tall = 100;
        var shares = Shares(d);
        double all = 0;
        foreach (var s in shares) all += s.Percent;
        var column = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        if (!isFuture)
        {
            column.Children.Add(new TextBlock { Text = Whole(all), TextAlignment = TextAlignment.Center, FontSize = 13, Margin = new Thickness(0, 0, 0, 4) });
            var seen = shares.FindAll(s => s.Percent / max * Tall >= 0.5);
            for (int i = seen.Count - 1; i >= 0; i--)
            {
                var part = Part(seen[i].Brush, seen[i].Percent / max * Tall, new CornerRadius(i == seen.Count - 1 ? 3 : 0, i == seen.Count - 1 ? 3 : 0, 0, 0));
                if (seen[i].Brush == "Other" && Is(d, "isRough")) part.Opacity = 0.5;
                column.Children.Add(part);
            }
        }
        column.Children.Add(Part("Line", 2, new CornerRadius(0)));
        var text = Note(label);
        text.TextWrapping = TextWrapping.NoWrap;
        text.TextAlignment = TextAlignment.Center;
        text.FontSize = 13;
        text.Margin = new Thickness(0, 5, 0, 0);
        if (key == picked) text.SetResourceReference(TextBlock.ForegroundProperty, "Ink");
        column.Children.Add(text);

        var button = new Button { Content = column, Style = (Style)window.Resources["Flat"], Padding = new Thickness(0, 6, 0, 6), IsHitTestVisible = !isFuture, Focusable = !isFuture };
        string about = name + ": " + Tell(shares);
        if (!isFuture) button.ToolTip = about;
        AutomationProperties.SetName(button, isFuture ? name : about);
        if (key == picked) button.SetResourceReference(Control.BackgroundProperty, "Track");
        button.Click += delegate { Pick(key, name); };
        Grid.SetColumn(button, box.ColumnDefinitions.Count);
        box.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        box.Children.Add(button);
    }

    static Border Part(string brush, double height, CornerRadius corner)
    {
        var b = new Border { Height = Math.Max(0, height), Margin = new Thickness(8, 0, 8, 0), CornerRadius = corner };
        b.SetResourceReference(Border.BackgroundProperty, brush);
        return b;
    }

    // A column was chosen: the card with this PC's spending shows that hour, day or week.
    void Pick(string key, string name, Dictionary<string, object> stats = null)
    {
        picked = key;
        pickedName = name;
        pickedStats = stats;
        foreach (var t in tabs.Values) t.IsChecked = false;
        var weeks = List(Get(view, "weeks"));
        for (int i = 0; i < weeks.Count; i++) if (key == "week:" + NumOr(Get(Obj(weeks[i]), "from"), 0)) shift = weeks.Count - 1 - i;
        ShowHistory();
        ShowPace();
        ShowPeriod();
    }

    Dictionary<string, object> PickedStats()
    {
        if (pickedStats != null) return pickedStats;
        foreach (object o in List(Get(view, "months"))) if (picked == "month:" + NumOr(Get(Obj(o), "from"), 0)) return Obj(Get(Obj(o), "stats"));
        foreach (object o in List(Get(view, "weeks")))
        {
            var w = Obj(o);
            if (picked == "week:" + NumOr(Get(w, "from"), 0)) return Obj(Get(w, "stats"));
            foreach (object x in List(Get(w, "days"))) if (picked == "day:" + NumOr(Get(Obj(x), "from"), 0)) return Obj(Get(Obj(x), "stats"));
        }
        return new Dictionary<string, object>();
    }

    // --- What this PC spent ---

    // What the card with this PC's spending shows: a limit, a day, or the chosen column.
    Dictionary<string, object> Period()
    {
        string key = "five_hour";
        foreach (var t in tabs) if (t.Value.IsChecked == true) key = t.Key;
        var stats = picked != null ? PickedStats() : Obj(Get(Obj(Get(view, "periods")), key));
        return whose == null ? stats : Obj(Get(Obj(Get(stats, "devices")), whose));
    }

    // isRefresh: only the numbers are new, not the choice.
    void ShowPeriod(bool isRefresh = false)
    {
        string spent = Find<StackPanel>("Whose").Children.Count > 0 ? T("Spent", "Потрачено") : T("This PC", "С этого компьютера");
        Find<TextBlock>("LocalTitle").Text = spent + (picked != null ? ", " + pickedName : "");
        if (view == null) return;
        var p = Period();
        bool ready = Is(view, "isFresh") || NumOr(Get(p, "requests"), 0) > 0;
        double output = NumOr(Get(p, "out"), 0);
        double all = output + NumOr(Get(p, "in"), 0) + NumOr(Get(p, "read"), 0) + NumOr(Get(p, "write"), 0);
        Find<TextBlock>("Messages").Text = ready ? Count(NumOr(Get(p, "messages"), 0)) : "…";
        Find<TextBlock>("Requests").Text = ready ? Count(NumOr(Get(p, "requests"), 0)) : "…";
        Find<TextBlock>("Tokens").Text = ready ? Count(all) : "…";
        Find<StackPanel>("TokensBox").ToolTip = T("Tokens: everything Claude read and wrote. Replies: ", "Токены: всё, что Claude прочитал и написал. В ответах: ") + Count(output) + ".";
        Find<TextBlock>("Cost").Text = ready ? Money(NumOr(Get(p, "cost"), 0)) : "…";
        double kwh = NumOr(Get(p, "kwh"), 0);
        double? rate = KwhPrice();
        var power = Find<TextBlock>("Power");
        power.Inlines.Clear();
        power.Inlines.Add(new Run(ready ? "≈ " + Amount(kwh) + T(" kWh", " кВт·ч") : "…") { FontWeight = FontWeights.SemiBold });
        if (ready && rate.HasValue) power.Inlines.Add(new Run("  ≈ " + Cash(kwh * rate.Value, currency)));
        if (isRefresh) Renew("Chats"); else ShowChats();
    }

    // The chats that spent the most in that time.
    void ShowChats()
    {
        var box = Find<StackPanel>("Chats");
        box.Children.Clear();
        var p = Period();
        var chats = List(Get(p, "chats"));
        if (!Is(view, "isFresh") && NumOr(Get(p, "requests"), 0) == 0) { box.Children.Add(Note(T("Counting. The first time takes up to a minute.", "Считаю расход. В первый раз это занимает до минуты."))); return; }
        if (chats.Count == 0 && NumOr(Get(p, "requests"), 0) > 0) { box.Children.Add(Note(whose != null ? T("Other devices do not tell which chats these were.", "Какие это были чаты, другие устройства не сообщают.") : T("Nothing is known about the chats of that time.", "Какие это были чаты, уже неизвестно."))); return; }
        if (chats.Count == 0) { box.Children.Add(Note(T("No requests from this PC in this period.", "За это время запросов с этого компьютера не было."))); return; }
        double max = 0;
        foreach (object c in chats) max = Math.Max(max, NumOr(Get(Obj(c), "cost"), 0));
        foreach (object c in chats) if (box.Children.Count < 5) box.Children.Add(ChatRow(Obj(c), max));
    }

    static string Amount(double n) { return n.ToString(n < 10 ? "0.0" : "#,0", Culture); }

    // What was typed into the field, with a comma or a point. Nothing usable -> null.
    double? KwhPrice()
    {
        double n;
        string text = Find<TextBox>("KwhPrice").Text.Trim().Replace(',', '.');
        return double.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out n) && n > 0 ? n : (double?)null;
    }

    void ShowKwhPrice()
    {
        bool was = isLoading;
        double? price = PriceOf(prices, currency);
        isLoading = true; // nobody has typed this
        Find<TextBox>("KwhPrice").Text = price.HasValue ? price.Value.ToString("0.###", Culture) : "";
        isLoading = was;
    }

    static TextBlock Note(string text)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return t;
    }

    static FrameworkElement ChatRow(Dictionary<string, object> c, double max)
    {
        double value = NumOr(Get(c, "cost"), 0);
        int n = (int)NumOr(Get(c, "requests"), 0);
        var row = new Grid { Margin = new Thickness(0, 2, 0, 3) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(112) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(68) });
        var title = new TextBlock { Text = Title(Get(c, "title")), TextTrimming = TextTrimming.CharacterEllipsis };
        title.ToolTip = title.Text;
        var requests = Note(n + T(Form(n, " request", "", " requests"), Form(n, " запрос", " запроса", " запросов")));
        requests.TextAlignment = TextAlignment.Right;
        var price = new TextBlock { Text = Money(value), TextAlignment = TextAlignment.Right };
        var bar = new Grid { Height = 3, Margin = new Thickness(0, 24, 0, 0), VerticalAlignment = VerticalAlignment.Top };
        double part = max > 0 ? value / max : 0;
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(part, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - part, GridUnitType.Star) });
        var fill = new Border { CornerRadius = new CornerRadius(1.5) };
        fill.SetResourceReference(Border.BackgroundProperty, "Mine");
        bar.Children.Add(fill);
        Grid.SetColumn(requests, 1);
        Grid.SetColumn(price, 2);
        Grid.SetColumnSpan(bar, 3);
        row.Children.Add(title); row.Children.Add(requests); row.Children.Add(price); row.Children.Add(bar);
        return row;
    }

    // --- Settings and reading the data ---

    void Save()
    {
        if (!hasConfig) return;
        var config = new Dictionary<string, object>();
        config["on"] = Find<CheckBox>("On").IsChecked == true;
        config["lang"] = T("en", "ru"); // the mod uses it for the texts in chats
        config["rows"] = Find<CheckBox>("RowsOn").IsChecked != true ? null : Find<RadioButton>("RowsFill").IsChecked == true ? "fill" : "lights";
        config["device"] = deviceName;
        config["shared"] = shared;
        config["currency"] = currency.Code;
        config["kwhPrices"] = prices;
        foreach (var r in rows) config[r.Key] = new Dictionary<string, object> { { "on", r.On.IsChecked == true }, { "limit", (int)r.Limit.Value } };
        try
        {
            string temp = ConfigPath + "." + Process.GetCurrentProcess().Id + ".tmp";
            File.WriteAllText(temp, new JavaScriptSerializer().Serialize(config), new UTF8Encoding(false));
            if (File.Exists(ConfigPath)) File.Replace(temp, ConfigPath, null); else File.Move(temp, ConfigPath);
        }
        catch (Exception e) { Find<TextBlock>("Foot").Text = T("Could not save the settings: ", "Не удалось сохранить настройки: ") + e.Message; }
    }

    static string Node()
    {
        try
        {
            string saved = File.ReadAllText(Path.Combine(Home, "node.txt"), Encoding.UTF8).Trim();
            if (File.Exists(saved)) return saved;
        }
        catch { }
        return "node.exe";
    }

    StreamWriter collector; // to collect.mjs, while it runs

    // collect.mjs works for as long as the window is open and sends new data soon after something has changed.
    void Collect()
    {
        while (true)
        {
            string problem = null;
            try
            {
                var start = new ProcessStartInfo(Node(), "\"" + Path.Combine(Home, "collect.mjs") + "\" --watch")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = Home
                };
                using (var p = Process.Start(start))
                {
                    var errors = new StringBuilder();
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) errors.AppendLine(e.Data); };
                    p.BeginErrorReadLine();
                    collector = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
                    string line;
                    while ((line = p.StandardOutput.ReadLine()) != null)
                    {
                        var data = Parse(line);
                        window.Dispatcher.BeginInvoke((Action)delegate { Apply(data); });
                    }
                    p.WaitForExit();
                    problem = errors.Length > 0 ? errors.ToString().Trim() : "exit code " + p.ExitCode;
                }
            }
            catch (Exception e) { problem = e.Message; }
            collector = null;
            window.Dispatcher.BeginInvoke((Action)delegate { Find<TextBlock>("Foot").Text = T("Could not read the data: ", "Не удалось прочитать данные: ") + problem.Substring(0, Math.Min(300, problem.Length)); });
            Thread.Sleep(15000);
        }
    }

    // The guard hook in settings.json is only needed for chats that were open before the installation.
    // Once they are all gone, it is removed.
    static void RetireGuard()
    {
        try
        {
            string flag = Path.Combine(Home, "guard.on"), claude = Path.GetDirectoryName(Home.TrimEnd('\\'));
            if (!File.Exists(flag)) return;
            var born = Directory.GetCreationTime(Path.Combine(claude, @"skills\limit-pause"));
            foreach (var p in Process.GetProcessesByName("claude"))
                using (p) try { if (Regex.IsMatch(p.MainModule.FileName, @"claude-code|\\\.local\\|\\npm\\") && p.StartTime < born) return; } catch { }
            string args = "\"" + Path.Combine(Home, "settings.mjs") + "\" remove \"" + Path.Combine(claude, "settings.json") + "\" \"" + Path.Combine(Home, "guard.mjs") + "\"";
            using (var p = Process.Start(new ProcessStartInfo(Node(), args) { UseShellExecute = false, CreateNoWindow = true }))
                if (p.WaitForExit(15000) && p.ExitCode == 0) File.Delete(flag);
        }
        catch { } // try again at the next refresh
    }

    static Dictionary<string, object> Parse(string json)
    {
        return (Dictionary<string, object>)Walk(new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(json));
    }

    // DeserializeObject returns arrays as object[], this turns them all into ArrayList.
    static object Walk(object o)
    {
        var d = o as Dictionary<string, object>;
        if (d != null)
        {
            foreach (string k in new List<string>(d.Keys)) d[k] = Walk(d[k]);
            return d;
        }
        var a = o as object[];
        if (a == null) return o;
        var list = new ArrayList();
        foreach (object x in a) list.Add(Walk(x));
        return list;
    }

    void Shot(string file)
    {
        window.UpdateLayout();
        var scroll = Find<ScrollViewer>("Scroll");
        // The whole page, or the inside of a window of a certain size.
        if (double.IsNaN(scroll.Width)) Save(file, Find<Grid>("Page"), 24, 20, 1.5); else Save(file, scroll, 0, 0, 1);
    }

    void Save(string file, FrameworkElement what, double left, double top, double scale)
    {
        double w = what.ActualWidth + 2 * left, h = what.ActualHeight + 2 * top;
        var image = new RenderTargetBitmap((int)(w * scale), (int)(h * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var at = VisualTreeHelper.GetOffset(what);
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen())
        {
            dc.DrawRectangle((Brush)window.Resources["Bg"], null, new Rect(0, 0, w, h));
            dc.DrawRectangle(new VisualBrush(what) { Stretch = Stretch.None, ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(at.X, at.Y, what.ActualWidth, what.ActualHeight) }, null, new Rect(left, top, what.ActualWidth, what.ActualHeight));
        }
        image.Render(v);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(image));
        using (var s = File.Create(file)) png.Save(s);
    }

    static void TakeShot(Application app, Dictionary<string, string> options, string theme)
    {
        var panel = new Panel(theme) { isShot = true };
        var data = Parse(File.ReadAllText(options["--view"], Encoding.UTF8));
        panel.window.ShowInTaskbar = false;
        panel.window.WindowStartupLocation = WindowStartupLocation.Manual;
        panel.window.Left = -4000;
        panel.window.Height = 500; // the page must not be stretched
        if (options.ContainsKey("--size"))
        {
            // On a canvas the page can be larger than the screen.
            var size = options["--size"].Split('x');
            var scroll = panel.Find<ScrollViewer>("Scroll");
            var canvas = new Canvas();
            panel.window.Content = canvas;
            canvas.Children.Add(scroll);
            scroll.Width = int.Parse(size[0]);
            scroll.Height = int.Parse(size[1]);
        }
        panel.window.Loaded += delegate
        {
            if (options.ContainsKey("--tab")) panel.tabs[options["--tab"]].IsChecked = true;
            panel.isEveryChat = options.ContainsKey("--chats");
            if (options.ContainsKey("--back")) panel.shift = int.Parse(options["--back"]);
            panel.Apply(data);
            if (options.ContainsKey("--history")) panel.Find<RadioButton>(options["--history"] == "months" ? "TabMonths" : "TabWeeks").IsChecked = true;
            if (options.ContainsKey("--speed")) panel.rows.Find(r => r.Key == options["--speed"]).Pick.IsChecked = true;
            if (options.ContainsKey("--hour")) ((Button)panel.Find<Canvas>("Pace").Children[int.Parse(options["--hour"])]).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            if (options.ContainsKey("--bar")) ((Button)panel.Find<Grid>("Bars").Children[int.Parse(options["--bar"])]).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            if (options.ContainsKey("--device")) foreach (RadioButton pick in panel.Find<StackPanel>("Whose").Children) if (AutomationProperties.GetName(pick) == options["--device"]) pick.IsChecked = true;
            if (options.ContainsKey("--sharing"))
            {
                panel.shared = options["--sharing"] == "no" ? null : options["--sharing"];
                var ask = panel.DevicesWindow();
                ask.WindowStartupLocation = WindowStartupLocation.Manual;
                ask.Left = -4000;
                ask.Show();
                panel.window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)delegate { panel.Save(options["--shot"], (FrameworkElement)ask.Content, 24, 18, 1.5); app.Shutdown(); });
                return;
            }
            panel.window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, (Action)delegate { panel.Shot(options["--shot"]); app.Shutdown(); });
        };
        app.Run(panel.window);
    }

    [STAThread]
    static void Main(string[] args)
    {
        var options = new Dictionary<string, string>();
        string theme = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--") && i + 1 < args.Length) options[args[i]] = args[++i];
            else if (args[i] == "light" || args[i] == "dark") theme = args[i];
            else if (args[i] == "en" || args[i] == "ru") isRussian = args[i] == "ru";
        }
        if (Array.IndexOf(args, "--rows") >= 0) { Rows.Run(theme); return; }
        if (options.ContainsKey("--rows-shot")) { Rows.TakeShot(options["--rows-shot"], theme, Array.IndexOf(args, "fill") >= 0); return; }
        var app = new Application();
        if (options.ContainsKey("--view")) { TakeShot(app, options, theme); return; }

        bool isOnly;
        using (var once = new Mutex(true, "LimitPausePanel", out isOnly))
        using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, "LimitPausePanelShow"))
        {
            if (!isOnly) { show.Set(); return; } // bring the window that is already open to the front
            var panel = new Panel(theme);
            new Thread(delegate()
            {
                while (show.WaitOne()) panel.window.Dispatcher.BeginInvoke((Action)delegate
                {
                    if (panel.window.WindowState == WindowState.Minimized) panel.window.WindowState = WindowState.Normal;
                    panel.window.Activate();
                });
            }) { IsBackground = true }.Start();
            panel.window.Loaded += delegate { new Thread(panel.Collect) { IsBackground = true }.Start(); };
            panel.window.StateChanged += delegate { var to = panel.collector; if (to != null) try { to.WriteLine(panel.window.WindowState == WindowState.Minimized ? "pause" : "go"); } catch { } };
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
            timer.Tick += delegate { ThreadPool.QueueUserWorkItem(delegate { RetireGuard(); }); };
            timer.Start();
            app.Run(panel.window);
        }
    }
}
