using System.Diagnostics;

namespace PocketCodex.App;

public sealed class MainForm : Form
{
    private readonly AppServices _services;
    private readonly TextBox _botTokenTextBox = new();
    private readonly TextBox _allowedUserTextBox = new();
    private readonly TextBox _httpProxyTextBox = new();
    private readonly TextBox _httpsProxyTextBox = new();
    private readonly TextBox _codexBaseUrlTextBox = new();
    private readonly TextBox _workspaceTextBox = new();
    private readonly CheckBox _enabledCheckBox = new();
    private readonly CheckBox _startupCheckBox = new();
    private readonly Label _statusLabel = new();
    private readonly TextBox _logTextBox = new();
    private readonly Button _saveButton = new();
    private readonly Button _startButton = new();
    private readonly Button _stopButton = new();
    private readonly Button _openDataButton = new();
    private readonly Button _browseWorkspaceButton = new();
    private readonly Button _detectCodexButton = new();

    public MainForm(AppServices services)
    {
        _services = services;
        Text = "PocketCodex";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(920, 620);
        Size = new Size(1040, 700);
        Font = new Font("Segoe UI", 9F);

        BuildLayout();
        LoadConfigToUi();
        WireEvents();

        _services.Log.EntryAdded += OnLogEntryAdded;
        _services.Log.Info("PocketCodex window opened.");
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
        base.OnFormClosing(e);
    }

    private void BuildLayout()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Padding = new Padding(14)
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 44));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 56));

        root.Controls.Add(BuildStatusPanel(), 0, 0);
        root.Controls.Add(BuildSettingsPanel(), 1, 0);
        Controls.Add(root);
    }

    private Control BuildStatusPanel()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(0, 0, 10, 0)
        };
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));

        var title = new Label
        {
            Text = "PocketCodex",
            Dock = DockStyle.Fill,
            Font = new Font(Font.FontFamily, 16F, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleLeft
        };

        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.TextAlign = ContentAlignment.MiddleLeft;

        var controls = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false
        };
        ConfigureButton(_startButton, "Start");
        ConfigureButton(_stopButton, "Stop");
        ConfigureButton(_openDataButton, "Open Data");
        controls.Controls.AddRange([_startButton, _stopButton, _openDataButton]);

        _logTextBox.Dock = DockStyle.Fill;
        _logTextBox.Multiline = true;
        _logTextBox.ReadOnly = true;
        _logTextBox.ScrollBars = ScrollBars.Vertical;
        _logTextBox.Font = new Font("Consolas", 9F);

        var hint = new Label
        {
            Text = "Telegram commands: /projects, /threads, /use, /status, /send",
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };

        panel.Controls.Add(title, 0, 0);
        panel.Controls.Add(_statusLabel, 0, 1);
        panel.Controls.Add(controls, 0, 2);
        panel.Controls.Add(_logTextBox, 0, 3);
        panel.Controls.Add(hint, 0, 4);
        return panel;
    }

    private Control BuildSettingsPanel()
    {
        var group = new GroupBox
        {
            Dock = DockStyle.Fill,
            Text = "Settings",
            Padding = new Padding(14)
        };

        var grid = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 3,
            RowCount = 11
        };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));

        for (int i = 0; i < 10; i++)
        {
            grid.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        }
        grid.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        _enabledCheckBox.Text = "Enable Telegram bot";
        _enabledCheckBox.Dock = DockStyle.Fill;
        grid.Controls.Add(_enabledCheckBox, 1, 0);

        _startupCheckBox.Text = "Start with Windows";
        _startupCheckBox.Dock = DockStyle.Fill;
        grid.Controls.Add(_startupCheckBox, 1, 1);

        AddLabeledTextBox(grid, 2, "Bot token", _botTokenTextBox, usePassword: true);
        AddLabeledTextBox(grid, 3, "Allowed user ID", _allowedUserTextBox);
        AddLabeledTextBox(grid, 4, "HTTP proxy", _httpProxyTextBox);
        AddLabeledTextBox(grid, 5, "HTTPS proxy", _httpsProxyTextBox);
        AddLabeledTextBox(grid, 6, "Codex HTTP URL", _codexBaseUrlTextBox);
        ConfigureButton(_detectCodexButton, "Detect");
        grid.Controls.Add(_detectCodexButton, 2, 6);

        AddLabeledTextBox(grid, 7, "Workspace", _workspaceTextBox);

        ConfigureButton(_browseWorkspaceButton, "Browse");
        grid.Controls.Add(_browseWorkspaceButton, 2, 7);

        _saveButton.Text = "Save";
        _saveButton.Dock = DockStyle.Left;
        _saveButton.Width = 120;
        grid.Controls.Add(_saveButton, 1, 9);

        var routeInfo = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Vertical,
            Text = "Codex control status:\r\n" +
                "Current Codex desktop builds may expose IPC instead of HTTP.\r\n" +
                "If Detect reports Codex IPC only, project/thread sync and approvals need the IPC adapter before they can work.\r\n\r\n" +
                "HTTP route defaults, when an HTTP endpoint exists:\r\n" +
                "/api/projects\r\n" +
                "/api/projects/{projectId}/threads\r\n" +
                "/api/threads/{threadId}/messages\r\n\r\n" +
                "Advanced route editing is available in data\\config.json while the app is closed."
        };
        grid.Controls.Add(routeInfo, 0, 10);
        grid.SetColumnSpan(routeInfo, 3);

        group.Controls.Add(grid);
        return group;
    }

    private static void AddLabeledTextBox(
        TableLayoutPanel grid,
        int row,
        string label,
        TextBox textBox,
        bool usePassword = false)
    {
        var labelControl = new Label
        {
            Text = label,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft
        };

        textBox.Dock = DockStyle.Fill;
        textBox.UseSystemPasswordChar = usePassword;

        grid.Controls.Add(labelControl, 0, row);
        grid.Controls.Add(textBox, 1, row);
    }

    private static void ConfigureButton(Button button, string text)
    {
        button.Text = text;
        button.Width = 94;
        button.Height = 32;
        button.Margin = new Padding(0, 5, 8, 5);
    }

    private void LoadConfigToUi()
    {
        AppConfig config = _services.ConfigStore.Snapshot();
        _enabledCheckBox.Checked = config.Telegram.Enabled;
        _botTokenTextBox.Text = config.Telegram.BotToken;
        _allowedUserTextBox.Text = config.Telegram.AllowedUserId;
        _httpProxyTextBox.Text = config.Proxy.HttpProxy;
        _httpsProxyTextBox.Text = config.Proxy.HttpsProxy;
        _codexBaseUrlTextBox.Text = config.Codex.BaseUrl;
        _workspaceTextBox.Text = config.Files.WorkspaceRoot;
        _startupCheckBox.Checked = _services.Startup.IsEnabled();
    }

    private AppConfig ReadConfigFromUi()
    {
        AppConfig config = _services.ConfigStore.Snapshot();
        config.Telegram.Enabled = _enabledCheckBox.Checked;
        config.Telegram.BotToken = _botTokenTextBox.Text.Trim();
        config.Telegram.AllowedUserId = _allowedUserTextBox.Text.Trim();
        config.Proxy.HttpProxy = _httpProxyTextBox.Text.Trim();
        config.Proxy.HttpsProxy = _httpsProxyTextBox.Text.Trim();
        config.Codex.BaseUrl = _codexBaseUrlTextBox.Text.Trim();
        config.Files.WorkspaceRoot = _workspaceTextBox.Text.Trim();
        return config;
    }

    private void WireEvents()
    {
        _saveButton.Click += (_, _) => SaveSettings();
        _startButton.Click += (_, _) =>
        {
            _enabledCheckBox.Checked = true;
            SaveSettings();
        };
        _stopButton.Click += (_, _) =>
        {
            _enabledCheckBox.Checked = false;
            SaveSettings();
        };
        _openDataButton.Click += (_, _) => OpenDataDirectory();
        _browseWorkspaceButton.Click += (_, _) => BrowseWorkspace();
        _detectCodexButton.Click += async (_, _) => await DetectCodexAsync();
    }

    private void SaveSettings()
    {
        try
        {
            AppConfig config = ReadConfigFromUi();
            _services.ConfigStore.Save(config);
            _services.Startup.SetEnabled(_startupCheckBox.Checked);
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

    private void OpenDataDirectory()
    {
        try
        {
            Directory.CreateDirectory(_services.Paths.DataDirectory);
            Process.Start(new ProcessStartInfo
            {
                FileName = _services.Paths.DataDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Open Data failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void BrowseWorkspace()
    {
        using var dialog = new FolderBrowserDialog
        {
            Description = "Select workspace root for file sending",
            InitialDirectory = Directory.Exists(_workspaceTextBox.Text) ? _workspaceTextBox.Text : AppContext.BaseDirectory,
            UseDescriptionForTitle = true
        };

        if (dialog.ShowDialog(this) == DialogResult.OK)
        {
            _workspaceTextBox.Text = dialog.SelectedPath;
        }
    }

    private async Task DetectCodexAsync()
    {
        _detectCodexButton.Enabled = false;
        _services.Log.Info("Detecting local Codex control endpoint...");
        try
        {
            CodexEndpointDetectionResult result = await CodexEndpointDetector.DetectAsync(CancellationToken.None);
            _services.Log.Info(result.Message);
            if (result.CandidatePorts.Count > 0)
            {
                _services.Log.Info($"Candidate Codex ports: {string.Join(", ", result.CandidatePorts)}");
            }
            if (result.NamedPipes.Count > 0)
            {
                _services.Log.Info($"Codex IPC pipes: {string.Join(", ", result.NamedPipes)}");
            }

            if (result.IsFound && result.BaseUrl is not null)
            {
                _codexBaseUrlTextBox.Text = result.BaseUrl;
                SaveSettings();
            }
            else
            {
                _services.Log.Info("Telegram polling can still run. Codex project/thread commands, desktop conversation sync, and approval buttons require a supported Codex control adapter.");
            }
        }
        catch (Exception ex)
        {
            _services.Log.Error($"Codex detection failed: {ex.Message}");
            MessageBox.Show(this, ex.Message, "Codex detection failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _detectCodexButton.Enabled = true;
        }
    }

    private void UpdateStatus()
    {
        _statusLabel.Text = _services.Bot.IsRunning
            ? "Status: Telegram bot running"
            : "Status: Telegram bot stopped";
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

        _logTextBox.AppendText($"{entry}{Environment.NewLine}");
        UpdateStatus();
    }
}
