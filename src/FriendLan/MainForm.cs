namespace FriendLan;

public sealed class MainForm : Form
{
    private readonly Button _host = MakeButton("Создать сеть");
    private readonly Button _invite = MakeButton("Новый код для друга");
    private readonly Button _join = MakeButton("Войти по приглашению");
    private readonly Button _accept = MakeButton("Принять ответ друга");
    private readonly Button _stop = MakeButton("Отключиться");
    private readonly Button _copy = MakeButton("Скопировать мой код");
    private readonly Button _applyName = MakeButton("Применить");
    private readonly Button _diagnostics = MakeButton("Диагностика");
    private readonly Button _saveLog = MakeButton("Сохранить лог…");
    private readonly Button _checkUpdates = MakeButton("Проверить обновления");
    private CancellationTokenSource? _updateCancel;
    private bool _installingUpdate;
    private readonly Button _retryDirect = MakeButton("Повторить прямые");
    private readonly CheckBox _direct = new() { Text = "Прямые соединения", Checked = true, AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
    private readonly Label _connectionNote = new() { AutoSize = true, MaximumSize = new Size(880, 0) };
    private readonly TextBox _name = new() { Dock = DockStyle.Fill, MaxLength = ClientName.MaxLength };
    private readonly string _preferencesFile = Path.Combine(AppContext.BaseDirectory, "client-settings.json");
    private string _displayName = ClientName.Default;
    private readonly CheckBox _compatibility = new() { Text = "Совместимость с AmneziaVPN", Checked = true, AutoSize = true, Padding = new Padding(0, 6, 0, 0) };
    private readonly TextBox _stun = new() { Text = PeerLink.DefaultStun, Dock = DockStyle.Fill };
    private readonly TextBox _outgoing = CodeBox(true);
    private readonly TextBox _incoming = CodeBox(false);
    private readonly TextBox _log = CodeBox(true);
    private readonly ListBox _peers = new() { Dock = DockStyle.Fill, IntegralHeight = false, HorizontalScrollbar = true };
    private readonly Label _address = new() { Text = "Сеть не запущена", AutoSize = true, Font = new Font("Segoe UI", 14, FontStyle.Bold) };
    private readonly Label _hint = new() { AutoSize = true, MaximumSize = new Size(880, 0), Text = "Ведущий создаёт сеть. Остальные получают его приглашение и возвращают код ответа." };
    private readonly Label _stats = new() { AutoSize = true };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly DiagnosticJournal _journal = new();
    private string _lastDiagnostics = "Сеанс ещё не создавался.";
    private string[] _lastDiagnosticAddresses = [];
    private NetworkSession? _session;
    private bool _busy, _closing, _closed;

    public MainForm(bool startHost = false)
    {
        _displayName = ClientPreferences.LoadName(_preferencesFile);
        _name.Text = _displayName;
        UpdateTitle();
        Font = new Font("Segoe UI", 10);
        BackColor = Color.FromArgb(246, 248, 252);
        MinimumSize = new Size(900, 680);
        var screen = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Size = new Size(Math.Min(1120, screen.Width - 24), Math.Min(1000, screen.Height - 24));
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;

        Padding = new Padding(16);
        var panes = new SplitContainer
        {
            Name = "events-splitter", Dock = DockStyle.Fill, Orientation = Orientation.Horizontal,
            Size = new Size(ClientSize.Width - 32, ClientSize.Height - 32), SplitterWidth = 7,
            Panel1MinSize = 230, Panel2MinSize = 180, FixedPanel = FixedPanel.Panel2
        };
        panes.SplitterDistance = Math.Max(230, panes.Height - 290);
        panes.Panel1.AutoScroll = true;
        var layout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, RowCount = 12, Padding = new Padding(4, 0, 4, 6) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var height in new[] { 42f, 26, 38, 34, 46, 44, 166, 44, 27, 80, 27 })
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        var title = new Label { Text = "FriendLan", Font = new Font("Segoe UI", 23, FontStyle.Bold), ForeColor = Color.FromArgb(28, 73, 145), AutoSize = true };
        layout.Controls.Add(title);
        layout.Controls.Add(new Label { Text = "Игровая сеть через интернет · Windows x64 · без VPS", AutoSize = true });
        var nameRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3 };
        nameRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 128));
        nameRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        nameRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        nameRow.Controls.Add(new Label { Text = "Ваше имя", AutoSize = true });
        nameRow.Controls.Add(_name); nameRow.Controls.Add(_applyName);
        layout.Controls.Add(nameRow);
        var stunRow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
        stunRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 128));
        stunRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        stunRow.Controls.Add(new Label { Text = "STUN-сервер", AutoSize = true }); stunRow.Controls.Add(_stun);
        layout.Controls.Add(stunRow);
        layout.Controls.Add(Row(_host, _invite, _stop, _compatibility));
        layout.Controls.Add(_address);
        var codes = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3 };
        codes.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50)); codes.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        codes.RowStyles.Add(new RowStyle(SizeType.Absolute, 26)); codes.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); codes.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        codes.Controls.Add(new Label { Text = "1. Мой код — отправьте другу целиком", AutoSize = true }, 0, 0);
        codes.Controls.Add(new Label { Text = "2. Код от друга — вставьте сюда", AutoSize = true }, 1, 0);
        codes.Controls.Add(_outgoing, 0, 1); codes.Controls.Add(_incoming, 1, 1);
        codes.Controls.Add(Row(_copy), 0, 2); codes.Controls.Add(Row(_join, _accept), 1, 2);
        layout.Controls.Add(codes);
        layout.Controls.Add(Row(_direct, _retryDirect));
        layout.Controls.Add(new Label { Text = "Участники / состояние соединения", AutoSize = true });
        layout.Controls.Add(_peers);
        layout.Controls.Add(_stats);
        var hints = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, RowCount = 2 };
        hints.Controls.Add(_hint); hints.Controls.Add(_connectionNote); layout.Controls.Add(hints);
        panes.Panel1.Controls.Add(layout);
        var bottom = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        bottom.RowStyles.Add(new RowStyle(SizeType.Absolute, 44)); bottom.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        bottom.Controls.Add(Row(new Label { Text = "События", AutoSize = true, Padding = new Padding(0, 8, 12, 0) }, _saveLog, _diagnostics, _checkUpdates));
        _log.Name = "events-log"; _log.WordWrap = false; _log.ScrollBars = ScrollBars.Both;
        bottom.Controls.Add(_log); panes.Panel2.Controls.Add(bottom);
        Controls.Add(panes);

        _host.Click += async (_, _) => await Perform(CreateHostAsync);
        _invite.Click += async (_, _) => await Perform(async () =>
        {
            _outgoing.Text = await _session!.InviteAsync();
            _incoming.Clear();
            Log("Новое приглашение готово. Оно предназначено одному участнику и действует 15 минут.");
        });
        _join.Click += async (_, _) => await Perform(async () =>
        {
            var offer = InviteCode.Decode(_incoming.Text);
            var result = await NetworkSession.JoinAsync(offer, CheckStun(), _compatibility.Checked, SaveName(), _direct.Checked, Trace);
            _session = result.Session; Subscribe(); _outgoing.Text = result.Answer;
            if (_session.CompatibilityActive) Log("Совместимость с AmneziaVPN активна для игровой подсети.");
            _hint.Text = "Верните свой код ведущему до окончания проверки. После подключения используйте IP участника, который создаст сервер игры.";
            Log("Код ответа готов. Отправьте его ведущему сейчас. Ваш IP: " + _session.LocalIp);
        });
        _accept.Click += async (_, _) => await Perform(() =>
        {
            _session!.Accept(_incoming.Text);
            _incoming.Clear();
            Log("Ответ принят. Проверяем прямое соединение…");
            return Task.CompletedTask;
        });
        _stop.Click += async (_, _) => await Perform(StopAsync);
        _saveLog.Click += async (_, _) => await Perform(SaveDiagnosticLogAsync);
        _checkUpdates.Click += async (_, _) => { if (_updateCancel != null) _updateCancel.Cancel(); else await Perform(CheckUpdatesAsync); };
        _direct.CheckedChanged += (_, _) => _session?.SetDirectConnections(_direct.Checked);
        _retryDirect.Click += (_, _) => { _session?.RetryDirectConnections(); Log("Запрошена повторная проверка прямых соединений."); };
        _diagnostics.Click += (_, _) =>
        {
            try { if (_session != null) { Clipboard.SetText(_session.GetDiagnostics()); Log("Диагностика скопирована. Для разбора ошибки нужны отчёты обеих сторон."); } }
            catch (Exception ex) { MessageBox.Show(this, "Не удалось скопировать диагностику: " + ex.Message); }
        };
        _applyName.Click += async (_, _) => await Perform(() =>
        {
            string name = SaveName();
            _session?.Rename(name);
            if (_outgoing.TextLength > 0)
            {
                try { _outgoing.Text = (InviteCode.Decode(_outgoing.Text) with { Name = name }).Encode(); }
                catch (FormatException) { }
            }
            Log("Ваше имя: " + name);
            return Task.CompletedTask;
        });
        _copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(_outgoing.Text); Log("Код скопирован."); }
            catch (Exception ex) { MessageBox.Show(this, "Не удалось скопировать: " + ex.Message); }
        };
        _timer.Tick += (_, _) => RefreshState();
        _timer.Start();
        FormClosing += ClosingAsync;
        Shown += async (_, _) => { if (startHost) await Perform(CreateHostAsync, showDialog: false); };
        Log(_journal.FilePath != null ? "Автоматический журнал: " + _journal.FilePath : "Журнал хранится в памяти: " + _journal.WriteError);
        ReadUpdateStatus();
        RefreshState();
    }

    private async Task CreateHostAsync()
    {
        _session = await NetworkSession.HostAsync(CheckStun(), _compatibility.Checked, SaveName(), _direct.Checked, Trace);
        Subscribe();
        _outgoing.Text = await _session.InviteAsync();
        _hint.Text = "Отправьте приглашение одному другу. Вставьте его ответ и нажмите «Принять ответ друга». Для следующего участника создайте новый код.";
        Log("Сеть создана. Ваш IP: " + _session.LocalIp);
        if (_session.CompatibilityActive) Log("Совместимость с AmneziaVPN активна для игровой подсети.");
    }

    private string SaveName()
    {
        string name = ClientName.Normalize(_name.Text);
        ClientPreferences.SaveName(_preferencesFile, name);
        _name.Text = _displayName = name;
        UpdateTitle();
        return name;
    }

    private void UpdateTitle() => Text = $"FriendLan · {_displayName} · прототип {Updates.CurrentVersion.ToString(3)}";

    private void ReadUpdateStatus()
    {
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, "update-status.json");
            if (!File.Exists(path)) return;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            Log("Последнее обновление: " + doc.RootElement.GetProperty("Message").GetString());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or KeyNotFoundException)
        { Log("Не удалось прочитать результат обновления: " + ex.Message); }
    }

    private async Task CheckUpdatesAsync()
    {
        _updateCancel = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        _checkUpdates.Text = "Отменить проверку"; RefreshState();
        try
        {
            Log("Проверка обновлений: https://github.com/" + Updates.Repository);
            var update = await Updates.CheckAsync(_updateCancel.Token);
            if (update == null) { Log("Установлена актуальная версия."); MessageBox.Show(this, "Установлена актуальная версия FriendLan.", "Обновления"); return; }
            if (MessageBox.Show(this, $"Доступна FriendLan {update.Version.ToString(3)} ({update.Size / 1048576.0:F1} МБ).\n\nСкачать и установить? После проверки файлов текущая сеть будет остановлена, а программа перезапущена. Ваше имя и логи сохранятся.",
                "Обновление FriendLan", MessageBoxButtons.YesNo, MessageBoxIcon.Information) != DialogResult.Yes) return;
            var progress = new Progress<string>(message =>
            {
                _checkUpdates.Text = "Отменить загрузку";
                if (!message.EndsWith('%') || message.EndsWith(": 0%") || message.EndsWith(": 25%") || message.EndsWith(": 50%") || message.EndsWith(": 75%") || message.EndsWith(": 100%")) Log(message);
            });
            var prepared = await Updates.PrepareAsync(update, AppContext.BaseDirectory, progress, _updateCancel.Token);
            _updateCancel.Token.ThrowIfCancellationRequested();
            _installingUpdate = true; _checkUpdates.Enabled = false;
            Log("Обновление проверено. Завершение сеанса перед установкой…");
            if (_session != null) await StopAsync();
            var info = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
            { UseShellExecute = false, CreateNoWindow = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden };
            foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", prepared.HelperFile, "-PlanFile", prepared.PlanFile }) info.ArgumentList.Add(arg);
            using var installer = System.Diagnostics.Process.Start(info) ?? throw new IOException("Не удалось запустить установку обновления.");
            Log("Установщик запущен. Программа сейчас перезапустится.");
            _closed = true; _closing = true; _timer.Stop(); BeginInvoke(Close);
        }
        catch (OperationCanceledException) { Log("Проверка или загрузка обновления отменена либо истекло время ожидания. Файлы клиента не заменены."); }
        finally { _updateCancel.Dispose(); _updateCancel = null; _installingUpdate = false; _checkUpdates.Text = "Проверить обновления"; }
    }

    private void Trace(string text) => _journal.Write("NETWORK", text);
    public void RecordUnhandledException(Exception exception) => _journal.Write("UNHANDLED", exception.ToString());

    private async Task SaveDiagnosticLogAsync()
    {
        using var dialog = new SaveFileDialog
        {
            Title = "Сохранить диагностический лог FriendLan", Filter = "Диагностический лог (*.log)|*.log",
            FileName = $"FriendLan-report-{DateTime.Now:yyyyMMdd-HHmmss}.log", DefaultExt = "log", AddExtension = true,
            InitialDirectory = Path.GetDirectoryName(_journal.FilePath) ?? AppContext.BaseDirectory
        };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        Log("Собираю диагностику Windows; это может занять до 35 секунд…");
        string details = _session?.GetDetailedDiagnostics() ?? _lastDiagnostics;
        string[] destinations = _session?.DiagnosticAddresses ?? _lastDiagnosticAddresses;
        string settings = $"Name={_displayName}; STUN={_stun.Text}; AmneziaCompatibility={_compatibility.Checked}; DirectConnections={_direct.Checked}; activeSession={_session != null}";
        string report = await DiagnosticReport.CreateAsync(_journal, details, settings, destinations, _stun.Text);
        await File.WriteAllTextAsync(dialog.FileName, report, new System.Text.UTF8Encoding(false));
        Log("Лог сохранён: " + dialog.FileName + ". Для разбора нужны файлы с обоих компьютеров после одной попытки.");
    }

    private string CheckStun()
    {
        var value = _stun.Text.Trim();
        var servers = StunServers.Parse(value);
        if (servers.Length == 0) throw new FormatException("Укажите хотя бы один STUN-сервер.");
        return string.Join(';', servers);
    }

    private void Subscribe() => _session!.Log += Log;
    private async Task Perform(Func<Task> action, bool showDialog = true)
    {
        if (_busy || _closing) return;
        _busy = true; RefreshState(); Cursor = Cursors.WaitCursor;
        bool wasIdle = _session == null;
        try { await action(); }
        catch (Exception ex)
        {
            _journal.Write("ERROR", ex.ToString());
            Log("Ошибка: " + ex.Message);
            if (showDialog) MessageBox.Show(this, ex.Message, "FriendLan", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            if (wasIdle && _session != null) await StopAsync();
        }
        finally { _busy = false; Cursor = Cursors.Default; RefreshState(); }
    }

    private async Task StopAsync()
    {
        var session = _session;
        if (session != null) { _lastDiagnostics = "Последний сеанс перед отключением:\n" + session.GetDetailedDiagnostics(); _lastDiagnosticAddresses = session.DiagnosticAddresses; }
        _session = null;
        if (session != null) await session.DisposeAsync();
        _outgoing.Clear(); _incoming.Clear();
        _hint.Text = "Сеть остановлена. Для нового подключения снова обменяйтесь кодами.";
        Log("Отключено. Очистка временного адаптера и правил завершена; возможные ошибки показаны выше.");
    }

    private void Log(string text)
    {
        _journal.Write("EVENT", text);
        AppendEvent(text);
    }

    private void AppendEvent(string text)
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired) { try { BeginInvoke(() => AppendEvent(text)); } catch (InvalidOperationException) { } return; }
        if (_log.TextLength > 120_000) _log.Text = _log.Text[^80_000..];
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}");
    }

    private void RefreshState()
    {
        bool ready = !_busy && !_closing;
        _host.Enabled = _join.Enabled = _stun.Enabled = ready && _session == null;
        _compatibility.Enabled = ready && _session == null;
        _name.ReadOnly = !ready;
        _applyName.Enabled = ready;
        _direct.Enabled = ready;
        _diagnostics.Enabled = ready && _session != null;
        _saveLog.Enabled = ready;
        _checkUpdates.Enabled = ready || (_updateCancel != null && !_closing && !_installingUpdate);
        _retryDirect.Enabled = ready && _session != null && _direct.Checked;
        _connectionNote.Text = _session?.ConnectionNote ?? "";
        _connectionNote.Visible = _connectionNote.Text.Length > 0;
        _hint.Visible = !_connectionNote.Visible;
        _invite.Enabled = _accept.Enabled = ready && _session?.IsHost == true;
        _stop.Enabled = ready && _session != null;
        _copy.Enabled = ready && _outgoing.TextLength > 0;
        _incoming.ReadOnly = !ready;
        _address.Text = _session == null ? "Сеть не запущена" : "Ваш IP: " + _session.LocalIp + " · " + _session.LocalName + (_session.IsHost ? " · ведущий" : " · участник");
        string[] peers = _session?.Peers ?? [];
        if (!_peers.Items.Cast<string>().SequenceEqual(peers))
        {
            _peers.BeginUpdate(); _peers.Items.Clear(); _peers.Items.AddRange(peers); _peers.EndUpdate();
        }
        var stats = _session?.Router.Counters ?? (0L, 0L, 0L);
        _stats.Text = $"Передано: {stats.Item1:N0} Б     Получено: {stats.Item2:N0} Б     Отброшено пакетов: {stats.Item3:N0}";
    }

    private async void ClosingAsync(object? sender, FormClosingEventArgs e)
    {
        if (_closed) return;
        e.Cancel = true;
        if (_busy || _closing) return;
        _closing = true; _timer.Stop(); RefreshState();
        try { await StopAsync(); }
        finally { _timer.Dispose(); _closed = true; Close(); }
    }

    private static Button MakeButton(string text) => new() { Text = text, AutoSize = true, MinimumSize = new Size(140, 34), Padding = new Padding(8, 0, 8, 0), FlatStyle = FlatStyle.System };
    protected override void Dispose(bool disposing)
    {
        if (disposing) { _timer.Dispose(); _journal.Dispose(); }
        base.Dispose(disposing);
    }
    private static TextBox CodeBox(bool readOnly) => new()
    {
        Multiline = true, ReadOnly = readOnly, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical,
        MaxLength = 100_000, Font = new Font("Consolas", 9), BackColor = readOnly ? Color.FromArgb(235, 240, 248) : Color.White
    };
    private static FlowLayoutPanel Row(params Control[] controls)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        row.Controls.AddRange(controls); return row;
    }
}
