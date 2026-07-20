using System.Drawing.Drawing2D;

namespace PocketAgents.App;

public sealed class MainForm : Form
{
    private readonly AppServices _services;
    private readonly Icon _appIcon = LoadApplicationIcon();
    private readonly TextBox _botTokenTextBox = new();
    private readonly TextBox _allowedUserTextBox = new();
    private readonly TextBox _proxyTextBox = new();
    private readonly TextBox _workspaceTextBox = new();
    private readonly ToggleSwitch _enabledToggle = new();
    private readonly ToggleSwitch _startupToggle = new();
    private readonly Label _providerLabel = ValueLabel();
    private readonly Label _proxyLabel = ValueLabel();
    private readonly Label _sidebarRunStatusLabel = new SidebarTextLabel();
    private readonly Label _pageTitle = new();
    private readonly TextBox _logTextBox = new();
    private readonly RoundedButton _providerEditButton = new();
    private readonly RoundedButton _proxyDetectButton = new();
    private readonly RoundedButton _proxyEditButton = new();
    private readonly RoundedButton _browseWorkspaceButton = new();
    private readonly TrackBar _fontSizeTrackBar = new();
    private readonly Label _fontSizeLabel = ValueLabel();
    private readonly Panel _contentHost = new();
    private readonly Panel _sidebar = new();
    private readonly List<NavButton> _navButtons = [];
    private readonly List<ThemeButton> _themeButtons = [];
    private readonly NotifyIcon _trayIcon = new();
    private readonly ContextMenuStrip _trayMenu = new();
    private readonly ToolStripMenuItem _trayToggleItem = new("开启");
    private readonly ToolStripMenuItem _trayStatusItem = new("未在运行");
    private ThemePalette _theme = ThemePalettes.Default;
    private string _activePage = "overview";
    private string _logLevelFilter = "INFO";
    private bool _syncingControls;
    private bool _suppressAutoSave;
    private bool _exitRequested;

    public MainForm(AppServices services)
    {
        _services = services;
        Text = "PocketAgents";
        Icon = _appIcon;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(620, 420);
        Size = new Size(680, 460);
        AppConfig initialConfig = _services.ConfigStore.Snapshot();
        float initialFontSize = ClampFontSize(initialConfig.Appearance.FontSize);
        _theme = ThemePalettes.Find(initialConfig.Appearance.Theme);
        Font = new Font("Microsoft YaHei UI", initialFontSize);
        AutoScaleMode = AutoScaleMode.Dpi;

        BuildLayout();
        BuildTrayIcon();
        LoadConfigToUi();
        WireEvents();
        ShowPage("overview");

        _services.Log.EntryAdded += OnLogEntryAdded;
        _services.Log.Info("PocketAgents window opened.");
        _services.Bot.ApplyConfig();
        UpdateStatus();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (Environment.GetCommandLineArgs().Any(arg => arg.Equals("--minimized", StringComparison.OrdinalIgnoreCase)))
        {
            WindowState = FormWindowState.Minimized;
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _services.ConfigStore.Save(ReadConfigFromUi());
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _trayMenu.Dispose();
        _appIcon.Dispose();
        base.OnFormClosing(e);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (!_exitRequested && WindowState == FormWindowState.Minimized)
        {
            Hide();
        }
    }

    private void BuildLayout()
    {
        var shell = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Padding = Padding.Empty,
            Margin = Padding.Empty
        };
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 130));
        shell.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        shell.Controls.Add(BuildSidebar(), 0, 0);
        shell.Controls.Add(BuildMainSurface(), 1, 0);
        Controls.Add(shell);
    }

    private void BuildTrayIcon()
    {
        _trayStatusItem.Enabled = false;
        _trayToggleItem.Click += (_, _) => ToggleBotFromTray();

        var showItem = new ToolStripMenuItem("显示窗口");
        showItem.Click += (_, _) => ShowFromTray();

        var exitItem = new ToolStripMenuItem("退出");
        exitItem.Click += (_, _) =>
        {
            _exitRequested = true;
            Close();
        };

        _trayMenu.Items.Add(_trayStatusItem);
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(_trayToggleItem);
        _trayMenu.Items.Add(showItem);
        _trayMenu.Items.Add(new ToolStripSeparator());
        _trayMenu.Items.Add(exitItem);

        _trayIcon.Icon = _appIcon;
        _trayIcon.ContextMenuStrip = _trayMenu;
        _trayIcon.Visible = true;
        _trayIcon.DoubleClick += (_, _) => ShowFromTray();
    }

    private static Icon LoadApplicationIcon()
    {
        try
        {
            Icon? extracted = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (extracted is not null)
            {
                using (extracted)
                {
                    return (Icon)extracted.Clone();
                }
            }
        }
        catch
        {
        }

        return (Icon)SystemIcons.Application.Clone();
    }

    private void ToggleBotFromTray()
    {
        _enabledToggle.Checked = !_enabledToggle.Checked;
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private Control BuildSidebar()
    {
        _sidebar.Dock = DockStyle.Fill;
        _sidebar.Padding = Padding.Empty;
        _sidebar.Margin = Padding.Empty;
        var navItems = new[]
        {
            CreateNavButton("overview", "常规"),
            CreateNavButton("telegram", "Telegram"),
            CreateNavButton("appearance", "外观"),
            CreateNavButton("logs", "日志")
        };
        for (int i = 0; i < navItems.Length; i++)
        {
            _sidebar.Controls.Add(navItems[i]);
        }

        _sidebarRunStatusLabel.Margin = Padding.Empty;
        _sidebarRunStatusLabel.TextAlign = ContentAlignment.MiddleCenter;
        _sidebarRunStatusLabel.AutoEllipsis = false;
        _sidebarRunStatusLabel.Font = new Font(Font.FontFamily, 8.5F, FontStyle.Bold);
        _sidebar.Controls.Add(_sidebarRunStatusLabel);
        _sidebar.Resize += (_, _) => LayoutSidebar(navItems);
        LayoutSidebar(navItems);
        return _sidebar;
    }

    private NavButton CreateNavButton(string pageKey, string text)
    {
        var button = new NavButton
        {
            PageKey = pageKey,
            Text = text,
            FlatStyle = FlatStyle.Flat,
            Margin = Padding.Empty,
            TextAlign = ContentAlignment.MiddleCenter,
            Font = new Font(Font.FontFamily, 9F, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        button.FlatAppearance.BorderSize = 0;
        button.UseVisualStyleBackColor = false;
        button.Click += (_, _) => ShowPage(pageKey);
        _navButtons.Add(button);
        return button;
    }

    private void LayoutSidebar(IReadOnlyList<NavButton> buttons)
    {
        const int top = 18;
        const int height = 44;
        for (int i = 0; i < buttons.Count; i++)
        {
            buttons[i].Bounds = new Rectangle(0, top + i * height, _sidebar.ClientSize.Width, height);
        }

        _sidebarRunStatusLabel.Bounds = new Rectangle(
            0,
            Math.Max(top + buttons.Count * height, _sidebar.ClientSize.Height - 58),
            _sidebar.ClientSize.Width,
            46);
    }

    private Control BuildMainSurface()
    {
        var main = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Padding = new Padding(18, 14, 14, 14),
            Margin = Padding.Empty
        };
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        main.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Margin = Padding.Empty
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 72));
        _pageTitle.Dock = DockStyle.Fill;
        _pageTitle.TextAlign = ContentAlignment.TopLeft;
        _pageTitle.Padding = new Padding(0, 2, 0, 0);
        _pageTitle.Font = new Font(Font.FontFamily, 13F, FontStyle.Bold);
        _pageTitle.AutoEllipsis = true;
        header.Controls.Add(_pageTitle, 0, 0);

        var switchPanel = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(0, 6, 2, 0),
            Margin = Padding.Empty
        };
        switchPanel.Resize += (_, _) => PositionHeaderToggle(switchPanel);
        switchPanel.Controls.Add(_enabledToggle);
        PositionHeaderToggle(switchPanel);
        header.Controls.Add(switchPanel, 1, 0);

        _contentHost.Dock = DockStyle.Fill;
        _contentHost.Margin = new Padding(0, 6, 0, 0);
        main.Controls.Add(header, 0, 0);
        main.Controls.Add(_contentHost, 0, 1);
        return main;
    }

    private void ShowPage(string pageKey)
    {
        _activePage = pageKey;
        _contentHost.Controls.Clear();
        Control page = pageKey switch
        {
            "telegram" => BuildTelegramPage(),
            "appearance" => BuildAppearancePage(),
            "logs" => BuildLogsPage(),
            _ => BuildOverviewPage()
        };

        _pageTitle.Text = pageKey switch
        {
            "telegram" => "Telegram",
            "appearance" => "外观",
            "logs" => "请求日志",
            _ => "常规"
        };

        _contentHost.Controls.Add(page);
        float fontSize = ClampFontSize(_fontSizeTrackBar.Value == 0 ? Font.Size : _fontSizeTrackBar.Value);
        ApplyFontSizeRecursive(this, fontSize);
        _logTextBox.Font = new Font("Consolas", fontSize);
        ApplyTheme();
    }

    private Control BuildOverviewPage()
    {
        var page = CreateScrollablePage();
        var grid = CreateContentGrid(74, 82, 82, 64);
        page.Controls.Add(grid);
        grid.Controls.Add(CreateMetricCard("cc-switch 提供商", _providerLabel, _providerEditButton, "修改"), 0, 0);
        grid.Controls.Add(CreateProxyCard(), 0, 1);
        grid.Controls.Add(CreateFieldCard("工作目录", "允许 Telegram 发送文件的根目录", _workspaceTextBox, _browseWorkspaceButton, "浏览"), 0, 2);
        grid.Controls.Add(CreateToggleCard("开机自启动", "登录 Windows 后自动启动 PocketAgents", _startupToggle), 0, 3);
        return page;
    }

    private Control BuildTelegramPage()
    {
        var page = CreateScrollablePage();
        var grid = CreateContentGrid(82, 82);
        page.Controls.Add(grid);
        grid.Controls.Add(CreateFieldCard("Bot Token", "Telegram bot 的访问令牌", _botTokenTextBox, usePassword: true), 0, 0);
        grid.Controls.Add(CreateFieldCard("用户 ID", "只允许这个 Telegram 用户控制本机", _allowedUserTextBox), 0, 1);
        return page;
    }

    private Control BuildAppearancePage()
    {
        var page = CreateScrollablePage();
        var grid = CreateContentGrid(108, 74);
        page.Controls.Add(grid);
        grid.Controls.Add(CreateThemeCard(), 0, 0);
        grid.Controls.Add(CreateFontSizeCard(), 0, 1);
        return page;
    }

    private Control BuildLogsPage()
    {
        var page = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = Padding.Empty
        };
        page.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var header = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            Margin = Padding.Empty
        };
        header.Controls.Add(new Label
        {
            Text = "请求日志",
            AutoSize = false,
            Width = 92,
            Height = 32,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font(Font.FontFamily, 11F, FontStyle.Bold),
            AutoEllipsis = true
        });
        var infoButton = CreateSmallButton("信息", 58);
        var debugButton = CreateSmallButton("调试", 58);
        var clearButton = CreateSmallButton("清空", 70);
        infoButton.Click += (_, _) =>
        {
            _logLevelFilter = "INFO";
            RenderLogEntries();
        };
        debugButton.Click += (_, _) =>
        {
            _logLevelFilter = "DEBUG";
            WriteDebugSnapshot();
            RenderLogEntries();
        };
        clearButton.Click += (_, _) => _logTextBox.Clear();
        header.Controls.Add(infoButton);
        header.Controls.Add(debugButton);
        header.Controls.Add(clearButton);

        _logTextBox.Dock = DockStyle.Fill;
        _logTextBox.Multiline = true;
        _logTextBox.ReadOnly = true;
        _logTextBox.ScrollBars = ScrollBars.Vertical;
        _logTextBox.Font = new Font("Consolas", 9F);
        _logTextBox.BorderStyle = BorderStyle.None;
        _logTextBox.Margin = Padding.Empty;

        var logHost = CreateCard();
        logHost.Padding = new Padding(12);
        logHost.Controls.Add(_logTextBox);
        page.Controls.Add(header, 0, 0);
        page.Controls.Add(logHost, 0, 1);
        RenderLogEntries();
        return page;
    }

    private Panel CreateScrollablePage()
    {
        return new Panel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Padding = Padding.Empty,
            Margin = Padding.Empty
        };
    }

    private static TableLayoutPanel CreateContentGrid(params int[] rowHeights)
    {
        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Top,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = rowHeights.Length,
            Padding = Padding.Empty,
            Margin = Padding.Empty
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (int height in rowHeights)
        {
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        }

        return grid;
    }

    private RoundedPanel CreateCard()
    {
        return new RoundedPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(14, 10, 14, 10),
            Margin = new Padding(0, 0, 0, 8),
            Radius = 7
        };
    }

    private Control CreateMetricCard(string title, Label valueLabel, Button? button = null, string? buttonText = null)
    {
        var card = CreateCard();
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, button is null ? 0 : 76));
        grid.Controls.Add(Label(title, ContentAlignment.MiddleLeft, bold: true), 0, 0);
        valueLabel.Dock = DockStyle.Fill;
        valueLabel.TextAlign = ContentAlignment.MiddleLeft;
        valueLabel.AutoEllipsis = true;
        grid.Controls.Add(valueLabel, 1, 0);
        if (button is not null)
        {
            ConfigureButton(button, buttonText ?? button.Text, 68);
            grid.Controls.Add(button, 2, 0);
        }

        card.Controls.Add(grid);
        return card;
    }

    private Control CreateProxyCard()
    {
        var card = CreateCard();
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = Padding.Empty };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 94));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 84));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 84));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.Controls.Add(Label("网络代理", ContentAlignment.MiddleLeft, bold: true), 0, 0);

        _proxyTextBox.Dock = DockStyle.Fill;
        _proxyTextBox.BorderStyle = BorderStyle.FixedSingle;
        _proxyTextBox.Margin = new Padding(0, 12, 8, 10);
        grid.Controls.Add(_proxyTextBox, 1, 0);
        ConfigureButton(_proxyDetectButton, "自动检测", 76);
        ConfigureButton(_proxyEditButton, "手动修改", 76);
        grid.Controls.Add(_proxyDetectButton, 2, 0);
        grid.Controls.Add(_proxyEditButton, 3, 0);
        card.Controls.Add(grid);
        return card;
    }

    private Control CreateFieldCard(
        string title,
        string hint,
        TextBox textBox,
        Button? button = null,
        string? buttonText = null,
        bool usePassword = false)
    {
        var card = CreateCard();
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2, Margin = Padding.Empty };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 94));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, button is null ? 0 : 78));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.Controls.Add(Label(title, ContentAlignment.MiddleLeft, bold: true), 0, 0);
        grid.Controls.Add(Label(hint, ContentAlignment.MiddleLeft), 1, 0);

        textBox.Dock = DockStyle.Fill;
        textBox.UseSystemPasswordChar = usePassword;
        textBox.BorderStyle = BorderStyle.FixedSingle;
        textBox.Margin = new Padding(0, 3, button is null ? 0 : 8, 0);
        grid.Controls.Add(textBox, 1, 1);
        if (button is null)
        {
            grid.SetColumnSpan(textBox, 2);
        }
        else
        {
            ConfigureButton(button, buttonText ?? button.Text, 72);
            grid.Controls.Add(button, 2, 1);
        }

        card.Controls.Add(grid);
        return card;
    }

    private Control CreateThemeCard()
    {
        var card = CreateCard();
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2, Margin = Padding.Empty };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 94));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        grid.Controls.Add(Label("主题配色", ContentAlignment.MiddleLeft, bold: true), 0, 0);

        var buttonPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = true,
            Margin = new Padding(0, 4, 0, 0),
            Padding = Padding.Empty
        };

        _themeButtons.Clear();
        foreach (ThemePalette palette in ThemePalettes.All)
        {
            var button = new ThemeButton
            {
                ThemeName = palette.Name,
                AccentColor = palette.Accent,
                Text = GetThemeDisplayName(palette.Name),
                Width = 108,
                Height = 34,
                Margin = new Padding(0, 3, 8, 3),
                Font = new Font(Font.FontFamily, 9F, FontStyle.Bold),
                Cursor = Cursors.Hand
            };
            button.Click += (_, _) => SetTheme(palette.Name);
            _themeButtons.Add(button);
            buttonPanel.Controls.Add(button);
        }

        grid.Controls.Add(buttonPanel, 1, 1);
        card.Controls.Add(grid);
        UpdateThemeButtons();
        return card;
    }

    private Control CreateFontSizeCard()
    {
        var card = CreateCard();
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 94));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 70));
        grid.Controls.Add(Label("字体大小", ContentAlignment.MiddleLeft, bold: true), 0, 0);

        _fontSizeTrackBar.Dock = DockStyle.Fill;
        ConfigureFontSizeTrackBar();
        _fontSizeTrackBar.TickStyle = TickStyle.None;
        _fontSizeTrackBar.Margin = new Padding(0, 12, 10, 0);
        grid.Controls.Add(_fontSizeTrackBar, 1, 0);

        _fontSizeLabel.TextAlign = ContentAlignment.MiddleRight;
        grid.Controls.Add(_fontSizeLabel, 2, 0);
        card.Controls.Add(grid);
        return card;
    }

    private Control CreateToggleCard(string title, string hint, ToggleSwitch toggle)
    {
        var card = CreateCard();
        var grid = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Margin = Padding.Empty };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 94));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 58));
        grid.Controls.Add(Label(title, ContentAlignment.MiddleLeft, bold: true), 0, 0);
        grid.Controls.Add(Label(hint, ContentAlignment.MiddleLeft), 1, 0);
        grid.Controls.Add(toggle, 2, 0);
        card.Controls.Add(grid);
        return card;
    }

    private Button CreateSmallButton(string text, int width)
    {
        var button = new RoundedButton();
        ConfigureButton(button, text, width);
        return button;
    }

    private static Label Label(
        string text,
        ContentAlignment alignment,
        bool bold = false,
        string? fontName = null,
        float size = 9F)
    {
        return new Label
        {
            Text = text,
            Dock = DockStyle.Fill,
            TextAlign = alignment,
            AutoEllipsis = true,
            Font = new Font(fontName ?? "Microsoft YaHei UI", size, bold ? FontStyle.Bold : FontStyle.Regular)
        };
    }

    private static Label ValueLabel()
    {
        return new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true
        };
    }

    private void LoadConfigToUi()
    {
        AppConfig config = _services.ConfigStore.Snapshot();
        _enabledToggle.Checked = config.Telegram.Enabled;
        _botTokenTextBox.Text = config.Telegram.BotToken;
        _allowedUserTextBox.Text = config.Telegram.AllowedUserId;
        _proxyTextBox.Text = string.IsNullOrWhiteSpace(config.Proxy.HttpProxy)
            ? config.Proxy.HttpsProxy
            : config.Proxy.HttpProxy;
        _workspaceTextBox.Text = config.Files.WorkspaceRoot;
        _startupToggle.Checked = _services.Startup.IsEnabled();
        string savedTheme = string.IsNullOrWhiteSpace(config.Appearance.Theme)
            ? ThemePalettes.Default.Name
            : config.Appearance.Theme;
        _theme = ThemePalettes.Find(savedTheme);
        ConfigureFontSizeTrackBar();
        int fontSize = (int)Math.Round(ClampFontSize(config.Appearance.FontSize));
        _fontSizeTrackBar.Value = Math.Clamp(fontSize, _fontSizeTrackBar.Minimum, _fontSizeTrackBar.Maximum);
        _fontSizeLabel.Text = $"{_fontSizeTrackBar.Value} pt";
    }

    private AppConfig ReadConfigFromUi()
    {
        AppConfig config = _services.ConfigStore.Snapshot();
        string proxy = _proxyTextBox.Text.Trim();
        config.Telegram.Enabled = _enabledToggle.Checked;
        config.Telegram.BotToken = _botTokenTextBox.Text.Trim();
        config.Telegram.AllowedUserId = _allowedUserTextBox.Text.Trim();
        config.Proxy.HttpProxy = proxy;
        config.Proxy.HttpsProxy = proxy;
        config.Files.WorkspaceRoot = _workspaceTextBox.Text.Trim();
        config.Appearance.Theme = _theme.Name;
        config.Appearance.FontSize = _fontSizeTrackBar.Value == 0 ? Font.Size : _fontSizeTrackBar.Value;
        return config;
    }

    private void WireEvents()
    {
        _enabledToggle.CheckedChanged += (_, _) => SaveSettings();
        _startupToggle.CheckedChanged += (_, _) =>
        {
            if (_syncingControls)
            {
                return;
            }

            try
            {
                _services.Startup.SetEnabled(_startupToggle.Checked);
                _services.ConfigStore.Save(ReadConfigFromUi());
                _services.Log.Info(_startupToggle.Checked ? "Startup enabled." : "Startup disabled.");
                UpdateStatus();
            }
            catch (Exception ex)
            {
                _services.Log.Error($"Failed to update startup setting: {ex.Message}");
                SyncStartupToggle();
                MessageBox.Show(this, ex.Message, "开机启动设置失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        };
        _browseWorkspaceButton.MouseDown += (_, _) => _suppressAutoSave = true;
        _browseWorkspaceButton.Click += (_, _) => BrowseWorkspace();
        _providerEditButton.Click += async (_, _) => await OpenCcSwitchAsync();
        _proxyDetectButton.Click += (_, _) => DetectProxy();
        _proxyEditButton.Click += (_, _) =>
        {
            _proxyTextBox.ReadOnly = false;
            _proxyTextBox.Focus();
            _proxyTextBox.SelectAll();
        };
        _proxyTextBox.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter)
            {
                return;
            }

            e.SuppressKeyPress = true;
            SaveSettings();
            SelectNextControl(_proxyTextBox, forward: true, tabStopOnly: true, nested: true, wrap: true);
        };
        _fontSizeTrackBar.ValueChanged += (_, _) => SetFontSize(_fontSizeTrackBar.Value);

        _botTokenTextBox.Leave += (_, _) => SaveSettingsIfNotSuppressed();
        _allowedUserTextBox.Leave += (_, _) => SaveSettingsIfNotSuppressed();
        _proxyTextBox.Leave += (_, _) => SaveSettingsIfNotSuppressed();
        _workspaceTextBox.Leave += (_, _) => SaveSettingsIfNotSuppressed();
    }

    private void SaveSettingsIfNotSuppressed()
    {
        if (_suppressAutoSave)
        {
            return;
        }

        SaveSettings();
    }

    private async Task OpenCcSwitchAsync()
    {
        try
        {
            CcSwitchStartResult result = await _services.CcSwitchRestarter.StartAsync(null, CancellationToken.None);
            _services.Log.Info(result.Message);
            UpdateStatus();
        }
        catch (Exception ex)
        {
            _services.Log.Error($"Failed to open cc-switch: {ex.Message}");
            MessageBox.Show(this, ex.Message, "打开 cc-switch 失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void DetectProxy()
    {
        string proxy = Environment.GetEnvironmentVariable("http_proxy")
            ?? Environment.GetEnvironmentVariable("HTTP_PROXY")
            ?? Environment.GetEnvironmentVariable("https_proxy")
            ?? Environment.GetEnvironmentVariable("HTTPS_PROXY")
            ?? "http://127.0.0.1:7890";
        _proxyTextBox.Text = proxy;
        SaveSettings();
    }

    private void SetFontSize(int fontSize)
    {
        float size = ClampFontSize(fontSize);
        _fontSizeLabel.Text = $"{size:0} pt";
        ApplyFontSizeRecursive(this, size);
        _logTextBox.Font = new Font("Consolas", size);
        _services.ConfigStore.Save(ReadConfigFromUi());
    }

    private static float ClampFontSize(float fontSize)
    {
        if (fontSize <= 0)
        {
            return 9F;
        }

        return Math.Clamp(fontSize, 8F, 12F);
    }

    private void ConfigureFontSizeTrackBar()
    {
        _fontSizeTrackBar.Minimum = 8;
        _fontSizeTrackBar.Maximum = 12;
        _fontSizeTrackBar.SmallChange = 1;
        _fontSizeTrackBar.LargeChange = 1;
    }

    private void SyncStartupToggle()
    {
        _syncingControls = true;
        try
        {
            _startupToggle.Checked = _services.Startup.IsEnabled();
        }
        finally
        {
            _syncingControls = false;
        }
    }

    private static void ApplyFontSizeRecursive(Control control, float size)
    {
        if (control is TextBox textBox && textBox.Multiline)
        {
            return;
        }

        float targetSize = control switch
        {
            NavButton => size,
            SidebarTextLabel => Math.Max(8F, size - 0.5F),
            System.Windows.Forms.Label label when label.Font.Bold => size,
            System.Windows.Forms.Label => size,
            Button => size,
            _ => size
        };
        control.Font = new Font(control.Font.FontFamily, targetSize, control.Font.Style);

        foreach (Control child in control.Controls)
        {
            ApplyFontSizeRecursive(child, size);
        }
    }

    private void SetTheme(string themeName)
    {
        ThemePalette next = ThemePalettes.Find(themeName);
        if (next.Name.Equals(_theme.Name, StringComparison.OrdinalIgnoreCase))
        {
            UpdateThemeButtons();
            return;
        }

        _theme = next;
        ApplyTheme();
        _services.ConfigStore.Save(ReadConfigFromUi());
        _services.Log.Info($"Theme changed to {_theme.Name}.");
    }

    private void SaveSettings()
    {
        try
        {
            AppConfig config = ReadConfigFromUi();
            _services.ConfigStore.Save(config);
            _services.Bot.ApplyConfig();
            _services.Log.Info("Settings saved.");
            UpdateStatus();
        }
        catch (Exception ex)
        {
            _services.Log.Error($"Failed to save settings: {ex.Message}");
            MessageBox.Show(this, ex.Message, "Save failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void BrowseWorkspace()
    {
        try
        {
            using var dialog = new FolderBrowserDialog
            {
                Description = "选择文件发送的工作目录",
                InitialDirectory = Directory.Exists(_workspaceTextBox.Text) ? _workspaceTextBox.Text : AppContext.BaseDirectory,
                ShowNewFolderButton = true,
                AutoUpgradeEnabled = false
            };

            if (dialog.ShowDialog(this) == DialogResult.OK)
            {
                _workspaceTextBox.Text = dialog.SelectedPath;
                SaveSettings();
            }
        }
        catch (Exception ex)
        {
            _services.Log.Error($"Failed to browse workspace: {ex.Message}");
            MessageBox.Show(this, ex.Message, "选择工作目录失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _suppressAutoSave = false;
        }
    }

    private void UpdateStatus()
    {
        bool isRunning = _services.Bot.IsRunning;
        string runStatus = isRunning ? "正在运行" : "未在运行";
        _sidebarRunStatusLabel.Text = runStatus;
        _sidebarRunStatusLabel.ForeColor = isRunning ? _theme.Success : _theme.Danger;
        _trayStatusItem.Text = runStatus;
        _trayToggleItem.Text = isRunning ? "关闭" : "开启";
        _trayIcon.Text = $"PocketAgents - {runStatus}";
        _providerLabel.Text = GetCurrentProviderText();
        string proxy = _proxyTextBox.Text.Trim();
        _proxyLabel.Text = string.IsNullOrWhiteSpace(proxy) ? "未设置" : proxy;
        SyncStartupToggle();
        _sidebarRunStatusLabel.Invalidate();
    }

    private void RenderLogEntries()
    {
        if (_logTextBox.IsDisposed)
        {
            return;
        }

        IEnumerable<LogEntry> entries = _services.Log.Entries;
        if (_logLevelFilter.Equals("INFO", StringComparison.OrdinalIgnoreCase))
        {
            entries = entries.Where(entry => !entry.Level.Equals("DEBUG", StringComparison.OrdinalIgnoreCase));
        }

        _logTextBox.Clear();
        foreach (LogEntry entry in entries)
        {
            _logTextBox.AppendText($"{entry}{Environment.NewLine}");
        }
    }

    private void WriteDebugSnapshot()
    {
        _services.Log.Debug($"Executable: {Application.ExecutablePath}");
        _services.Log.Debug($"Startup command: {_services.Startup.GetRegisteredCommand() ?? "未设置"}");
        _services.Log.Debug($"Bot running: {_services.Bot.IsRunning}");
        _services.Log.Debug($"Proxy: {_proxyTextBox.Text.Trim()}");
        _services.Log.Debug($"Workspace: {_workspaceTextBox.Text.Trim()}");
    }

    private string GetCurrentProviderText()
    {
        try
        {
            CcSwitchCatalog catalog = _services.CcSwitch.LoadCodexProviders();
            CcSwitchProvider? provider = catalog.Providers.FirstOrDefault(item => item.IsCurrent);
            return provider is null ? "未选择" : $"{provider.Name} ({provider.Id})";
        }
        catch
        {
            return "未检测到 cc-switch";
        }
    }

    private void ApplyTheme()
    {
        ApplyThemeRecursive(this, _theme.Background);
        _enabledToggle.ApplyTheme(_theme);
        _startupToggle.ApplyTheme(_theme);
        ApplySidebarText(_sidebar);
        UpdateNavState();
        UpdateThemeButtons();
        UpdateStatus();
        Invalidate(true);
    }

    private void PositionHeaderToggle(Control host)
    {
        _enabledToggle.Location = new Point(
            Math.Max(0, host.ClientSize.Width - _enabledToggle.Width - 4),
            6);
    }

    private void ApplyThemeRecursive(Control control, Color parentBackColor)
    {
        Color childBackColor = parentBackColor;

        switch (control)
        {
            case MainForm:
                control.BackColor = _theme.Background;
                childBackColor = _theme.Background;
                break;
            case RoundedPanel rounded:
                rounded.BackColor = _theme.Surface;
                rounded.BorderColor = _theme.Border;
                childBackColor = _theme.Surface;
                break;
            case TextBox:
            case ComboBox:
                control.BackColor = _theme.Input;
                childBackColor = _theme.Input;
                break;
            case NavButton nav:
                bool active = nav.PageKey.Equals(_activePage, StringComparison.OrdinalIgnoreCase);
                nav.BackColor = active ? _theme.NavActive : _theme.Sidebar;
                nav.FlatAppearance.MouseOverBackColor = _theme.NavHover;
                childBackColor = nav.BackColor;
                break;
            case ThemeButton themeButton:
                ApplyThemeButtonStyle(themeButton);
                childBackColor = themeButton.BackColor;
                break;
            case Button button:
                button.BackColor = _theme.Button;
                button.FlatAppearance.BorderColor = _theme.Button;
                button.FlatAppearance.MouseOverBackColor = _theme.Accent;
                childBackColor = _theme.Button;
                break;
            default:
                control.BackColor = ReferenceEquals(control, _sidebar) ? _theme.Sidebar : parentBackColor;
                childBackColor = control.BackColor;
                break;
        }

        control.ForeColor = control is Button and not NavButton ? _theme.ButtonText : _theme.Text;
        foreach (Control child in control.Controls)
        {
            ApplyThemeRecursive(child, childBackColor);
        }
    }

    private void UpdateNavState()
    {
        foreach (NavButton button in _navButtons)
        {
            bool active = button.PageKey.Equals(_activePage, StringComparison.OrdinalIgnoreCase);
            button.BackColor = active ? _theme.NavActive : _theme.Sidebar;
            button.ForeColor = _theme.SidebarText;
            button.FlatAppearance.MouseOverBackColor = _theme.NavHover;
        }
    }

    private void UpdateThemeButtons()
    {
        foreach (ThemeButton button in _themeButtons)
        {
            ApplyThemeButtonStyle(button);
            button.Invalidate();
        }
    }

    private void ApplyThemeButtonStyle(ThemeButton button)
    {
        bool selected = button.ThemeName.Equals(_theme.Name, StringComparison.OrdinalIgnoreCase);
        button.BackColor = selected ? _theme.Accent : _theme.Input;
        button.ForeColor = selected ? Color.White : _theme.Text;
        button.BorderColor = selected ? _theme.Accent : _theme.Border;
        button.BorderThickness = selected ? 2 : 1;
        button.FlatAppearance.BorderColor = button.BorderColor;
        button.FlatAppearance.MouseOverBackColor = selected ? _theme.Accent : _theme.NavHover;
        button.Selected = selected;
    }

    private static string GetThemeDisplayName(string themeName)
    {
        return themeName switch
        {
            "Clash Dark" => "深色",
            "Graphite" => "石墨",
            "Cloud" => "浅色",
            _ => themeName
        };
    }

    private void ApplySidebarText(Control control)
    {
        control.ForeColor = _theme.SidebarText;
        foreach (Control child in control.Controls)
        {
            ApplySidebarText(child);
        }

    }

    private static void ConfigureButton(Button button, string text, int width)
    {
        button.Text = text;
        button.Width = width;
        button.Height = 32;
        button.Margin = new Padding(6, 4, 6, 4);
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 0;
        button.TextAlign = ContentAlignment.MiddleCenter;
        button.UseVisualStyleBackColor = false;
        button.Cursor = Cursors.Hand;
    }

    private void OnLogEntryAdded(object? sender, LogEntry entry)
    {
        if (IsDisposed)
        {
            return;
        }

        if (InvokeRequired)
        {
            BeginInvoke(() => OnLogEntryAdded(sender, entry));
            return;
        }

        if (_logLevelFilter.Equals("INFO", StringComparison.OrdinalIgnoreCase)
            && entry.Level.Equals("DEBUG", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _logTextBox.AppendText($"{entry}{Environment.NewLine}");
        UpdateStatus();
    }
}

internal sealed class NavButton : Button
{
    public string PageKey { get; set; } = "";

    public NavButton()
    {
        SetStyle(
            ControlStyles.UserPaint
            | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        using var fill = new SolidBrush(BackColor);
        e.Graphics.FillRectangle(fill, ClientRectangle);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var textBrush = new SolidBrush(ForeColor);
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        e.Graphics.DrawString(Text, Font, textBrush, ClientRectangle, format);
    }
}

internal sealed class SidebarTextLabel : Label
{
    public SidebarTextLabel()
    {
        SetStyle(
            ControlStyles.UserPaint
            | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        using var fill = new SolidBrush(BackColor);
        e.Graphics.FillRectangle(fill, ClientRectangle);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var textBrush = new SolidBrush(ForeColor);
        using var format = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        e.Graphics.DrawString(Text, Font, textBrush, ClientRectangle, format);
    }
}

internal class RoundedButton : Button
{
    public int Radius { get; set; } = 7;

    public Color BorderColor { get; set; } = Color.Transparent;

    public int BorderThickness { get; set; }

    public RoundedButton()
    {
        SetStyle(
            ControlStyles.UserPaint
            | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Parent?.BackColor ?? BackColor);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle rect = ClientRectangle;
        rect.Width -= 1;
        rect.Height -= 1;
        using GraphicsPath path = CreateRoundRect(rect, Radius);
        using var fill = new SolidBrush(BackColor);
        using var textBrush = new SolidBrush(ForeColor);
        e.Graphics.FillPath(fill, path);
        if (BorderThickness > 0)
        {
            using var border = new Pen(BorderColor, BorderThickness);
            e.Graphics.DrawPath(border, path);
        }

        TextRenderer.DrawText(
            e.Graphics,
            Text,
            Font,
            rect,
            ForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    private static GraphicsPath CreateRoundRect(Rectangle rect, int radius)
    {
        int diameter = Math.Max(1, radius * 2);
        var path = new GraphicsPath();
        path.AddArc(rect.Left, rect.Top, diameter, diameter, 180, 90);
        path.AddArc(rect.Right - diameter, rect.Top, diameter, diameter, 270, 90);
        path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal sealed class ThemeButton : RoundedButton
{
    public string ThemeName { get; set; } = "";

    public Color AccentColor { get; set; } = Color.White;

    public bool Selected { get; set; }
}

internal sealed class RoundedPanel : Panel
{
    public int Radius { get; set; } = 7;

    public Color BorderColor { get; set; } = Color.FromArgb(84, 84, 96);

    public RoundedPanel()
    {
        DoubleBuffered = true;
        Resize += (_, _) => UpdateRegion();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle rect = ClientRectangle;
        rect.Width -= 1;
        rect.Height -= 1;
        using GraphicsPath path = CreateRoundRect(rect, Radius);
        using var border = new Pen(BorderColor);
        e.Graphics.DrawPath(border, path);
    }

    private void UpdateRegion()
    {
        if (Width <= 0 || Height <= 0)
        {
            return;
        }

        Rectangle rect = ClientRectangle;
        using GraphicsPath path = CreateRoundRect(rect, Radius);
        Region = new Region(path);
    }

    private static GraphicsPath CreateRoundRect(Rectangle rect, int radius)
    {
        int diameter = Math.Max(1, radius * 2);
        var path = new GraphicsPath();
        path.AddArc(rect.Left, rect.Top, diameter, diameter, 180, 90);
        path.AddArc(rect.Right - diameter, rect.Top, diameter, diameter, 270, 90);
        path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal sealed class ToggleSwitch : CheckBox
{
    private ThemePalette _theme = ThemePalettes.Default;

    public ToggleSwitch()
    {
        SetStyle(
            ControlStyles.UserPaint
            | ControlStyles.AllPaintingInWmPaint
            | ControlStyles.OptimizedDoubleBuffer
            | ControlStyles.ResizeRedraw,
            true);
        Width = 42;
        Height = 24;
        Appearance = Appearance.Button;
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Text = "";
        Cursor = Cursors.Hand;
        Margin = new Padding(3, 4, 3, 3);
    }

    public void ApplyTheme(ThemePalette theme)
    {
        _theme = theme;
        BackColor = Parent?.BackColor ?? theme.Background;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Rectangle track = new(6, 6, Width - 12, Height - 12);
        using GraphicsPath path = CreateRoundRect(track, track.Height / 2);
        using var fill = new SolidBrush(_theme.ToggleOff);
        e.Graphics.FillPath(fill, path);

        int knobSize = Math.Max(9, track.Height - 2);
        int knobX = Checked ? track.Right - knobSize - 1 : track.Left + 1;
        Rectangle knob = new(knobX, track.Top + 1, knobSize, knobSize);
        using var knobBrush = new SolidBrush(Checked ? _theme.Success : _theme.Danger);
        e.Graphics.FillEllipse(knobBrush, knob);
    }

    private static GraphicsPath CreateRoundRect(Rectangle rect, int radius)
    {
        int diameter = Math.Max(1, radius * 2);
        var path = new GraphicsPath();
        path.AddArc(rect.Left, rect.Top, diameter, diameter, 180, 90);
        path.AddArc(rect.Right - diameter, rect.Top, diameter, diameter, 270, 90);
        path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(rect.Left, rect.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}

internal sealed record ThemePalette(
    string Name,
    Color Background,
    Color Sidebar,
    Color Surface,
    Color Input,
    Color Border,
    Color Text,
    Color SidebarText,
    Color Accent,
    Color Button,
    Color ButtonText,
    Color NavActive,
    Color NavHover,
    Color Success,
    Color Danger,
    Color ToggleOff);

internal static class ThemePalettes
{
    public static IReadOnlyList<ThemePalette> All { get; } =
    [
        new(
            "Clash Dark",
            Color.FromArgb(42, 40, 55),
            Color.FromArgb(68, 68, 82),
            Color.FromArgb(104, 104, 113),
            Color.FromArgb(45, 42, 58),
            Color.FromArgb(82, 78, 94),
            Color.White,
            Color.White,
            Color.FromArgb(28, 171, 201),
            Color.FromArgb(112, 112, 120),
            Color.White,
            Color.FromArgb(52, 50, 66),
            Color.FromArgb(76, 76, 90),
            Color.FromArgb(62, 201, 126),
            Color.FromArgb(216, 67, 67),
            Color.FromArgb(64, 61, 67)),
        new(
            "Graphite",
            Color.FromArgb(32, 34, 38),
            Color.FromArgb(43, 46, 52),
            Color.FromArgb(52, 56, 64),
            Color.FromArgb(35, 38, 43),
            Color.FromArgb(74, 78, 86),
            Color.FromArgb(235, 238, 242),
            Color.FromArgb(235, 238, 242),
            Color.FromArgb(54, 163, 121),
            Color.FromArgb(76, 82, 92),
            Color.White,
            Color.FromArgb(39, 42, 48),
            Color.FromArgb(58, 62, 70),
            Color.FromArgb(54, 198, 128),
            Color.FromArgb(218, 73, 73),
            Color.FromArgb(65, 65, 65)),
        new(
            "Cloud",
            Color.FromArgb(244, 247, 250),
            Color.FromArgb(38, 45, 56),
            Color.White,
            Color.FromArgb(250, 252, 253),
            Color.FromArgb(220, 226, 232),
            Color.FromArgb(28, 36, 44),
            Color.White,
            Color.FromArgb(32, 132, 170),
            Color.FromArgb(32, 132, 170),
            Color.White,
            Color.FromArgb(32, 132, 170),
            Color.FromArgb(52, 61, 75),
            Color.FromArgb(42, 174, 112),
            Color.FromArgb(210, 70, 70),
            Color.FromArgb(190, 196, 202))
    ];

    public static ThemePalette Default { get; } = All[0];

    public static ThemePalette Find(string? name)
    {
        return All.FirstOrDefault(theme => theme.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? Default;
    }
}
