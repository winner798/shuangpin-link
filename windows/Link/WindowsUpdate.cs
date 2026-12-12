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
    const string ApiBase = "https://api.github.com/repos/winner798/shuangpin-link/releases/";
    const string ManifestName = "update-manifest.json";
    const string ReleasesBase = "https://github.com/winner798/shuangpin-link/releases/";
    static readonly Regex VersionName = new(@"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\z");
    static readonly HashSet<string> ReleaseHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "github.com", "api.github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"
    };
    static readonly HttpClient Http = CreateClient(true);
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
        long offset = 0, bool json = false)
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
            if (offset > 0) request.Headers.Range = new RangeHeaderValue(offset, null);
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false);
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

    static async Task<byte[]> ReadBounded(HttpResponseMessage response, int limit, CancellationToken cancel)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden &&
            response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0"))
            throw new HttpRequestException("GitHub 匿名请求额度已用完。", null, System.Net.HttpStatusCode.TooManyRequests);
        response.EnsureSuccessStatusCode();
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
        CheckWith(direct ? Direct.Value : Http, cancel, fallback);

    internal static async Task<WindowsRelease?> CheckWith(HttpClient client, CancellationToken cancel, Action? fallback = null)
    {
        // Bound the whole check, including redirects and slow response bodies.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(32));
        bool limited = false;
        for (int attempt = 0; ; attempt++)
        {
            using var step = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            step.CancelAfter(TimeSpan.FromSeconds(attempt == 1 ? 15 : 8));
            try
            {
                var uri = attempt == 1 ? await ApiAsset(client, null, step.Token)
                    : new Uri(ReleasesBase + "latest/download/" + ManifestName);
                using var response = await Open(client, uri, step.Token);
                var bytes = await ReadBounded(response, MaxManifestBytes, step.Token);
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
                else await Task.Delay(350, deadline.Token);
            }
        }
    }

    internal static async Task<HttpResponseMessage> OpenInstaller(HttpClient client, string version, long offset,
        CancellationToken cancel, bool preferApi = false)
    {
        if (version.Length > 40 || !VersionName.IsMatch(version)) throw new InvalidDataException("更新版本信息无效。");
        for (int attempt = 0; ; attempt++)
        {
            using var step = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            step.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                bool api = attempt == 0 ? preferApi : !preferApi;
                var uri = api ? await ApiAsset(client, version, step.Token).ConfigureAwait(false)
                    : new Uri(ReleasesBase + $"download/v{version}/{InstallerName}");
                var response = await Open(client, uri, step.Token, offset).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return response;
                using (response)
                    throw new HttpRequestException("GitHub 安装包请求失败。", null, response.StatusCode);
            }
            catch (Exception error) when (attempt == 0 && !cancel.IsCancellationRequested && SwitchEndpoint(error)) { }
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
            var client = direct ? Direct.Value : Http;
            int attempts = 0;
            await DownloadTo(file, release, (offset, token) => OpenInstaller(client, version, offset, token, attempts++ % 2 != 0),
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
