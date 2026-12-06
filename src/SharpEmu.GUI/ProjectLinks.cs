// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.GUI;

internal static class ProjectLinks
{
    private const string RepositorySlug = "sharpemu/sharpemu";
    private const string NightlyRepositorySlug = "sharpemu/sharpemu-nightly";
    private const string ApiRepositoryRoot = "https://api.github.com/repos";

    public static string RepositoryUrl => $"https://github.com/{RepositorySlug}";

    public static string LatestCommitApiUrl =>
        $"{ApiRepositoryRoot}/{RepositorySlug}/commits/main";

    public static string ReleasesApiUrl =>
        $"{ApiRepositoryRoot}/{RepositorySlug}/releases?per_page=30";

    public static string NightlyReleasesApiUrl(int page, int pageSize) =>
        $"{ApiRepositoryRoot}/{NightlyRepositorySlug}/releases?per_page={pageSize}&page={page}";

    public static string CommitApiUrl(string sha) =>
        $"{ApiRepositoryRoot}/{RepositorySlug}/commits/{sha}";

    public static string CompareApiUrl(string baseSha, string headSha) =>
        $"{ApiRepositoryRoot}/{RepositorySlug}/compare/{baseSha}...{headSha}";

    public static string CommitUrl(string sha) => $"{RepositoryUrl}/commit/{sha}";

    public static string DocumentUrl(string path) =>
        $"{RepositoryUrl}/blob/main/{path.TrimStart('/')}";
}
