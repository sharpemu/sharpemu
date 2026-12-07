// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SharpEmu.Logging;

namespace SharpEmu.GUI;

/// <summary>Self-contained Windows updater; the emulator layers do not depend on it.</summary>
public static class Updater
{
    public const string ApplyArgument = "--sharpemu-apply-update";
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(10);
    private static readonly HttpClient Http = CreateHttpClient();

    private const int NightlyLimit = 30;
    private const int NightlyPageLimit = 3;
    private const int NightlyPageSize = 100;
    private static readonly Regex CommitLinkPattern = new(@"/commit/([0-9a-f]{40})\b", RegexOptions.CultureInvariant);
    private static readonly Regex BodyFieldPattern = new(@"^([A-Za-z]+):[ \t]*(\S.*?)[ \t]*\r?$", RegexOptions.CultureInvariant | RegexOptions.Multiline);
    private static readonly Regex FullShaPattern = new("^[0-9a-f]{40}$", RegexOptions.CultureInvariant);

    public sealed record UpdateInfo(string Sha, string Name, string DownloadUrl, long Size, string Sha256, string TagName);

    public sealed record UpdateEntry(BuildChannel Channel, string Title, string Sha, DateTimeOffset Date, UpdateInfo Asset);

    public sealed record UpdateCommit(string Sha, string Subject, string Author, DateTimeOffset Date, string Url);

    public sealed record UpdateComparison(
        string Status,
        int AheadBy,
        int BehindBy,
        int TotalCommits,
        IReadOnlyList<UpdateCommit> Commits,
        string HtmlUrl);

    public sealed class RateLimitedException() : Exception("The GitHub API request limit was reached.");

    public static bool IsSupported =>
        BuildInfo.Channel != BuildChannel.Unofficial &&
        BuildInfo.CommitSha is not null &&
        TryGetPlatform(out _);

    public static bool IsInstalled(UpdateEntry entry, string? currentSha) =>
        currentSha is not null && entry.Sha.StartsWith(currentSha, StringComparison.OrdinalIgnoreCase);

    public static async Task<IReadOnlyList<UpdateEntry>> GetReleasesAsync(CancellationToken cancellationToken = default)
    {
        var platform = CurrentPlatform();
        var json = await GetStringAsync(ProjectLinks.ReleasesApiUrl, cancellationToken);
        return ParseReleaseEntries(json, platform.Rid, platform.Extension);
    }

    public static async Task<IReadOnlyList<UpdateEntry>> GetNightliesAsync(CancellationToken cancellationToken = default)
    {
        var platform = CurrentPlatform();
        var entries = new List<UpdateEntry>();
        for (var page = 1; page <= NightlyPageLimit && entries.Count < NightlyLimit; page++)
        {
            var json = await GetStringAsync(ProjectLinks.NightlyReleasesApiUrl(page, NightlyPageSize), cancellationToken);
            entries.AddRange(ParseNightlyEntries(json, platform.Rid, platform.Extension, DateTimeOffset.UtcNow));
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.GetArrayLength() < NightlyPageSize)
            {
                break;
            }
        }

        return NewestNightlies(entries);
    }

    // GitHub orders the releases of one day by tag name, which says nothing about their age.
    internal static IReadOnlyList<UpdateEntry> NewestNightlies(IEnumerable<UpdateEntry> entries) =>
        entries.OrderByDescending(entry => entry.Date).Take(NightlyLimit).ToList();

    public static async Task<DateTimeOffset> GetCommitDateAsync(string sha, CancellationToken cancellationToken = default)
    {
        using var document = JsonDocument.Parse(await GetStringAsync(ProjectLinks.CommitApiUrl(sha), cancellationToken));
        return document.RootElement.GetProperty("commit").GetProperty("committer").GetProperty("date").GetDateTimeOffset();
    }

    public static async Task<UpdateComparison> CompareAsync(
        string baseSha,
        string headSha,
        CancellationToken cancellationToken = default) =>
        ParseComparison(await GetStringAsync(ProjectLinks.CompareApiUrl(baseSha, headSha), cancellationToken));

    public static async Task<UpdateEntry?> FindNewestUpdateAsync(
        string currentSha,
        bool includeNightly,
        CancellationToken cancellationToken = default)
    {
        var releases = GetReleasesAsync(cancellationToken);
        var nightlies = includeNightly
            ? GetNightliesAsync(cancellationToken)
            : Task.FromResult<IReadOnlyList<UpdateEntry>>([]);
        var currentDate = GetCommitDateAsync(currentSha, cancellationToken);
        await Task.WhenAll(releases, nightlies, currentDate);

        var newest = (await releases).Concat(await nightlies)
            .Where(entry => !IsInstalled(entry, currentSha) && entry.Date > currentDate.Result)
            .MaxBy(entry => entry.Date);
        if (newest is null)
        {
            return null;
        }

        var comparison = await CompareAsync(currentSha, newest.Sha, cancellationToken);
        return comparison.Status == "ahead" ? newest : null;
    }

    public static async Task DownloadAndRestartAsync(
        UpdateInfo update,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var root = Path.Combine(Path.GetTempPath(), "SharpEmu.Update");
        var payload = Path.Combine(root, "payload");
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }

        var launched = false;
        try
        {
            Directory.CreateDirectory(root);
            var archive = Path.Combine(root, update.Name);
            using (var response = await Http.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var output = File.Create(archive);
                var buffer = new byte[81920];
                long written = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    written += read;
                    progress?.Report(update.Size == 0 ? 0 : (int)(written * 100 / update.Size));
                }

                if (written != update.Size)
                {
                    throw new InvalidDataException($"Downloaded {written} bytes; expected {update.Size}.");
                }
            }

            await using (var archiveStream = File.OpenRead(archive))
            {
                var actualSha256 = Convert.ToHexString(await SHA256.HashDataAsync(archiveStream, cancellationToken));
                if (!string.Equals(actualSha256, update.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"SHA-256 mismatch; expected {update.Sha256}, got {actualSha256}.");
                }
            }

            var platform = CurrentPlatform();
            var stagedExe = ExtractArchive(archive, payload, platform.Extension, platform.ExecutableName);

            var start = new ProcessStartInfo(stagedExe)
            {
                UseShellExecute = false,
                WorkingDirectory = payload,
            };
            start.ArgumentList.Add(ApplyArgument);
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            start.ArgumentList.Add(AppContext.BaseDirectory);
            using var helper = Process.Start(start)
                ?? throw new InvalidOperationException("The update installer could not be started.");
            launched = true;
        }
        finally
        {
            if (!launched)
            {
                TryDeleteDirectory(root);
            }
        }
    }

    /// <summary>Runs from the downloaded executable after the old GUI exits.</summary>
    public static bool TryApply(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (args.Length != 3 || args[0] != ApplyArgument)
        {
            return false;
        }

        var backup = Path.Combine(Path.GetTempPath(), $"SharpEmu.UpdateBackup-{Environment.ProcessId}");
        var changed = new List<(string Destination, string? Backup)>();
        try
        {
            if (int.TryParse(args[1], out var oldPid))
            {
                try
                {
                    if (!Process.GetProcessById(oldPid).WaitForExit(30_000))
                    {
                        throw new TimeoutException("SharpEmu did not close within 30 seconds.");
                    }
                }
                catch (ArgumentException)
                {
                    // The old process has already exited.
                }
            }

            var source = AppContext.BaseDirectory;
            var target = Path.GetFullPath(args[2]);
            Directory.CreateDirectory(backup);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(source, file);
                if (relative.Equals("gui-settings.json", StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith("user" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith("logs" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    relative.StartsWith("Languages" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var destination = Path.Combine(target, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                string? backupFile = null;
                if (File.Exists(destination))
                {
                    backupFile = Path.Combine(backup, relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(backupFile)!);
                    File.Copy(destination, backupFile, overwrite: true);
                }
                changed.Add((destination, backupFile));
                File.Copy(file, destination, overwrite: true);
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(destination, File.GetUnixFileMode(file));
                }
            }

            using var restarted = Process.Start(new ProcessStartInfo(
                Path.Combine(target, CurrentPlatform().ExecutableName))
            {
                UseShellExecute = false,
                WorkingDirectory = target,
            }) ?? throw new InvalidOperationException("The updated SharpEmu could not be started.");
            TryDeleteDirectory(backup);
        }
        catch (Exception ex)
        {
            exitCode = 1;
            foreach (var (destination, backupFile) in changed.AsEnumerable().Reverse())
            {
                try
                {
                    if (backupFile is null)
                    {
                        File.Delete(destination);
                    }
                    else if (File.Exists(backupFile))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        File.Copy(backupFile, destination, overwrite: true);
                    }
                }
                catch
                {
                    // Best-effort rollback; the original error is more useful to the user.
                }
            }
            TryDeleteDirectory(backup);
            try
            {
                File.WriteAllText(Path.Combine(args[2], "update-error.log"), ex.ToString());
            }
            catch
            {
                // Best-effort diagnostics only.
            }
        }

        return true;
    }

    internal static IReadOnlyList<UpdateEntry> ParseReleaseEntries(string json, string rid, string extension)
    {
        using var document = JsonDocument.Parse(json);
        var suffix = $"-{rid}{extension}";
        var entries = new List<UpdateEntry>();
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (IsDraft(release) ||
                GetString(release, "tag_name") is not { } tag ||
                GetDate(release, "published_at") is not { } published ||
                CommitLinkPattern.Match(GetString(release, "body") ?? "") is not { Success: true } commit)
            {
                continue;
            }

            var sha = commit.Groups[1].Value;
            var asset = FindAsset(
                release,
                sha,
                tag,
                name => name.StartsWith("sharpemu-", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
            if (asset is not null)
            {
                entries.Add(new UpdateEntry(BuildChannel.Release, tag, sha, published, asset));
            }
        }

        return entries;
    }

    internal static IReadOnlyList<UpdateEntry> ParseNightlyEntries(
        string json,
        string stream,
        string extension,
        DateTimeOffset now)
    {
        using var document = JsonDocument.Parse(json);
        var tagPattern = new Regex($"^{Regex.Escape(stream)}-([0-9a-f]{{7,40}})$", RegexOptions.CultureInvariant);
        var entries = new List<UpdateEntry>();
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (IsDraft(release) ||
                GetString(release, "tag_name") is not { } tag ||
                tagPattern.Match(tag) is not { Success: true } tagMatch)
            {
                continue;
            }

            var fields = BodyFieldPattern.Matches(GetString(release, "body") ?? "")
                .GroupBy(match => match.Groups[1].Value, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First().Groups[2].Value, StringComparer.OrdinalIgnoreCase);
            if (!fields.TryGetValue("Commit", out var sha) ||
                !FullShaPattern.IsMatch(sha) ||
                !fields.TryGetValue("Committed", out var committedText) ||
                !DateTimeOffset.TryParse(committedText, out var committed))
            {
                continue;
            }

            if (fields.TryGetValue("Expires", out var expiresText) &&
                DateTimeOffset.TryParse(expiresText, out var expires) &&
                expires <= now)
            {
                continue;
            }

            var assetName = $"sharpemu-{tag}{extension}";
            var asset = FindAsset(
                release,
                sha,
                tag,
                name => string.Equals(name, assetName, StringComparison.OrdinalIgnoreCase));
            if (asset is not null)
            {
                entries.Add(new UpdateEntry(BuildChannel.Nightly, tagMatch.Groups[1].Value, sha, committed, asset));
            }
        }

        return entries;
    }

    internal static UpdateComparison ParseComparison(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var commits = new List<UpdateCommit>();
        if (root.TryGetProperty("commits", out var commitArray) && commitArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in commitArray.EnumerateArray())
            {
                var commit = item.GetProperty("commit");
                var message = GetString(commit, "message") ?? "";
                var newline = message.IndexOf('\n');
                commits.Add(new UpdateCommit(
                    GetString(item, "sha") ?? "",
                    (newline < 0 ? message : message[..newline]).Trim(),
                    commit.TryGetProperty("author", out var author) ? GetString(author, "name") ?? "" : "",
                    commit.TryGetProperty("committer", out var committer) && GetDate(committer, "date") is { } date
                        ? date
                        : default,
                    GetString(item, "html_url") ?? ""));
            }
        }

        return new UpdateComparison(
            GetString(root, "status") ?? "",
            GetInt(root, "ahead_by"),
            GetInt(root, "behind_by"),
            GetInt(root, "total_commits"),
            commits,
            GetString(root, "html_url") ?? "");
    }

    internal static void ThrowIfRateLimited(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests ||
            (response.StatusCode == HttpStatusCode.Forbidden &&
             response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) &&
             remaining.Contains("0")))
        {
            throw new RateLimitedException();
        }
    }

    private static async Task<string> GetStringAsync(string url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CheckTimeout);
        using var response = await Http.GetAsync(url, timeout.Token);
        ThrowIfRateLimited(response);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(timeout.Token);
    }

    private static UpdateInfo? FindAsset(JsonElement release, string sha, string tag, Func<string, bool> matches)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var asset in assets.EnumerateArray())
        {
            var name = GetString(asset, "name") ?? "";
            var digest = GetString(asset, "digest") ?? "";
            var url = GetString(asset, "browser_download_url");
            if (!matches(name) ||
                url is null ||
                !asset.TryGetProperty("size", out var size) ||
                size.ValueKind != JsonValueKind.Number ||
                !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ||
                digest.Length != "sha256:".Length + 64 ||
                !digest["sha256:".Length..].All(Uri.IsHexDigit))
            {
                continue;
            }

            return new UpdateInfo(sha, name, url, size.GetInt64(), digest["sha256:".Length..], tag);
        }

        return null;
    }

    private static bool IsDraft(JsonElement release) =>
        release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True;

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset? GetDate(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String &&
        value.TryGetDateTimeOffset(out var date)
            ? date
            : null;

    private static int GetInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : 0;

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    private static string ExtractArchive(
        string archive,
        string payload,
        string extension,
        string executableName)
    {
        if (extension == ".zip")
        {
            ZipFile.ExtractToDirectory(archive, payload);
        }
        else
        {
            Directory.CreateDirectory(payload);
            using var compressed = File.OpenRead(archive);
            using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
            TarFile.ExtractToDirectory(gzip, payload, overwriteFiles: false);
        }

        var executable = Path.Combine(payload, executableName);
        if (!File.Exists(executable))
        {
            throw new InvalidDataException($"The update archive does not contain {executableName}.");
        }

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(executable, File.GetUnixFileMode(executable) | UnixFileMode.UserExecute);
        }

        return executable;
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SharpEmu", "0.0.1"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    private static PlatformInfo CurrentPlatform() =>
        TryGetPlatform(out var platform)
            ? platform
            : throw new PlatformNotSupportedException("SharpEmu updates require a Windows or Linux x64 process.");

    private static bool TryGetPlatform([NotNullWhen(true)] out PlatformInfo? platform)
    {
        platform = RuntimeInformation.ProcessArchitecture != Architecture.X64 ? null
            : OperatingSystem.IsWindows() ? new("win-x64", ".zip", "SharpEmu.exe")
            : OperatingSystem.IsLinux() ? new("linux-x64", ".tar.gz", "SharpEmu")
            : null;
        return platform is not null;
    }

    private sealed record PlatformInfo(string Rid, string Extension, string ExecutableName);
}
