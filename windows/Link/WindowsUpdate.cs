using System.Net;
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
    const int InstallerRangeBytes = 4 * 1024 * 1024;
    static readonly TimeSpan BodyIdleTimeout = TimeSpan.FromSeconds(8);
    const int MaxRedirects = 5;
    const string Platform = "windows-x64";
    const string InstallerName = "ShuangpinLinkSetup.exe";
    const string ApiBase = "https://api.github.com/repos/winner798/shuangpin-link/releases/";
    const string ManifestName = "update-manifest.json";
    const string ReleasesBase = "https://github.com/winner798/shuangpin-link/releases/";
    static readonly Regex VersionName = new(@"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\z");
    static readonly HashSet<string> ReleaseHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com", "api.github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"
    };
    static readonly Lazy<HttpClient> Http = new(() => CreateClient(true));
    static readonly Lazy<HttpClient> Direct = new(() => CreateClient(false));
    static HttpClient CreateClient(bool proxy) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = proxy,
        ConnectTimeout = TimeSpan.FromSeconds(7),
        PooledConnectionLifetime = TimeSpan.FromMinutes(3),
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

    static async Task<HttpResponseMessage> Open(HttpClient client, Uri address, CancellationToken cancel,
        RangeHeaderValue? range = null, bool json = false, Action<Uri>? resolved = null)
    {
        for (int redirects = 0; ; redirects++)
        {
            if (address.Scheme != Uri.UriSchemeHttps || address.UserInfo.Length != 0
                || !address.IsDefaultPort || address.Fragment.Length != 0 || !ReleaseHosts.Contains(address.IdnHost))
                throw new InvalidDataException("更新下载地址无效。");

            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.UserAgent.ParseAdd("ShuangpinLink-Windows/" + Current.VersionName);
            request.Headers.Accept.ParseAdd(json ? "application/vnd.github+json" : "application/octet-stream");
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
            request.Headers.AcceptEncoding.ParseAdd("identity");
            request.Headers.Range = range;
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
            {
                if (response.IsSuccessStatusCode) resolved?.Invoke(address);
                return response;
            }

            using (response)
            {
                if (redirects == MaxRedirects || response.Headers.Location is not { } location
                    || !Uri.TryCreate(address, location, out var next))
                    throw new InvalidDataException("更新下载重定向无效。");
                address = next;
            }
        }
    }

    static void EnsureGitHubSuccess(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Forbidden && (response.Headers.RetryAfter is not null ||
            response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0")))
            throw new HttpRequestException("GitHub 匿名请求额度已用完。", null, HttpStatusCode.TooManyRequests);
        response.EnsureSuccessStatusCode();
    }

    static async Task<byte[]> ReadBounded(HttpResponseMessage response, int limit, CancellationToken cancel)
    {
        EnsureGitHubSuccess(response);
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("更新信息过大。");
        using var body = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
        var buffer = new byte[limit + 1];
        int length = await body.ReadAtLeastAsync(buffer, buffer.Length, false, cancel).ConfigureAwait(false);
        if (length > limit) throw new InvalidDataException("更新信息过大。");
        return buffer[..length];
    }

    sealed record ReleaseInfo([property: System.Text.Json.Serialization.JsonPropertyName("tag_name")] string Tag, Asset[] Assets);
    sealed record Asset(long Id, string Name);

    // Derive both URLs locally. No download URL from metadata is ever followed.
    static async Task<Uri> ApiAsset(HttpClient client, string? version, CancellationToken cancel)
    {
        var route = version == null ? "latest" : "tags/v" + version;
        using var response = await Open(client, new Uri(ApiBase + route), cancel, json: true).ConfigureAwait(false);
        var bytes = await ReadBounded(response, 256 * 1024, cancel).ConfigureAwait(false);
        var release = JsonSerializer.Deserialize<ReleaseInfo>(bytes, Json);
        string name = version == null ? ManifestName : InstallerName;
        if (release is { Tag.Length: > 0, Assets: not null } && (version == null || release.Tag == "v" + version))
        {
            var asset = release.Assets.FirstOrDefault(item => item is { Id: > 0 } && item.Name == name);
            if (asset != null) return new Uri(ApiBase + "assets/" + asset.Id);
        }
        throw new HttpRequestException("未找到对应的发布附件。", null, System.Net.HttpStatusCode.NotFound);
    }

    static bool SwitchEndpoint(Exception error) =>
        error is OperationCanceledException or HttpRequestException or IOException;

    internal static Task<WindowsRelease?> Check(CancellationToken cancel, bool direct = false, Action? fallback = null) =>
        CheckWith(direct ? Direct.Value : Http.Value, cancel, fallback);

    internal static async Task<WindowsRelease?> CheckWith(HttpClient client, CancellationToken cancel, Action? fallback = null)
    {
        // Bound the whole check, including redirects and slow response bodies.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        bool limited = false;
        for (int attempt = 0; ; attempt++)
        {
            using var step = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            step.CancelAfter(TimeSpan.FromSeconds(attempt == 1 ? 9 : 5));
            try
            {
                var uri = attempt == 1 ? await ApiAsset(client, null, step.Token).ConfigureAwait(false)
                    : new Uri(ReleasesBase + "latest/download/" + ManifestName);
                using var response = await Open(client, uri, step.Token).ConfigureAwait(false);
                var bytes = await ReadBounded(response, MaxManifestBytes, step.Token).ConfigureAwait(false);
                return VerifyManifest(bytes);
            }
            catch (Exception error) when (!deadline.IsCancellationRequested && SwitchEndpoint(error))
            {
                limited |= error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests };
                if (attempt == 2)
                {
                    if (limited) throw new HttpRequestException("GitHub 请求受限。", error, System.Net.HttpStatusCode.TooManyRequests);
                    throw;
                }
                if (attempt == 0) fallback?.Invoke();
                else await Task.Delay(250, deadline.Token).ConfigureAwait(false);
            }
        }
    }

    sealed class InstallerSource(HttpClient client, string version, int rangeBytes)
    {
        readonly Uri release = new(ReleasesBase + $"download/v{version}/{InstallerName}");
        Uri? asset;
        Uri? resolved;
        byte[]? prefetchBuffer;
        bool useApi = true;
        bool apiUnavailable;
        bool apiLimited;

        public bool ApiLimited => apiLimited;

        public void SwitchRoute()
        {
            resolved = null;
            useApi = !useApi && !apiUnavailable;
        }

        public async Task<HttpResponseMessage> OpenRange(long from, long to, CancellationToken cancel)
        {
            using var step = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            step.CancelAfter(TimeSpan.FromSeconds(useApi && resolved is null && asset is null ? 8 : 5));
            try
            {
                var uri = resolved ?? (useApi
                    ? asset ??= await ApiAsset(client, version, step.Token).ConfigureAwait(false)
                    : release);
                return await OpenRangeAt(uri, from, to, step.Token, address =>
                {
                    if (address.IdnHost is "release-assets.githubusercontent.com" or "objects.githubusercontent.com")
                        resolved = address;
                }).ConfigureAwait(false);
            }
            catch (HttpRequestException error) when (useApi && resolved is null &&
                error.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.NotFound)
            {
                apiUnavailable = true;
                apiLimited = error.StatusCode == HttpStatusCode.TooManyRequests;
                throw;
            }
        }

        public Task<ReadOnlyMemory<byte>>? Prefetch(long from, long to, long size, CancellationToken cancel) => resolved is { } address
            ? PrefetchRange(address, from, to, size, cancel) : null;

        async Task<ReadOnlyMemory<byte>> PrefetchRange(Uri address, long from, long to, long size, CancellationToken cancel)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            idle.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                using var response = await OpenRangeAt(address, from, to, idle.Token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.PartialContent) return ReadOnlyMemory<byte>.Empty;
                ValidateInstallerResponse(response, from, to, size);
                idle.CancelAfter(BodyIdleTimeout);
                using var body = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                var bytes = (prefetchBuffer ??= new byte[rangeBytes]).AsMemory(0, (int)(to - from + 1));
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int count = await ReadInstaller(body, bytes[offset..], idle).ConfigureAwait(false);
                    offset += count;
                }
                if (response.Content.Headers.ContentLength is null)
                    await EnsureInstallerEnd(body, idle).ConfigureAwait(false);
                return bytes;
            }
            catch (Exception error) when (SwitchEndpoint(error) || error is InvalidDataException)
            { return ReadOnlyMemory<byte>.Empty; }
        }

        async Task<HttpResponseMessage> OpenRangeAt(Uri address, long from, long to, CancellationToken cancel,
            Action<Uri>? resolve = null)
        {
            var response = await Open(client, address, cancel, new RangeHeaderValue(from, to), resolved: resolve)
                .ConfigureAwait(false);
            try
            {
                EnsureGitHubSuccess(response);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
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
        IProgress<UpdateDownloadProgress>? progress = null, bool direct = false)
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
            await DownloadTo(file, release, direct ? Direct.Value : Http.Value, cancel, progress).ConfigureAwait(false);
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

    internal static async Task DownloadTo(Stream file, WindowsRelease release, HttpClient client, CancellationToken cancel,
        IProgress<UpdateDownloadProgress>? progress = null, int rangeBytes = InstallerRangeBytes)
    {
        string version = release.Version.VersionName;
        if (version.Length > 40 || !VersionName.IsMatch(version) || release.Size is <= 0 or > MaxInstallerBytes)
            throw new InvalidDataException("更新包信息无效。");

        if (rangeBytes is <= 0 or > InstallerRangeBytes) throw new ArgumentOutOfRangeException(nameof(rangeBytes));
        var source = new InstallerSource(client, version, rangeBytes);
        if (file.Length > release.Size) file.SetLength(0);
        var buffer = new byte[128 * 1024];
        long nextReport = 0;
        bool started = false;
        int failures = 0;
        while (file.Length < release.Size)
        {
            cancel.ThrowIfCancellationRequested();
            long offset = file.Length;
            long end = Math.Min(offset + rangeBytes, release.Size) - 1;
            using var lookAhead = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            Task<ReadOnlyMemory<byte>>? next = null;
            try
            {
                using (var response = await source.OpenRange(offset, end, cancel).ConfigureAwait(false))
                {
                    ValidateInstallerResponse(response, offset, end, release.Size);
                    bool full = response.StatusCode == HttpStatusCode.OK;
                    if (!started || failures > 0)
                        progress?.Report(new UpdateDownloadProgress(offset));
                    started = true;
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                    idle.CancelAfter(BodyIdleTimeout);
                    using var body = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                    if (!full && end + 1 < release.Size)
                    {
                        // A single lookahead overlaps requests. Only contiguous bytes are written to disk.
                        next = source.Prefetch(end + 1, Math.Min(end + 1 + rangeBytes, release.Size) - 1,
                            release.Size, lookAhead.Token);
                    }

                    long limit = full ? release.Size : end + 1;
                    long position = full ? 0 : offset;
                    file.Position = position;
                    while (position < limit)
                    {
                        int count = await ReadInstaller(body,
                            buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - position)), idle).ConfigureAwait(false);
                        if (full && position == 0 && offset > 0)
                        {
                            // Keep the cached prefix until a complete response starts delivering data.
                            cancel.ThrowIfCancellationRequested();
                            file.SetLength(0);
                            nextReport = 0;
                        }
                        await file.WriteAsync(buffer.AsMemory(0, count), cancel).ConfigureAwait(false);
                        position += count;
                        if (Environment.TickCount64 >= nextReport)
                        {
                            nextReport = Environment.TickCount64 + 250;
                            progress?.Report(new UpdateDownloadProgress(position));
                        }
                    }

                    if (response.Content.Headers.ContentLength is null)
                    {
                        try { await EnsureInstallerEnd(body, idle).ConfigureAwait(false); }
                        catch
                        {
                            // A response without a length is only complete after EOF confirms its size.
                            file.SetLength(full ? 0 : offset);
                            throw;
                        }
                    }
                }

                if (next is not null)
                {
                    var following = await next.ConfigureAwait(false);
                    if (following.IsEmpty)
                    {
                        cancel.ThrowIfCancellationRequested();
                        source.SwitchRoute();
                        started = false;
                        progress?.Report(new UpdateDownloadProgress(file.Length, Retrying: true));
                    }
                    else await file.WriteAsync(following, cancel).ConfigureAwait(false);
                }

                if (Environment.TickCount64 >= nextReport)
                {
                    nextReport = Environment.TickCount64 + 250;
                    if (started) progress?.Report(new UpdateDownloadProgress(file.Position));
                }
                failures = 0;
            }
            catch (Exception error) when (!cancel.IsCancellationRequested &&
                (error is OperationCanceledException or HttpRequestException or InvalidDataException))
            {
                lookAhead.Cancel();
                if (file.Length >= offset + rangeBytes) failures = 0;
                if (++failures >= 4)
                {
                    if (error is InvalidDataException) throw;
                    if (source.ApiLimited && file.Length == 0)
                        throw new HttpRequestException("GitHub 请求受限。", error, HttpStatusCode.TooManyRequests);
                    if (error is HttpRequestException { StatusCode: not null }) throw;
                    throw new HttpRequestException("安装包传输多次中断，已保留下载进度。", error);
                }
                source.SwitchRoute();
                progress?.Report(new UpdateDownloadProgress(file.Length, Retrying: true));
                if (failures > 1) await Task.Delay(250 * (failures - 1), cancel).ConfigureAwait(false);
            }
            finally
            {
                lookAhead.Cancel();
                if (next is not null) await next.ConfigureAwait(false);
            }
        }

        cancel.ThrowIfCancellationRequested();
        progress?.Report(new UpdateDownloadProgress(release.Size, Verifying: true));
        file.Position = 0;
        if (!CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(file, cancel).ConfigureAwait(false), release.Sha256))
        {
            file.SetLength(0);
            throw new InvalidDataException("安装包校验失败。");
        }
    }

    static void ValidateInstallerResponse(HttpResponseMessage response, long from, long to, long size)
    {
        var headers = response.Content.Headers;
        bool full = response.StatusCode == HttpStatusCode.OK;
        if (!full && (response.StatusCode != HttpStatusCode.PartialContent ||
            headers.ContentRange is not { Unit: "bytes" } range || range.From != from || range.To != to || range.Length != size))
            throw new InvalidDataException("续传范围与发布信息不一致。");
        long expectedLength = full ? size : to - from + 1;
        if (full && headers.ContentRange is not null || headers.ContentLength is long length && length != expectedLength ||
            headers.ContentType?.MediaType is "application/json" or "application/vnd.github+json" ||
            headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("安装包长度或编码与发布信息不一致。");
    }

    static async Task<int> ReadInstaller(Stream body, Memory<byte> buffer, CancellationTokenSource idle)
    {
        idle.CancelAfter(BodyIdleTimeout);
        int count;
        try { count = await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
        catch (IOException error) { throw new HttpRequestException("安装包传输中断。", error); }
        if (count == 0) throw new HttpRequestException("安装包传输提前结束。");
        return count;
    }

    static async Task EnsureInstallerEnd(Stream body, CancellationTokenSource idle)
    {
        idle.CancelAfter(BodyIdleTimeout);
        int count;
        try { count = await body.ReadAsync(new byte[1], idle.Token).ConfigureAwait(false); }
        catch (IOException error) { throw new HttpRequestException("安装包传输中断。", error); }
        if (count != 0) throw new InvalidDataException("安装包长度超出发布信息。");
    }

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
