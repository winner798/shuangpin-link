using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using ShuangpinLink;

internal static class UpdateDownloadFixture
{
    sealed class ReleaseHandler : HttpMessageHandler
    {
        public bool UnsafeRedirect;
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            Calls++;
            var uri = request.RequestUri!;
            if (uri.Host == "github.com") throw new HttpRequestException("Simulated outage");
            if (uri.Host != "api.github.com" || request.Headers.UserAgent.Count == 0 ||
                request.Headers.Authorization != null) throw new InvalidOperationException("Unexpected update request.");
            if (uri.AbsolutePath.EndsWith("/releases/tags/v1.0.0"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"tag_name":"v1.0.0","assets":[{"name":"ShuangpinLinkSetup.exe","id":123}]}""")
                });
            if (!uri.AbsolutePath.EndsWith("/releases/assets/123") ||
                request.Headers.Range?.Ranges.Single().From != 512 ||
                request.Headers.Accept.Single().MediaType != "application/octet-stream")
                throw new InvalidOperationException("Invalid fallback or resume request.");
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent);
            if (UnsafeRedirect)
            {
                response.StatusCode = HttpStatusCode.Redirect;
                response.Headers.Location = new Uri("https://example.invalid/installer");
            }
            return Task.FromResult(response);
        }
    }

    public static async Task Run()
    {
        byte[] installer = new byte[2560];
        new Random(545).NextBytes(installer);
        var release = new WindowsRelease(new UpdateVersion(1, "1.0.0"), installer.Length, SHA256.HashData(installer));
        using var file = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var handler = new ReleaseHandler();
        using var client = new HttpClient(handler);
        using (var response = await WindowsUpdate.OpenInstaller(client, "1.0.0", 512, timeout.Token))
            if (handler.Calls != 3 || response.StatusCode != HttpStatusCode.PartialContent)
                throw new InvalidOperationException("GitHub API fallback failed.");
        handler.UnsafeRedirect = true;
        try
        {
            using var response = await WindowsUpdate.OpenInstaller(client, "1.0.0", 512, timeout.Token);
            throw new InvalidOperationException("Untrusted redirect was accepted.");
        }
        catch (InvalidDataException) when (handler.Calls == 6) { }
        var offsets = new List<long>();
        await WindowsUpdate.DownloadTo(file, release, (offset, _) =>
        {
            offsets.Add(offset);
            if (offset == 0)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(installer[..512]) };
                response.Content.Headers.ContentLength = installer.Length;
                return Task.FromResult(response);
            }
            var remaining = new HttpResponseMessage(HttpStatusCode.PartialContent)
            { Content = new ByteArrayContent(installer[(int)offset..]) };
            remaining.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, installer.Length - 1, installer.Length);
            return Task.FromResult(remaining);
        }, timeout.Token);
        if (!offsets.SequenceEqual(new long[] { 0, 512 }) || !file.ToArray().SequenceEqual(installer))
            throw new InvalidDataException("A dropped response did not resume from the last written byte.");

        file.SetLength(512);
        await WindowsUpdate.DownloadTo(file, release, (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new ByteArrayContent(installer) }), timeout.Token);
        if (!file.ToArray().SequenceEqual(installer)) throw new InvalidDataException("A full fallback response was appended instead of replacing the partial file.");

        file.GetBuffer()[0] ^= 1;
        try
        {
            await WindowsUpdate.DownloadTo(file, release, (_, _) => throw new InvalidOperationException(), timeout.Token);
            throw new InvalidOperationException("A corrupted cached download passed SHA-256 verification.");
        }
        catch (InvalidDataException) when (file.Length == 0) { }
        Console.WriteLine("Windows updater resumed a dropped download, handled a full response, and rejected corrupted bytes.");
    }
}
