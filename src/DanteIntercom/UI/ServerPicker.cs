using DanteIntercom.Protocol;

namespace DanteIntercom.UI;

/// <summary>Выбор матрицы: автопоиск в подсети или адрес вручную (с подсказкой из найденных серверов).</summary>
public sealed class ServerPicker : Form
{
    private readonly RadioButton _auto = new() { Text = "Искать матрицу в сети автоматически", AutoSize = true };
    private readonly RadioButton _manual = new() { Text = "Подключаться к адресу:", AutoSize = true };
    private readonly TextBox _addr = new() { Width = 250 };
    private readonly NumericUpDown _port = new() { Minimum = 1025, Maximum = 65000, Width = 90 };
    private readonly ListView _found = new() { View = View.Details, FullRowSelect = true, MultiSelect = false, HideSelection = false };
    private readonly Button _find = new() { Text = "Найти в сети", AutoSize = true };
    private readonly Label _findStatus = new() { AutoSize = true, ForeColor = Color.DimGray };

    public string Address { get; private set; }
    public int Port { get; private set; }

    public ServerPicker(string address, int port)
    {
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Подключение к матрице";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false; MaximizeBox = false; ShowInTaskbar = false;
        Font = new Font("Segoe UI", 9.5f);
        ClientSize = new Size(600, 440);

        _auto.Location = new Point(14, 14);
        var portLbl = new Label { Text = "Порт системы:", AutoSize = true, Location = new Point(34, 44) };
        _port.Location = new Point(140, 41);
        var portHint = new Label { Text = "по умолчанию 7300; другой порт — если в сети несколько систем", AutoSize = true, ForeColor = Color.DimGray, Location = new Point(238, 44) };
        _manual.Location = new Point(14, 78);
        _addr.Location = new Point(34, 104);
        _addr.Width = 300;
        var addrHint = new Label { Text = "IP или имя ПК, можно с портом: 192.168.1.10 или 192.168.1.10:7300", AutoSize = true, ForeColor = Color.DimGray, Location = new Point(34, 132) };

        var foundLbl = new Label { Text = "Найденные матрицы (щелчок — подставить адрес):", AutoSize = true, Location = new Point(14, 164) };
        _found.SetBounds(14, 188, 572, 190);
        _found.Columns.Add("Сервер", 140);
        _found.Columns.Add("Шоу", 140);
        _found.Columns.Add("Адрес", 140);
        _found.Columns.Add("Состояние", 140);
        _find.Location = new Point(14, 392);
        _findStatus.Location = new Point(130, 398);

        var ok = new Button { Text = "Подключиться", Width = 120, Height = 30, Location = new Point(370, 396), DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Отмена", Width = 90, Height = 30, Location = new Point(496, 396), DialogResult = DialogResult.Cancel };
        _find.Top = ok.Top; _findStatus.Top = ok.Top + 6;

        Controls.AddRange(new Control[] { _auto, portLbl, _port, portHint, _manual, _addr, addrHint, foundLbl, _found, _find, _findStatus, ok, cancel });
        AcceptButton = ok; CancelButton = cancel;

        _addr.Text = address ?? "";
        _port.Value = Math.Clamp(port, 1025, 65000);
        (string.IsNullOrWhiteSpace(address) ? _auto : _manual).Checked = true;
        _addr.TextChanged += (_, _) => { if (_addr.Focused) _manual.Checked = true; };
        _auto.CheckedChanged += (_, _) => _addr.Enabled = _manual.Checked;
        _addr.Enabled = _manual.Checked;
        _find.Click += async (_, _) => await Find();
        _found.SelectedIndexChanged += (_, _) =>
        {
            if (_found.SelectedItems.Count == 0 || _found.SelectedItems[0].Tag is not ServerInfo si) return;
            _manual.Checked = true;
            _addr.Text = si.Port == (int)_port.Value ? si.Address.ToString() : $"{si.Address}:{si.Port}";
        };
        ok.Click += (_, e) =>
        {
            if (_manual.Checked && string.IsNullOrWhiteSpace(_addr.Text))
            {
                MessageBox.Show(this, "Введите адрес матрицы или выберите автопоиск.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
                DialogResult = DialogResult.None;
                return;
            }
            Address = _manual.Checked ? _addr.Text.Trim() : "";
            Port = (int)_port.Value;
        };
        Shown += async (_, _) => await Find();
    }

    private async Task Find()
    {
        _find.Enabled = false;
        _findStatus.Text = "Поиск…";
        try
        {
            var list = await Discovery.FindServersAsync((int)_port.Value, 1000);
            _found.Items.Clear();
            foreach (var s in list.OrderBy(x => x.Role).ThenBy(x => x.Name))
            {
                string state = (s.Role == ServerRole.Primary ? "основной" : "резервный") + (s.Active ? "" : ", ожидание");
                var it = new ListViewItem(new[] { s.Name, s.Show, $"{s.Address}:{s.Port}", state }) { Tag = s };
                _found.Items.Add(it);
            }
            _findStatus.Text = list.Count == 0 ? "Не найдено. Введите адрес вручную." : $"Найдено: {list.Count}";
        }
        catch (Exception ex) { _findStatus.Text = "Ошибка поиска: " + ex.Message; }
        finally { _find.Enabled = true; }
    }
}
