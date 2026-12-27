using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace ShuangpinLink;

internal sealed partial class LinkWindow
{
    static readonly UTF8Encoding ClipEncoding = new(false, true);
    readonly SemaphoreSlim clipboardChanged = new(0, 1);
    CancellationTokenSource? clipboardLink;
    Task clipboardWorkers = Task.CompletedTask;
    OutgoingClip? clipboardPending;
    uint lastClipboardSequence;
    uint syncBaseline;
    bool readingClipboard, captureQueued;
    bool listeningClipboard;
    long lastClipboardSentAt;
    bool clipboardPeerReady;
    bool changingClipboardPair;
    sealed record OutgoingClip(string Id, long SentAt, string Envelope, uint Sequence);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        lastClipboardSequence = PrivateClipboard.Sequence;
        WTSRegisterSessionNotification(Handle, 0);
        RefreshClipboardListener();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        WTSUnRegisterSessionNotification(Handle);
        if (listeningClipboard) RemoveClipboardFormatListener(Handle);
        listeningClipboard = false;
        base.OnHandleDestroyed(e);
    }

    void RefreshClipboardListener()
    {
        if (!IsHandleCreated || IsDisposed || Disposing) return;
        bool needed = !sessionLocked && !exiting && (CanRecordHistory || clipboardLink is not null);
        if (needed == listeningClipboard) return;
        if (needed)
        {
            lastClipboardSequence = PrivateClipboard.Sequence;
            listeningClipboard = AddClipboardFormatListener(Handle);
        }
        else if (RemoveClipboardFormatListener(Handle)) listeningClipboard = false;
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == 0x02B1)
        {
            if (message.WParam == 7) // WTS_SESSION_LOCK
            {
                sessionLocked = true;
                historyWindow?.Close();
                StopClipboard();
            }
            else if (message.WParam == 8)
            {
                sessionLocked = false;
                lastClipboardSequence = PrivateClipboard.Sequence;
                RestartClipboard();
            }
        }
        if (message.Msg == 0x031D && !captureQueued && PrivateClipboard.Sequence != lastClipboardSequence && !exiting && !Disposing)
        {
            captureQueued = true;
            BeginInvoke(() =>
            {
                captureQueued = false;
                if (!exiting && !IsDisposed && !Disposing) CaptureClipboard();
            });
        }
        base.WndProc(ref message);
    }

    void RestartClipboard()
    {
        StopClipboard();
        syncBaseline = PrivateClipboard.Sequence;
        if (sessionLocked || session is not { Paused: false } device || changingClipboardPair || IsDisposed || exiting) return;
        var relay = new Relay(device.Server, device.Device.Token);
        clipboardLink = new CancellationTokenSource();
        var token = clipboardLink.Token;
        clipboardWorkers = Task.WhenAll(ReceiveClipboard(relay, device.Key, token), UploadClipboard(relay, token),
            MonitorImages(relay, device, token));
        RefreshClipboardListener();
    }

    void StopClipboard()
    {
        if (clipboardLink is { } source)
        {
            source.Cancel();
            if (session is { ImagesEnabled: true } device && (device.Paused || changingClipboardPair || sessionLocked || exiting))
                _ = UnregisterImages(device);
            _ = FinishClipboardWorkers(source, clipboardWorkers);
            clipboardLink = null;
        }
        clipboardPending = null;
        clipboardPeerReady = false;
        StopImageOperations();
        RefreshClipboardListener();
        if (sessionLocked || changingClipboardPair || exiting || session is not { ImagesEnabled: true, Paused: false }) PruneImageCache(clear: true);
    }

    static async Task FinishClipboardWorkers(CancellationTokenSource source, Task workers)
    {
        try { await workers; }
        catch (OperationCanceledException) { }
        catch (HttpRequestException) when (source.IsCancellationRequested) { }
        finally { source.Dispose(); }
    }

    void CaptureClipboard()
    {
        uint sequence = PrivateClipboard.Sequence;
        if (sequence == lastClipboardSequence) return;
        lastClipboardSequence = sequence;
        clipboardPending = null;
        NoteLocalClipboardChange();
        if (!readingClipboard) _ = ReadClipboardChanges();
    }

    async Task ReadClipboardChanges()
    {
        readingClipboard = true;
        try
        {
            long generation;
            do
            {
                generation = localClipboardGeneration;
                await ReadClipboardChange(lastClipboardSequence, generation);
            } while (generation != localClipboardGeneration && !exiting && !IsDisposed);
        }
        finally { readingClipboard = false; }
    }

    async Task ReadClipboardChange(uint sequence, long generation)
    {
        var link = clipboardLink;
        bool send = clipboardPeerReady && clipboardLink is { IsCancellationRequested: false } && sequence != syncBaseline;
        if ((!CanRecordHistory && !send) || !InteractiveDesktop()) return;
        try
        {
            if (send && session is { ImagesEnabled: true } && ClipboardImages.HasImageFormat() &&
                await CaptureNewImage(sequence)) return;
            bool marked = send && session is { SendMarked: true, Paused: false };
            (uint Sequence, string? Text) snapshot;
            for (int attempt = 0; ; attempt++)
            {
                if (generation != localClipboardGeneration || sequence != PrivateClipboard.Sequence) return;
                try { snapshot = await Task.Run(() => PrivateClipboard.ReadText(sequence, marked)); break; }
                catch (ExternalException) when (attempt < 7) { await Task.Delay(8 << attempt); }
            }
            if ((marked && clipboardLink != link) || generation != localClipboardGeneration || snapshot.Sequence != PrivateClipboard.Sequence ||
                exiting || IsDisposed || !InteractiveDesktop()) return;
            sequence = lastClipboardSequence = snapshot.Sequence;
            if (snapshot.Text is not { Length: > 0 } text || ClipEncoding.GetByteCount(text) > ClipboardWire.TextLimit) return;

            _ = AddHistory(text);
            if (!send || clipboardLink != link || !clipboardPeerReady || session is not { Paused: false } device) return;
            long sentAt = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), lastClipboardSentAt + 1);
            string id = Guid.NewGuid().ToString("N");
            byte[] bytes = ClipEncoding.GetBytes(text);
            try
            {
                clipboardPending = new OutgoingClip(id, sentAt,
                    ClipboardWire.Seal(device.Key, ClipboardWire.Owner, id, sentAt, bytes), sequence);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            lastClipboardSentAt = sentAt;
            if (clipboardChanged.CurrentCount == 0) clipboardChanged.Release();
        }
        catch (Exception error) when (error is ExternalException or ArgumentException or CryptographicException or FormatException)
        { }
    }

    async Task UploadClipboard(Relay relay, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (clipboardPending is not { } outgoing)
            { await clipboardChanged.WaitAsync(token); continue; }

            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!clipboardPeerReady || outgoing.Sequence != PrivateClipboard.Sequence
                || outgoing.SentAt <= now - ClipboardWire.Lifetime || outgoing.SentAt > now + ClipboardWire.AllowedClockSkew)
            { clipboardPending = null; continue; }
            try
            {
                token.ThrowIfCancellationRequested();
                await relay.Send<object>(HttpMethod.Put, "clip", token,
                    new { outgoing.Id, outgoing.SentAt, outgoing.Envelope }, protocol: "v2");
                token.ThrowIfCancellationRequested();
                if (clipboardPending == outgoing) clipboardPending = null;
            }
            catch (HttpRequestException error) when (!token.IsCancellationRequested
                && error.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Conflict)
            {
                if (clipboardPending == outgoing) clipboardPending = null;
                if (error.StatusCode != HttpStatusCode.BadRequest) clipboardPeerReady = false;
            }
            catch (Exception error) when (Retryable(error, token))
            {
                if (clipboardPending == outgoing)
                {
                    clipboardChanged.Wait(0);
                    int retry = error is HttpRequestException { StatusCode: not null } ? 1500 : 300;
                    await clipboardChanged.WaitAsync(retry, token);
                }
            }
        }
    }

    async Task ReceiveClipboard(Relay relay, string key, CancellationToken token)
    {
        long after = 0;
        int retryMs = 150;
        while (!token.IsCancellationRequested)
        {
            try
            {
                int wait = clipboardPeerReady ? 20 : 0;
                var clip = await relay.Send<Clip>(HttpMethod.Get, $"clip?after={after}&wait={wait}", token, protocol: "v2");
                token.ThrowIfCancellationRequested();
                retryMs = 150;
                if (!clipboardPeerReady)
                {
                    // A copy made before the relay confirms both devices is a local-only copy.
                    syncBaseline = PrivateClipboard.Sequence;
                    clipboardPeerReady = true;
                }
                const string online = "已配对 · 加密剪贴板在线";
                if (connectionStatus.Text != online) connectionStatus.Text = online;
                if (clip is null) continue;
                if (clip.Revision <= after) throw new InvalidDataException("中继返回的剪贴板版本无效。");
                CaptureClipboard();
                // One long poll can span a local copy, an image response and a newer
                // text message. Compare their times, then guard the write by sequence.
                if (clip.Envelope != null && session != null &&
                    clip.SentAt > Math.Max(session.AcceptedClipboardTime, lastLocalClipboardAt) &&
                    clip.SentAt > lastClipboardSentAt)
                {
                    try { await ApplyAuthenticatedClipboard(key, clip, PrivateClipboard.Sequence, token); }
                    catch (ExternalException)
                    {
                        connectionStatus.Text = "剪贴板正忙，稍后重试";
                        await Task.Delay(750, token);
                        continue;
                    }
                    catch (Exception ex) when (ex is CryptographicException or InvalidDataException or FormatException)
                    {
                        after = clip.Revision; // Do not poll a rejected envelope indefinitely.
                        throw;
                    }
                }
                after = clip.Revision;
            }
            catch (Exception error) when (Retryable(error, token))
            {
                bool unpaired = error is HttpRequestException { StatusCode: HttpStatusCode.Conflict };
                bool unauthorized = error is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized };
                if (unpaired || unauthorized)
                {
                    clipboardPending = null;
                    clipboardPeerReady = false;
                }
                connectionStatus.Text = unpaired ? "等待手机配对" : unauthorized ? "设备已解绑，请重新配对。"
                    : "剪贴板暂不可用，正在重试。";
                await Task.Delay(unpaired || unauthorized ? 5000 : retryMs, token);
                retryMs = Math.Min(retryMs * 2, 3000);
            }
        }
    }

    async Task ApplyAuthenticatedClipboard(string key, Clip clip, uint sequence, CancellationToken token)
    {
        if (session is not { Paused: false } active || clip is not { Id: { } id, Sender: { } sender, Envelope: { } envelope })
            return;
        byte[] plain = ClipboardWire.Open(key, sender, ClipboardWire.Peer, id, clip.SentAt, envelope,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), active.AcceptedClipboardTime);
        try
        {
            string text = ClipEncoding.GetString(plain);
            if (text.Contains('\0')) throw new InvalidDataException("剪贴板文字格式无效。");
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (session is not { Paused: false } current || current.Device != active.Device ||
                    clip.SentAt <= current.AcceptedClipboardTime || sequence != PrivateClipboard.Sequence) return;
                // A UAC prompt can briefly hide the desktop without a lock notification.
                // Do not consume the relay revision before the clipboard is writable.
                if (!InteractiveDesktop())
                {
                    if (attempt >= 6) throw new ExternalException();
                    await Task.Delay(50 << attempt, token);
                    continue;
                }
                try { if (!PrivateClipboard.Write(Handle, sequence, text)) return; }
                catch (ExternalException) when (attempt < 7)
                {
                    await Task.Delay(8 << attempt, token);
                    continue;
                }
                session = current with { AcceptedClipboardTime = clip.SentAt };
                SaveSession();
                lastClipboardSequence = PrivateClipboard.Sequence;
                clipboardPending = null;
                sendingImage?.Cancel();
                receivingImage?.Cancel();
                _ = AddHistory(text);
                return;
            }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    [DllImport("user32.dll", SetLastError = true)] static extern bool AddClipboardFormatListener(nint window);
    [DllImport("user32.dll", SetLastError = true)] static extern bool RemoveClipboardFormatListener(nint window);
}
