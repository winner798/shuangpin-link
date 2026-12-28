using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace ShuangpinLink;

internal sealed partial class LinkWindow
{
    const string ShortcutValue = "CustomPhrasesV1";
    static readonly byte[] ShortcutPurpose = Encoding.UTF8.GetBytes("ShuangpinLink.Shortcuts.v1");
    const int ShortcutLimit = 24576;

    static string DecodeShortcuts(byte[] plain) =>
        string.Join(Environment.NewLine, Encoding.ASCII.GetString(plain)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(row =>
            {
                var parts = row.Split('\t', 2);
                if (parts.Length != 2 || !Regex.IsMatch(parts[0], @"\A[a-z]{2,12}\z"))
                    throw new InvalidDataException("收到的短语格式不正确。");
                try { return parts[0] + " " + new UTF8Encoding(false, true).GetString(Convert.FromHexString(parts[1])); }
                catch (Exception error) when (error is FormatException or DecoderFallbackException)
                { throw new InvalidDataException("收到的短语格式不正确。", error); }
            }));

    static byte[] EncodeShortcuts(string[] lines)
    {
        var payload = new StringBuilder();
        foreach (string line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var match = Regex.Match(line, @"\A([a-z]{2,12})[ \t]+([^\x00]+)\z");
            if (!match.Success || string.IsNullOrWhiteSpace(match.Groups[2].Value))
                throw new InvalidDataException("缩写须为 2～12 个小写英文字母，后面用空格分隔短语。");
            byte[] bytes = Encoding.UTF8.GetBytes(match.Groups[2].Value);
            try
            {
                if (bytes.Length > 2048) throw new InvalidDataException("单条短语不能超过 2048 字节。");
                payload.Append(match.Groups[1].Value).Append('\t')
                    .Append(Convert.ToHexString(bytes).ToLowerInvariant()).Append('\n');
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            if (payload.Length > ShortcutLimit) throw new InvalidDataException("短语总量已达到上限。");
        }
        return Encoding.ASCII.GetBytes(payload.Length == 0 ? "\n" : payload.ToString());
    }

    sealed record ShortcutTransfer(string Envelope);

    Task EditShortcuts()
    {
        var wrapped = Registry.GetValue(ImePreferences, ShortcutValue, null) as byte[];
        string original = "";
        if (wrapped is not null)
        {
            byte[] plain = ProtectedData.Unprotect(wrapped, ShortcutPurpose, DataProtectionScope.CurrentUser);
            try
            {
                original = DecodeShortcuts(plain);
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        using var dialog = new Form
        {
            Text = "自定义短语", StartPosition = FormStartPosition.CenterParent,
            Width = 560, Height = 410, MinimumSize = new Size(360, 250),
            MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false, Font = Font
        };
        var hint = new Label { Text = "每行填写缩写、空格、短语，按行序显示。支持 {换行}、{日期}、{时间}。", Dock = DockStyle.Top, Height = 36 };
        var editor = new TextBox { Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, Text = original };
        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft };
        var save = new GlassButton { Text = "保存", AutoSize = true };
        var cancel = new GlassButton { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
        var send = new GlassButton { Text = "发送到手机", AutoSize = true };
        var receive = new GlassButton { Text = "从手机接收", AutoSize = true };
        using var closed = new CancellationTokenSource();
        dialog.FormClosed += (_, _) => closed.Cancel();
        async Task Transfer(bool sending)
        {
            if (session is not { } device)
            {
                hint.Text = "请先配对手机。";
                return;
            }
            foreach (Control control in new Control[] { editor, send, receive, save }) control.Enabled = false;
            hint.Text = sending ? "正在加密发送…" : "正在接收…";
            try
            {
                var relay = new Relay(device.Server, device.Device.Token);
                if (sending)
                {
                    byte[] plain = EncodeShortcuts(editor.Lines);
                    try
                    {
                        string envelope = Relay.Seal(device.Key, "shortcuts", plain);
                        await relay.Send<ShortcutTransfer>(HttpMethod.Put, "shortcuts", closed.Token, new { envelope }, protocol: "v2");
                        hint.Text = "已发送。请在手机上接收，传输记录保留 1 小时。";
                    }
                    finally { CryptographicOperations.ZeroMemory(plain); }
                }
                else
                {
                    var incoming = await relay.Send<ShortcutTransfer>(HttpMethod.Get, "shortcuts", closed.Token, protocol: "v2");
                    if (incoming is null) { hint.Text = "没有待接收的短语。"; return; }
                    byte[] plain = Relay.Open(device.Key, "shortcuts", incoming.Envelope, ShortcutLimit);
                    try
                    {
                        var local = editor.Lines.Where(line => !string.IsNullOrWhiteSpace(line));
                        var remote = DecodeShortcuts(plain).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
                        editor.Text = string.Join(Environment.NewLine, local.Concat(remote).Distinct(StringComparer.Ordinal));
                        hint.Text = "已合并到编辑框。确认顺序和内容后保存。";
                    }
                    finally { CryptographicOperations.ZeroMemory(plain); }
                }
            }
            catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
            catch (InvalidDataException error) { if (!dialog.IsDisposed) hint.Text = error.Message; }
            catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotFound)
            { if (!dialog.IsDisposed) hint.Text = "互联服务暂未支持短语互传。"; }
            catch (Exception error) when (error is HttpRequestException or CryptographicException or FormatException or OperationCanceledException)
            { if (!dialog.IsDisposed) hint.Text = "短语互传失败，请重试。"; }
            finally
            {
                if (!dialog.IsDisposed)
                    foreach (Control control in new Control[] { editor, send, receive, save }) control.Enabled = true;
            }
        }
        send.Click += async (_, _) => await Transfer(true);
        receive.Click += async (_, _) => await Transfer(false);
        save.Click += (_, _) =>
        {
            try
            {
                byte[] plain = EncodeShortcuts(editor.Lines);
                try
                {
                    Registry.SetValue(ImePreferences, ShortcutValue,
                        ProtectedData.Protect(plain, ShortcutPurpose, DataProtectionScope.CurrentUser),
                        RegistryValueKind.Binary);
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
                dialog.DialogResult = DialogResult.OK;
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or CryptographicException)
            {
                hint.Text = error is InvalidDataException ? error.Message : "保存失败，请重试。";
            }
        };
        actions.Controls.AddRange([save, cancel, receive, send]);
        dialog.Controls.AddRange([editor, actions, hint]);
        dialog.CancelButton = cancel;
        dialog.ShowDialog(this);
        return Task.CompletedTask;
    }
}
