using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace FriendLan;

public sealed record AvailableUpdate(Version Version, string Tag, Uri Archive, long Size, string? Digest, Uri Checksums);
public sealed record UpdateFile(string Path, string Sha256, long Length);
public sealed record UpdateManifest(string Version, UpdateFile[] Files);
public sealed record PreparedUpdate(string PlanFile, string HelperFile);
public sealed record UpdateFeed(string Repository, string Version, string Tag, string Archive, long Size, string Sha256);

public static class Updates
{
    public const string Repository = "R-710/FriendLan";
    public const string ArchiveName = "FriendLan-Windows-x64.zip";
    public static Version CurrentVersion => typeof(Updates).Assembly.GetName().Version!;
    private const long MaxPackage = 512 * 1024 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static Version ParseVersion(string tag)
    {
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version) || version.Major < 0 || version.Minor < 0)
            throw new FormatException("Некорректная версия релиза.");
        return new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
    }

    public static AvailableUpdate? ParseRelease(string json, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) return null;
        string tag = root.GetProperty("tag_name").GetString()!;
        var version = ParseVersion(tag);
        if (version <= ParseVersion(current.ToString())) return null;
        var assets = root.GetProperty("assets").EnumerateArray().ToArray();
        var zip = assets.SingleOrDefault(a => a.GetProperty("name").GetString() == ArchiveName);
        var sums = assets.SingleOrDefault(a => a.GetProperty("name").GetString() == "SHA256SUMS.txt");
        if (zip.ValueKind == JsonValueKind.Undefined || sums.ValueKind == JsonValueKind.Undefined)
            throw new IOException("Релиз ещё не готов: отсутствует архив или SHA256SUMS.txt. Повторите позже.");
        Uri Asset(JsonElement asset, string name)
        {
            string expected = $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(tag)}/{name}";
            var uri = new Uri(asset.GetProperty("browser_download_url").GetString()!);
            if (uri.AbsoluteUri != expected) throw new IOException("Адрес загрузки не соответствует репозиторию FriendLan.");
            return uri;
        }
        long size = zip.GetProperty("size").GetInt64();
        if (size is <= 0 or > MaxPackage || sums.GetProperty("size").GetInt64() > 64_000) throw new IOException("Некорректный размер файлов обновления.");
        string? digest = zip.TryGetProperty("digest", out var hash) ? hash.GetString() : null;
        return new(version, tag, Asset(zip, ArchiveName), size, digest, Asset(sums, "SHA256SUMS.txt"));
    }

    public static async Task<AvailableUpdate?> CheckAsync(CancellationToken cancellation = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(25));
        using var feed = await GetAsync(new Uri($"https://github.com/{Repository}/releases/latest/download/update.json"), timeout.Token);
        if (feed.IsSuccessStatusCode) return ParseFeed(await ReadLimitedAsync(feed, 64_000, timeout.Token), CurrentVersion);
        if (feed.StatusCode != HttpStatusCode.NotFound) feed.EnsureSuccessStatusCode();
        using var response = await GetAsync(new Uri($"https://api.github.com/repos/{Repository}/releases/latest"), timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) throw new IOException("Публичного релиза пока нет. Повторите проверку позже.");
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests) throw new IOException("GitHub ограничил частоту запросов. Повторите проверку позже.");
        response.EnsureSuccessStatusCode();
        string text = await ReadLimitedAsync(response, 1_000_000, timeout.Token);
        return ParseRelease(text, CurrentVersion);
    }

    public static AvailableUpdate? ParseFeed(string text, Version current)
    {
        var feed = JsonSerializer.Deserialize<UpdateFeed>(text, Json) ?? throw new IOException("Некорректные сведения об обновлении.");
        var version = ParseVersion(feed.Version);
        if (feed.Repository != Repository || feed.Archive != ArchiveName || ParseVersion(feed.Tag) != version ||
            feed.Size is <= 0 or > MaxPackage || feed.Sha256 == null || !System.Text.RegularExpressions.Regex.IsMatch(feed.Sha256,"^[a-fA-F0-9]{64}$"))
            throw new IOException("Сведения об обновлении не соответствуют FriendLan.");
        if (version <= ParseVersion(current.ToString())) return null;
        string prefix = $"https://github.com/{Repository}/releases/download/{Uri.EscapeDataString(feed.Tag)}/";
        return new(version, feed.Tag, new Uri(prefix + ArchiveName), feed.Size, "sha256:" + feed.Sha256.ToLowerInvariant(), new Uri(prefix + "SHA256SUMS.txt"));
    }

    private static async Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken cancellation)
    {
        for (int redirects = 0; redirects < 6; redirects++)
        {
            if (uri.Scheme != "https" || !(uri.Host is "api.github.com" or "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
                throw new IOException("Недопустимый адрес сервера обновлений.");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("FriendLan/" + CurrentVersion);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(uri.Host == "api.github.com" ? "application/vnd.github+json" : "application/octet-stream"));
            var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            { uri = location.IsAbsoluteUri ? location : new Uri(uri, location); response.Dispose(); continue; }
            return response;
        }
        throw new IOException("Слишком много перенаправлений GitHub.");
    }

    private static async Task<string> ReadLimitedAsync(HttpResponseMessage response, int limit, CancellationToken cancellation)
    {
        using var stream = await response.Content.ReadAsStreamAsync(cancellation);
        using var buffer = new MemoryStream(); var bytes = new byte[8192]; int count;
        while ((count = await stream.ReadAsync(bytes, cancellation)) > 0)
        { if (buffer.Length + count > limit) throw new IOException("Слишком большой ответ сервера."); await buffer.WriteAsync(bytes.AsMemory(0, count), cancellation); }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static string ReadChecksum(string text)
    {
        var matches = System.Text.RegularExpressions.Regex.Matches(text, @"(?im)^([0-9a-f]{64})\s+\*?FriendLan-Windows-x64\.zip\s*$");
        if (matches.Count != 1) throw new IOException("Не найдена однозначная контрольная сумма архива.");
        return matches[0].Groups[1].Value.ToLowerInvariant();
    }

    public static string SafePath(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || relative.Length > 220 || relative.Contains('\\') || relative.Contains(':') ||
            relative.StartsWith('/') || relative.Split('/').Any(p => p is "" or "." or ".." || p.EndsWith('.') || p.EndsWith(' ') || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new IOException("Недопустимый путь в обновлении.");
        string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string full = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) throw new IOException("Файл вне каталога обновления.");
        return full;
    }

    public static async Task<PreparedUpdate> PrepareAsync(AvailableUpdate update, string installDirectory, IProgress<string>? progress = null, CancellationToken cancellation = default)
    {
        string work = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FriendLan", "updates", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        progress?.Report("Загрузка контрольной суммы…");
        using var sumsResponse = await GetAsync(update.Checksums, cancellation); sumsResponse.EnsureSuccessStatusCode();
        string expected = ReadChecksum(await ReadLimitedAsync(sumsResponse, 64_000, cancellation));
        string zipPath = Path.Combine(work, "update.zip");
        using (var response = await GetAsync(update.Archive, cancellation))
        {
            response.EnsureSuccessStatusCode();
            using var input = await response.Content.ReadAsStreamAsync(cancellation);
            using var output = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
            byte[] bytes = new byte[65536]; long received = 0; int count, lastPercent = -1;
            while ((count = await input.ReadAsync(bytes, cancellation)) > 0)
            {
                received += count;
                if (received > update.Size || received > MaxPackage) throw new IOException("Размер архива не совпал с релизом.");
                await output.WriteAsync(bytes.AsMemory(0, count), cancellation);
                int percent = (int)(received * 100 / update.Size);
                if (percent != lastPercent) { lastPercent = percent; progress?.Report($"Загрузка обновления: {percent}%"); }
            }
            if (received != update.Size) throw new IOException("Архив загружен не полностью.");
        }
        progress?.Report("Проверка архива…");
        using (var zipStream = File.OpenRead(zipPath))
        {
            string actual = Convert.ToHexString(await SHA256.HashDataAsync(zipStream, cancellation)).ToLowerInvariant();
            if (actual != expected || (update.Digest != null && !string.Equals(update.Digest, "sha256:" + actual, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("Контрольная сумма не совпала. Обновление не установлено.");
        }
        string stage = Path.Combine(work, "stage");
        await Task.Run(() => ExtractVerified(zipPath, stage, update.Version), cancellation);
        string trustedHelper = Path.Combine(AppContext.BaseDirectory, "update", "Install-Update.ps1");
        string helper = Path.Combine(work, "Install-Update.ps1"); File.Copy(trustedHelper, helper);
        var plan = new
        {
            InstallDirectory = Path.GetFullPath(installDirectory), StageDirectory = Path.Combine(stage, "app"),
            WorkDirectory = work, ProcessId = Environment.ProcessId, Version = update.Version.ToString(),
            ManifestSha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(stage, "app", "update-manifest.json"))))
        };
        string planPath = Path.Combine(work, "plan.json"); await File.WriteAllTextAsync(planPath, JsonSerializer.Serialize(plan), cancellation);
        return new(planPath, helper);
    }

    public static void ExtractVerified(string archive, string destination, Version expectedVersion)
    {
        using var zip = ZipFile.OpenRead(archive);
        if (zip.Entries.Count > 2500 || zip.Entries.Sum(e => e.Length) > MaxPackage) throw new IOException("Архив обновления превышает лимиты.");
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/')) continue;
            SafePath(destination, entry.FullName);
            if (!entry.FullName.StartsWith("app/", StringComparison.Ordinal) || !entries.TryAdd(entry.FullName, entry) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new IOException("Некорректная структура архива.");
        }
        if (!entries.TryGetValue("app/update-manifest.json", out var manifestEntry) || manifestEntry.Length > 1_000_000)
            throw new IOException("Отсутствует манифест обновления.");
        using var reader = new StreamReader(manifestEntry.Open());
        string manifestText = reader.ReadToEnd();
        var manifest = JsonSerializer.Deserialize<UpdateManifest>(manifestText, Json) ?? throw new IOException("Некорректный манифест.");
        if (ParseVersion(manifest.Version) != ParseVersion(expectedVersion.ToString()) || manifest.Files == null || manifest.Files.Length == 0)
            throw new IOException("Версия манифеста не совпала с релизом.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in manifest.Files)
        {
            SafePath(Path.Combine(destination, "app"), file.Path);
            if (file.Path.Equals("client-settings.json", StringComparison.OrdinalIgnoreCase) || file.Path.StartsWith("logs/", StringComparison.OrdinalIgnoreCase) ||
                file.Path.Equals("update-manifest.json", StringComparison.OrdinalIgnoreCase) || !names.Add(file.Path) ||
                !entries.TryGetValue("app/" + file.Path, out var entry) || entry.Length != file.Length || !System.Text.RegularExpressions.Regex.IsMatch(file.Sha256, "^[0-9a-fA-F]{64}$"))
                throw new IOException("Список файлов обновления некорректен.");
            string target = SafePath(Path.Combine(destination, "app"), file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using (var input = entry.Open()) using (var output = new FileStream(target, FileMode.CreateNew)) input.CopyTo(output);
            using var check = File.OpenRead(target);
            if (!Convert.ToHexString(SHA256.HashData(check)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)) throw new IOException("Повреждён файл обновления: " + file.Path);
        }
        if (entries.Count != names.Count + 1 || !names.Contains("FriendLan.exe") || !names.Contains("FriendLan.dll") || !names.Contains("wintun.dll") || !names.Contains("update/Install-Update.ps1"))
            throw new IOException("В обновлении отсутствуют обязательные файлы или есть лишние.");
        File.WriteAllText(SafePath(destination, "app/update-manifest.json"), manifestText);
    }
}
