using LibreHardwareMonitor.Hardware;
using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Reflection;

namespace PcMonitor;

public sealed class MainForm : Form
{
    private readonly Computer computer;
    private readonly System.Windows.Forms.Timer timer;
    private readonly Label cpuTemp = ValueLabel("-- °C");
    private readonly Label cpuLoad = ValueLabel("-- %");
    private readonly Label gpuTemp = ValueLabel("-- °C");
    private readonly Label gpuLoad = ValueLabel("-- %");
    private readonly Label ramUsed = ValueLabel("-- GB");
    private readonly Label ramPercent = ValueLabel("-- %");
    private readonly Label status = new();
    private readonly Label updated = new();
    private readonly DataGridView grid = new();
    private readonly Dictionary<string, Queue<float>> history = new();
    private readonly TrendPanel trend = new();
    private bool ready;
    private bool refreshInProgress;
    private readonly Panel pageHost = new();
    private readonly Panel sidebar = new();
    private string activePage = "Главная";
    private readonly Dictionary<string, SoftButton> navButtons = new();
    private readonly Dictionary<string, List<Label>> cardValueLabels = new();
    private List<(string Device, string Name, SensorType Type, float Value)> latestRows = new();
    private readonly Label diskDetails = new();
    private readonly ListView diskList = new();
    private readonly TextBox diskPath = new();
    private string currentDiskPath = "";
    private readonly Stack<string> diskNavigationHistory = new();
    private int diskLoadVersion;
    private DateTime lastProcessScan = DateTime.MinValue;
    private List<(string Name, double Mb)> cachedTopProcesses = new();
    private bool closing;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern int GetDeviceCaps(IntPtr hdc, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DEVMODE devMode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY;
        public uint dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDC(string driver, string device, string? output, IntPtr initData);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetICMProfile(IntPtr hdc, ref uint size, System.Text.StringBuilder profileName);

    private static uint GetRefreshRate(string deviceName)
    {
        var mode = new DEVMODE { dmDeviceName = new string('\0', 32), dmFormName = new string('\0', 32) };
        mode.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
        return EnumDisplaySettings(deviceName, -1, ref mode) ? mode.dmDisplayFrequency : 0;
    }

    private static string GetColorProfile(string deviceName)
    {
        IntPtr hdc = CreateDC("DISPLAY", deviceName, null, IntPtr.Zero);
        if (hdc == IntPtr.Zero) return "";
        try
        {
            uint size = 0;
            GetICMProfile(hdc, ref size, new System.Text.StringBuilder(1));
            if (size == 0) return "";
            var path = new System.Text.StringBuilder((int)size);
            return GetICMProfile(hdc, ref size, path) ? path.ToString() : "";
        }
        finally { DeleteDC(hdc); }
    }

    private static string BuildColorProfileDetails(string profilePath)
    {
        var lines = new List<string>();
        if (string.IsNullOrWhiteSpace(profilePath))
        {
            lines.Add("ICC-профиль: не назначен или Windows не предоставила сведения.");
            lines.Add("Цветовая коррекция: параметры профиля не обнаружены.");
        }
        else
        {
            lines.Add($"ICC-профиль: {Path.GetFileName(profilePath)}");
            lines.Add($"Путь: {profilePath}");
            try
            {
                var info = new FileInfo(profilePath);
                if (info.Exists)
                {
                    lines.Add($"Файл профиля: доступен · {Math.Max(1, (int)Math.Ceiling(info.Length / 1024.0))} КБ · изменён {info.LastWriteTime:dd.MM.yyyy HH:mm}");
                    lines.Add("Цветовая коррекция: профиль ICC назначен для дисплея.");
                }
                else
                {
                    lines.Add("Файл профиля не найден по указанному пути.");
                    lines.Add("Цветовая коррекция: проверьте назначение профиля в управлении цветом Windows.");
                }
            }
            catch
            {
                lines.Add("Сведения о файле профиля получить не удалось.");
                lines.Add("Цветовая коррекция: назначенный ICC-профиль отображается выше.");
            }
        }
        lines.Add("Гамма/LUT видеокарты: текущие числовые значения Windows стандартным способом не предоставляет.");
        lines.Add("Изменить профиль и параметры коррекции можно через кнопку «Управление цветом».");
        return string.Join(Environment.NewLine, lines);
    }

    private static int GetDisplayColorDepth()
    {
        const int BITSPIXEL = 12;
        const int PLANES = 14;
        IntPtr hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero) return 0;
        try
        {
            int bitsPerPixel = GetDeviceCaps(hdc, BITSPIXEL);
            int planes = GetDeviceCaps(hdc, PLANES);
            return bitsPerPixel > 0 && planes > 0 ? bitsPerPixel * planes : 0;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdc);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile,
                     ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    public MainForm()
    {
        Text = "NOVA • PC Monitor";
        // Use the executable's embedded NOVA.ico for the window and Windows taskbar.
        // This keeps the taskbar icon identical to the application/Explorer icon.
        Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath)
            ?? (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
        ShowInTaskbar = true;
        MinimumSize = new Size(980, 720);
        Size = new Size(1220, 860);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96F, 96F);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(14, 19, 29);
        ForeColor = Color.FromArgb(235, 240, 248);
        Font = new Font("Segoe UI", 9.5f);
        DoubleBuffered = true;

        computer = new Computer
        {
            IsCpuEnabled = true, IsGpuEnabled = true, IsMemoryEnabled = true,
            IsMotherboardEnabled = true, IsControllerEnabled = true,
            IsStorageEnabled = true
        };

        BuildUi();
        status.Text = "●  ПОДКЛЮЧЕНИЕ ДАТЧИКОВ...";
        status.ForeColor = Color.FromArgb(190, 202, 220);

        timer = new System.Windows.Forms.Timer { Interval = 1000 };
        timer.Tick += async (_, _) => await RefreshDataAsync();
        timer.Start();
        Shown += async (_, _) =>
        {
            await InitializeHardwareAsync();
            if (!closing && !IsDisposed) await RefreshDataAsync();
        };
        FormClosing += (_, _) =>
        {
            closing = true;
            timer.Stop();
            // If a sensor poll is still running, its finally block closes the
            // hardware provider after the background update has completed.
            if (ready && !refreshInProgress)
            {
                ready = false;
                _ = Task.Run(() => { try { computer.Close(); } catch { } });
            }
        };
    }

    private void BuildUi()
    {
        var shell = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Padding = new Padding(0), BackColor = BackColor };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 218));
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Controls.Add(shell);

        sidebar.Dock = DockStyle.Fill;
        sidebar.BackColor = Color.FromArgb(18, 25, 37);
        sidebar.Padding = new Padding(14, 18, 14, 14);
        shell.Controls.Add(sidebar, 0, 0);

        AddNav("Главная", "⌂");
        AddNav("CPU", "▥");
        AddNav("GPU", "▧");
        AddNav("RAM", "▤");
        AddNav("Диски", "▰");
        AddNav("Все датчики", "▦");
        AddNav("Параметры экрана", "▣");
        // Keep feedback separate and pinned to the bottom of the navigation rail.
        AddNav("Идеи и вопросы", "✉", bottom: true);

        var main = new Panel { Dock = DockStyle.Fill, Padding = new Padding(26, 22, 26, 18) };
        shell.Controls.Add(main, 1, 0);
        pageHost.Dock = DockStyle.Fill;
        main.Controls.Add(pageHost);
        ShowPage("Главная");
    }

    private void AddNav(string name, string icon, bool bottom = false)
    {
        var b = new SoftButton
        {
            CornerRadius = 12,
            Text = name == "Параметры экрана"
                ? "   " + icon + "     Параметры\n         Экрана"
                : "   " + icon + "     " + name,
            Tag = name,
            Dock = bottom ? DockStyle.Bottom : DockStyle.Top,
            Height = name == "Параметры экрана" ? 58 : 48,
            FlatStyle = FlatStyle.Flat,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Segoe UI", 10, FontStyle.Bold),
            ForeColor = Color.FromArgb(190, 202, 220),
            BackColor = Color.Transparent,
            Cursor = Cursors.Hand,
            Margin = new Padding(0, 3, 0, 3)
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(29, 41, 58);
        b.FlatAppearance.MouseDownBackColor = Color.FromArgb(42, 57, 78);
        b.Click += (_, _) => ShowPage(name);
        navButtons[name] = b;
        sidebar.Controls.Add(b);
        if (!bottom) sidebar.Controls.SetChildIndex(b, 1);
    }

    private void ShowPage(string page)
    {
        activePage = page;
        foreach (var item in navButtons)
        {
            bool selected = item.Key == page;
            // Keep the active state calm: a soft graphite-blue fill, without the
            // bright blue perimeter that WinForms can show around the selected item.
            item.Value.IsSelected = selected;
            item.Value.BackColor = selected ? Color.FromArgb(34, 47, 66) : Color.Transparent;
            item.Value.ForeColor = selected ? Color.FromArgb(248, 250, 255) : Color.FromArgb(184, 198, 218);
            item.Value.Invalidate();
            // WinForms FlatButton rejects a fully transparent BorderColor.
            // BorderSize is zero, so an opaque sidebar-matched color keeps the edge invisible.
            item.Value.FlatAppearance.BorderColor = Color.FromArgb(18, 25, 37);
            item.Value.FlatAppearance.BorderSize = 0;
            item.Value.FlatAppearance.MouseOverBackColor = selected ? Color.FromArgb(34, 47, 66) : Color.FromArgb(29, 41, 58);
            item.Value.FlatAppearance.MouseDownBackColor = Color.FromArgb(42, 57, 78);
        }

        pageHost.SuspendLayout();
        // Detach long-lived widgets before disposing the previous page tree.
        grid.Parent?.Controls.Remove(grid);
        trend.Parent?.Controls.Remove(trend);
        diskList.Parent?.Controls.Remove(diskList);
        diskPath.Parent?.Controls.Remove(diskPath);
        diskDetails.Parent?.Controls.Remove(diskDetails);
        // Dispose the previous page tree so stale controls cannot remain painted underneath
        // the newly created page (which looked like duplicated/copied text).
        foreach (Control oldPage in pageHost.Controls.Cast<Control>().ToArray())
        {
            pageHost.Controls.Remove(oldPage);
            oldPage.Dispose();
        }
        cardValueLabels.Clear();
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Margin = Padding.Empty, Padding = Padding.Empty };
        // The display page uses one continuous surface behind the toolbar and both monitor cards.
        if (page == "Параметры экрана") layout.BackColor = Color.FromArgb(19, 24, 34);
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 88));
        if (page == "Главная")
        {
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 66));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 34));
        }
        else if (page == "Параметры экрана")
        {
            // Keep the display page spacious: no empty metric-card strip above the monitor list.
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 8));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        }
        else
        {
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 156));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        }
        pageHost.Controls.Add(layout);

        string heading = page == "Главная" ? "Добро пожаловать в NOVA" : page == "Все датчики" ? "Все датчики системы" : page == "Диски" ? "Накопители" : page == "RAM" ? "Оперативная память" : page == "CPU" ? "Процессор" : page == "Параметры экрана" ? "Параметры экрана" : page == "Идеи и вопросы" ? "Идеи и вопросы" : "Видеокарта";
        string sub = page == "Главная" ? "Ваш компьютер под контролем — выберите раздел слева." : page == "Параметры экрана" ? "Сведения обо всех подключённых мониторах и их настройках." : page == "Идеи и вопросы" ? "Напишите, что добавить в NOVA PC Monitor или что нужно исправить." : "Показатели выбранного раздела обновляются автоматически каждую секунду.";
        var head = new Panel { Dock = DockStyle.Fill, BackColor = page == "Параметры экрана" ? Color.FromArgb(19, 24, 34) : BackColor };
        head.Controls.Add(new Label { Text = heading, Font = new Font("Segoe UI", 20, FontStyle.Bold), ForeColor = Color.White, AutoSize = false, AutoEllipsis = true, Location = new Point(2, 2), Size = new Size(760, 36), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = Color.Transparent });
        head.Controls.Add(new Label { Text = sub, Font = new Font("Segoe UI", 9), ForeColor = Color.FromArgb(135, 151, 174), AutoSize = false, AutoEllipsis = true, Location = new Point(5, 44), Size = new Size(760, 24), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right, BackColor = Color.Transparent });
        layout.Controls.Add(head, 0, 0);

        var cards = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true, AutoScroll = true, BackColor = BackColor, Padding = new Padding(4, 6, 8, 10), FlowDirection = FlowDirection.LeftToRight };
        if (page == "Главная" || page == "RAM" || page == "CPU" || page == "GPU" || page == "Все датчики")
        {
            var cardsScrollHost = CreateBoundaryScrollHost(cards,
                () => Math.Max(0, cards.DisplayRectangle.Height - cards.ClientSize.Height),
                () => Math.Max(0, -cards.AutoScrollPosition.Y),
                value => cards.AutoScrollPosition = new Point(0, value),
                BackColor);
            layout.Controls.Add(cardsScrollHost, 0, 1);
        }
        else layout.Controls.Add(cards, 0, 1);
        AddPageCards(cards, page);

        if (page == "Главная")
        {
            var welcome = new GradientSurfacePanel { Dock = DockStyle.Fill, Padding = new Padding(22), CornerRadius = 18,
                GradientStart = Color.FromArgb(37, 48, 78), GradientEnd = Color.FromArgb(27, 35, 57), Accent = Color.FromArgb(111, 151, 235) };
            welcome.Controls.Add(new Label { Text = "NOVA PC Monitor", Font = new Font("Segoe UI", 17, FontStyle.Bold), ForeColor = Color.White, AutoSize = true, Location = new Point(24, 27) });
            welcome.Controls.Add(new Label { Text = "Выберите CPU, GPU, RAM или Диски в левой панели,\\nчтобы открыть отдельный экран с соответствующими значениями.", Font = new Font("Segoe UI", 10), ForeColor = Color.FromArgb(170, 185, 205), AutoSize = true, Location = new Point(26, 67) });
            layout.Controls.Add(welcome, 0, 2);
        }
        else if (page == "Диски")
        {
            var browser = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(17, 23, 34), Padding = new Padding(16) };
            // A clean graphite toolbar surface replaces the old navigation strip entirely.
            var toolbar = new GradientSurfacePanel
            {
                Dock = DockStyle.Top, Height = 96, CornerRadius = 14,
                GradientStart = Color.FromArgb(24, 30, 41), GradientEnd = Color.FromArgb(21, 27, 37),
                Accent = Color.FromArgb(21, 27, 37), HideOuterEdge = true,
                Padding = new Padding(10, 5, 10, 5), Margin = new Padding(0, 0, 0, 5)
            };

            Button MakeDiskNavButton(string caption, string glyph, int width, Color normal, Color hover, Action action, bool compact = false)
            {
                // Custom icon badge is intentionally scoped to the Disks page buttons only.
                var button = new Button
                {
                    Text = string.Empty, Width = width, Height = 40,
                    FlatStyle = FlatStyle.Flat, ForeColor = Color.FromArgb(225, 235, 248),
                    BackColor = normal, Font = new Font("Segoe UI", compact ? 9.3f : 9.5f, FontStyle.Bold),
                    TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(0),
                    Margin = new Padding(0, 0, 5, 3), Cursor = Cursors.Hand, UseVisualStyleBackColor = false
                };
                button.FlatAppearance.BorderSize = 0;
                button.FlatAppearance.MouseOverBackColor = hover;
                button.FlatAppearance.MouseDownBackColor = Color.FromArgb(65, 83, 112);
                void RoundCorners()
                {
                    if (button.Width < 2 || button.Height < 2) return;
                    using var path = new GraphicsPath();
                    int r = 18, d = r * 2;
                    path.AddArc(0, 0, d, d, 180, 90);
                    path.AddArc(button.Width - d - 1, 0, d, d, 270, 90);
                    path.AddArc(button.Width - d - 1, button.Height - d - 1, d, d, 0, 90);
                    path.AddArc(0, button.Height - d - 1, d, d, 90, 90);
                    path.CloseFigure();
                    button.Region = new Region(path);
                }
                button.Resize += (_, _) => { RoundCorners(); button.Invalidate(); };
                button.Paint += (_, e) =>
                {
                    var g = e.Graphics;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    int size = 32;
                    var badge = new Rectangle(8, (button.Height - size) / 2, size, size);
                    var shadow = new Rectangle(badge.X, badge.Y + 2, badge.Width, badge.Height);
                    // The refresh control had an unwanted dark trace behind its icon badge.
                    // Keep the soft depth on the other disk buttons, but omit that shadow here.
                    if (caption != "Обновить")
                    {
                        using (var shadowPath = new GraphicsPath())
                        {
                            int r = 13, d = r * 2;
                            shadowPath.AddArc(shadow.Left, shadow.Top, d, d, 180, 90);
                            shadowPath.AddArc(shadow.Right - d, shadow.Top, d, d, 270, 90);
                            shadowPath.AddArc(shadow.Right - d, shadow.Bottom - d, d, d, 0, 90);
                            shadowPath.AddArc(shadow.Left, shadow.Bottom - d, d, d, 90, 90);
                            shadowPath.CloseFigure();
                            using var shadowBrush = new SolidBrush(Color.FromArgb(75, 4, 8, 15));
                            g.FillPath(shadowBrush, shadowPath);
                        }
                    }
                    using (var badgePath = new GraphicsPath())
                    {
                        int r = 13, d = r * 2;
                        badgePath.AddArc(badge.Left, badge.Top, d, d, 180, 90);
                        badgePath.AddArc(badge.Right - d, badge.Top, d, d, 270, 90);
                        badgePath.AddArc(badge.Right - d, badge.Bottom - d, d, d, 0, 90);
                        badgePath.AddArc(badge.Left, badge.Bottom - d, d, d, 90, 90);
                        badgePath.CloseFigure();
                        var top = ControlPaint.Light(normal, 0.30f);
                        var bottom = ControlPaint.Dark(normal, 0.28f);
                        using var fill = new LinearGradientBrush(badge, top, bottom, LinearGradientMode.Vertical);
                        g.FillPath(fill, badgePath);
                        using var border = new Pen(Color.FromArgb(125, 190, 211, 240), 1.15f);
                        g.DrawPath(border, badgePath);
                        var inner = Rectangle.Inflate(badge, -2, -2);
                        using var innerPath = new GraphicsPath();
                        int ir = 10, id = ir * 2;
                        innerPath.AddArc(inner.Left, inner.Top, id, id, 180, 90);
                        innerPath.AddArc(inner.Right - id, inner.Top, id, id, 270, 90);
                        innerPath.AddArc(inner.Right - id, inner.Bottom - id, id, id, 0, 90);
                        innerPath.AddArc(inner.Left, inner.Bottom - id, id, id, 90, 90);
                        innerPath.CloseFigure();
                        using var innerShine = new Pen(Color.FromArgb(35, 245, 250, 255), 1f);
                        g.DrawPath(innerShine, innerPath);
                    }
                    using (var shine = new Pen(Color.FromArgb(90, 240, 248, 255), 1.2f))
                        g.DrawLine(shine, badge.Left + 10, badge.Top + 3, badge.Right - 10, badge.Top + 3);
                    using var iconFont = new Font("Segoe UI Symbol", glyph == "↻" ? 18f : 19f, FontStyle.Bold, GraphicsUnit.Point);
                    TextRenderer.DrawText(g, glyph, iconFont, badge, Color.FromArgb(239, 247, 255),
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                    var textBounds = new Rectangle(badge.Right + 9, 0, Math.Max(0, button.Width - badge.Right - 15), button.Height);
                    TextRenderer.DrawText(g, caption, button.Font, textBounds, Color.FromArgb(230, 239, 250),
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
                };
                RoundCorners();
                button.Click += (_, _) => action();
                return button;
            }

            // The former Back/Refresh top bar and path caption are intentionally removed.
            // Disk navigation remains available through the quick folders and file list.

            var quickBar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true, AutoScroll = false, BackColor = Color.Transparent, Padding = new Padding(0, 2, 0, 2), FlowDirection = FlowDirection.LeftToRight, Margin = Padding.Empty };
            void Quick(string caption, string glyph, Environment.SpecialFolder folder, bool accent = false)
            {
                string path = Environment.GetFolderPath(folder);
                if (string.IsNullOrWhiteSpace(path)) return;
                var q = MakeDiskNavButton(caption, glyph, caption == "Папка пользователя" ? 126 : caption == "Рабочий стол" ? 108 : 104,
                    accent ? Color.FromArgb(43, 65, 96) : Color.FromArgb(29, 42, 59),
                    accent ? Color.FromArgb(57, 84, 121) : Color.FromArgb(43, 60, 83),
                    () => NavigateDisk(path, false));
                quickBar.Controls.Add(q);
            }
            var backButton = MakeDiskNavButton("Назад", "←", 88,
                Color.FromArgb(38, 57, 82), Color.FromArgb(53, 77, 108),
                () =>
                {
                    while (diskNavigationHistory.Count > 0)
                    {
                        string previousPath = diskNavigationHistory.Pop();
                        if (string.Equals(previousPath, currentDiskPath, StringComparison.OrdinalIgnoreCase)) continue;
                        NavigateDisk(previousPath, false, true);
                        break;
                    }
                });
            quickBar.Controls.Add(backButton);
            Quick("Папка пользователя", "⌂", Environment.SpecialFolder.UserProfile, true);
            Quick("Рабочий стол", "▣", Environment.SpecialFolder.DesktopDirectory);
            Quick("Документы", "▤", Environment.SpecialFolder.MyDocuments);
            var downloadsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(downloadsPath))
                quickBar.Controls.Add(MakeDiskNavButton("Загрузки", "↓", 96, Color.FromArgb(29, 42, 59), Color.FromArgb(43, 60, 83), () => NavigateDisk(downloadsPath, false)));
            var appDataPath = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(appDataPath))
                quickBar.Controls.Add(MakeDiskNavButton("AppData", "⚙", 94, Color.FromArgb(38, 57, 82), Color.FromArgb(53, 77, 108), () => NavigateDisk(appDataPath, false)));
            var localAppDataPath = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppDataPath))
                quickBar.Controls.Add(MakeDiskNavButton("AppData Local", "◈", 116, Color.FromArgb(38, 57, 82), Color.FromArgb(53, 77, 108), () => NavigateDisk(localAppDataPath, false)));
            toolbar.Controls.Add(quickBar);

            diskList.Dock = DockStyle.Fill; diskList.View = View.Details; diskList.FullRowSelect = true; diskList.GridLines = false; diskList.HideSelection = false;
            diskList.BackColor = Color.FromArgb(21, 29, 43); diskList.ForeColor = Color.FromArgb(232, 239, 249); diskList.BorderStyle = BorderStyle.None;
            diskList.Font = new Font("Segoe UI", 9.7f); diskList.HeaderStyle = ColumnHeaderStyle.Nonclickable; diskList.OwnerDraw = true;
            diskList.OwnerDraw = true;
            diskList.DrawColumnHeader += (_, e) =>
            {
                using var headerBrush = new SolidBrush(Color.FromArgb(31, 43, 62));
                e.Graphics.FillRectangle(headerBrush, e.Bounds);
                using var linePen = new Pen(Color.FromArgb(48, 65, 88));
                e.Graphics.DrawLine(linePen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                using var headerFont = new Font("Segoe UI", 8.7f, FontStyle.Bold);
                var headerBounds = Rectangle.Inflate(e.Bounds, e.ColumnIndex == 0 ? -16 : -10, 0);
                var headerFlags = e.ColumnIndex == 0
                    ? TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis
                    : TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis;
                TextRenderer.DrawText(e.Graphics, e.Header?.Text ?? string.Empty, headerFont,
                    headerBounds, Color.FromArgb(190, 207, 228), headerFlags);
            };
            diskList.DrawItem += (_, e) => { /* Subitems paint the complete row for consistent alternating surfaces. */ };
            diskList.DrawSubItem += (_, e) =>
            {
                bool selected = e.Item?.Selected == true;
                Color rowColor = selected ? Color.FromArgb(48, 73, 104) : (e.ItemIndex % 2 == 0 ? Color.FromArgb(25, 34, 49) : Color.FromArgb(22, 30, 44));
                using var rowBrush = new SolidBrush(rowColor);
                e.Graphics.FillRectangle(rowBrush, e.Bounds);
                if (e.ColumnIndex == 0)
                {
                    string kind = e.Item?.SubItems.Count > 1 ? e.Item.SubItems[1].Text : "";
                    bool drive = kind.Contains("диск", StringComparison.OrdinalIgnoreCase) || kind.Contains("fixed", StringComparison.OrdinalIgnoreCase) || kind.Contains("removable", StringComparison.OrdinalIgnoreCase);
                    bool folder = kind.Contains("пап", StringComparison.OrdinalIgnoreCase) || kind.Contains("directory", StringComparison.OrdinalIgnoreCase);
                    bool up = (e.SubItem?.Text ?? "").StartsWith("..", StringComparison.Ordinal);
                    Color badge = drive ? Color.FromArgb(37, 76, 105) : folder ? Color.FromArgb(67, 67, 105) : Color.FromArgb(47, 62, 82);
                    if (selected) badge = Color.FromArgb(67, 103, 140);
                    var badgeRect = new Rectangle(e.Bounds.Left + 12, e.Bounds.Top + 8, 31, Math.Max(24, e.Bounds.Height - 16));
                    using (var badgeBrush = new SolidBrush(badge))
                    using (var badgePath = new GraphicsPath())
                    {
                        int radius = 8, diameter = radius * 2;
                        badgePath.AddArc(badgeRect.Left, badgeRect.Top, diameter, diameter, 180, 90);
                        badgePath.AddArc(badgeRect.Right - diameter, badgeRect.Top, diameter, diameter, 270, 90);
                        badgePath.AddArc(badgeRect.Right - diameter, badgeRect.Bottom - diameter, diameter, diameter, 0, 90);
                        badgePath.AddArc(badgeRect.Left, badgeRect.Bottom - diameter, diameter, diameter, 90, 90);
                        badgePath.CloseFigure(); e.Graphics.FillPath(badgeBrush, badgePath);
                    }
                    string symbol = up ? "↑" : drive ? "▣" : folder ? "▰" : "▤";
                    TextRenderer.DrawText(e.Graphics, symbol, new Font("Segoe UI Symbol", 12f, FontStyle.Bold), badgeRect, Color.FromArgb(214, 231, 249), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                }
                using var separatorPen = new Pen(Color.FromArgb(39, 50, 66));
                e.Graphics.DrawLine(separatorPen, e.Bounds.Left + 10, e.Bounds.Bottom - 1, e.Bounds.Right - 10, e.Bounds.Bottom - 1);
                var textBounds = Rectangle.Inflate(e.Bounds, -13, 0);
                TextFormatFlags cellFlags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix;
                if (e.ColumnIndex == 0) { textBounds.X += 39; cellFlags |= TextFormatFlags.Left; }
                else if (e.ColumnIndex == 1 || e.ColumnIndex == 3) cellFlags |= TextFormatFlags.HorizontalCenter;
                else cellFlags |= TextFormatFlags.Right;
                TextRenderer.DrawText(e.Graphics, e.SubItem?.Text ?? string.Empty, diskList.Font, textBounds,
                    selected ? Color.White : (e.ColumnIndex == 1 ? Color.FromArgb(174, 195, 220) : Color.FromArgb(225, 233, 243)), cellFlags);
            };
            diskList.Columns.Clear();
            diskList.Columns.Add("Имя файла или папки", 300);
            diskList.Columns.Add("Тип", 130);
            diskList.Columns.Add("Размер / свободно", 210);
            diskList.Columns.Add("Дата изменения", 165);
            var rowSpacer = new ImageList { ImageSize = new Size(1, 50), ColorDepth = ColorDepth.Depth32Bit };
            rowSpacer.Images.Add(new Bitmap(1, 50)); diskList.SmallImageList = rowSpacer;
            void LayoutDiskColumns()
            {
                if (diskList.Columns.Count != 4 || diskList.ClientSize.Width <= 0) return;
                // The custom purple scrollbar sits beside the ListView, outside its client area.
                int available = Math.Max(260, diskList.ClientSize.Width - 4);
                int c0 = (int)(available * .43);
                int c1 = (int)(available * .15);
                int c2 = (int)(available * .21);
                int c3 = Math.Max(80, available - c0 - c1 - c2);
                diskList.Columns[0].Width = c0;
                diskList.Columns[1].Width = c1;
                diskList.Columns[2].Width = c2;
                diskList.Columns[3].Width = c3;
            }
            diskList.Resize += (_, _) => LayoutDiskColumns();
            diskList.HandleCreated += (_, _) => LayoutDiskColumns();
            // Fine-grained eased wheel scrolling for the Disk ListView.
            // Small pixel steps and a slower easing curve avoid row-like jumps,
            // while LVM_SCROLL keeps the native list and purple thumb synchronized.
            double pendingDiskWheelPixels = 0;
            const int LVM_SCROLL = 0x1014;
            var diskWheelTimer = new System.Windows.Forms.Timer { Interval = 10 };
            diskWheelTimer.Tick += (_, _) =>
            {
                if (diskList.IsDisposed || !diskList.IsHandleCreated)
                {
                    pendingDiskWheelPixels = 0;
                    diskWheelTimer.Stop();
                    return;
                }
                if (Math.Abs(pendingDiskWheelPixels) < 0.75)
                {
                    pendingDiskWheelPixels = 0;
                    diskWheelTimer.Stop();
                    return;
                }

                // Move a small fraction of the remaining distance each tick.
                // The 8px cap keeps motion detailed even after a large wheel turn.
                int step = (int)Math.Round(pendingDiskWheelPixels * 0.16);
                if (step == 0) step = Math.Sign(pendingDiskWheelPixels);
                step = Math.Clamp(step, -8, 8);
                SendMessage(diskList.Handle, LVM_SCROLL, IntPtr.Zero, (IntPtr)step);
                pendingDiskWheelPixels -= step;
            };
            diskList.MouseWheel += (_, e) =>
            {
                if (diskList.Items.Count == 0 || e.Delta == 0) return;
                double wheelNotches = e.Delta / (double)System.Windows.Forms.SystemInformation.MouseWheelScrollDelta;
                // Preserve high-resolution wheel deltas from precision touchpads.
                pendingDiskWheelPixels = Math.Clamp(pendingDiskWheelPixels - wheelNotches * 120.0, -2400.0, 2400.0);
                if (!diskWheelTimer.Enabled) diskWheelTimer.Start();
            };
            diskList.Disposed += (_, _) => diskWheelTimer.Dispose();
            LayoutDiskColumns();
            diskList.DoubleClick += (_, _) => { if (diskList.SelectedItems.Count > 0) NavigateDisk(diskList.SelectedItems[0].Tag?.ToString() ?? "", false); };
            diskList.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Back) { NavigateDisk("..", true); e.Handled = true; }
                else if (e.KeyCode == Keys.Enter && diskList.SelectedItems.Count > 0)
                { NavigateDisk(diskList.SelectedItems[0].Tag?.ToString() ?? "", false); e.Handled = true; }
            };
            var diskTableSurface = new GradientSurfacePanel
            {
                Dock = DockStyle.Fill, CornerRadius = 18,
                // Refined neutral graphite surface, scoped to the Disk page only.
                GradientStart = Color.FromArgb(22, 29, 41), GradientEnd = Color.FromArgb(18, 25, 36),
                Accent = Color.FromArgb(76, 91, 112), HideOuterEdge = false, Padding = new Padding(11), Margin = new Padding(0, 7, 0, 0)
            };
            var diskScrollHost = CreateBoundaryScrollHost(diskList,
                () => Math.Max(0, diskList.Items.Count - Math.Max(1, (diskList.ClientSize.Height - 28) / 50)),
                () => { try { return diskList.Items.Count > 0 ? Math.Max(0, diskList.TopItem?.Index ?? 0) : 0; } catch { return 0; } },
                value =>
                {
                    try
                    {
                        if (diskList.Items.Count > 0)
                            diskList.TopItem = diskList.Items[Math.Clamp(value, 0, diskList.Items.Count - 1)];
                    }
                    catch { }
                },
                Color.FromArgb(22, 29, 41));
            diskTableSurface.Controls.Add(diskScrollHost);
            browser.Controls.Add(diskTableSurface); browser.Controls.Add(toolbar);
            layout.Controls.Add(browser, 0, 2);
            _ = PopulateDiskListAsync();
        }
        else if (page == "Идеи и вопросы")
        {
            var feedback = new GradientSurfacePanel
            {
                Dock = DockStyle.Fill, CornerRadius = 16, Padding = new Padding(22),
                GradientStart = Color.FromArgb(29, 42, 61), GradientEnd = Color.FromArgb(20, 28, 42),
                Accent = Color.FromArgb(111, 151, 235)
            };
            var prompt = new Label
            {
                Text = "Что хотелось бы изменить или добавить?",
                Dock = DockStyle.Top, Height = 30, ForeColor = Color.FromArgb(225, 233, 245),
                Font = new Font("Segoe UI", 11, FontStyle.Bold)
            };
            var hint = new Label
            {
                Text = "Опишите идею, проблему или пожелание. Например: новый показатель, улучшение вкладки или ошибка в интерфейсе.",
                Dock = DockStyle.Top, Height = 48, ForeColor = Color.FromArgb(145, 163, 188),
                Font = new Font("Segoe UI", 9.2f)
            };
            var suggestion = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true, AcceptsTab = true,
                ScrollBars = ScrollBars.Vertical, BackColor = Color.FromArgb(14, 21, 33),
                ForeColor = Color.FromArgb(235, 240, 248), BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Segoe UI", 10), PlaceholderText = "Ваш вопрос, предложение или описание ошибки..."
            };
            var actions = new Panel { Dock = DockStyle.Bottom, Height = 54, Padding = new Padding(0, 10, 0, 0) };
            var copy = new SoftButton
            {
                Text = "Скопировать сообщение", Width = 205, Height = 38, Dock = DockStyle.Left,
                CornerRadius = 10, BackColor = Color.FromArgb(56, 76, 112),
                ForeColor = Color.White, Font = new Font("Segoe UI", 9, FontStyle.Bold),
                Cursor = Cursors.Hand, FlatStyle = FlatStyle.Flat
            };
            copy.FlatAppearance.BorderSize = 0;
            var feedbackStatus = new Label
            {
                Text = "", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(14, 0, 0, 0), ForeColor = Color.FromArgb(112, 218, 169),
                Font = new Font("Segoe UI", 9)
            };
            copy.Click += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(suggestion.Text))
                {
                    feedbackStatus.ForeColor = Color.FromArgb(235, 180, 110);
                    feedbackStatus.Text = "Сначала напишите сообщение.";
                    return;
                }
                try
                {
                    Clipboard.SetText(suggestion.Text.Trim());
                    feedbackStatus.ForeColor = Color.FromArgb(112, 218, 169);
                    feedbackStatus.Text = "Скопировано. Теперь можно отправить текст в чат поддержки.";
                }
                catch
                {
                    feedbackStatus.ForeColor = Color.Salmon;
                    feedbackStatus.Text = "Не удалось скопировать текст. Попробуйте ещё раз.";
                }
            };
            actions.Controls.Add(feedbackStatus);
            actions.Controls.Add(copy);
            feedback.Controls.Add(suggestion);
            feedback.Controls.Add(actions);
            feedback.Controls.Add(hint);
            feedback.Controls.Add(prompt);
            layout.Controls.Add(feedback, 0, 2);
        }
        else if (page == "Параметры экрана")
        {
            // Keep the area behind the display controls neutral, matching the main
            // application background; the monitor cards retain their own styling.
            Color displayBackground = Color.FromArgb(19, 24, 34);
            var displayRoot = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
                BackColor = displayBackground, Margin = Padding.Empty, Padding = Padding.Empty
            };
            displayRoot.RowStyles.Add(new RowStyle(SizeType.Absolute, 52));
            displayRoot.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var displayToolbar = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill, BackColor = displayBackground, WrapContents = false,
                FlowDirection = FlowDirection.LeftToRight, AutoScroll = false,
                Padding = new Padding(0, 2, 0, 0), Margin = Padding.Empty,
                BorderStyle = BorderStyle.None
            };
            var displayList = new Panel
            {
                Dock = DockStyle.Fill, AutoScroll = true, BackColor = displayBackground,
                Padding = new Padding(2, 2, 12, 12), Margin = Padding.Empty
            };
            DisplayActionButton MakeDisplayAction(string caption, string icon, int width, Color fill, Action action)
            {
                var button = new DisplayActionButton
                {
                    Text = caption, IconGlyph = icon, Width = width, Height = 36,
                    Font = new Font("Segoe UI", 8.2f, FontStyle.Bold),
                    ForeColor = Color.FromArgb(238, 245, 255), BackColor = fill,
                    Cursor = Cursors.Hand, Margin = new Padding(0, 0, 7, 0), TabStop = false
                };
                button.Click += (_, _) => action();
                return button;
            }
            displayToolbar.Controls.Add(MakeDisplayAction("Обновить", "↻", 116, Color.FromArgb(43, 68, 96), () => PopulateDisplayCards(displayList)));
            displayToolbar.Controls.Add(MakeDisplayAction("Настройки экрана", "▢", 148, Color.FromArgb(43, 76, 91), () => OpenDisplayTool("ms-settings:display")));
            displayToolbar.Controls.Add(MakeDisplayAction("Частота и режим", "◷", 145, Color.FromArgb(55, 66, 105), () => OpenDisplayTool("ms-settings:display-advanced")));
            displayToolbar.Controls.Add(MakeDisplayAction("Ночной свет", "☼", 120, Color.FromArgb(92, 72, 75), () => OpenDisplayTool("ms-settings:nightlight")));
            displayToolbar.Controls.Add(MakeDisplayAction("Управление цветом", "◉", 150, Color.FromArgb(76, 62, 105), () => OpenDisplayTool("colorcpl.exe", true)));
            displayToolbar.Controls.Add(MakeDisplayAction("Калибровка цвета", "✧", 148, Color.FromArgb(54, 83, 91), () => OpenDisplayTool("dccw.exe", true)));
            displayRoot.Controls.Add(displayToolbar, 0, 0);

            displayRoot.Controls.Add(displayList, 0, 1);
            layout.Controls.Add(displayRoot, 0, 2);
            PopulateDisplayCards(displayList);
        }
        else if (page == "RAM")
        {
            var detail = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(19, 24, 34), Padding = new Padding(22) };
            var caption = new Label { Text = "ИСПОЛЬЗОВАНИЕ ПАМЯТИ", ForeColor = Color.FromArgb(135, 151, 174), Font = new Font("Segoe UI", 9, FontStyle.Bold), Dock = DockStyle.Top, Height = 30 };
            var ramContent = new Panel { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Color.FromArgb(19, 24, 34) };
            diskDetails.Dock = DockStyle.None; diskDetails.Size = new Size(900, 420); diskDetails.Font = new Font("Segoe UI", 10.5f, FontStyle.Regular);
            diskDetails.ForeColor = Color.White; diskDetails.Text = "Данные обновляются..."; diskDetails.Location = new Point(0, 8);
            ramContent.Controls.Add(diskDetails);
            var ramScrollHost = CreateBoundaryScrollHost(ramContent,
                () => Math.Max(0, ramContent.DisplayRectangle.Height - ramContent.ClientSize.Height),
                () => Math.Max(0, -ramContent.AutoScrollPosition.Y),
                value => ramContent.AutoScrollPosition = new Point(Math.Max(0, -ramContent.AutoScrollPosition.X), value));
            // RAM details are wider than the viewport, so provide a matching
            // custom horizontal scrollbar and cover the native Windows gutter.
            var ramHorizontalBar = new BoundaryHorizontalScrollBar(
                () => Math.Max(0, ramContent.DisplayRectangle.Width - ramContent.ClientSize.Width),
                () => Math.Max(0, -ramContent.AutoScrollPosition.X),
                value => ramContent.AutoScrollPosition = new Point(value, Math.Max(0, -ramContent.AutoScrollPosition.Y)))
            {
                Dock = DockStyle.Bottom, Height = 22, BackColor = detail.BackColor
            };
            ramScrollHost.Controls.Add(ramHorizontalBar);
            ramHorizontalBar.BringToFront();
            detail.Controls.Add(ramScrollHost); detail.Controls.Add(caption); layout.Controls.Add(detail, 0, 2);
        }
        else if (page == "CPU")
        {
            var cpuLayout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, BackColor = BackColor };
            cpuLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 58));
            cpuLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 42));
            trend.Dock = DockStyle.Fill;
            cpuLayout.Controls.Add(trend, 0, 0);
            var dataPanel = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(19, 24, 34), Padding = new Padding(12, 10, 12, 12) };
            var label = new Label { Text = "ТЕКУЩИЕ ПОКАЗАТЕЛИ ПРОЦЕССОРА", Dock = DockStyle.Top, Height = 38, ForeColor = Color.FromArgb(164, 181, 204), Font = new Font("Segoe UI", 9.1f, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(4, 0, 0, 0) };
            dataPanel.Controls.Add(label);
            ConfigureGrid();
            grid.Dock = DockStyle.Fill;
            grid.ScrollBars = ScrollBars.Horizontal;
            var gridScrollHost = CreateBoundaryScrollHost(grid,
                () => { try { return Math.Max(0, grid.Rows.Count - Math.Max(1, grid.DisplayedRowCount(false))); } catch { return 0; } },
                () => { try { return Math.Max(0, grid.FirstDisplayedScrollingRowIndex); } catch { return 0; } },
                value => { try { int max = Math.Max(0, grid.Rows.Count - Math.Max(1, grid.DisplayedRowCount(false))); if (grid.Rows.Count > 0) grid.FirstDisplayedScrollingRowIndex = Math.Clamp(value, 0, max); } catch { } });
            dataPanel.Controls.Add(gridScrollHost);
            cpuLayout.Controls.Add(dataPanel, 0, 1);
            layout.Controls.Add(cpuLayout, 0, 2);
        }
        else
        {
            var dataPanel = new Panel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(19, 24, 34), Padding = new Padding(12, 10, 12, 12) };
            var label = new Label { Text = page == "Все датчики" ? "ТЕКУЩИЕ ПОКАЗАТЕЛИ" : "ДАТЧИКИ ВЫБРАННОГО УСТРОЙСТВА", Dock = DockStyle.Top, Height = 38, ForeColor = Color.FromArgb(164, 181, 204), Font = new Font("Segoe UI", 9.1f, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(4, 0, 0, 0) };
            dataPanel.Controls.Add(label);
            ConfigureGrid();
            grid.Dock = DockStyle.Fill;
            grid.ScrollBars = ScrollBars.Horizontal;
            if (page == "Все датчики")
            {
                var gridScrollHost = CreateBoundaryScrollHost(grid,
                    () => { try { return Math.Max(0, grid.Rows.Count - Math.Max(1, grid.DisplayedRowCount(false))); } catch { return 0; } },
                    () => { try { return Math.Max(0, grid.FirstDisplayedScrollingRowIndex); } catch { return 0; } },
                    value => { try { int max = Math.Max(0, grid.Rows.Count - Math.Max(1, grid.DisplayedRowCount(false))); if (grid.Rows.Count > 0) grid.FirstDisplayedScrollingRowIndex = Math.Clamp(value, 0, max); } catch { } },
                    dataPanel.BackColor, topInset: 40, bottomInset: 24);
                EnableGridMouseWheelVerticalScroll(grid);
                dataPanel.Controls.Add(gridScrollHost);
            }
            else if (page == "GPU")
            {
                // Keep the GPU-specific horizontal scrolling and column sizing;
                // the visual style is shared with CPU and the all-sensors page.
                grid.ScrollBars = ScrollBars.None;
                grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
                if (grid.Columns.Count >= 4)
                {
                    grid.Columns[0].Width = 280;
                    grid.Columns[1].Width = 300;
                    grid.Columns[2].Width = 180;
                    grid.Columns[3].Width = 150;
                }

                var gpuScrollHost = CreateBoundaryScrollHost(grid,
                    () => { try { return Math.Max(0, grid.Rows.Count - Math.Max(1, grid.DisplayedRowCount(false))); } catch { return 0; } },
                    () => { try { return Math.Max(0, grid.FirstDisplayedScrollingRowIndex); } catch { return 0; } },
                    value => { try { int max = Math.Max(0, grid.Rows.Count - Math.Max(1, grid.DisplayedRowCount(false))); if (grid.Rows.Count > 0) grid.FirstDisplayedScrollingRowIndex = Math.Clamp(value, 0, max); } catch { } },
                    dataPanel.BackColor, topInset: 40, bottomInset: 42);
                EnableGridMouseWheelVerticalScroll(grid);
                var gpuHorizontalBar = new BoundaryHorizontalScrollBar(
                    () => Math.Max(0, grid.Columns.Cast<DataGridViewColumn>().Where(c => c.Visible).Sum(c => c.Width) - grid.ClientSize.Width),
                    () => Math.Max(0, grid.HorizontalScrollingOffset),
                    value => { try { grid.HorizontalScrollingOffset = Math.Max(0, value); } catch { } })
                {
                    Dock = DockStyle.Bottom, Height = 22, BackColor = dataPanel.BackColor
                };
                gpuScrollHost.Controls.Add(gpuHorizontalBar);
                gpuHorizontalBar.BringToFront();
                dataPanel.Controls.Add(gpuScrollHost);
            }
            else dataPanel.Controls.Add(grid);
            layout.Controls.Add(dataPanel, 0, 2);
        }

        pageHost.ResumeLayout();
        RenderRows();
    }

    private static Panel CreateBoundaryScrollHost(Control scrollable, Func<int> getMaximum, Func<int> getValue, Action<int> setValue, Color? gutterColor = null, int topInset = 32, int bottomInset = 16)
    {
        // The all-sensors page uses the surrounding panel colour for the scrollbar gutters,
        // so the narrow side recesses blend into the panel instead of exposing a contrasting strip.
        Color surfaceColor = gutterColor ?? scrollable.BackColor;
        var host = new Panel { Dock = DockStyle.Fill, BackColor = surfaceColor, Margin = Padding.Empty, Padding = Padding.Empty };
        scrollable.Dock = DockStyle.Fill;
        host.Controls.Add(scrollable);
        var bar = new BoundaryScrollBar(getMaximum, getValue, setValue, topInset, bottomInset)
        {
            // Cover the native AutoScroll gutter completely so no thin white
            // strip can peek out beside the custom rounded scrollbar.
            Dock = DockStyle.Right, Width = 22, BackColor = surfaceColor
        };
        host.Controls.Add(bar);
        bar.BringToFront();
        return host;
    }

    private static void EnableGridMouseWheelVerticalScroll(DataGridView sensorGrid)
    {
        // Keep the sensor table anchored while the wheel moves its own rows.
        sensorGrid.MouseEnter += (_, _) => sensorGrid.Focus();
        sensorGrid.MouseWheel += (_, e) =>
        {
            if (sensorGrid.Rows.Count == 0) return;
            int notches = e.Delta / System.Windows.Forms.SystemInformation.MouseWheelScrollDelta;
            if (notches == 0) return;
            int visibleRows;
            try { visibleRows = Math.Max(1, sensorGrid.DisplayedRowCount(false)); }
            catch { visibleRows = 6; }
            int current;
            try { current = Math.Max(0, sensorGrid.FirstDisplayedScrollingRowIndex); }
            catch { current = 0; }
            int maximum = Math.Max(0, sensorGrid.Rows.Count - visibleRows);
            try { sensorGrid.FirstDisplayedScrollingRowIndex = Math.Clamp(current - notches * 3, 0, maximum); }
            catch { }
        };
    }

    private static void OpenDisplayTool(string target, bool executable = false)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Не удалось открыть инструмент Windows.\n{ex.Message}", "NOVA PC Monitor", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private static async void PopulateDisplayCards(Panel host)
    {
        if (host == null || host.IsDisposed || host.Disposing) return;

        // Show the page immediately; hardware/ICC queries run away from the UI thread.
        var screens = Screen.AllScreens.OrderByDescending(x => x.Primary).ToList();
        // Replace the page with one stable graphite loading surface. The cards are
        // created only after every monitor query has completed, avoiding partial paints.
        var loading = new ScreenLoadingPanel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(19, 24, 34),
            Message = "Загружаем параметры экрана…"
        };
        host.SuspendLayout();
        host.BackColor = Color.FromArgb(19, 24, 34);
        host.Controls.Clear();
        host.Controls.Add(loading);
        host.ResumeLayout(true);

        List<(int Scale, uint? RefreshRate, int? ColorDepth, string ColorDetails)> displayInfo;
        try
        {
            displayInfo = await Task.Run(() => screens.Select(screen =>
            {
                int scale = 100;
                try
                {
                    var center = new Point(screen.Bounds.Left + screen.Bounds.Width / 2, screen.Bounds.Top + screen.Bounds.Height / 2);
                    IntPtr monitor = MonitorFromPoint(center, 2);
                    if (monitor != IntPtr.Zero && GetDpiForMonitor(monitor, 0, out uint dpiX, out _) == 0 && dpiX > 0)
                        scale = (int)Math.Round(dpiX * 100.0 / 96.0);
                }
                catch { }

                uint? refreshRate = null;
                int? colorDepth = null;
                string iccProfile = "";
                try { uint hz = GetRefreshRate(screen.DeviceName); if (hz > 1) refreshRate = hz; } catch { }
                try { int depth = GetDisplayColorDepth(); if (depth > 0) colorDepth = depth; } catch { }
                try { iccProfile = GetColorProfile(screen.DeviceName); } catch { }
                return (Scale: scale, RefreshRate: refreshRate, ColorDepth: colorDepth, ColorDetails: BuildColorProfileDetails(iccProfile));
            }).ToList());
        }
        catch (Exception ex)
        {
            if (!host.IsDisposed && !host.Disposing && host.IsHandleCreated)
                loading.Message = "Не удалось загрузить параметры экрана. Нажмите «Обновить».";
            Debug.WriteLine($"Display settings load failed: {ex}");
            return;
        }

        if (host.IsDisposed || host.Disposing || !host.IsHandleCreated) return;

        Color displaySurface = Color.FromArgb(32, 45, 66);
        host.SuspendLayout();
        host.Controls.Clear();
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, BackColor = Color.Transparent, Margin = Padding.Empty,
            Padding = Padding.Empty, GrowStyle = TableLayoutPanelGrowStyle.AddRows,
            Width = Math.Max(720, host.ClientSize.Width - 20)
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        host.Controls.Add(grid);

        int cardWidth = Math.Max(360, (host.ClientSize.Width - 48) / 2);
        if (host.Tag is EventHandler oldResize) host.Resize -= oldResize;
        EventHandler resizeGrid = (_, _) =>
        {
            grid.Width = Math.Max(720, host.ClientSize.Width - 20);
            foreach (Control c in grid.Controls) c.Width = Math.Max(360, (host.ClientSize.Width - 48) / 2);
        };
        host.Tag = resizeGrid;
        host.Resize += resizeGrid;

        if (screens.Count == 0)
        {
            grid.Controls.Add(CreateDisplayPlaceholder(cardWidth, "ДИСПЛЕИ НЕ ОБНАРУЖЕНЫ", "Нет данных о подключённых мониторах."), 0, 0);
            host.ResumeLayout(true);
            return;
        }

        // The primary display is always placed in the left column and the secondary one to its right.
        var visibleScreens = screens.Take(2).ToList();
        for (int i = 0; i < visibleScreens.Count; i++)
        {
            var screen = visibleScreens[i];
            var info = displayInfo[i];
            int scale = info.Scale;
            uint? refreshRate = info.RefreshRate;
            int? colorDepth = info.ColorDepth;
            string colorDetails = info.ColorDetails;

            Color accent = screen.Primary ? Color.FromArgb(91, 177, 255) : Color.FromArgb(151, 133, 244);
            var card = new GradientSurfacePanel
            {
                Width = cardWidth, Height = 500, Dock = DockStyle.Fill,
                Margin = new Padding(0, 0, 14, 16), Padding = new Padding(16),
                CornerRadius = 18, GradientStart = displaySurface,
                GradientEnd = displaySurface, Accent = accent, HideOuterEdge = true,
                BackColor = displaySurface, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };

            var content = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
                BackColor = Color.Transparent, Margin = Padding.Empty, Padding = Padding.Empty
            };
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 82));
            content.RowStyles.Add(new RowStyle(SizeType.Absolute, 112));
            content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var top = new Panel { Dock = DockStyle.Fill, BackColor = Color.Transparent };
            var title = new Label
            {
                Text = (screen.Primary ? "●  ОСНОВНОЙ ДИСПЛЕЙ" : "○  ДОПОЛНИТЕЛЬНЫЙ ДИСПЛЕЙ"),
                Dock = DockStyle.Left, Width = 230, AutoEllipsis = true,
                ForeColor = Color.White, Font = new Font("Segoe UI", 9.5f, FontStyle.Bold),
                BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleLeft
            };
            var device = new Label
            {
                Text = screen.DeviceName, Dock = DockStyle.Right, Width = Math.Max(100, cardWidth - 270), AutoEllipsis = true,
                ForeColor = Color.FromArgb(137, 159, 190), Font = new Font("Segoe UI", 8.5f),
                BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleRight
            };
            top.Controls.Add(device); top.Controls.Add(title);
            content.Controls.Add(top, 0, 0);

            var resolutionPanel = new GradientSurfacePanel { Dock = DockStyle.Fill, CornerRadius = 14, GradientStart = Color.FromArgb(38, 58, 83), GradientEnd = Color.FromArgb(31, 44, 64), Accent = accent, HideOuterEdge = true, Padding = new Padding(14, 8, 14, 6), Margin = new Padding(0, 2, 0, 8) };
            resolutionPanel.Controls.Add(new Label { Text = "ТЕКУЩЕЕ РАЗРЕШЕНИЕ", Dock = DockStyle.Top, Height = 20, ForeColor = Color.FromArgb(143, 166, 196), Font = new Font("Segoe UI", 8, FontStyle.Bold), BackColor = Color.Transparent });
            resolutionPanel.Controls.Add(new Label { Text = $"{screen.Bounds.Width}  ×  {screen.Bounds.Height}", Dock = DockStyle.Fill, ForeColor = Color.White, Font = new Font("Segoe UI", 21, FontStyle.Bold), BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleLeft });
            content.Controls.Add(resolutionPanel, 0, 1);

            var metrics = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, BackColor = Color.Transparent, Margin = new Padding(0, 0, 0, 8) };
            for (int m = 0; m < 4; m++) metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
            void Metric(int column, string caption, string value, Color valueColor)
            {
                var tile = new GradientSurfacePanel { Dock = DockStyle.Fill, CornerRadius = 12, GradientStart = Color.FromArgb(35, 48, 69), GradientEnd = Color.FromArgb(29, 39, 56), Accent = valueColor, HideOuterEdge = true, Margin = new Padding(column == 0 ? 2 : 0, 0, 6, 0), Padding = new Padding(7, 7, 3, 4) };
                tile.Controls.Add(new Label { Text = caption, Dock = DockStyle.Top, Height = 24, ForeColor = Color.FromArgb(137, 157, 184), Font = new Font("Segoe UI", 7.5f, FontStyle.Bold), BackColor = Color.Transparent, AutoEllipsis = true });
                tile.Controls.Add(new Label { Text = value, Dock = DockStyle.Fill, ForeColor = valueColor, Font = new Font("Segoe UI", 14, FontStyle.Bold), BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true });
                metrics.Controls.Add(tile, column, 0);
            }
            Metric(0, "ЧАСТОТА", refreshRate.HasValue ? $"{refreshRate.Value} Гц" : "—", accent);
            Metric(1, "МАСШТАБ", $"{scale}%", Color.FromArgb(110, 211, 190));
            Metric(2, "ЦВЕТ", colorDepth.HasValue ? $"{colorDepth.Value} бит" : "—", Color.FromArgb(196, 160, 255));
            Metric(3, "ОРИЕНТАЦИЯ", screen.Bounds.Height >= screen.Bounds.Width ? "Портрет" : "Альбом", Color.FromArgb(236, 190, 117));
            content.Controls.Add(metrics, 0, 2);

            var colorPanel = new GradientSurfacePanel
            {
                Dock = DockStyle.Fill, CornerRadius = 16,
                GradientStart = Color.FromArgb(33, 43, 65), GradientEnd = Color.FromArgb(25, 34, 49),
                Accent = Color.FromArgb(174, 139, 255), HideOuterEdge = true,
                BackColor = Color.FromArgb(25, 34, 49), Padding = new Padding(14, 10, 12, 10)
            };
            colorPanel.Controls.Add(new Label { Text = "ЦВЕТОВОЙ ПРОФИЛЬ И КОРРЕКЦИЯ", Dock = DockStyle.Top, Height = 30, ForeColor = Color.FromArgb(164, 184, 213), Font = new Font("Segoe UI", 9.5f, FontStyle.Bold), BackColor = Color.Transparent });
            var colorScroll = new ColorProfileScrollPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, Padding = new Padding(0, 4, 14, 4) };
            var colorText = new Label
            {
                Text = colorDetails, AutoSize = true,
                ForeColor = Color.FromArgb(230, 236, 247), Font = new Font("Segoe UI", 10.5f),
                BackColor = Color.Transparent, Padding = new Padding(0, 2, 8, 10)
            };
            colorScroll.SetContent(colorText);
            colorPanel.Controls.Add(colorScroll);
            content.Controls.Add(colorPanel, 0, 3);

            card.Controls.Add(content);
            grid.Controls.Add(card, i % 2, i / 2);
        }

        if (visibleScreens.Count == 1)
        {
            var noSecondary = CreateDisplayPlaceholder(cardWidth, "ДОПОЛНИТЕЛЬНЫЙ ДИСПЛЕЙ", "Нет данных — дополнительный монитор не обнаружен.");
            noSecondary.Dock = DockStyle.Fill;
            grid.Controls.Add(noSecondary, 1, 0);
        }

        host.ResumeLayout(true);
        resizeGrid(host, EventArgs.Empty);
    }

    private static Control CreateDisplayPlaceholder(int width, string titleText, string details)
    {
        var placeholder = new GradientSurfacePanel
        {
            Width = width, Height = 500, Margin = new Padding(0, 0, 14, 16), Padding = new Padding(20),
            CornerRadius = 18, GradientStart = Color.FromArgb(32, 45, 66), GradientEnd = Color.FromArgb(32, 45, 66),
            Accent = Color.FromArgb(105, 121, 150), HideOuterEdge = true, BackColor = Color.FromArgb(32, 45, 66)
        };
        placeholder.Dock = DockStyle.Fill;
        placeholder.Controls.Add(new Label { Text = titleText, Dock = DockStyle.Top, Height = 42, ForeColor = Color.FromArgb(183, 197, 218), Font = new Font("Segoe UI", 10, FontStyle.Bold), BackColor = Color.Transparent });
        placeholder.Controls.Add(new Label { Text = details, Dock = DockStyle.Fill, ForeColor = Color.FromArgb(139, 155, 179), Font = new Font("Segoe UI", 11), BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleCenter });
        return placeholder;
    }

    [DllImport("Shcore.dll", EntryPoint = "GetDpiForMonitor", PreserveSig = true)]
    private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr MonitorFromPoint(Point pt, uint dwFlags);

    private void AddPageCards(FlowLayoutPanel host, string page)
    {
        void card(string key, string title, string initialValue, string icon)
        {
            Color accent = title.Contains("CPU", StringComparison.OrdinalIgnoreCase) ? Color.FromArgb(78, 177, 232) :
                           title.Contains("GPU", StringComparison.OrdinalIgnoreCase) ? Color.FromArgb(151, 133, 244) :
                           title.Contains("RAM", StringComparison.OrdinalIgnoreCase) ? Color.FromArgb(74, 199, 177) :
                           title.Contains("Накопители", StringComparison.OrdinalIgnoreCase) ? Color.FromArgb(91, 157, 238) :
                           Color.FromArgb(111, 177, 222);

            // Keep the metric content on one continuous card surface so there is no
            // separate grey inset behind the values.
            var panel = new GradientSurfacePanel
            {
                Height = page == "Все датчики" ? 104 : 126,
                Width = page == "Все датчики" ? Math.Max(340, host.ClientSize.Width - host.Padding.Horizontal - 14) : 340,
                Margin = new Padding(0, 0, 14, 14),
                CornerRadius = 16, GradientStart = Color.FromArgb(31, 40, 56),
                GradientEnd = Color.FromArgb(25, 32, 46), Accent = accent,
                BackColor = Color.FromArgb(27, 35, 49), Padding = new Padding(12)
            };
            var row = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1,
                // Let the card's soft gradient continue behind the icon and metric text;
                // avoid a separate grey rectangle inside the card.
                BackColor = Color.Transparent, Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 66));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            // Keep the original full-height coloured icon tile, but make it a soft vertical pill.
            // Its width stays aligned with the left grid column and its height fills the card.
            var iconTile = new SoftIconTilePanel
            {
                Dock = DockStyle.Fill, Margin = new Padding(0, 0, 12, 0),
                CornerRadius = 33, AccentColor = accent,
                // Transparent corners reveal the same card gradient as the surrounding
                // surface, eliminating the dark fringe without changing the icon itself.
                BackColor = Color.Transparent
            };
            // The symbol itself sits on a soft, rounded colour medallion.
            // Keep the full-height accent tile unchanged; soften only the inner icon.
            iconTile.Controls.Add(new RoundedMetricGlyphPanel
            {
                Dock = DockStyle.Fill, Glyph = icon, AccentColor = accent,
                BackColor = Color.Transparent
            });

            var textStack = new TableLayoutPanel
            {
                Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2,
                BackColor = Color.Transparent, Margin = Padding.Empty,
                Padding = new Padding(0, 7, 0, 4)
            };
            textStack.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
            textStack.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var titleLabel = new Label
            {
                Text = title.ToUpperInvariant(), Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
                ForeColor = Color.FromArgb(160, 176, 198),
                AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft,
                BackColor = Color.Transparent, AutoSize = false
            };
            var valueLabel = new Label
            {
                Text = initialValue, Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 16, FontStyle.Bold),
                ForeColor = Color.White, AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft,
                BackColor = Color.Transparent, AutoSize = false
            };
            textStack.Controls.Add(titleLabel, 0, 0);
            textStack.Controls.Add(valueLabel, 0, 1);
            row.Controls.Add(iconTile, 0, 0);
            row.Controls.Add(textStack, 1, 0);
            panel.Controls.Add(row);
            host.Controls.Add(panel);
            if (page == "Все датчики")
            {
                // Keep the single sensor-status card stretched across the available row,
                // including when the application window is resized.
                host.SizeChanged += (sender, args) =>
                    panel.Width = Math.Max(340, host.ClientSize.Width - host.Padding.Horizontal - 14);
            }

            if (!cardValueLabels.ContainsKey(key)) cardValueLabels[key] = new List<Label>();
            cardValueLabels[key].Add(valueLabel);
        }

        if (page == "Главная" || page == "CPU") { card("cpuTemp", "Температура CPU", cpuTemp.Text, "♨"); card("cpuLoad", "Загрузка CPU", cpuLoad.Text, "▥"); }
        if (page == "Главная" || page == "GPU") { card("gpuTemp", "Температура GPU", gpuTemp.Text, "◈"); card("gpuLoad", "Загрузка GPU", gpuLoad.Text, "▧"); }
        if (page == "Главная" || page == "RAM") { card("ramUsed", "Занято RAM", ramUsed.Text, "▤"); card("ramPercent", "Использование RAM", ramPercent.Text, "◌"); }
        if (page == "Главная" || page == "Диски") card("diskInfo", "Накопители", "См. подробности ниже", "▰");
        if (page == "Главная" || page == "Все датчики") card("status", "Статус датчиков", status.Text, "●");
        UpdateCardValues();
    }

    private void UpdateCardValues()
    {
        SetCardText("cpuTemp", cpuTemp.Text);
        SetCardText("cpuLoad", cpuLoad.Text);
        SetCardText("gpuTemp", gpuTemp.Text);
        SetCardText("gpuLoad", gpuLoad.Text);
        SetCardText("ramUsed", ramUsed.Text);
        SetCardText("ramPercent", ramPercent.Text);
        SetCardText("status", status.Text);
    }

    private void SetCardText(string key, string value)
    {
        if (!cardValueLabels.TryGetValue(key, out var labels)) return;
        foreach (var label in labels) SetLabelText(label, value);
    }

    private void ConfigureGrid()
    {
        // Shared premium sensor-table styling. This changes presentation only:
        // columns, live values, filtering and the existing scroll behaviour stay intact.
        grid.ReadOnly = true;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.AllowUserToResizeRows = false;
        grid.AllowUserToResizeColumns = false;
        grid.RowHeadersVisible = false;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.BackgroundColor = Color.FromArgb(19, 25, 36);
        grid.BorderStyle = BorderStyle.None;
        grid.EnableHeadersVisualStyles = false;
        grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        grid.ColumnHeadersHeight = 46;
        grid.RowTemplate.Height = 44;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;
        grid.GridColor = Color.FromArgb(39, 49, 65);
        grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.None;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.MultiSelect = false;
        grid.RowTemplate.Resizable = DataGridViewTriState.False;
        grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Color.FromArgb(31, 40, 56),
            ForeColor = Color.FromArgb(177, 194, 216),
            Font = new Font("Segoe UI", 8.6f, FontStyle.Bold),
            Alignment = DataGridViewContentAlignment.MiddleLeft,
            Padding = new Padding(14, 0, 10, 0),
            SelectionBackColor = Color.FromArgb(31, 40, 56),
            WrapMode = DataGridViewTriState.False
        };
        grid.DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Color.FromArgb(21, 28, 40),
            ForeColor = Color.FromArgb(225, 233, 244),
            SelectionBackColor = Color.FromArgb(48, 57, 78),
            SelectionForeColor = Color.White,
            Padding = new Padding(14, 5, 10, 5),
            Font = new Font("Segoe UI", 9.4f, FontStyle.Regular),
            Alignment = DataGridViewContentAlignment.MiddleLeft
        };
        grid.AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Color.FromArgb(24, 32, 45),
            ForeColor = Color.FromArgb(225, 233, 244),
            SelectionBackColor = Color.FromArgb(48, 57, 78),
            SelectionForeColor = Color.White,
            Padding = new Padding(14, 5, 10, 5),
            Font = new Font("Segoe UI", 9.4f, FontStyle.Regular)
        };
        if (grid.Columns.Count == 0)
        {
            grid.Columns.Add("device", "УСТРОЙСТВО");
            grid.Columns.Add("sensor", "ДАТЧИК");
            grid.Columns.Add("value", "ЗНАЧЕНИЕ");
            grid.Columns.Add("type", "ТИП");
        }
        if (grid.Columns.Count >= 4)
        {
            grid.Columns[0].FillWeight = 25;
            grid.Columns[1].FillWeight = 34;
            grid.Columns[2].FillWeight = 19;
            grid.Columns[3].FillWeight = 14;
            grid.Columns[2].DefaultCellStyle = new DataGridViewCellStyle
            {
                Font = new Font("Segoe UI", 9.6f, FontStyle.Bold),
                ForeColor = Color.FromArgb(157, 202, 235),
                SelectionForeColor = Color.White,
                SelectionBackColor = Color.FromArgb(48, 57, 78),
                Padding = new Padding(14, 5, 10, 5),
                Alignment = DataGridViewContentAlignment.MiddleLeft
            };
            grid.Columns[3].DefaultCellStyle = new DataGridViewCellStyle
            {
                Font = new Font("Segoe UI", 8.7f, FontStyle.Bold),
                ForeColor = Color.FromArgb(160, 174, 196),
                SelectionForeColor = Color.White,
                SelectionBackColor = Color.FromArgb(48, 57, 78),
                Padding = new Padding(14, 5, 10, 5),
                Alignment = DataGridViewContentAlignment.MiddleLeft
            };
        }
    }

    private void RenderRows()
    {
        if (grid.Parent == null || !grid.Visible || activePage == "Главная" || activePage == "RAM" || activePage == "Диски") return;
        var filtered = latestRows.Where(x => activePage switch
        {
            "CPU" => x.Device.Contains("CPU", StringComparison.OrdinalIgnoreCase) || x.Device.Contains("процессор", StringComparison.OrdinalIgnoreCase),
            "GPU" => x.Device.Contains("GPU", StringComparison.OrdinalIgnoreCase) || x.Device.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || x.Device.Contains("AMD", StringComparison.OrdinalIgnoreCase) || x.Device.Contains("Intel", StringComparison.OrdinalIgnoreCase),
            _ => true
        }).Take(250).ToList();

        // Do not clear and recreate the DataGridView on every sensor tick.
        // Rebuilding rows forces WinForms to recalculate its scroll range and
        // briefly resets the custom purple thumb, which looks like a hitch.
        // Keep existing rows and update only the changing value cells.
        bool sameRows = grid.Rows.Count == filtered.Count;
        if (sameRows)
        {
            for (int i = 0; i < filtered.Count; i++)
            {
                string key = filtered[i].Device + "\u001f" + filtered[i].Name + "\u001f" + filtered[i].Type;
                if (!Equals(grid.Rows[i].Tag, key)) { sameRows = false; break; }
            }
        }

        grid.SuspendLayout();
        try
        {
            if (!sameRows)
            {
                int first = -1;
                try { first = grid.FirstDisplayedScrollingRowIndex; } catch { }
                grid.Rows.Clear();
                foreach (var x in filtered)
                {
                    int row = grid.Rows.Add(x.Device, x.Name, $"{x.Value:0.##} {Unit(x.Type)}", x.Type.ToString());
                    grid.Rows[row].Tag = x.Device + "\u001f" + x.Name + "\u001f" + x.Type;
                }
                if (first >= 0 && first < grid.Rows.Count)
                {
                    try { grid.FirstDisplayedScrollingRowIndex = first; } catch { }
                }
            }
            else
            {
                for (int i = 0; i < filtered.Count; i++)
                {
                    var x = filtered[i];
                    string value = $"{x.Value:0.##} {Unit(x.Type)}";
                    if (!Equals(grid.Rows[i].Cells[2].Value, value))
                        grid.Rows[i].Cells[2].Value = value;
                }
            }
        }
        finally { grid.ResumeLayout(); }
    }

    private Control MakeCard(string heading, Label first, Label second, string firstCaption, string secondCaption)
    {
        var p = CardPanel();
        var h = new Label { Text = heading, ForeColor = Color.FromArgb(147, 164, 188), Font = new Font("Segoe UI", 9, FontStyle.Bold), Location = new Point(18, 14), AutoSize = true };
        first.Location = new Point(18, 48); second.Location = new Point(250, 48);
        var c1 = new Label { Text = firstCaption.ToUpperInvariant(), ForeColor = Color.FromArgb(119, 134, 156), Location = new Point(20, 112), AutoSize = true, Font = new Font("Segoe UI", 8, FontStyle.Bold) };
        var c2 = new Label { Text = secondCaption.ToUpperInvariant(), ForeColor = Color.FromArgb(119, 134, 156), Location = new Point(252, 112), AutoSize = true, Font = new Font("Segoe UI", 8, FontStyle.Bold) };
        p.Controls.AddRange(new Control[] { h, first, second, c1, c2 });
        return p;
    }

    private Control MakeSimpleCard(string heading, string description)
    {
        var p = CardPanel();
        p.Controls.Add(new Label { Text = heading, ForeColor = Color.FromArgb(147, 164, 188), Font = new Font("Segoe UI", 9, FontStyle.Bold), Location = new Point(18, 14), AutoSize = true });
        var disks = new Label { Name = "diskInfo", Text = description, ForeColor = Color.FromArgb(222, 230, 241), Font = new Font("Segoe UI", 11), Location = new Point(20, 52), Size = new Size(470, 72) };
        p.Controls.Add(disks);
        return p;
    }

    private Panel CardPanel() => new GradientSurfacePanel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 12, 0),
        CornerRadius = 16, GradientStart = Color.FromArgb(28, 40, 58), GradientEnd = Color.FromArgb(21, 29, 44),
        Accent = Color.FromArgb(78, 160, 210) };
    private static Image LoadBrandImage()
    {
        using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("PcMonitor.NOVA.png");
        if (stream is null) throw new InvalidOperationException("Встроенная иконка NOVA.png не найдена в сборке.");
        using var source = new Bitmap(stream);
        return new Bitmap(source);
    }

    private static Label ValueLabel(string text) => new() { Text = text, AutoSize = true, ForeColor = Color.White, Font = new Font("Segoe UI", 24, FontStyle.Bold) };

    private async Task InitializeHardwareAsync()
    {
        try
        {
            await Task.Run(() => computer.Open());
            if (closing || IsDisposed || Disposing)
            {
                try { await Task.Run(() => computer.Close()); } catch { }
                return;
            }
            ready = true;
            status.Text = "●  ДАТЧИКИ ПОДКЛЮЧЕНЫ";
            status.ForeColor = Color.FromArgb(91, 214, 157);
        }
        catch (Exception ex)
        {
            if (closing || IsDisposed || Disposing) return;
            ready = false;
            status.Text = "●  ОШИБКА ИНИЦИАЛИЗАЦИИ";
            status.ForeColor = Color.Salmon;
            updated.Text = "Не удалось открыть аппаратные датчики: " + ex.Message;
        }
    }

    private sealed record HardwareSnapshot(
        float? CpuTemperature, float? CpuLoad, float? GpuTemperature, float? GpuLoad,
        List<(string Device, string Name, SensorType Type, float Value)> Rows);

    private async Task RefreshDataAsync()
    {
        // Never overlap hardware polls or perform sensor enumeration on the UI thread.
        if (refreshInProgress || IsDisposed || Disposing || closing) return;
        refreshInProgress = true;
        try
        {
            if (ready)
            {
                var snapshot = await Task.Run(() =>
                {
                    computer.Accept(new UpdateVisitor());
                    var all = Flatten(computer.Hardware).ToList();
                    var cpuSensors = all.Where(x => x.HardwareType == HardwareType.Cpu)
                        .SelectMany(x => x.Sensors).ToList();
                    var gpuSensors = all.Where(x => x.HardwareType == HardwareType.GpuNvidia ||
                        x.HardwareType == HardwareType.GpuAmd || x.HardwareType == HardwareType.GpuIntel)
                        .SelectMany(x => x.Sensors).ToList();

                    var rows = new List<(string Device, string Name, SensorType Type, float Value)>();
                    foreach (var hardware in all)
                        foreach (var sensor in hardware.Sensors)
                            if (sensor.Value is float value)
                                rows.Add((hardware.Name, sensor.Name, sensor.SensorType, value));

                    var orderedRows = rows.OrderBy(x => x.Device, StringComparer.CurrentCultureIgnoreCase)
                        .ThenBy(x => x.Type).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                    return new HardwareSnapshot(
                        FindBest(cpuSensors, SensorType.Temperature), FindBest(cpuSensors, SensorType.Load),
                        FindBest(gpuSensors, SensorType.Temperature), FindBest(gpuSensors, SensorType.Load), orderedRows);
                });

                if (IsDisposed || Disposing || closing) return;
                SetLabelText(cpuTemp, FormatSensor(snapshot.CpuTemperature, "°C"));
                SetLabelText(cpuLoad, FormatSensor(snapshot.CpuLoad, "%"));
                SetLabelText(gpuTemp, FormatSensor(snapshot.GpuTemperature, "°C"));
                SetLabelText(gpuLoad, FormatSensor(snapshot.GpuLoad, "%"));
                if (snapshot.CpuLoad.HasValue) AddHistory("CPU", snapshot.CpuLoad.Value);
                if (snapshot.GpuLoad.HasValue) AddHistory("GPU", snapshot.GpuLoad.Value);
                latestRows = snapshot.Rows;
                RenderRows();
                if (trend.Parent != null && trend.Visible) trend.SetData(history);
            }

            var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref mem) && mem.ullTotalPhys > 0)
            {
                double used = (mem.ullTotalPhys - mem.ullAvailPhys) / 1073741824d;
                double total = mem.ullTotalPhys / 1073741824d;
                string usedText = $"{used:0.0} / {total:0.0} GB";
                string percentText = $"{mem.dwMemoryLoad}%";
                if (ramUsed.Text != usedText) ramUsed.Text = usedText;
                if (ramPercent.Text != percentText) ramPercent.Text = percentText;

                if (activePage == "RAM")
                {
                    double availableGb = mem.ullAvailPhys / 1073741824d;
                    if ((DateTime.UtcNow - lastProcessScan).TotalSeconds >= 5)
                    {
                        var processSnapshot = await Task.Run(() =>
                        {
                            var snapshot = new List<(string Name, double Mb)>();
                            foreach (var proc in Process.GetProcesses())
                            {
                                try { snapshot.Add((proc.ProcessName, proc.WorkingSet64 / 1048576d)); }
                                catch { }
                                finally { proc.Dispose(); }
                            }
                            return snapshot.OrderByDescending(x => x.Mb).Take(10).ToList();
                        });
                        if (IsDisposed || Disposing || closing) return;
                        cachedTopProcesses = processSnapshot;
                        lastProcessScan = DateTime.UtcNow;
                    }
                    var processText = string.Join(Environment.NewLine, cachedTopProcesses
                        .Select(x => $"  • {x.Name,-24} {x.Mb,8:0} МБ"));
                    diskDetails.Text =
                        $"ФИЗИЧЕСКАЯ ПАМЯТЬ\r\n" +
                        $"Всего: {total:0.00} ГБ     Используется: {used:0.00} ГБ     Доступно: {availableGb:0.00} ГБ\r\n" +
                        $"Загрузка памяти: {mem.dwMemoryLoad}%\r\n\r\n" +
                        $"ПРОЦЕССЫ С НАИБОЛЬШИМ ПОТРЕБЛЕНИЕМ RAM (рабочий набор)\r\n{processText}\r\n\r\n" +
                        "Примечание: сумма по процессам может отличаться от общей занятой памяти Windows из-за общей памяти, кэша и системных резервов.";
                }
            }
            UpdateCardValues();
            SetLabelText(updated, $"Обновлено: {DateTime.Now:HH:mm:ss}   •   Автообновление: 1 сек.");
        }
        catch (Exception ex) { if (!IsDisposed && !Disposing && !closing) updated.Text = "Ошибка чтения датчиков: " + ex.Message; }
        finally
        {
            refreshInProgress = false;
            if (closing && ready)
            {
                ready = false;
                try { await Task.Run(() => computer.Close()); } catch { }
            }
        }
    }

    private static string FormatSensor(float? value, string unit) =>
        value.HasValue ? $"{value.Value:0.0} {unit}" : "Н/Д";

    private static void SetLabelText(Label label, string value)
    {
        if (!label.IsDisposed && !string.Equals(label.Text, value, StringComparison.Ordinal))
            label.Text = value;
    }

    private sealed record DiskEntry(string Name, string Type, string Size, string Modified, string Tag);

    private async Task PopulateDiskListAsync()
    {
        if (activePage != "Диски" || diskList.IsDisposed) return;
        int requestVersion = Interlocked.Increment(ref diskLoadVersion);
        string requestedPath = currentDiskPath;
        diskPath.Text = string.IsNullOrWhiteSpace(requestedPath) ? "Этот компьютер" : requestedPath;

        try
        {
            var entries = await Task.Run(() =>
            {
                var result = new List<DiskEntry>();
                if (string.IsNullOrWhiteSpace(requestedPath))
                {
                    foreach (var drive in DriveInfo.GetDrives())
                    {
                        string size = "Нет данных";
                        try
                        {
                            if (drive.IsReady)
                                size = $"{drive.AvailableFreeSpace / 1073741824d:0.0} ГБ свободно / {drive.TotalSize / 1073741824d:0.0} ГБ";
                        }
                        catch (Exception ex) { size = "Ошибка доступа: " + ex.Message; }
                        string type = drive.DriveType.ToString();
                        result.Add(new DiskEntry(drive.Name, type == "Fixed" ? "Локальный диск" : type, size, "", drive.Name));
                    }
                }
                else
                {
                    try
                    {
                        var parent = Directory.GetParent(requestedPath);
                        if (parent != null) result.Add(new DiskEntry(".. (вверх)", "Папка", "", "", ".."));
                        foreach (var dir in Directory.EnumerateDirectories(requestedPath))
                        {
                            try { var info = new DirectoryInfo(dir); result.Add(new DiskEntry(info.Name, "Папка", "", info.LastWriteTime.ToString("dd.MM.yyyy HH:mm"), dir)); }
                            catch { }
                        }
                        foreach (var file in Directory.EnumerateFiles(requestedPath))
                        {
                            try { var info = new FileInfo(file); result.Add(new DiskEntry(info.Name, "Файл", $"{info.Length / 1048576d:0.##} МБ", info.LastWriteTime.ToString("dd.MM.yyyy HH:mm"), file)); }
                            catch { }
                        }
                        // Sort in memory after enumeration; filesystem I/O stays off the UI thread.
                        var parentEntry = result.FirstOrDefault(x => x.Tag == "..");
                        result = result.Where(x => x.Tag != "..").OrderBy(x => x.Type == "Папка" ? 0 : 1)
                            .ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
                        if (parentEntry != null) result.Insert(0, parentEntry);
                    }
                    catch (Exception ex)
                    {
                        result.Add(new DiskEntry("Не удалось открыть: " + ex.Message, "", "", "", ""));
                    }
                }
                return result;
            });

            if (IsDisposed || Disposing || diskList.IsDisposed || activePage != "Диски" || requestVersion != Volatile.Read(ref diskLoadVersion)) return;
            diskList.BeginUpdate();
            try
            {
                diskList.Items.Clear();
                foreach (var entry in entries)
                {
                    var item = new ListViewItem(entry.Name);
                    item.SubItems.Add(entry.Type);
                    item.SubItems.Add(entry.Size);
                    item.SubItems.Add(entry.Modified);
                    item.Tag = entry.Tag;
                    diskList.Items.Add(item);
                }
                if (diskList.Items.Count == 0) diskList.Items.Add(new ListViewItem("Нет доступных элементов."));
            }
            finally { diskList.EndUpdate(); }
        }
        catch (Exception ex)
        {
            if (!IsDisposed && !Disposing && !diskList.IsDisposed && requestVersion == Volatile.Read(ref diskLoadVersion))
            {
                diskList.BeginUpdate();
                try { diskList.Items.Clear(); diskList.Items.Add(new ListViewItem("Не удалось открыть: " + ex.Message)); }
                finally { diskList.EndUpdate(); }
            }
        }
    }

    private void NavigateDisk(string target, bool parentAction, bool fromHistory = false)
    {
        try
        {
            string previousPath = currentDiskPath;
            if (parentAction || target == "..")
            {
                if (string.IsNullOrEmpty(currentDiskPath)) return;
                currentDiskPath = Directory.GetParent(currentDiskPath)?.FullName ?? "";
            }
            else if (Directory.Exists(target)) currentDiskPath = target;
            else if (File.Exists(target)) Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            else if (DriveInfo.GetDrives().Any(d => string.Equals(d.Name, target, StringComparison.OrdinalIgnoreCase))) currentDiskPath = target;

            if (!fromHistory && !string.Equals(previousPath, currentDiskPath, StringComparison.OrdinalIgnoreCase))
                diskNavigationHistory.Push(previousPath);
            _ = PopulateDiskListAsync();
        }
        catch (Exception ex) { MessageBox.Show("Не удалось открыть элемент. Проверьте доступ и подключение диска.\n\n" + ex.Message, "NOVA — Диски", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
    }

    private static float? FindBest(List<ISensor> sensors, SensorType type)
    {
        ISensor? first = null;
        ISensor? preferred = null;
        foreach (var sensor in sensors)
        {
            if (sensor.SensorType != type || !sensor.Value.HasValue) continue;
            first ??= sensor;
            bool isPreferred = type switch
            {
                SensorType.Temperature => sensor.Name.Contains("Package", StringComparison.OrdinalIgnoreCase) || sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase),
                SensorType.Load => sensor.Name.Contains("Total", StringComparison.OrdinalIgnoreCase) || sensor.Name.Contains("Core", StringComparison.OrdinalIgnoreCase),
                _ => false
            };
            if (isPreferred) { preferred = sensor; break; }
        }
        return (preferred ?? first)?.Value;
    }

    private void AddHistory(string key, float value)
    {
        if (!history.TryGetValue(key, out var q)) history[key] = q = new Queue<float>();
        q.Enqueue(value); while (q.Count > 60) q.Dequeue();
    }

    private static string Unit(SensorType type) => type switch
    {
        SensorType.Temperature => "°C", SensorType.Load => "%", SensorType.Clock => "MHz",
        SensorType.Fan => "RPM", SensorType.Voltage => "V", SensorType.Power => "W",
        SensorType.Data => "GB", SensorType.SmallData => "MB", _ => ""
    };

    private static IEnumerable<IHardware> Flatten(IEnumerable<IHardware> source)
    {
        foreach (var h in source) { yield return h; foreach (var child in Flatten(h.SubHardware)) yield return child; }
    }

    private sealed class UpdateVisitor : IVisitor
    {
        public void VisitComputer(IComputer computer) => computer.Traverse(this);
        public void VisitHardware(IHardware hardware) { hardware.Update(); foreach (var sub in hardware.SubHardware) sub.Accept(this); }
        public void VisitSensor(ISensor sensor) { }
        public void VisitParameter(IParameter parameter) { }
    }
}




internal sealed class ScreenLoadingPanel : Panel
{
    private readonly System.Windows.Forms.Timer animationTimer;
    private float angle;
    private string message = "Загрузка…";

    public string Message
    {
        get => message;
        set { message = value ?? "Загрузка…"; Invalidate(); }
    }

    public ScreenLoadingPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        animationTimer = new System.Windows.Forms.Timer { Interval = 35 };
        animationTimer.Tick += (_, _) => { angle = (angle + 12f) % 360f; Invalidate(); };
        animationTimer.Start();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.Clear(Color.FromArgb(19, 24, 34));
        float dpi = DeviceDpi / 96f;
        int diameter = Math.Max(38, (int)(42 * dpi));
        int centerX = ClientSize.Width / 2;
        int centerY = ClientSize.Height / 2 - (int)(13 * dpi);
        var ring = new Rectangle(centerX - diameter / 2, centerY - diameter / 2, diameter, diameter);
        using (var track = new Pen(Color.FromArgb(48, 62, 82), Math.Max(3f, 4f * dpi)))
            e.Graphics.DrawArc(track, ring, 0, 360);
        using (var active = new Pen(Color.FromArgb(143, 125, 255), Math.Max(3f, 4f * dpi)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            e.Graphics.DrawArc(active, ring, angle, 105);
        using var font = new Font("Segoe UI", 9.5f, FontStyle.Bold);
        using var brush = new SolidBrush(Color.FromArgb(174, 190, 214));
        var textSize = e.Graphics.MeasureString(message, font);
        e.Graphics.DrawString(message, font, brush, Math.Max(8, centerX - textSize.Width / 2), centerY + diameter / 2 + 18 * dpi);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            animationTimer.Stop();
            animationTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class DisplayActionButton : Button
{
    public string IconGlyph { get; set; } = "•";

    public DisplayActionButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw |
                 ControlStyles.Selectable, false);
        FlatStyle = FlatStyle.Flat;
        UseVisualStyleBackColor = false;
        TabStop = false;
        TextAlign = ContentAlignment.MiddleLeft;

        // WinForms can still draw the themed blue hover/focus edge on Button
        // even when BorderSize is zero. Keep every native state border disabled;
        // the rounded surface is painted exclusively in OnPaint below.
        FlatAppearance.BorderSize = 0;
        FlatAppearance.BorderColor = BackColor;
        FlatAppearance.MouseOverBackColor = BackColor;
        FlatAppearance.MouseDownBackColor = BackColor;
    }

    protected override void OnBackColorChanged(EventArgs e)
    {
        base.OnBackColorChanged(e);
        FlatAppearance.BorderColor = BackColor;
        FlatAppearance.MouseOverBackColor = BackColor;
        FlatAppearance.MouseDownBackColor = BackColor;
        Invalidate();
    }

    protected override void OnGotFocus(EventArgs e)
    {
        // Do not display a keyboard focus cue around display toolbar actions.
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        var r = new Rectangle(0, 0, Width - 1, Height - 1);
        int radius = 15;
        using var path = RoundedPath(r, radius);
        Color baseColor = Enabled ? BackColor : Color.FromArgb(48, 53, 65);
        using (var brush = new LinearGradientBrush(r,
            ControlPaint.Light(baseColor, 0.12f), baseColor, LinearGradientMode.Vertical))
            g.FillPath(brush, path);

        // A softly rounded icon capsule keeps the toolbar symbols visually consistent.
        int badgeSize = 23;
        var badge = new Rectangle(6, (Height - badgeSize) / 2, badgeSize, badgeSize);
        using (var badgePath = RoundedPath(badge, 8))
        using (var badgeBrush = new SolidBrush(Color.FromArgb(42, 220, 235, 255)))
            g.FillPath(badgeBrush, badgePath);
        using (var iconFont = new Font("Segoe UI Symbol", 11.5f, FontStyle.Bold, GraphicsUnit.Point))
        using (var iconBrush = new SolidBrush(ForeColor))
        {
            var size = g.MeasureString(IconGlyph, iconFont);
            g.DrawString(IconGlyph, iconFont, iconBrush,
                badge.X + (badge.Width - size.Width) / 2f,
                badge.Y + (badge.Height - size.Height) / 2f - 1f);
        }
        using (var textBrush = new SolidBrush(ForeColor))
        using (var textFont = new Font(Font, FontStyle.Bold))
        {
            var textRect = new RectangleF(35, 0, Math.Max(0, Width - 40), Height);
            var format = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            g.DrawString(Text, textFont, textBrush, textRect, format);
        }
        // No focus/hover outline: keep the display toolbar visually clean.
    }

    private static GraphicsPath RoundedPath(Rectangle rect, int radius)
    {
        int d = Math.Max(2, Math.Min(radius * 2, Math.Min(rect.Width, rect.Height)));
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal sealed class SoftButton : Button
{
    public int CornerRadius { get; set; } = 12;
    public bool IsSelected { get; set; }
    protected override bool ShowFocusCues => false;

    public SoftButton()
    {
        FlatStyle = FlatStyle.Flat;
        UseVisualStyleBackColor = false;
        FlatAppearance.BorderSize = 0;
        FlatAppearance.MouseDownBackColor = Color.FromArgb(38, 53, 72);
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (!IsSelected || ClientSize.Width < 12 || ClientSize.Height < 16) return;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int barHeight = Math.Min(25, ClientSize.Height - 18);
        var bar = new Rectangle(5, (ClientSize.Height - barHeight) / 2, 3, barHeight);
        using var path = new GraphicsPath();
        path.AddArc(bar.X, bar.Y, 4, 4, 180, 90);
        path.AddArc(bar.Right - 4, bar.Y, 4, 4, 270, 90);
        path.AddArc(bar.Right - 4, bar.Bottom - 4, 4, 4, 0, 90);
        path.AddArc(bar.X, bar.Bottom - 4, 4, 4, 90, 90);
        path.CloseFigure();
        using var glow = new LinearGradientBrush(bar,
            Color.FromArgb(225, 133, 155, 255), Color.FromArgb(225, 91, 207, 204),
            LinearGradientMode.Vertical);
        g.FillPath(glow, path);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        int d = Math.Max(2, CornerRadius * 2);
        var path = new GraphicsPath();
        path.AddArc(0, 0, d, d, 180, 90);
        path.AddArc(Math.Max(0, Width - d - 1), 0, d, d, 270, 90);
        path.AddArc(Math.Max(0, Width - d - 1), Math.Max(0, Height - d - 1), d, d, 0, 90);
        path.AddArc(0, Math.Max(0, Height - d - 1), d, d, 90, 90);
        path.CloseFigure();
        Region?.Dispose();
        Region = new Region(path);
        path.Dispose();
    }
}


internal sealed class SoftIconTilePanel : Panel
{
    public int CornerRadius { get; set; } = 29;
    public Color AccentColor { get; set; } = Color.FromArgb(90, 170, 230);

    public SoftIconTilePanel()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        SetStyle(ControlStyles.SupportsTransparentBackColor, true);
        // Let the parent card paint through the capsule's rounded corners.
        BackColor = Color.Transparent;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        base.OnPaintBackground(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        var bounds = ClientRectangle;
        if (bounds.Width < 4 || bounds.Height < 4) return;

        // Full-bleed capsule: volume is created with light and tonal transitions,
        // never with a dark perimeter, stroke, or offset shadow.
        var body = new Rectangle(0, 0, bounds.Width, bounds.Height);
        int radius = Math.Min(CornerRadius, Math.Min(body.Width, body.Height) / 2);
        using var path = MakeRoundedPath(body, radius);
        Color top = Blend(Color.FromArgb(65, 76, 98), AccentColor, 0.43f);
        Color middle = Blend(Color.FromArgb(38, 48, 68), AccentColor, 0.30f);
        Color bottom = Blend(Color.FromArgb(24, 32, 49), AccentColor, 0.25f);

        // Clip all lighting to the capsule so its outer edge stays clean and even.
        var oldClip = g.Clip;
        g.SetClip(path);
        using (var bodyBrush = new LinearGradientBrush(body, top, bottom, LinearGradientMode.Vertical))
        {
            var blend = new ColorBlend(3)
            {
                Colors = new[] { top, middle, bottom },
                Positions = new[] { 0f, 0.48f, 1f }
            };
            bodyBrush.InterpolationColors = blend;
            g.FillPath(bodyBrush, path);
        }

        // Soft accent light in the upper half gives the tile a rounded, illuminated face.
        int glowW = Math.Max(8, (int)(body.Width * 0.72f));
        int glowH = Math.Max(8, (int)(body.Height * 0.72f));
        var glowRect = new Rectangle(body.X + (body.Width - glowW) / 2,
            body.Y - glowH / 3, glowW, glowH);
        using (var glowBrush = new SolidBrush(Color.FromArgb(10, 255, 255, 255)))
            g.FillEllipse(glowBrush, glowRect);

        // Broad glossy highlight, fading smoothly into the main colour.
        var sheenRect = new Rectangle(body.X + 4, body.Y + 3,
            Math.Max(1, body.Width - 8), Math.Max(4, body.Height / 2));
        using var sheenPath = MakeRoundedPath(sheenRect, Math.Max(2, radius - 4));
        using (var sheenBrush = new LinearGradientBrush(sheenRect,
            Color.FromArgb(18, 255, 255, 255), Color.FromArgb(0, 255, 255, 255),
            LinearGradientMode.Vertical))
            g.FillPath(sheenBrush, sheenPath);

        // A faint lower-face shade creates the impression of a softly raised, rounded edge.
        int shadeH = Math.Max(4, body.Height / 3);
        var shadeRect = new Rectangle(body.X + 2, body.Bottom - shadeH,
            Math.Max(1, body.Width - 4), shadeH);
        using (var shadePath = MakeRoundedPath(shadeRect, Math.Max(2, radius - 2)))
        using (var shadeBrush = new LinearGradientBrush(shadeRect,
            Color.FromArgb(0, 5, 10, 20), Color.FromArgb(32, 5, 10, 20),
            LinearGradientMode.Vertical))
            g.FillPath(shadeBrush, shadePath);

        // A thin soft reflection near the top reads as a specular highlight, not an outline.
        int reflectionY = body.Y + Math.Max(5, body.Height / 9);
        var reflectionRect = new Rectangle(body.X + body.Width / 4, reflectionY,
            Math.Max(2, body.Width / 2), Math.Max(1, body.Height / 22));
        using (var reflectionPath = MakeRoundedPath(reflectionRect, Math.Max(1, body.Height / 30)))
        using (var reflectionBrush = new SolidBrush(Color.FromArgb(12, 255, 255, 255)))
            g.FillPath(reflectionBrush, reflectionPath);
        g.Clip = oldClip;
        oldClip.Dispose();
    }

    protected override void OnResize(EventArgs e)
    {
        // Keep the control un-clipped: the anti-aliased capsule edge blends into
        // the parent surface instead of exposing a dark Region/BackColor fringe.
        base.OnResize(e);
        Invalidate();
    }

    private static Color Blend(Color a, Color b, float amount) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * amount),
        (int)(a.G + (b.G - a.G) * amount),
        (int)(a.B + (b.B - a.B) * amount));

    private static GraphicsPath MakeRoundedPath(Rectangle r, int radius)
    {
        int d = Math.Max(2, Math.Min(radius * 2, Math.Min(r.Width, r.Height)));
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal sealed class RoundedMetricGlyphPanel : Panel
{
    public string Glyph { get; set; } = "●";
    public Color AccentColor { get; set; } = Color.FromArgb(90, 170, 230);

    public RoundedMetricGlyphPanel()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Color.Transparent;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        int diameter = Math.Min(42, Math.Min(ClientSize.Width - 10, ClientSize.Height - 10));
        if (diameter < 14) return;

        int x = (ClientSize.Width - diameter) / 2;
        int y = (ClientSize.Height - diameter) / 2;
        var face = new Rectangle(x, y, diameter, diameter);
        var shadow = new Rectangle(x + 1, y + 2, diameter, diameter);
        var rim = Rectangle.Inflate(face, 1, 1);

        // A soft contact shadow and a narrow luminous rim make the medallion
        // read as a small raised, glass-like 3D element rather than a flat dot.
        using (var shadowBrush = new SolidBrush(Color.FromArgb(42, 3, 7, 15)))
            g.FillEllipse(shadowBrush, shadow);
        using (var rimBrush = new LinearGradientBrush(rim,
            Blend(AccentColor, Color.White, .42f), Blend(AccentColor, Color.Black, .28f),
            LinearGradientMode.Vertical))
            g.FillEllipse(rimBrush, rim);

        var inner = Rectangle.Inflate(face, -1, -1);
        using (var faceBrush = new LinearGradientBrush(inner,
            Blend(AccentColor, Color.White, .20f),
            Blend(AccentColor, Color.FromArgb(8, 13, 25), .48f), LinearGradientMode.Vertical))
            g.FillEllipse(faceBrush, inner);

        // Subtle upper glass reflection and a lower shaded crescent add depth
        // while keeping the original per-section accent colour recognizable.
        var shine = new Rectangle(inner.X + inner.Width / 7, inner.Y + 2,
            Math.Max(2, inner.Width * 5 / 7), Math.Max(5, inner.Height / 2));
        using (var shineBrush = new LinearGradientBrush(shine,
            Color.FromArgb(66, 255, 255, 255), Color.FromArgb(0, 255, 255, 255),
            LinearGradientMode.Vertical))
            g.FillEllipse(shineBrush, shine);

        var shade = new Rectangle(inner.X + 2, inner.Y + inner.Height / 2,
            Math.Max(2, inner.Width - 4), Math.Max(3, inner.Height / 2 - 2));
        using (var shadeBrush = new LinearGradientBrush(shade,
            Color.FromArgb(0, 4, 8, 18), Color.FromArgb(45, 4, 8, 18),
            LinearGradientMode.Vertical))
            g.FillEllipse(shadeBrush, shade);

        using var font = new Font("Segoe UI Symbol", 17, FontStyle.Bold, GraphicsUnit.Point);
        var glyphRect = new RectangleF(inner.X, inner.Y - 1, inner.Width, inner.Height);
        using (var glyphShadow = new SolidBrush(Color.FromArgb(105, 5, 9, 18)))
        using (var glyphBrush = new SolidBrush(Color.FromArgb(248, 250, 255)))
        using (var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
        {
            var shadowRect = glyphRect; shadowRect.Offset(0, 1.1f);
            g.DrawString(Glyph, font, glyphShadow, shadowRect, format);
            g.DrawString(Glyph, font, glyphBrush, glyphRect, format);
        }

        // Small specular arc at the top edge completes the polished finish.
        using var highlight = new Pen(Color.FromArgb(76, 255, 255, 255), 1f);
        g.DrawArc(highlight, inner.X + 4, inner.Y + 3, inner.Width - 8,
            Math.Max(8, inner.Height / 2), 205, 130);
    }

    private static Color Blend(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t),
        (int)(a.G + (b.G - a.G) * t),
        (int)(a.B + (b.B - a.B) * t));
}

internal sealed class GradientSurfacePanel : Panel
{
    public int CornerRadius { get; set; } = 16;
    // When enabled, paint and clip to the exact outer bounds so the parent surface
    // cannot show through as a dark or colored one-pixel perimeter.
    public bool HideOuterEdge { get; set; }
    public Color GradientStart { get; set; } = Color.FromArgb(28, 40, 58);
    public Color GradientEnd { get; set; } = Color.FromArgb(21, 29, 44);
    public Color Accent { get; set; } = Color.FromArgb(78, 160, 210);

    public GradientSurfacePanel()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        BackColor = Color.Transparent;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        var bounds = ClientRectangle;
        if (!HideOuterEdge) { bounds.Width -= 1; bounds.Height -= 1; }
        if (bounds.Width < 3 || bounds.Height < 3) return;

        using var path = Rounded(bounds, CornerRadius);
        var oldClip = g.Clip;
        g.SetClip(path);

        // A smoother, low-contrast graphite gradient gives every shared card
        // a more refined material while preserving its existing accent identity.
        Color top = Soften(GradientStart);
        Color bottom = Soften(GradientEnd);
        using (var surface = new LinearGradientBrush(bounds, top, bottom, LinearGradientMode.Vertical))
        {
            surface.InterpolationColors = new ColorBlend(7)
            {
                Colors = new[]
                {
                    Lighten(top, .075f),
                    Lighten(top, .038f),
                    Blend(top, bottom, .28f),
                    Blend(top, bottom, .52f),
                    Blend(top, bottom, .76f),
                    Blend(top, bottom, .91f),
                    bottom
                },
                Positions = new[] { 0f, .12f, .30f, .52f, .73f, .89f, 1f }
            };
            g.FillPath(surface, path);
        }

        // Diffused accent light is wider and more transparent, so the surface
        // feels softly illuminated instead of visibly tinted or outlined.
        int glowSize = Math.Max(56, (int)(Math.Min(bounds.Width, bounds.Height) * 1.85));
        var glowRect = new Rectangle(bounds.X - glowSize / 3, bounds.Y - glowSize / 2,
            glowSize, glowSize);
        using (var glow = new PathGradientBrush(new[]
        {
            new Point(glowRect.Left, glowRect.Top), new Point(glowRect.Right, glowRect.Top),
            new Point(glowRect.Right, glowRect.Bottom), new Point(glowRect.Left, glowRect.Bottom)
        }))
        {
            glow.CenterColor = Color.FromArgb(13, Soften(Accent));
            glow.SurroundColors = new[]
            {
                Color.FromArgb(0, Accent), Color.FromArgb(0, Accent),
                Color.FromArgb(0, Accent), Color.FromArgb(0, Accent)
            };
            g.FillEllipse(glow, glowRect);
        }

        // Gentle top reflection and lower ambient shade add depth without a
        // hard frame. Both are clipped to the rounded surface above.
        var sheenRect = new Rectangle(bounds.X, bounds.Y, bounds.Width, Math.Max(24, bounds.Height / 3));
        using (var sheen = new LinearGradientBrush(sheenRect,
            Color.FromArgb(10, 232, 239, 249), Color.FromArgb(0, 232, 239, 249),
            LinearGradientMode.Vertical))
            g.FillRectangle(sheen, sheenRect);

        // A restrained accent reflection along the upper edge ties the cards together
        // visually while keeping each section's established accent colour.
        var accentLine = new Rectangle(bounds.X + CornerRadius, bounds.Y + 1,
            Math.Max(1, bounds.Width - CornerRadius * 2), 1);
        using (var accentPen = new Pen(Color.FromArgb(24, Accent), 1f))
            g.DrawLine(accentPen, accentLine.Left, accentLine.Top, accentLine.Right, accentLine.Top);

        var lowerRect = new Rectangle(bounds.X, bounds.Y + bounds.Height * 2 / 3,
            bounds.Width, Math.Max(1, bounds.Height / 3));
        using (var lower = new LinearGradientBrush(lowerRect,
            Color.FromArgb(0, Soften(Accent)), Color.FromArgb(6, Soften(Accent)), LinearGradientMode.Vertical))
            g.FillRectangle(lower, lowerRect);

        // A soft inset highlight keeps rounded edges legible without a dark rim.
        var inner = Rectangle.Inflate(bounds, -1, -1);
        using (var innerPath = Rounded(inner, Math.Max(2, CornerRadius - 1)))
        using (var edge = new Pen(Color.FromArgb(11, 222, 231, 243), 1f))
            g.DrawPath(edge, innerPath);

        g.Clip = oldClip;
        oldClip.Dispose();
    }

    private static Color Blend(Color a, Color b, float t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
    private static Color Lighten(Color c, float amount) => Blend(c, Color.FromArgb(255, 255, 255), amount);
    private static Color Soften(Color c) => Blend(c, Color.FromArgb(54, 59, 70), .16f);

    protected override void OnResize(EventArgs eventargs)
    {
        base.OnResize(eventargs);
        int regionWidth = HideOuterEdge ? Width : Width - 1;
        int regionHeight = HideOuterEdge ? Height : Height - 1;
        using var path = Rounded(new Rectangle(0, 0, Math.Max(1, regionWidth), Math.Max(1, regionHeight)), CornerRadius);
        Region = new Region(path);
        Invalidate();
    }

    private static GraphicsPath Rounded(Rectangle rect, int radius)
    {
        int d = Math.Max(2, radius * 2);
        var path = new GraphicsPath();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal sealed class TrendPanel : Panel
{
    private Dictionary<string, Queue<float>> data = new();
    public TrendPanel()
    {
        BackColor = Color.FromArgb(24, 33, 49);
        Padding = new Padding(16);
        DoubleBuffered = true;
        ResizeRedraw = true;
    }
    public void SetData(Dictionary<string, Queue<float>> source)
    {
        data = source.ToDictionary(k => k.Key, v => new Queue<float>(v.Value));
        Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingQuality = CompositingQuality.HighQuality;
        var bounds = ClientRectangle;
        if (bounds.Width < 120 || bounds.Height < 100) return;
        using (var chartPath = new GraphicsPath())
        {
            int r = 18, d = r * 2;
            chartPath.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
            chartPath.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
            chartPath.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            chartPath.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
            chartPath.CloseFigure();
            var oldClip = g.Clip;
            g.SetClip(chartPath);
            using (var bg = new LinearGradientBrush(bounds,
                Color.FromArgb(38, 51, 74), Color.FromArgb(23, 31, 46), LinearGradientMode.Vertical))
                g.FillPath(bg, chartPath);
            using (var glow = new PathGradientBrush(new[]
            {
                new Point(bounds.Left, bounds.Top), new Point(bounds.Right, bounds.Top),
                new Point(bounds.Right, bounds.Bottom), new Point(bounds.Left, bounds.Bottom)
            }))
            {
                glow.CenterColor = Color.FromArgb(20, 107, 157, 224);
                glow.SurroundColors = new[] { Color.FromArgb(0, 107, 157, 224), Color.FromArgb(0, 107, 157, 224), Color.FromArgb(0, 107, 157, 224), Color.FromArgb(0, 107, 157, 224) };
                g.FillEllipse(glow, new Rectangle(-bounds.Width / 5, -bounds.Height, bounds.Width * 2 / 3, bounds.Height * 2));
            }
            g.Clip = oldClip;
            oldClip.Dispose();
        }

        using var titleFont = new Font("Segoe UI", 9, FontStyle.Bold);
        using var smallFont = new Font("Segoe UI", 8);
        using var titleBrush = new SolidBrush(Color.FromArgb(190, 207, 230));
        using var mutedBrush = new SolidBrush(Color.FromArgb(135, 154, 181));
        g.DrawString("ЗАГРУЗКА CPU И GPU  /  ИСТОРИЯ ПОСЛЕДНИХ 60 СЕКУНД", titleFont, titleBrush, 16, 10);

        int left = 54, top = 40, width = Math.Max(100, ClientSize.Width - 82), height = Math.Max(40, ClientSize.Height - 62);
        for (int i = 0; i <= 4; i++)
        {
            float y = top + height * i / 4f;
            using var gridPen = new Pen(Color.FromArgb(i == 4 ? 38 : 22, 160, 181, 207), 1f);
            gridPen.DashPattern = new float[] { 2.5f, 4f };
            g.DrawLine(gridPen, left, y, left + width, y);
            g.DrawString($"{100 - i * 25}%", smallFont, mutedBrush, 8, y - 7);
        }
        DrawLine("CPU", Color.FromArgb(76, 184, 255), left, top, width, height, g);
        DrawLine("GPU", Color.FromArgb(184, 145, 255), left, top, width, height, g);
        using var cpuBrush = new SolidBrush(Color.FromArgb(76, 184, 255));
        using var gpuBrush = new SolidBrush(Color.FromArgb(184, 145, 255));
        g.FillEllipse(cpuBrush, left + width - 78, 13, 7, 7);
        g.FillEllipse(gpuBrush, left + width - 34, 13, 7, 7);
        g.DrawString("CPU", smallFont, titleBrush, left + width - 68, 9);
        g.DrawString("GPU", smallFont, titleBrush, left + width - 24, 9);
    }
    private void DrawLine(string key, Color color, int x, int y, int w, int h, Graphics g)
    {
        if (!data.TryGetValue(key, out var q) || q.Count < 2) return;
        var vals = q.ToArray();
        var points = vals.Select((v, i) => new PointF(x + i * w / 59f, y + h - Math.Clamp(v, 0, 100) / 100f * h)).ToArray();
        if (points.Length < 2) return;
        using var curve = new GraphicsPath();
        curve.AddCurve(points, .35f);
        // Subtle luminous under-stroke improves readability without changing the data.
        using (var glowPen = new Pen(Color.FromArgb(22, color), 10f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawPath(glowPen, curve);
        using (var softPen = new Pen(Color.FromArgb(78, color), 4.5f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawPath(softPen, curve);
        using (var pen = new Pen(color, 2.1f) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round })
            g.DrawPath(pen, curve);
        var last = points[^1];
        using (var halo = new SolidBrush(Color.FromArgb(42, color))) g.FillEllipse(halo, last.X - 7, last.Y - 7, 14, 14);
        using (var dot = new SolidBrush(color)) g.FillEllipse(dot, last.X - 3, last.Y - 3, 6, 6);
    }
}


// A compact, theme-matched scroll viewport for the colour-profile details.
// It avoids the bright native Windows scrollbar/frame and provides a soft,
// rounded thumb that can be used with the wheel, track clicks, or dragging.
internal sealed class ColorProfileScrollPanel : Panel
{
    private Label? contentLabel;
    private int scrollOffset;
    private bool dragging;
    private int dragStartY;
    private int dragStartOffset;
    private const int ScrollbarWidth = 10;
    private const int ScrollbarRight = 3;

    public ColorProfileScrollPanel()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        AutoScroll = false; // Keep the viewport fixed; only its text content moves.
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        TabStop = true;
        BackColor = Color.Transparent;
    }

    public void SetContent(Label label)
    {
        if (contentLabel != null) Controls.Remove(contentLabel);
        contentLabel = label;
        Controls.Add(label);
        // The viewport owns the wheel input. Letting it bubble to the outer
        // display page makes the whole card move while the user scrolls here.
        label.MouseEnter += (_, _) => Focus();
        label.MouseDown += (_, e) => { if (e.Button == MouseButtons.Middle) Focus(); };
        UpdateContentLayout();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        UpdateContentLayout();
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Focus(); }

    // Consume WM_MOUSEWHEEL here instead of forwarding it to the parent
    // FlowLayoutPanel. This keeps the colour-profile panel anchored in place.
    protected override void WndProc(ref Message m)
    {
        const int WM_MOUSEWHEEL = 0x020A;
        if (m.Msg == WM_MOUSEWHEEL)
        {
            int delta = unchecked((short)((long)m.WParam >> 16));
            ScrollBy(-delta / 3);
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        // Do not call the base implementation: it may pass the wheel message
        // to the parent page and scroll the complete display card.
        ScrollBy(-e.Delta / 3);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || contentLabel == null) return;
        var thumb = GetThumbBounds();
        var track = GetTrackBounds();
        if (thumb.Contains(e.Location))
        {
            dragging = true;
            dragStartY = e.Y;
            dragStartOffset = scrollOffset;
            Capture = true;
        }
        else if (track.Contains(e.Location))
        {
            int direction = e.Y < thumb.Top ? -1 : 1;
            ScrollBy(direction * Math.Max(40, ClientSize.Height - 40));
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!dragging || contentLabel == null) return;
        var track = GetTrackBounds();
        var thumb = GetThumbBounds();
        int travel = Math.Max(1, track.Height - thumb.Height);
        int max = GetMaxOffset();
        int delta = e.Y - dragStartY;
        SetOffset(dragStartOffset + (int)Math.Round(delta * max / (double)travel));
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
        {
            dragging = false;
            Capture = false;
        }
    }

    private void UpdateContentLayout()
    {
        if (contentLabel == null || IsDisposed) return;
        int textWidth = Math.Max(40, ClientSize.Width - ScrollbarWidth - ScrollbarRight - Padding.Horizontal);
        contentLabel.MaximumSize = new Size(textWidth, 0);
        contentLabel.PerformLayout();
        contentLabel.Location = new Point(Padding.Left, Padding.Top - scrollOffset);
        SetOffset(scrollOffset);
    }

    private int GetMaxOffset() => contentLabel == null
        ? 0 : Math.Max(0, contentLabel.Height + Padding.Vertical - ClientSize.Height);

    private void ScrollBy(int amount) => SetOffset(scrollOffset + amount);

    private void SetOffset(int value)
    {
        int max = GetMaxOffset();
        scrollOffset = Math.Clamp(value, 0, max);
        if (contentLabel != null)
            contentLabel.Location = new Point(Padding.Left, Padding.Top - scrollOffset);
        Invalidate();
    }

    private Rectangle GetTrackBounds()
    {
        int x = ClientSize.Width - ScrollbarWidth - ScrollbarRight;
        // Move only the upper limit farther down again; keep the lower limit
        // where it was so the scrollbar retains its previous bottom reach.
        const int topInset = 32;
        const int bottomInset = 16;
        int trackHeight = Math.Max(1, ClientSize.Height - topInset - bottomInset);
        return new Rectangle(x, topInset, ScrollbarWidth, trackHeight);
    }

    private Rectangle GetThumbBounds()
    {
        var track = GetTrackBounds();
        int max = GetMaxOffset();
        if (max <= 0) return Rectangle.Empty;

        // Keep the handle compact even when the profile text is very long.
        // A shorter handle is easier to position precisely and cannot get
        // visually swallowed by the top/bottom padding of the track.
        int thumbHeight = Math.Min(track.Height, 42);
        thumbHeight = Math.Max(Math.Min(22, track.Height), thumbHeight);
        int travel = Math.Max(0, track.Height - thumbHeight);
        double progress = Math.Clamp(scrollOffset / (double)max, 0d, 1d);
        int y = track.Top + (int)Math.Round(travel * progress);
        // Clamp explicitly to the usable track so rounding can never push the
        // rounded thumb beyond either end of the viewport.
        y = Math.Clamp(y, track.Top, track.Bottom - thumbHeight);
        return new Rectangle(track.Left, y, track.Width, thumbHeight);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (GetMaxOffset() <= 0) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var track = GetTrackBounds();
        var thumb = GetThumbBounds();
        using (var trackPath = Rounded(track, 5))
        using (var trackBrush = new SolidBrush(Color.FromArgb(34, 48, 69)))
            e.Graphics.FillPath(trackBrush, trackPath);
        using (var thumbPath = Rounded(thumb, 5))
        using (var thumbBrush = new LinearGradientBrush(thumb, Color.FromArgb(116, 132, 165), Color.FromArgb(151, 133, 244), LinearGradientMode.Vertical))
            e.Graphics.FillPath(thumbBrush, thumbPath);
        using var highlight = new Pen(Color.FromArgb(35, 220, 228, 255), 1f);
        e.Graphics.DrawLine(highlight, thumb.Left + 3, thumb.Top + 4, thumb.Right - 3, thumb.Top + 4);
    }

    private static GraphicsPath Rounded(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath();
        int d = Math.Max(2, radius * 2);
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}


// Shared rounded scrollbar for RAM, CPU, all-sensors and home-page scroll areas.
// Its end insets match the colour-profile scrollbar so the thumb stays inside
// the viewport at both extremes.
internal sealed class BoundaryScrollBar : Panel
{
    private readonly Func<int> getMaximum;
    private readonly Func<int> getValue;
    private readonly Action<int> setValue;
    private readonly System.Windows.Forms.Timer refreshTimer;
    private int lastMaximum = int.MinValue;
    private int lastValue = int.MinValue;
    private bool dragging;
    private int dragStartY;
    private int dragStartValue;
    // Freeze the drag geometry at pointer-down. Content refreshes can change
    // the scroll range while the user is dragging; recalculating it on every
    // mouse move makes the thumb jump or appear to stop.
    private int dragMaximum;
    private int dragTravel;
    private const int ScrollbarWidth = 10;
    private const int ScrollbarRight = 3;
    private readonly int topInset;
    private readonly int bottomInset;

    public BoundaryScrollBar(Func<int> maximum, Func<int> value, Action<int> setter, int topInset = 32, int bottomInset = 16)
    {
        getMaximum = maximum; getValue = value; setValue = setter;
        this.topInset = Math.Max(0, topInset);
        this.bottomInset = Math.Max(0, bottomInset);
        DoubleBuffered = true; ResizeRedraw = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Cursor = Cursors.Hand;
        refreshTimer = new System.Windows.Forms.Timer { Interval = 60 };
        refreshTimer.Tick += (_, _) =>
        {
            if (IsDisposed || dragging || !IsHandleCreated) return;
            int maximumNow = Math.Max(0, getMaximum());
            int valueNow = Math.Clamp(getValue(), 0, maximumNow);
            bool shouldBeVisible = maximumNow > 0;
            if (Visible != shouldBeVisible) Visible = shouldBeVisible;
            // Avoid repainting the thumb when nothing moved. Polling at a
            // shorter interval makes genuine scroll changes appear continuous.
            if (maximumNow != lastMaximum || valueNow != lastValue)
            {
                lastMaximum = maximumNow;
                lastValue = valueNow;
                Invalidate();
            }
        };
        refreshTimer.Start();
        Disposed += (_, _) => refreshTimer.Dispose();
    }

    private Rectangle GetTrackBounds()
    {
        int x = Math.Max(0, ClientSize.Width - ScrollbarWidth - ScrollbarRight);
        int safeTop = Math.Min(topInset, Math.Max(0, ClientSize.Height - 1));
        int safeBottom = Math.Min(bottomInset, Math.Max(0, ClientSize.Height - safeTop - 1));
        int height = Math.Max(1, ClientSize.Height - safeTop - safeBottom);
        return new Rectangle(x, safeTop, ScrollbarWidth, height);
    }

    private Rectangle GetThumbBounds()
    {
        var track = GetTrackBounds();
        int max = Math.Max(0, getMaximum());
        if (max <= 0) return Rectangle.Empty;
        int thumbHeight = Math.Min(track.Height, 42);
        thumbHeight = Math.Max(Math.Min(22, track.Height), thumbHeight);
        int travel = Math.Max(0, track.Height - thumbHeight);
        double progress = Math.Clamp(getValue() / (double)max, 0d, 1d);
        int y = track.Top + (int)Math.Round(travel * progress);
        y = Math.Clamp(y, track.Top, track.Bottom - thumbHeight);
        return new Rectangle(track.Left, y, track.Width, thumbHeight);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || getMaximum() <= 0) return;
        var thumb = GetThumbBounds();
        if (thumb.Contains(e.Location))
        {
            var track = GetTrackBounds();
            dragging = true;
            dragStartY = e.Y;
            dragStartValue = Math.Clamp(getValue(), 0, Math.Max(0, getMaximum()));
            dragMaximum = Math.Max(0, getMaximum());
            dragTravel = Math.Max(1, track.Height - thumb.Height);
            Capture = true;
        }
        else if (GetTrackBounds().Contains(e.Location))
        {
            int direction = e.Y < thumb.Top ? -1 : 1;
            setValue(Math.Clamp(getValue() + direction * Math.Max(1, getMaximum() / 8), 0, getMaximum()));
            lastValue = int.MinValue;
            Invalidate();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!dragging) return;
        int delta = e.Y - dragStartY;
        int target = dragStartValue + (int)Math.Round(delta * dragMaximum / (double)dragTravel);
        setValue(Math.Clamp(target, 0, dragMaximum));
        lastValue = int.MinValue;
        Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left)
        {
            dragging = false;
            Capture = false;
            Invalidate();
        }
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && dragging)
        {
            dragging = false;
            Invalidate();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (getMaximum() <= 0) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var track = GetTrackBounds(); var thumb = GetThumbBounds();
        using (var trackPath = Rounded(track, 5))
        using (var trackBrush = new SolidBrush(Color.FromArgb(34, 48, 69))) e.Graphics.FillPath(trackBrush, trackPath);
        using (var thumbPath = Rounded(thumb, 5))
        using (var thumbBrush = new LinearGradientBrush(thumb, Color.FromArgb(116, 132, 165), Color.FromArgb(151, 133, 244), LinearGradientMode.Vertical)) e.Graphics.FillPath(thumbBrush, thumbPath);
        using var highlight = new Pen(Color.FromArgb(35, 220, 228, 255), 1f);
        e.Graphics.DrawLine(highlight, thumb.Left + 3, thumb.Top + 4, thumb.Right - 3, thumb.Top + 4);
    }

    private static GraphicsPath Rounded(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath(); int d = Math.Max(2, radius * 2);
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure(); return path;
    }
}


// Horizontal counterpart to BoundaryScrollBar, used only on the RAM page.
// The end insets keep the thumb fully inside the track at both extremes.
internal sealed class BoundaryHorizontalScrollBar : Panel
{
    private readonly Func<int> getMaximum;
    private readonly Func<int> getValue;
    private readonly Action<int> setValue;
    private readonly System.Windows.Forms.Timer refreshTimer;
    private int lastMaximum = int.MinValue;
    private int lastValue = int.MinValue;
    private bool dragging;
    private int dragStartX;
    private int dragStartValue;
    private int dragMaximum;
    private int dragTravel;
    private const int ScrollbarHeight = 10;
    private const int ScrollbarBottom = 3;
    private const int LeftInset = 32;
    private const int RightInset = 16;

    public BoundaryHorizontalScrollBar(Func<int> maximum, Func<int> value, Action<int> setter)
    {
        getMaximum = maximum; getValue = value; setValue = setter;
        DoubleBuffered = true; ResizeRedraw = true;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        Cursor = Cursors.Hand;
        refreshTimer = new System.Windows.Forms.Timer { Interval = 60 };
        refreshTimer.Tick += (_, _) =>
        {
            if (IsDisposed || dragging || !IsHandleCreated) return;
            int maximumNow = Math.Max(0, getMaximum());
            int valueNow = Math.Clamp(getValue(), 0, maximumNow);
            bool shouldBeVisible = maximumNow > 0;
            if (Visible != shouldBeVisible) Visible = shouldBeVisible;
            if (maximumNow != lastMaximum || valueNow != lastValue)
            {
                lastMaximum = maximumNow; lastValue = valueNow; Invalidate();
            }
        };
        refreshTimer.Start();
        Disposed += (_, _) => refreshTimer.Dispose();
    }

    private Rectangle GetTrackBounds()
    {
        int width = Math.Max(1, ClientSize.Width - LeftInset - RightInset);
        int y = Math.Max(0, ClientSize.Height - ScrollbarHeight - ScrollbarBottom);
        return new Rectangle(LeftInset, y, width, ScrollbarHeight);
    }

    private Rectangle GetThumbBounds()
    {
        Rectangle track = GetTrackBounds();
        int maximum = Math.Max(0, getMaximum());
        if (maximum <= 0) return Rectangle.Empty;
        int thumbWidth = Math.Min(track.Width, 42);
        thumbWidth = Math.Max(Math.Min(22, track.Width), thumbWidth);
        int travel = Math.Max(0, track.Width - thumbWidth);
        double progress = Math.Clamp(getValue() / (double)maximum, 0d, 1d);
        int x = track.Left + (int)Math.Round(travel * progress);
        x = Math.Clamp(x, track.Left, track.Right - thumbWidth);
        return new Rectangle(x, track.Top, thumbWidth, track.Height);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || getMaximum() <= 0) return;
        Rectangle thumb = GetThumbBounds();
        if (thumb.Contains(e.Location))
        {
            Rectangle track = GetTrackBounds();
            dragging = true; dragStartX = e.X;
            dragStartValue = Math.Clamp(getValue(), 0, Math.Max(0, getMaximum()));
            dragMaximum = Math.Max(0, getMaximum());
            dragTravel = Math.Max(1, track.Width - thumb.Width);
            Capture = true;
        }
        else if (GetTrackBounds().Contains(e.Location))
        {
            int direction = e.X < thumb.Left ? -1 : 1;
            setValue(Math.Clamp(getValue() + direction * Math.Max(1, getMaximum() / 8), 0, getMaximum()));
            lastValue = int.MinValue; Invalidate();
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!dragging) return;
        int delta = e.X - dragStartX;
        int target = dragStartValue + (int)Math.Round(delta * dragMaximum / (double)dragTravel);
        setValue(Math.Clamp(target, 0, dragMaximum));
        lastValue = int.MinValue; Invalidate();
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left) { dragging = false; Capture = false; Invalidate(); }
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && dragging) { dragging = false; Invalidate(); }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (getMaximum() <= 0) return;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle track = GetTrackBounds(); Rectangle thumb = GetThumbBounds();
        using (var trackPath = RoundedHorizontal(track, 5))
        using (var trackBrush = new SolidBrush(Color.FromArgb(34, 48, 69))) e.Graphics.FillPath(trackBrush, trackPath);
        using (var thumbPath = RoundedHorizontal(thumb, 5))
        using (var thumbBrush = new LinearGradientBrush(thumb, Color.FromArgb(116, 132, 165), Color.FromArgb(151, 133, 244), LinearGradientMode.Horizontal)) e.Graphics.FillPath(thumbBrush, thumbPath);
        using var highlight = new Pen(Color.FromArgb(35, 220, 228, 255), 1f);
        e.Graphics.DrawLine(highlight, thumb.Left + 4, thumb.Top + 3, thumb.Left + 4, thumb.Bottom - 3);
    }

    private static GraphicsPath RoundedHorizontal(Rectangle bounds, int radius)
    {
        var path = new GraphicsPath(); int d = Math.Max(2, radius * 2);
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure(); return path;
    }
}
