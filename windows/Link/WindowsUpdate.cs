using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShuangpinLink;

internal sealed record UpdateVersion(int VersionCode, string VersionName);
internal sealed record WindowsRelease(UpdateVersion Version, long Size, byte[] Sha256);
internal sealed record UpdateDownloadProgress(long Received, bool Retrying = false, bool Verifying = false);

internal static class WindowsUpdate
{
    const int MaxManifestBytes = 16 * 1024;
    const long MaxInstallerBytes = 300L * 1024 * 1024;
    const int MaxRedirects = 5;
    const string Platform = "windows-x64";
    const string InstallerName = "ShuangpinLinkSetup.exe";
    const string ReleasesBase = "https://github.com/winner798/shuangpin-link/releases/";
    static readonly Regex VersionName = new(@"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\z");
    static readonly HashSet<string> ReleaseHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"
    };
    static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false,
    }) { Timeout = Timeout.InfiniteTimeSpan };
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly string CacheDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ShuangpinLink", "updates");

    sealed record Envelope(string Manifest, string Signature);
    sealed record Artifact(long Size, string Sha256);
    sealed record Manifest(int VersionCode, string VersionName, Dictionary<string, Artifact> Files);

    internal static UpdateVersion Current { get; } = ReadVersion();

    static UpdateVersion ReadVersion()
    {
        using var stream = Resource("ShuangpinLink.UpdateVersion.json");
        return JsonSerializer.Deserialize<UpdateVersion>(stream, Json)
            ?? throw new InvalidDataException("缺少当前版本信息。");
    }

    static Stream Resource(string name) => typeof(WindowsUpdate).Assembly.GetManifestResourceStream(name)
        ?? throw new InvalidDataException("缺少更新配置。");

    static async Task<HttpResponseMessage> OpenReleaseFile(string path, CancellationToken cancel, long offset = 0)
    {
        Uri address = new Uri(ReleasesBase + path);
        for (int redirects = 0; ; redirects++)
        {
            if (address.Scheme != Uri.UriSchemeHttps || address.UserInfo.Length != 0
                || !address.IsDefaultPort || address.Fragment.Length != 0 || !ReleaseHosts.Contains(address.IdnHost))
                throw new InvalidDataException("更新下载地址无效。");

            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            request.Headers.AcceptEncoding.ParseAdd("identity");
            if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
            var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;

            using (response)
            {
                if (redirects == MaxRedirects || response.Headers.Location is not { } location
                    || !Uri.TryCreate(address, location, out var next))
                    throw new InvalidDataException("更新下载重定向无效。");
                address = next;
            }
        }
    }

    internal static async Task<WindowsRelease?> Check(CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await OpenReleaseFile("latest/download/update-manifest.json", deadline.Token);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxManifestBytes)
            throw new InvalidDataException("更新信息过大。");

        using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
        var buffer = new byte[MaxManifestBytes + 1];
        int length = await body.ReadAtLeastAsync(buffer, buffer.Length, false, deadline.Token);
        if (length > MaxManifestBytes) throw new InvalidDataException("更新信息过大。");
        return VerifyManifest(buffer.AsSpan(0, length));
    }

    static WindowsRelease? VerifyManifest(ReadOnlySpan<byte> contents)
    {
        var envelope = JsonSerializer.Deserialize<Envelope>(contents, Json);
        if (envelope is not { Manifest.Length: > 0, Signature.Length: > 0 })
            throw new InvalidDataException("缺少更新签名。");
        var rawManifest = Convert.FromBase64String(envelope.Manifest);
        using var key = new StreamReader(Resource("ShuangpinLink.UpdatePublicKey.txt"));
        var keyBytes = Convert.FromBase64String(key.ReadToEnd());
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(keyBytes, out int bytesRead);
        if (bytesRead != keyBytes.Length || !rsa.VerifyData(rawManifest, Convert.FromBase64String(envelope.Signature),
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new CryptographicException("更新签名校验失败。");

        var manifest = JsonSerializer.Deserialize<Manifest>(rawManifest, Json);
        if (manifest is not { VersionCode: > 0 and <= 2_100_000_000, VersionName.Length: > 0 and <= 40 }
            || !VersionName.IsMatch(manifest.VersionName))
            throw new InvalidDataException("更新版本信息无效。");
        if (manifest.VersionCode <= Current.VersionCode) return null;

        if (manifest.Files is null || !manifest.Files.TryGetValue(Platform, out var file)
            || file is not { Size: > 0 and <= MaxInstallerBytes, Sha256.Length: 64 }
            || file.Sha256.Any(character => !(character is >= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new InvalidDataException("更新包信息无效。");
        return new WindowsRelease(new UpdateVersion(manifest.VersionCode, manifest.VersionName),
            file.Size, Convert.FromHexString(file.Sha256));
    }

    internal static async Task<string> Download(WindowsRelease release, CancellationToken cancel,
        IProgress<UpdateDownloadProgress>? progress = null)
    {
        string version = release.Version.VersionName;
        if (version.Length > 40 || !VersionName.IsMatch(version))
            throw new InvalidDataException("更新版本信息无效。");
        Directory.CreateDirectory(CacheDirectory);
        if (File.GetAttributes(CacheDirectory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("更新缓存目录不可用。");
        string partial = Path.Combine(CacheDirectory, $"{Convert.ToHexString(release.Sha256)}.partial");
        if (File.Exists(partial) && File.GetAttributes(partial).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("更新缓存文件不可用。");
        await using (var file = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
            bufferSize: 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            await DownloadTo(file, release, (offset, token) => OpenReleaseFile($"download/v{version}/{InstallerName}", token, offset),
                cancel, progress).ConfigureAwait(false);
        }

        cancel.ThrowIfCancellationRequested();
        string directory = Directory.CreateDirectory(Path.Combine(CacheDirectory, Guid.NewGuid().ToString("N"))).FullName;
        string installer = Path.Combine(directory, InstallerName);
        try
        {
            File.Move(partial, installer);
            return installer;
        }
        catch
        {
            RemoveDownload(installer);
            throw;
        }
    }

    internal static async Task DownloadTo(Stream file, WindowsRelease release,
        Func<long, CancellationToken, Task<HttpResponseMessage>> open, CancellationToken cancel,
        IProgress<UpdateDownloadProgress>? progress = null)
    {
        if (file.Length > release.Size) file.SetLength(0);
        var buffer = new byte[128 * 1024];
        long nextReport = 0;
        for (int failures = 0; file.Length < release.Size;)
        {
            cancel.ThrowIfCancellationRequested();
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            idle.CancelAfter(TimeSpan.FromSeconds(45));
            long offset = file.Length;
            try
            {
                using var response = await open(offset, idle.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var headers = response.Content.Headers;
                if (response.StatusCode == System.Net.HttpStatusCode.OK)
                {
                    if (offset > 0) file.SetLength(0); // A server that ignores Range returned the complete file.
                    offset = 0;
                }
                else if (response.StatusCode != System.Net.HttpStatusCode.PartialContent ||
                    headers.ContentRange is not { Unit: "bytes" } range || range.From != offset ||
                    range.To != release.Size - 1 || range.Length != release.Size)
                    throw new InvalidDataException("续传范围与发布信息不一致。");

                if (headers.ContentLength is long length && length != release.Size - offset ||
                    headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("安装包长度或编码与发布信息不一致。");

                file.Position = offset;
                progress?.Report(new UpdateDownloadProgress(offset));
                using var body = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                while (file.Position < release.Size)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(45));
                    int count;
                    try { count = await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
                    catch (IOException error) { throw new HttpRequestException("安装包传输中断。", error); }
                    if (count == 0) throw new HttpRequestException("安装包传输提前结束。");
                    if (count > release.Size - file.Position) throw new InvalidDataException("安装包长度超出发布信息。");
                    await file.WriteAsync(buffer.AsMemory(0, count), cancel).ConfigureAwait(false);
                    if (Environment.TickCount64 >= nextReport)
                    {
                        nextReport = Environment.TickCount64 + 250;
                        progress?.Report(new UpdateDownloadProgress(file.Position));
                    }
                }
            }
            catch (Exception error) when (!cancel.IsCancellationRequested && IsInterruptedDownload(error))
            {
                if (++failures > 5) throw new HttpRequestException("安装包传输多次中断，已保留下载进度。", error);
                progress?.Report(new UpdateDownloadProgress(file.Length, Retrying: true));
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(8, 1 << (failures - 1))), cancel).ConfigureAwait(false);
            }
        }

        progress?.Report(new UpdateDownloadProgress(release.Size, Verifying: true));
        file.Position = 0;
        if (!CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(file, cancel).ConfigureAwait(false), release.Sha256))
        {
            file.SetLength(0);
            throw new InvalidDataException("安装包校验失败。");
        }
    }

    static bool IsInterruptedDownload(Exception error) => error is OperationCanceledException ||
        error is HttpRequestException request && (request.StatusCode is null || (int)request.StatusCode is 408 or 429 or >= 500 and <= 599);

    internal static void RemoveDownload(string installer)
    {
        string? directory = Path.GetDirectoryName(installer);
        if (directory is null || !Guid.TryParseExact(Path.GetFileName(directory), "N", out _)
            || !StringComparer.OrdinalIgnoreCase.Equals(Path.GetDirectoryName(directory), CacheDirectory)) return;

        try
        {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return;
            File.Delete(installer + ".partial");
            File.Delete(installer);
            Directory.Delete(directory);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static void CleanPreviousDownloads()
    {
        try
        {
            if (!Directory.Exists(CacheDirectory) || (File.GetAttributes(CacheDirectory) & FileAttributes.ReparsePoint) != 0)
                return;
            foreach (string directory in Directory.EnumerateDirectories(CacheDirectory))
                RemoveDownload(Path.Combine(directory, InstallerName));
            foreach (string file in Directory.EnumerateFiles(CacheDirectory, "*.partial"))
                if (Path.GetFileNameWithoutExtension(file) is { Length: 64 } hash && hash.All(Uri.IsHexDigit) &&
                    File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-7)) File.Delete(file);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
