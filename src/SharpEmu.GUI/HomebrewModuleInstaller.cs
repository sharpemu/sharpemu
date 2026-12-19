// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SharpEmu.Core.Runtime;

namespace SharpEmu.GUI;

internal static class HomebrewModuleInstaller
{
    internal const string ReleasePage = "https://github.com/sharpemu/sharpemu-modules/releases/latest";
    private const string ReleaseApi = "https://api.github.com/repos/sharpemu/sharpemu-modules/releases/latest";
    private const string DownloadRoot = "https://github.com/sharpemu/sharpemu-modules/releases/download/";
    private const string ArchiveName = HomebrewSupport.LibcModuleName + ".zip";
    private const string VersionFile = HomebrewSupport.LibcModuleName + ".version";
    private const long MaxModuleBytes = 16 * 1024 * 1024;

    private static readonly HttpClient Http = CreateClient();

    private sealed record Release(string Tag, string Commit, long Size, string Digest);
    private sealed record Installation(string Commit, string Digest);

    internal static string? InstalledVersion(string directory) =>
        File.Exists(Path.Combine(directory, HomebrewSupport.LibcFileName)) ? ReadInstallation(directory)?.Commit : null;

    internal static async Task InstallAsync(string destination, IProgress<int>? progress, CancellationToken cancellationToken,
        HttpClient? client = null)
    {
        client ??= Http;
        var release = await FindReleaseAsync(client, cancellationToken);
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        var parent = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(parent);
        using var installLock = new FileStream(Path.Combine(parent, ".homebrew-libc.install.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

        var currentPath = Path.Combine(destination, HomebrewSupport.LibcFileName);
        if (ReadInstallation(destination) is { } current &&
            string.Equals(current.Commit, release.Commit, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(currentPath) &&
            string.Equals(await HashFileAsync(currentPath, cancellationToken), current.Digest, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var staging = Path.Combine(parent, $".homebrew-libc-{Guid.NewGuid():N}");
        var payload = Path.Combine(staging, "payload");
        var preserveBackup = false;
        try
        {
            Directory.CreateDirectory(payload);
            var zipPath = Path.Combine(staging, ArchiveName);
            await UpscalerInstaller.DownloadAsync(client, DownloadRoot + release.Tag + "/" + ArchiveName, zipPath,
                release.Size, release.Digest, progress, 0, release.Size, cancellationToken);
            var modulePath = Path.Combine(payload, HomebrewSupport.LibcFileName);
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var entry = zip.GetEntry(HomebrewSupport.LibcFileName);
                if (entry is null || entry.Length is <= 0 or > MaxModuleBytes)
                {
                    throw new InvalidDataException($"Missing or invalid {HomebrewSupport.LibcFileName} in the release archive.");
                }

                await using var source = entry.Open();
                await using var output = File.Create(modulePath);
                await source.CopyToAsync(output, cancellationToken);
            }

            var digest = await HashFileAsync(modulePath, cancellationToken);
            await File.WriteAllLinesAsync(Path.Combine(payload, VersionFile), [release.Commit, digest], cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            UpscalerInstaller.PublishFiles(payload, destination, [HomebrewSupport.LibcFileName, VersionFile],
                Path.Combine(staging, "backup"), ref preserveBackup);
        }
        finally
        {
            if (!preserveBackup && Directory.Exists(staging))
            {
                try
                {
                    Directory.Delete(staging, recursive: true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"[GUI][WARN] Could not remove {staging}: {exception.Message}");
                }
            }
        }
    }

    private static async Task<Release> FindReleaseAsync(HttpClient client, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(ReleaseApi, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var contents = await response.Content.ReadAsStreamAsync(cancellationToken);

        try
        {
            using var document = await JsonDocument.ParseAsync(contents, cancellationToken: cancellationToken);
            var root = document.RootElement;
            var tag = root.GetProperty("tag_name").GetString();
            var commit = root.GetProperty("target_commitish").GetString();
            if (!IsCommit(tag))
            {
                throw new InvalidDataException("The latest module release does not have a commit tag.");
            }

            foreach (var asset in root.GetProperty("assets").EnumerateArray())
            {
                if (asset.GetProperty("name").GetString() != ArchiveName)
                {
                    continue;
                }

                var size = asset.GetProperty("size").GetInt64();
                var digest = asset.GetProperty("digest").GetString();
                const string prefix = "sha256:";
                if (size is <= 0 or > MaxModuleBytes || digest is null ||
                    !digest.StartsWith(prefix, StringComparison.Ordinal) || !IsSha256(digest[prefix.Length..]))
                {
                    throw new InvalidDataException($"GitHub did not provide a valid size and SHA-256 for {ArchiveName}.");
                }

                return new Release(tag!, IsCommit(commit) ? commit! : tag!, size, digest[prefix.Length..].ToUpperInvariant());
            }
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new InvalidDataException("GitHub returned invalid module release metadata.", exception);
        }

        throw new InvalidDataException($"The latest module release is missing {ArchiveName}.");
    }

    private static Installation? ReadInstallation(string directory)
    {
        try
        {
            var lines = File.ReadAllLines(Path.Combine(directory, VersionFile));
            return lines is [var commit, var digest] && IsCommit(commit) && IsSha256(digest)
                ? new Installation(commit, digest)
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken));
    }

    private static bool IsCommit(string? value) => value is { Length: >= 7 and <= 40 } && value.All(Uri.IsHexDigit);
    private static bool IsSha256(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(45) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SharpEmu/1.0");
        return client;
    }
}
