using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using ShuangpinLink;

internal static class UpdateDownloadFixture
{
    const string Cdn = "release-assets.githubusercontent.com";
    const string Metadata = "/repos/winner798/shuangpin-link/releases/tags/v1.0.0";
    const string Asset = "/repos/winner798/shuangpin-link/releases/assets/123";
    const string Website = "/winner798/shuangpin-link/releases/download/v1.0.0/ShuangpinLinkSetup.exe";

    sealed class Handler(Func<Uri, RangeItemHeaderValue?, CancellationToken, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            string media = uri.AbsolutePath == Metadata || uri.AbsolutePath.EndsWith("/releases/latest")
                ? "application/vnd.github+json" : "application/octet-stream";
            if (request.Headers.UserAgent.Count == 0 || request.Headers.Authorization != null ||
                request.Headers.Accept.Single().MediaType != media || !request.Headers.AcceptEncoding.Contains(new("identity")))
                throw new InvalidOperationException("Unexpected update request headers.");
            return Task.FromResult(respond(uri, request.Headers.Range?.Ranges.Single(), cancel));
        }
    }

    sealed class Observer(Action<UpdateDownloadProgress> report) : IProgress<UpdateDownloadProgress>
    {
        public void Report(UpdateDownloadProgress value) => report(value);
    }

    sealed class GatedStream(byte[] bytes, Task gate) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
        {
            await gate.WaitAsync(cancel);
            return await base.ReadAsync(buffer, cancel);
        }
    }

    sealed class StallingStream(byte[] prefix, TaskCompletionSource waiting) : MemoryStream(prefix)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancel = default)
        {
            int count = await base.ReadAsync(buffer, cancel);
            if (count > 0) return count;
            waiting.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancel);
            throw new InvalidOperationException("The stalled body should have been cancelled.");
        }
    }

    public static async Task Run()
    {
        byte[] installer = new byte[2560];
        new Random(545).NextBytes(installer);
        var release = new WindowsRelease(new UpdateVersion(1, "1.0.0"), installer.Length, SHA256.HashData(installer));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await RangeRequests(release, installer, timeout.Token);
        await DropAndResume(release, installer, timeout.Token);
        await DirectFullResponse(release, installer, timeout.Token);
        await RejectUnsafeRedirect(release, timeout.Token);
        await CancelAndResume(release, installer, timeout.Token);
        await RateLimit(release, installer, timeout.Token);
        Console.WriteLine("Windows updater verified bounded parallel ranges, redirect reuse, fallback, cancellation, resume, and SHA-256.");
    }

    static async Task RangeRequests(WindowsRelease release, byte[] installer, CancellationToken cancel)
    {
        int apiCalls = 0;
        var ranges = new List<(long?, long?)>();
        var reports = new List<UpdateDownloadProgress>();
        var secondRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new Handler((uri, range, _) =>
        {
            if (uri.Host == "api.github.com")
            {
                apiCalls++;
                return uri.AbsolutePath == Metadata && range is null ? ReleaseInfo()
                    : uri.AbsolutePath == Asset && range is { From: 0, To: 1023 } ? Redirect(Cdn)
                    : throw new InvalidOperationException("Unexpected asset API request.");
            }
            if (uri.Host != Cdn || uri.PathAndQuery != "/installer?temporary=proof" || range is null)
                throw new InvalidOperationException("The trusted CDN redirect was not reused.");
            ranges.Add((range.From, range.To));
            if (range.From == 0)
                return Partial(new StreamContent(new GatedStream(installer[..1024], secondRequest.Task)), 0, 1023, installer.Length);
            secondRequest.TrySetResult();
            return Partial(installer, range.From!.Value, range.To!.Value);
        }));
        using var file = new MemoryStream();
        await WindowsUpdate.DownloadTo(file, release, client, cancel, new Observer(reports.Add), rangeBytes: 1024);
        if (apiCalls != 2 || !ranges.SequenceEqual(new (long?, long?)[] { (0, 1023), (1024, 2047), (2048, 2559) }) ||
            reports.First().Received != 0 || !reports.Last().Verifying || !file.ToArray().SequenceEqual(installer))
            throw new InvalidDataException("Bounded CDN requests, early progress, or verification failed.");
    }

    static async Task DropAndResume(WindowsRelease release, byte[] installer, CancellationToken cancel)
    {
        var offsets = new List<long?>();
        var reports = new List<UpdateDownloadProgress>();
        using var client = new HttpClient(new Handler((uri, range, _) =>
        {
            if (uri.Host == "api.github.com" && uri.AbsolutePath == Metadata) return ReleaseInfo();
            offsets.Add(range?.From);
            if (uri.Host == "api.github.com" && uri.AbsolutePath == Asset && range?.From == 0)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(installer[..512]) };
                response.Content.Headers.ContentLength = installer.Length;
                return response;
            }
            if (uri.Host == "github.com" && uri.AbsolutePath == Website && range is { From: 512, To: 2559 })
                return Partial(installer, 512, 2559);
            throw new InvalidOperationException("Invalid fallback or resume request.");
        }));
        using var file = new MemoryStream();
        await WindowsUpdate.DownloadTo(file, release, client, cancel, new Observer(reports.Add));
        if (!offsets.SequenceEqual(new long?[] { 0, 512 }) || !file.ToArray().SequenceEqual(installer) ||
            !reports.Any(value => value is { Retrying: true, Received: 512 }))
            throw new InvalidDataException("A dropped response did not resume from the last written byte.");
    }

    static async Task DirectFullResponse(WindowsRelease release, byte[] installer, CancellationToken cancel)
    {
        int lookups = 0;
        using var client = new HttpClient(new Handler((uri, range, _) =>
        {
            if (uri.AbsolutePath == Metadata) { lookups++; return ReleaseInfo(); }
            if (uri.AbsolutePath == Asset && range is { From: 512, To: 1535 })
                return Partial(installer, 513, 1535); // Correct length for its own range, wrong start byte for this request.
            if (uri.Host == "github.com" && uri.AbsolutePath == Website && range is { From: 512, To: 1535 })
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(installer) };
            throw new InvalidOperationException("A full fallback made an extra request.");
        }));
        using var file = new MemoryStream();
        file.SetLength(512);
        await WindowsUpdate.DownloadTo(file, release, client, cancel, rangeBytes: 1024);
        if (lookups != 1 || !file.ToArray().SequenceEqual(installer))
            throw new InvalidDataException("A full fallback response was appended instead of replacing the partial file.");

        file.GetBuffer()[0] ^= 1;
        try
        {
            await WindowsUpdate.DownloadTo(file, release, client, cancel);
            throw new InvalidOperationException("A corrupted cached download passed SHA-256 verification.");
        }
        catch (InvalidDataException) when (file.Length == 0) { }
    }

    static async Task RejectUnsafeRedirect(WindowsRelease release, CancellationToken cancel)
    {
        int lookups = 0;
        using var client = new HttpClient(new Handler((uri, _, _) =>
        {
            if (uri.AbsolutePath == Metadata) { lookups++; return ReleaseInfo(); }
            if (uri.AbsolutePath is Asset or Website) return Redirect("example.invalid");
            throw new InvalidOperationException("Untrusted redirect was followed.");
        }));
        using var file = new MemoryStream();
        try
        {
            await WindowsUpdate.DownloadTo(file, release, client, cancel);
            throw new InvalidOperationException("Untrusted redirect was accepted.");
        }
        catch (InvalidDataException) when (lookups == 1 && file.Length == 0) { }
    }

    static async Task CancelAndResume(WindowsRelease release, byte[] installer, CancellationToken cancel)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = new HttpClient(new Handler((uri, range, _) =>
        {
            if (uri.AbsolutePath == Metadata) return ReleaseInfo();
            if (uri.AbsolutePath != Asset) throw new InvalidOperationException("Unexpected resume route.");
            if (range is { From: 0, To: 2559 })
                return Partial(new StreamContent(new StallingStream(installer[..512], waiting)), 0, 2559, installer.Length);
            if (range is { From: 512, To: 2559 }) return Partial(installer, 512, 2559);
            throw new InvalidOperationException("The cancellation did not retain the written prefix.");
        }));
        using var file = new MemoryStream();
        Task download = WindowsUpdate.DownloadTo(file, release, client, stop.Token);
        await waiting.Task.WaitAsync(cancel);
        await stop.CancelAsync();
        try
        {
            await download.WaitAsync(TimeSpan.FromSeconds(1), cancel);
            throw new InvalidOperationException("Stalled download did not cancel.");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested && file.Length == 512) { }
        await WindowsUpdate.DownloadTo(file, release, client, cancel);
        if (!file.ToArray().SequenceEqual(installer)) throw new InvalidDataException("Cancelled download could not be resumed.");
    }

    static async Task RateLimit(WindowsRelease release, byte[] installer, CancellationToken cancel)
    {
        int apiCalls = 0;
        int websiteCalls = 0;
        using var client = new HttpClient(new Handler((uri, range, _) =>
        {
            if (uri.Host == "api.github.com")
            {
                apiCalls++;
                var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
                response.Headers.TryAddWithoutValidation("X-RateLimit-Remaining", "0");
                return response;
            }
            if (uri.Host == "github.com" && websiteCalls++ == 0)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (uri.Host == "github.com" && range is { From: 0, To: 2559 }) return Partial(installer, 0, 2559);
            throw new InvalidOperationException("Unexpected rate-limit fallback.");
        }));
        using var file = new MemoryStream();
        await WindowsUpdate.DownloadTo(file, release, client, cancel);
        if (apiCalls != 1 || websiteCalls != 2 || !file.ToArray().SequenceEqual(installer))
            throw new InvalidDataException("The updater repeated an API request during rate limiting.");
    }

    static HttpResponseMessage Partial(byte[] installer, long from, long to) =>
        Partial(new ByteArrayContent(installer[(int)from..((int)to + 1)]), from, to, installer.Length);

    static HttpResponseMessage Partial(HttpContent content, long from, long to, long size)
    {
        content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, size);
        content.Headers.ContentLength = to - from + 1;
        return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = content };
    }

    static HttpResponseMessage Redirect(string host)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new Uri($"https://{host}/installer?temporary=proof");
        return response;
    }

    static HttpResponseMessage ReleaseInfo() => new(HttpStatusCode.OK)
    {
        Content = new StringContent("""{"tag_name":"v1.0.0","assets":[{"name":"ShuangpinLinkSetup.exe","id":123}]}""")
    };
}
