namespace PcCast;

public sealed class MainForm : Form
{
    private static readonly int[] Heights = { 0, 1080, 720, 1440 };
    private static readonly string[] Encoders = { "auto", "nvenc", "amf", "qsv", "x264" };

    private readonly AppSettings _s = AppSettings.Load();

    private readonly ComboBox _tv = new() { DropDownStyle = ComboBoxStyle.DropDown, Width = 230 };
    private readonly Button _scan = new() { Text = "Найти", AutoSize = true };
    private readonly TextBox _pin = new() { MaxLength = 4, Width = 70 };
    private readonly ComboBox _mon = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
    private readonly ComboBox _res = MakeCombo("Как на экране", "1080p", "720p", "1440p");
    private readonly ComboBox _fps = MakeCombo("24", "30", "60");
    private readonly NumericUpDown _bitrate = new() { Minimum = 2, Maximum = 60, Width = 70 };
    private readonly ComboBox _enc = MakeCombo("Авто", "NVIDIA (NVENC)", "AMD (AMF)", "Intel (QuickSync)", "Процессор (x264)");
    private readonly Button _start = new() { Text = "Начать трансляцию", AutoSize = true, Padding = new Padding(10, 4, 10, 4) };
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(420, 0) };

    private Streamer? _streamer;
    private bool _busy;

    public MainForm()
    {
        Text = "PC Cast — экран ПК на Android TV";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14);

        var screens = Screen.AllScreens;
        for (var i = 0; i < screens.Length; i++)
            _mon.Items.Add($"Экран {i + 1} ({screens[i].Bounds.Width}×{screens[i].Bounds.Height})");
        _mon.SelectedIndex = Math.Clamp(_s.MonitorIndex, 0, _mon.Items.Count - 1);

        _res.SelectedIndex = Math.Clamp(_s.ResolutionIndex, 0, Heights.Length - 1);
        _fps.SelectedItem = _s.Fps.ToString();
        if (_fps.SelectedIndex < 0) _fps.SelectedIndex = 1;
        _bitrate.Value = Math.Clamp(_s.BitrateMbps, 2, 60);
        _enc.SelectedIndex = Math.Clamp(_s.EncoderIndex, 0, Encoders.Length - 1);
        _tv.Text = _s.LastTv;

        var table = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill };
        void Row(string label, Control control)
        {
            table.RowCount++;
            var row = table.RowCount - 1;
            table.Controls.Add(new Label
            {
                Text = label,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 6, 14, 6),
            }, 0, row);
            control.Margin = new Padding(0, 3, 0, 3);
            table.Controls.Add(control, 1, row);
        }

        var tvRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        tvRow.Controls.Add(_tv);
        tvRow.Controls.Add(_scan);

        var pinRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        pinRow.Controls.Add(_pin);
        pinRow.Controls.Add(new Label
        {
            Text = "нужен только при первом подключении",
            AutoSize = true,
            ForeColor = SystemColors.GrayText,
            Margin = new Padding(8, 6, 0, 0),
        });

        Row("Телевизор:", tvRow);
        Row("PIN с экрана ТВ:", pinRow);
        Row("Экран:", _mon);
        Row("Разрешение:", _res);
        Row("Кадров/с:", _fps);
        Row("Битрейт, Мбит/с:", _bitrate);
        Row("Кодировщик:", _enc);

        table.RowCount++;
        _status.Margin = new Padding(0, 12, 0, 6);
        table.Controls.Add(_status, 0, table.RowCount - 1);
        table.SetColumnSpan(_status, 2);

        table.RowCount++;
        table.Controls.Add(_start, 0, table.RowCount - 1);
        table.SetColumnSpan(_start, 2);

        Controls.Add(table);

        _scan.Click += async (_, _) => await ScanAsync();
        _start.Click += StartStopClick;
        _enc.SelectedIndexChanged += (_, _) => _s.DetectedEncoder = "";
        Shown += async (_, _) => await ScanAsync();
        FormClosing += (_, _) =>
        {
            _streamer?.Stop();
            SaveSettings();
        };
    }

    private static ComboBox MakeCombo(params string[] items)
    {
        var c = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 230 };
        c.Items.AddRange(items);
        return c;
    }

    private void SetStatus(string text) => _status.Text = text;

    private async Task ScanAsync()
    {
        if (_streamer != null || _busy) return;
        _scan.Enabled = false;
        SetStatus("Ищу ТВ в сети…");
        try
        {
            var list = await Discovery.ScanAsync();
            var previous = _tv.Text;
            _tv.Items.Clear();
            foreach (var tv in list) _tv.Items.Add(tv);
            if (list.Count > 0)
            {
                var pick = list.FirstOrDefault(t => t.Address == _s.LastTv) ?? list[0];
                _tv.SelectedItem = pick;
                SetStatus(list.Count == 1 ? $"Найден ТВ: {pick.Name}" : $"Найдено ТВ: {list.Count}");
            }
            else
            {
                _tv.Text = previous;
                SetStatus("ТВ не найден. Откройте PC Cast на ТВ или введите его IP-адрес вручную.");
            }
        }
        catch (Exception ex)
        {
            SetStatus("Ошибка поиска: " + ex.Message);
        }
        finally
        {
            _scan.Enabled = true;
        }
    }

    private async void StartStopClick(object? sender, EventArgs e)
    {
        if (_streamer != null)
        {
            _streamer.Stop();
            return;
        }
        if (_busy) return;

        _busy = true;
        _start.Enabled = false;
        Streamer? streamer = null;
        try
        {
            var tv = _tv.SelectedItem as TvInfo
                     ?? ParseManual(_tv.Text)
                     ?? throw new InvalidOperationException("Выберите ТВ или введите его IP-адрес.");

            var ffmpeg = await FfmpegManager.EnsureAsync(new Progress<string>(SetStatus));

            var encoder = Encoders[Math.Clamp(_enc.SelectedIndex, 0, Encoders.Length - 1)];
            if (encoder == "auto")
            {
                if (string.IsNullOrEmpty(_s.DetectedEncoder))
                {
                    SetStatus("Определяю видеокодировщик…");
                    _s.DetectedEncoder = await FfmpegManager.DetectEncoderAsync(ffmpeg);
                }
                encoder = _s.DetectedEncoder;
            }

            var options = new StreamOptions(
                Heights[Math.Clamp(_res.SelectedIndex, 0, Heights.Length - 1)],
                int.Parse((string)_fps.SelectedItem!),
                (int)_bitrate.Value,
                encoder,
                Math.Max(0, _mon.SelectedIndex));

            _s.LastTv = tv.Address;
            SaveSettings();

            streamer = new Streamer();
            var current = streamer;
            streamer.Stopped += reason => BeginInvoke(() => OnStopped(current, reason));

            SetStatus($"Подключаюсь к «{tv.Name}»…");
            await streamer.StartAsync(tv, _pin.Text.Trim(), _s.ClientId, Environment.MachineName, ffmpeg, options);

            _streamer = streamer;
            SetRunning(true);
            SetStatus($"Идёт трансляция на «{tv.Name}» ({encoder}). Чтобы закончить, нажмите «Остановить».");
        }
        catch (Exception ex)
        {
            streamer?.Dispose();
            SetStatus(ex.Message);
            SetRunning(false);
        }
        finally
        {
            _busy = false;
            _start.Enabled = true;
        }
    }

    private void OnStopped(Streamer streamer, string reason)
    {
        if (_streamer != streamer) return;
        _streamer = null;
        streamer.Dispose();
        SetRunning(false);
        SetStatus(string.IsNullOrEmpty(reason) ? "Трансляция остановлена." : reason);
    }

    private void SetRunning(bool running)
    {
        _start.Text = running ? "Остановить" : "Начать трансляцию";
        foreach (Control c in new Control[] { _tv, _scan, _pin, _mon, _res, _fps, _bitrate, _enc })
            c.Enabled = !running;
    }

    private static TvInfo? ParseManual(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return null;
        var host = text;
        var port = Discovery.DefaultControlPort;
        var idx = text.LastIndexOf(':');
        if (idx > 0 && int.TryParse(text[(idx + 1)..], out var p))
        {
            host = text[..idx];
            port = p;
        }
        return new TvInfo(host, host, port);
    }

    private void SaveSettings()
    {
        _s.MonitorIndex = Math.Max(0, _mon.SelectedIndex);
        _s.ResolutionIndex = Math.Max(0, _res.SelectedIndex);
        if (int.TryParse(_fps.SelectedItem as string, out var fps)) _s.Fps = fps;
        _s.BitrateMbps = (int)_bitrate.Value;
        _s.EncoderIndex = Math.Max(0, _enc.SelectedIndex);
        _s.Save();
    }
}
