using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using QRCoder;

namespace ShuangpinLink;

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        using var instance = new Mutex(true, @"Local\ShuangpinLink", out bool first);
        using var showSettings = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ShuangpinLink.ShowSettings");
        bool startHidden = args.Contains("--tray");
        if (!first)
        {
            if (!startHidden) showSettings.Set();
            return;
        }
        if (InputPaths.InstalledEngine() is { } engine)
        {
            try { InputPaths.StartTool(engine, InputPaths.Server).Dispose(); }
            catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception) { }
        }
        ApplicationConfiguration.Initialize();
        using var window = new LinkWindow(startHidden);
        _ = window.Handle;
        var activation = ThreadPool.RegisterWaitForSingleObject(showSettings, (_, _) =>
        {
            try { window.BeginInvoke(window.Reveal); }
            catch (InvalidOperationException) { }
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        try { Application.Run(window); }
        finally { activation.Unregister(null); }
    }
}

internal sealed partial class LinkWindow : Form
{
    static readonly string DataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShuangpinLink", "state");
    static readonly string StateFile = Path.Combine(DataDirectory, "device.bin");
    const int DictionaryLimit = 8 * 1024 * 1024;
    readonly TextBox server = new() { Text = "https://1.15.223.20/ime-sync/" };
    readonly TextBox setupCode = new() { UseSystemPasswordChar = true };
    readonly PictureBox qr = new() { Size = new Size(204, 204), SizeMode = PictureBoxSizeMode.Zoom, TabStop = false };
    readonly Label status = new() { AutoSize = true };
    readonly Label connectionStatus = new() { AutoSize = true, Text = "尚未绑定服务器" };
    readonly CheckBox pause = new GlassCheckBox { AutoSize = true, Text = "暂停剪贴板同步" };
    readonly CheckBox share = new GlassCheckBox { AutoSize = true, Text = "共享个人词库", Checked = true };
    readonly CheckBox learning = new GlassCheckBox { AutoSize = true, Text = "学习选词习惯", Checked = true };
    readonly CheckBox fuzzy = new GlassCheckBox { AutoSize = true, Text = "模糊拼音（en/eng、in/ing）" };
    readonly CheckBox englishCorrection = new GlassCheckBox { AutoSize = true, Text = "英文自动纠错" };
    const string ImePreferences = @"HKEY_CURRENT_USER\Software\ShuangpinLink\IME";
    readonly CheckBox directUpdate = new GlassCheckBox { AutoSize = true, Text = "仅更新时直连 GitHub（不使用系统代理）" };
    readonly GlassButton checkUpdate = new() { Text = "检查更新" };
    readonly GlassButton cancelUpdate = new() { Text = "取消更新", Visible = false };
    readonly Label updateStatus = new() { AutoSize = true, Text = $"当前版本 {WindowsUpdate.Current.VersionName}" };
    readonly NotifyIcon tray = new() { Text = "双拼互联", Icon = SystemIcons.Application, Visible = true };
    readonly System.Windows.Forms.Timer qrExpiry = new() { Interval = 5 * 60 * 1000 };
    readonly bool startHidden;
    Session? session;
    CancellationTokenSource? link;
    CancellationTokenSource? updateRequest;
    Task updateCleanup = Task.CompletedTask;
    Task updateCancellation = Task.CompletedTask;
    Task[] workers = [];
    bool updating;
    bool exiting;
    bool closingUpdate;
    bool busy;
    bool learningEnabled = true;
    bool fuzzyEnabled;
    bool correctionEnabled;
    readonly SemaphoreSlim dictionaryGate = new(1, 1);

    internal LinkWindow(bool startHidden)
    {
        this.startHidden = startHidden;
        try { session = LoadSession(); }
        catch (Exception error) when (error is IOException or CryptographicException or JsonException)
        { status.Text = "设备设置无法读取，请用一次性恢复码恢复。"; }
        try
        {
            learningEnabled = RimeFiles.LearningEnabled;
            fuzzyEnabled = RimeFiles.FuzzyEnabled;
            correctionEnabled = Microsoft.Win32.Registry.GetValue(ImePreferences, "EnglishAutocorrect", 0) is 1;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { status.Text = "无法读取词库的学习设置。"; }
        if (session is { } device) server.Text = device.Server;

        BuildLayout();
        ConfigureHistory();
        ConfigureImages();
        checkUpdate.Click += async (_, _) => await CheckForUpdates();
        cancelUpdate.Click += (_, _) => CancelUpdate();

        tray.ContextMenuStrip = new ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add("打开设置", null, (_, _) => Reveal());
        tray.ContextMenuStrip.Items.Add("剪贴板历史", null, async (_, _) => { Reveal(); await ShowHistory(); });
        tray.ContextMenuStrip.Items.Add("检查更新", null, async (_, _) => { Reveal(); updatesTab.Checked = true; await CheckForUpdates(); });
        tray.ContextMenuStrip.Items.Add("暂停或恢复剪贴板互通", null, (_, _) => pause.Checked = !pause.Checked);
        tray.ContextMenuStrip.Items.Add("退出", null, (_, _) => { exiting = true; Close(); });
        tray.DoubleClick += (_, _) => Reveal();
        qrExpiry.Tick += (_, _) => ClearQr();

        UpdateControls();
        pause.CheckedChanged += (_, _) =>
        {
            if (updating || session is null) return;
            session = session with { Paused = pause.Checked };
            RestartClipboard();
            try { SaveSession(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
            { status.Text = "剪贴板开关在本次运行中已生效，但暂时无法保存。"; }
            UpdateControls();
        };
        share.CheckedChanged += async (_, _) => await RunAction(async () =>
        {
            if (updating || session is null) return;
            session = session with { ShareDictionary = share.Checked };
            SaveSession();
            await Restart();
        });
        learning.CheckedChanged += async (_, _) =>
        {
            if (updating) return;
            if (busy)
            {
                UpdateControls();
                return;
            }
            bool enabled = learning.Checked;
            await RunAction(async () =>
            {
                await dictionaryGate.WaitAsync();
                try
                {
                    await RimeFiles.SetLearning(enabled, CancellationToken.None);
                    learningEnabled = enabled;
                    status.Text = enabled ? "两种输入方案的选词学习已启用。" : "两种输入方案的选词学习已暂停。";
                }
                finally { dictionaryGate.Release(); }
            });
        };
        fuzzy.CheckedChanged += async (_, _) =>
        {
            if (updating) return;
            if (busy) { UpdateControls(); return; }
            bool enabled = fuzzy.Checked;
            await RunAction(async () =>
            {
                status.Text = "正在更新模糊拼音设置…";
                await dictionaryGate.WaitAsync();
                try
                {
                    await RimeFiles.SetFuzzy(enabled, CancellationToken.None);
                    fuzzyEnabled = enabled;
                    status.Text = enabled ? "两种方案均已开启模糊拼音。" : "两种方案均已关闭模糊拼音。";
                }
                finally { dictionaryGate.Release(); }
            });
        };
        englishCorrection.CheckedChanged += async (_, _) =>
        {
            if (updating) return;
            if (busy) { UpdateControls(); return; }
            await RunAction(() =>
            {
                bool enabled = englishCorrection.Checked;
                Microsoft.Win32.Registry.SetValue(ImePreferences, "EnglishAutocorrect", enabled ? 1 : 0);
                correctionEnabled = enabled;
                return Task.CompletedTask;
            });
        };
    }

    Button ActionButton(string label, Func<Task> action, bool primary = false)
    {
        var button = new GlassButton { Text = label };
        StyleButton(button, primary);
        button.Click += async (_, _) => await RunAction(action);
        return button;
    }

    async Task RunAction(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        try { await action(); }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Unauthorized)
        { status.Text = "凭据无效或已撤销。"; }
        catch (HttpRequestException) { status.Text = "连接失败，请检查服务器地址或配对状态。"; }
        catch (InvalidDataException error) { status.Text = error.Message; }
        catch (Exception error) when (error is ArgumentException or IOException or InvalidOperationException or CryptographicException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { status.Text = "操作失败。请检查输入法安装和设备设置。"; }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException) { status.Text = "操作超时，请稍后重试。"; }
        finally { busy = false; UpdateControls(); }
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        if (startHidden) Hide();
        updateCleanup = Task.Run(WindowsUpdate.CleanPreviousDownloads);
        await Restart();
        RestartClipboard();
    }

    internal void Reveal() { Show(); WindowState = FormWindowState.Normal; Activate(); }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!exiting && e.CloseReason == CloseReason.UserClosing)
        { e.Cancel = true; Hide(); return; }
        StopClipboard();
        link?.Cancel();
        closingUpdate = true;
        CancelUpdate();
        ClearQr();
        CloseHistory();
        tray.Dispose();
        base.OnFormClosing(e);
    }

    async Task Restart()
    {
        link?.Cancel();
        try { await Task.WhenAll(workers); }
        catch (OperationCanceledException) { }
        link?.Dispose();
        link = null;
        workers = [];
        if (session is not { ShareDictionary: true }) return;
        link = new CancellationTokenSource();
        workers = [DictionaryLoop(link.Token)];
    }

    static bool Retryable(Exception error, CancellationToken token) => !token.IsCancellationRequested &&
        error is HttpRequestException or OperationCanceledException or ExternalException or IOException or InvalidDataException or CryptographicException or FormatException or ArgumentException or JsonException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception;

    async Task DictionaryLoop(CancellationToken token)
    {
        await Task.Delay(TimeSpan.FromSeconds(10), token);
        while (!token.IsCancellationRequested)
        {
            try { await SyncDictionary(token, automatic: true); }
            catch (Exception error) when (Retryable(error, token)) { }
            await Task.Delay(TimeSpan.FromMinutes(10), token);
        }
    }

    async Task SyncNow()
    {
        if (session is not { ShareDictionary: true }) { status.Text = "请先启用个人词库共享。"; return; }
        await SyncDictionary(link?.Token ?? CancellationToken.None);
        status.Text = "个人词库已检查同步。";
    }

    async Task CheckForUpdates()
    {
        if (updateRequest is not null || closingUpdate) return;
        using var request = new CancellationTokenSource();
        using var meter = new System.Windows.Forms.Timer { Interval = 500 };
        updateRequest = request;
        checkUpdate.Enabled = directUpdate.Enabled = false;
        bool direct = directUpdate.Checked;
        cancelUpdate.Enabled = cancelUpdate.Visible = true;
        string? installer = null;
        bool launched = false;
        bool checking = true;
        bool downloading = false;
        bool CurrentRequest() => updateRequest == request && !request.IsCancellationRequested && !closingUpdate && !IsDisposed;
        void ShowUpdateStatus(string message)
        {
            if (!closingUpdate && !IsDisposed) updateStatus.Text = message;
        }
        try
        {
            updateStatus.Text = "正在检查更新…";
            IProgress<string> checkProgress = new Progress<string>(message =>
            {
                if (CurrentRequest() && checking) updateStatus.Text = message;
            });
            var release = await Task.Run(() => WindowsUpdate.Check(request.Token, direct,
                () => checkProgress.Report("正在尝试 GitHub 备用更新入口…")), request.Token);
            checking = false;
            request.Token.ThrowIfCancellationRequested();
            if (release is null)
            {
                updateStatus.Text = $"当前版本 {WindowsUpdate.Current.VersionName} 已是最新版本。";
                return;
            }

            string version = release.Version.VersionName;
            updateStatus.Text = $"可更新至 {version}。";
            await WaitForUpdateWindow(request.Token);
            if (MessageBox.Show(this, $"可更新至 {version}，安装包约 {release.Size / (1024d * 1024):0.#} MiB。现在下载？",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            request.Token.ThrowIfCancellationRequested();

            downloading = true;
            updateStatus.Text = $"正在连接 GitHub，准备下载 {version}…";
            UpdateDownloadProgress? lastProgress = null;
            long lastChange = Stopwatch.GetTimestamp();
            long sampleTime = lastChange;
            long sampleBytes = 0;
            long received = 0;
            double speed = 0;

            void RenderProgress()
            {
                if (!CurrentRequest() || !downloading) return;
                bool slow = Stopwatch.GetElapsedTime(lastChange) >= TimeSpan.FromSeconds(3);
                if (lastProgress is null)
                {
                    if (slow) updateStatus.Text = "正在等待 GitHub 响应，仍可取消…";
                    return;
                }

                string amount = $"{100d * received / release.Size:0}%（{received / 1048576d:0.0} / {release.Size / 1048576d:0.0} MiB）";
                string rate = speed >= 1048576 ? $"{speed / 1048576:0.0} MiB/s" : $"{speed / 1024:0} KiB/s";
                updateStatus.Text = lastProgress.Verifying ? "下载完成，正在校验安装包…"
                    : lastProgress.Retrying ? $"正在切换下载连接 · {amount}"
                    : slow ? $"正在等待下载数据 · {amount}"
                    : speed > 0 ? $"正在下载 {version} · {amount} · {rate}"
                    : $"正在下载 {version} · {amount}";
            }

            var progress = new Progress<UpdateDownloadProgress>(value =>
            {
                if (!CurrentRequest() || !downloading) return;
                long now = Stopwatch.GetTimestamp();
                double elapsed = Stopwatch.GetElapsedTime(sampleTime, now).TotalSeconds;
                if (lastProgress is null || value.Retrying || lastProgress.Retrying || value.Received < received)
                {
                    sampleTime = now;
                    sampleBytes = value.Received;
                    speed = 0;
                }
                else if (elapsed >= 0.5)
                {
                    speed = (value.Received - sampleBytes) / elapsed;
                    sampleTime = now;
                    sampleBytes = value.Received;
                }
                if (value.Received != received || value.Retrying != lastProgress?.Retrying) lastChange = now;
                lastProgress = value;
                received = value.Received;
                RenderProgress();
            });
            meter.Tick += (_, _) => RenderProgress();
            meter.Start();
            installer = await Task.Run(async () =>
            {
                await updateCleanup.WaitAsync(request.Token).ConfigureAwait(false);
                return await WindowsUpdate.Download(release, request.Token, progress, direct).ConfigureAwait(false);
            }, request.Token);
            downloading = false;
            meter.Stop();
            request.Token.ThrowIfCancellationRequested();
            updateStatus.Text = "安装包校验通过。";
            await WaitForUpdateWindow(request.Token);
            if (MessageBox.Show(this, $"现在安装 {version}？安装时双拼互联会暂时退出。",
                    Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            {
                updateStatus.Text = "已取消安装。";
                return;
            }
            request.Token.ThrowIfCancellationRequested();

            var start = new ProcessStartInfo(installer) { UseShellExecute = true };
            start.ArgumentList.Add("--wait-for");
            start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动更新安装程序。");
            launched = true;
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.TooManyRequests)
        {
            ShowUpdateStatus(direct ? "GitHub 请求次数已达上限，请稍后重试。" :
                "GitHub 请求次数已达上限。可勾选下方直连后重试，或稍后再试。");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        { ShowUpdateStatus("暂时没有可用的更新包。"); }
        catch (HttpRequestException error)
        {
            string reason = error.StatusCode is { } code ? $"GitHub 返回 HTTP {(int)code}" : error.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "无法解析 GitHub 域名",
                HttpRequestError.SecureConnectionError => "GitHub 安全连接失败",
                HttpRequestError.ProxyTunnelError => "无法通过代理连接 GitHub",
                _ => "GitHub 连接中断"
            };
            ShowUpdateStatus(reason + (downloading ? "。重新检查可继续下载。" :
                direct ? "。请取消直连或稍后重试。" : "。请检查代理或尝试下方直连选项。"));
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or CryptographicException or FormatException)
        { ShowUpdateStatus("更新信息或安装包校验失败。"); }
        catch (OperationCanceledException)
        { ShowUpdateStatus(request.IsCancellationRequested ? (downloading ? "已取消下载，重新检查可继续。" : "已取消更新。") : "更新请求超时，请重试。"); }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        { ShowUpdateStatus("无法下载或打开更新安装包，请重试。"); }
        finally
        {
            checking = downloading = false;
            meter.Stop();
            await updateCancellation;
            updateCancellation = Task.CompletedTask;
            updateRequest = null;
            if (!closingUpdate && !IsDisposed)
            {
                checkUpdate.Enabled = directUpdate.Enabled = true;
                cancelUpdate.Visible = false;
            }
            if (!launched && installer is not null) await Task.Run(() => WindowsUpdate.RemoveDownload(installer));
        }

        if (launched)
        {
            exiting = true;
            Close();
        }
    }

    void CancelUpdate()
    {
        if (updateRequest is not { IsCancellationRequested: false } request) return;
        updateCancellation = request.CancelAsync();
        if (closingUpdate || IsDisposed) return;
        cancelUpdate.Enabled = false;
        updateStatus.Text = "正在取消更新…";
    }

    async Task WaitForUpdateWindow(CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        while (!Visible)
        {
            var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnVisibleChanged(object? sender, EventArgs e)
            {
                if (Visible) shown.TrySetResult();
            }
            VisibleChanged += OnVisibleChanged;
            try { await shown.Task.WaitAsync(cancel); }
            finally { VisibleChanged -= OnVisibleChanged; }
        }
        cancel.ThrowIfCancellationRequested();
    }

    async Task ClearDictionary()
    {
        if (MessageBox.Show(this, "清空电脑学到的词条、词频和连续输入记录，并关闭电脑的词库共享？词库会备份在本机，连续输入记录会删除。", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        if (session is { } device)
        {
            session = device with { ShareDictionary = false, DownloadedDictionary = 0, UploadedDictionary = null };
            SaveSession();
            await Restart();
        }
        await dictionaryGate.WaitAsync();
        try { await RimeFiles.ClearDictionary(CancellationToken.None); }
        finally { dictionaryGate.Release(); }
        status.Text = "本机个人词库已清空。";
    }

    string? exportedDictionaryRevision;
    async Task SyncDictionary(CancellationToken token, bool automatic = false)
    {
        await dictionaryGate.WaitAsync(token);
        try
        {
            if (session is not { ShareDictionary: true } device) return;
            var relay = new Relay(device.Server, device.Device.Token);
            // The deployer temporarily closes the Rime engine. Let automatic
            // maintenance wait for a quiet desktop rather than disrupting typing.
            if (automatic && !CanMaintainDictionary()) return;
            var revision = await Task.Run(RimeFiles.DictionaryRevision, token);
            if (!automatic || device.UploadedDictionary is null || revision != exportedDictionaryRevision)
            {
                if (automatic && !CanMaintainDictionary()) return;
                var bytes = await RimeFiles.Export(token);
                if (bytes is not null)
                {
                    string hash = Relay.Encode(SHA256.HashData(bytes));
                    if (device.UploadedDictionary != hash)
                    {
                        string envelope = Relay.Seal(device.Key, "dictionary", bytes);
                        long version = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        await relay.Send<object>(HttpMethod.Put, "dictionary", token, new { version, envelope });
                        token.ThrowIfCancellationRequested();
                        session = session! with { UploadedDictionary = hash };
                        SaveSession();
                    }
                }
                exportedDictionaryRevision = revision;
            }
            var incoming = await relay.Send<Snapshot>(HttpMethod.Get, $"dictionary?after={device.DownloadedDictionary}", token);
            if (incoming is null || automatic && !CanMaintainDictionary()) return;
            await RimeFiles.Import(Relay.Open(device.Key, "dictionary", incoming.Envelope, DictionaryLimit), token);
            session = session! with { DownloadedDictionary = incoming.Version };
            SaveSession();
        }
        finally { dictionaryGate.Release(); }
    }

    bool CanMaintainDictionary()
    {
        if (sessionLocked || exiting) return false;
        var last = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref last) && unchecked((uint)Environment.TickCount - last.Tick) >= 15000;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct LastInput { public uint Size, Tick; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetLastInputInfo(ref LastInput last);

    async Task Connect(bool recover)
    {
        string code = setupCode.Text.Trim();
        if (code.Length != 43) { status.Text = "请输入 43 位启用码或恢复码。"; return; }
        string address = server.Text.Trim().TrimEnd('/') + "/";
        var relay = new Relay(address, code);
        if (recover && MessageBox.Show(this, "恢复会解除所有配对并清除服务器同步数据。确认使用一次性恢复码？", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var device = await relay.Send<Device>(HttpMethod.Post, recover ? "recover" : "bootstrap", CancellationToken.None);
        if (device is null) throw new InvalidOperationException();
        link?.Cancel();
        try
        {
            await StopBeforeAccountChange();
            session = new Session(address, device, Relay.Encode(RandomNumberGenerator.GetBytes(32)));
            setupCode.Clear();
            SaveSession();
            status.Text = "已绑定服务器，可配对手机。";
            await Restart();
        }
        finally { changingClipboardPair = false; RestartClipboard(); }
        await Invite();
    }

    async Task StopBeforeAccountChange()
    {
        changingClipboardPair = true;
        StopClipboard();
        lastClipboardSentAt = 0;
        try { await Task.WhenAll(workers); }
        catch (OperationCanceledException) { }
        ClearQr();
    }

    async Task Invite()
    {
        if (session is not { } device) { status.Text = "请先绑定服务器。"; return; }
        var relay = new Relay(device.Server, device.Device.Token);
        try
        {
            var invite = await relay.Send<Invitation>(HttpMethod.Post, "invite", CancellationToken.None);
            if (invite is null) throw new InvalidOperationException();
            string payload = JsonSerializer.Serialize(new Pairing(1, device.Server, invite.Invite, device.Key), Relay.Json);
            using var qrData = QRCodeGenerator.GenerateQrCode(payload, QRCodeGenerator.ECCLevel.M);
            using var image = new QRCode(qrData);
            ClearQr();
            qr.Image = image.GetGraphic(5);
            qrBox.Visible = true;
            interopPage.ScrollControlIntoView(qrBox);
            qrExpiry.Start();
            status.Text = "配对码已生成。";
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Conflict)
        { status.Text = "手机已配对。如需更换，请先解除原配对。"; }
    }

    void ClearQr()
    {
        qrExpiry.Stop();
        qrBox.Visible = false;
        qr.Image?.Dispose();
        qr.Image = null;
    }

    sealed record LinkedDevice(string Role, string Suffix, long Seen);

    async Task ShowDevices()
    {
        if (session is not { } device) { status.Text = "请先绑定服务器。"; return; }
        var relay = new Relay(device.Server, device.Device.Token);
        var devices = await relay.Send<LinkedDevice[]>(HttpMethod.Get, "devices", CancellationToken.None);
        if (session?.Device != device.Device || devices == null) return;
        var lines = devices.Take(2).Select(d =>
        {
            var whenSeen = d.Seen is > 0 and < 253402300800000
                ? DateTimeOffset.FromUnixTimeMilliseconds(d.Seen).LocalDateTime.ToString("MM-dd HH:mm:ss")
                : "本次服务启动后尚未连接";
            return $"{(d.Role == "owner" ? "电脑" : "手机")} · {d.Suffix}    {whenSeen}";
        });
        MessageBox.Show(this, string.Join(Environment.NewLine, lines), "已配对设备 · 最近连接时间");
    }

    async Task ResetPeer()
    {
        if (session is not { } device) return;
        if (MessageBox.Show(this, "解除手机配对并清除远程同步数据？", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        var relay = new Relay(device.Server, device.Device.Token);
        link?.Cancel();
        try
        {
            await StopBeforeAccountChange();
            await relay.Send<object>(HttpMethod.Post, "reset-peer", CancellationToken.None);
            session = session! with { Key = Relay.Encode(RandomNumberGenerator.GetBytes(32)), DownloadedDictionary = 0,
                UploadedDictionary = null, AcceptedClipboardTime = 0, ImagesEnabled = false, SendMarked = false };
            SaveSession();
        }
        finally { changingClipboardPair = false; await Restart(); RestartClipboard(); }
        status.Text = "手机配对已解除。";
    }

    void UpdateControls()
    {
        updating = true;
        if (session is { } device)
        {
            pause.Checked = device.Paused;
            share.Checked = device.ShareDictionary;
            sendMarked.Checked = device.SendMarked;
            syncImages.Checked = device.ImagesEnabled;
            keepImageMetadata.Checked = device.PreserveImageMetadata;
        }
        if (session is null) connectionStatus.Text = "尚未绑定服务器";
        else if (session.Paused) connectionStatus.Text = "剪贴板互通已暂停";
        else if (!clipboardPeerReady) connectionStatus.Text = "已绑定服务器，正在确认配对";
        learning.Checked = learningEnabled;
        fuzzy.Checked = fuzzyEnabled;
        englishCorrection.Checked = correctionEnabled;
        pause.Enabled = share.Enabled = session is not null;
        syncImages.Enabled = session is { Paused: false };
        sendMarked.Enabled = session is { Paused: false };
        keepImageMetadata.Enabled = session is { Paused: false, ImagesEnabled: true };
        if (session is not null && server.Text.Length == 0) server.Text = session.Server;
        updating = false;
    }

    static Session? LoadSession()
    {
        if (!File.Exists(StateFile)) return null;
        byte[] data = ProtectedData.Unprotect(File.ReadAllBytes(StateFile), null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<Session>(data, Relay.Json); }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    void SaveSession()
    {
        Directory.CreateDirectory(DataDirectory);
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(session, Relay.Json);
        byte[] data;
        try { data = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        File.WriteAllBytes(StateFile + ".tmp", data);
        File.Move(StateFile + ".tmp", StateFile, overwrite: true);
    }
}
