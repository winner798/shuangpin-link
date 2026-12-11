using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using ShuangpinLink;

internal static class UpdateDownloadFixture
{
    public static async Task Run()
    {
        byte[] installer = new byte[2560];
        new Random(545).NextBytes(installer);
        var release = new WindowsRelease(new UpdateVersion(1, "1.0.0"), installer.Length, SHA256.HashData(installer));
        using var file = new MemoryStream();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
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
