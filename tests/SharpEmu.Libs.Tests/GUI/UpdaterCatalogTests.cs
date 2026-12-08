// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Net;
using SharpEmu.GUI;
using SharpEmu.Logging;
using Xunit;

namespace SharpEmu.Libs.Tests.GUI;

public sealed class UpdaterCatalogTests
{
    private const string WinDigest = "cf60349df6df11497f533ed53fdc40580af93a8b4ff6ffa073f6940797e02923";
    private const string ReleaseSha = "d191aad7a3b2263869b6344c7ec67f20fb68d9d8";
    private const string NightlySha = "2f889a0849a02666502813627fe4cc5d094119e1";
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ParseReleaseEntries_ReadsCommitFromReleaseNotesLink()
    {
        var json = $$"""
            [
              {
                "tag_name": "v0.0.9-violet",
                "draft": false,
                "published_at": "2026-12-04T21:24:17Z",
                "body": "Automated SharpEmu v0.0.9-violet build for commit [`d191aad`](https://github.com/sharpemu/sharpemu/commit/{{ReleaseSha}}).\n\n## Changes",
                "assets": [
                  {
                    "name": "sharpemu-0.0.9-violet-linux-x64.tar.gz",
                    "size": 89283300,
                    "digest": "sha256:b2dfa425e4f3b6c84655ec85dd4363127eb27881f3650442df82d33e7f870195",
                    "browser_download_url": "https://example.invalid/linux.tar.gz"
                  },
                  {
                    "name": "sharpemu-0.0.9-violet-win-x64.zip",
                    "size": 86590283,
                    "digest": "sha256:{{WinDigest}}",
                    "browser_download_url": "https://example.invalid/win.zip"
                  }
                ]
              }
            ]
            """;

        var entries = Updater.ParseReleaseEntries(json, "win-x64", ".zip");

        var entry = Assert.Single(entries);
        Assert.Equal(BuildChannel.Release, entry.Channel);
        Assert.Equal("v0.0.9-violet", entry.Title);
        Assert.Equal(ReleaseSha, entry.Sha);
        Assert.Equal(DateTimeOffset.Parse("2026-12-04T21:24:17Z"), entry.Date);
        Assert.Equal("sharpemu-0.0.9-violet-win-x64.zip", entry.Asset.Name);
        Assert.Equal(WinDigest, entry.Asset.Sha256);
        Assert.Equal(86590283, entry.Asset.Size);
        Assert.Equal("https://example.invalid/win.zip", entry.Asset.DownloadUrl);
    }

    [Fact]
    public void ParseReleaseEntries_SkipsReleasesWithoutPlatformAssetOrDigest()
    {
        var json = $$"""
            [
              {
                "tag_name": "v0.1.0",
                "draft": true,
                "published_at": null,
                "body": "commit https://github.com/sharpemu/sharpemu/commit/{{ReleaseSha}}",
                "assets": [
                  { "name": "sharpemu-0.1.0-win-x64.zip", "size": 1, "digest": "sha256:{{WinDigest}}", "browser_download_url": "https://example.invalid/a" }
                ]
              },
              {
                "tag_name": "v0.0.9",
                "draft": false,
                "published_at": "2026-12-01T00:00:00Z",
                "body": "commit https://github.com/sharpemu/sharpemu/commit/{{ReleaseSha}}",
                "assets": [
                  { "name": "sharpemu-0.0.9-linux-x64.tar.gz", "size": 1, "digest": "sha256:{{WinDigest}}", "browser_download_url": "https://example.invalid/b" }
                ]
              },
              {
                "tag_name": "v0.0.8",
                "draft": false,
                "published_at": "2026-11-01T00:00:00Z",
                "body": "commit https://github.com/sharpemu/sharpemu/commit/{{ReleaseSha}}",
                "assets": [
                  { "name": "sharpemu-0.0.8-win-x64.zip", "size": 1, "digest": null, "browser_download_url": "https://example.invalid/c" }
                ]
              },
              {
                "tag_name": "v0.0.7",
                "draft": false,
                "published_at": "2026-10-01T00:00:00Z",
                "body": "No commit link here.",
                "assets": [
                  { "name": "sharpemu-0.0.7-win-x64.zip", "size": 1, "digest": "sha256:{{WinDigest}}", "browser_download_url": "https://example.invalid/d" }
                ]
              }
            ]
            """;

        Assert.Empty(Updater.ParseReleaseEntries(json, "win-x64", ".zip"));
    }

    [Fact]
    public void ParseNightlyEntries_ReadsStreamRelease()
    {
        var json = NightlyJson("win-x64-2f889a0", "sharpemu-win-x64-2f889a0.zip", NightlyBody("2027-03-05T23:49:58Z"));

        var entries = Updater.ParseNightlyEntries(json, "win-x64", ".zip", Now);

        var entry = Assert.Single(entries);
        Assert.Equal(BuildChannel.Nightly, entry.Channel);
        Assert.Equal("2f889a0", entry.Title);
        Assert.Equal(NightlySha, entry.Sha);
        Assert.Equal(DateTimeOffset.Parse("2026-12-05T23:40:00Z"), entry.Date);
        Assert.Equal("win-x64-2f889a0", entry.Asset.TagName);
        Assert.Equal(WinDigest, entry.Asset.Sha256);
    }

    [Fact]
    public void ParseNightlyEntries_DoesNotMatchLongerStreamPrefix()
    {
        var json = NightlyJson("osx-x64-app-2f889a0", "sharpemu-osx-x64-app-2f889a0.zip", NightlyBody("2027-03-05T23:49:58Z"));

        Assert.Empty(Updater.ParseNightlyEntries(json, "osx-x64", ".tar.gz", Now));
    }

    [Fact]
    public void ParseNightlyEntries_HidesExpiredBuilds()
    {
        var json = NightlyJson("win-x64-2f889a0", "sharpemu-win-x64-2f889a0.zip", NightlyBody("2026-12-06T11:59:59Z"));

        Assert.Empty(Updater.ParseNightlyEntries(json, "win-x64", ".zip", Now));
    }

    [Fact]
    public void ParseNightlyEntries_SkipsBodiesWithoutCommit()
    {
        var json = NightlyJson(
            "win-x64-2f889a0",
            "sharpemu-win-x64-2f889a0.zip",
            "Source: sharpemu/sharpemu\nCommitted: 2026-12-05T23:40:00Z\nExpires: 2027-03-05T23:49:58Z");

        Assert.Empty(Updater.ParseNightlyEntries(json, "win-x64", ".zip", Now));
    }

    [Fact]
    public void NewestNightlies_OrdersByCommitDateAndKeepsTheNewest()
    {
        var listed = Enumerable.Range(0, 40).Select(day => new Updater.UpdateEntry(
            BuildChannel.Nightly,
            $"build{day}",
            NightlySha,
            Now.AddDays(day),
            new Updater.UpdateInfo(NightlySha, "a.zip", "https://example.invalid/a.zip", 1, WinDigest, "tag")));

        var newest = Updater.NewestNightlies(listed);

        Assert.Equal(30, newest.Count);
        Assert.Equal("build39", newest[0].Title);
        Assert.Equal("build10", newest[^1].Title);
    }

    [Fact]
    public void ParseComparison_ReadsAheadCommits()
    {
        var json = """
            {
              "status": "ahead",
              "ahead_by": 2,
              "behind_by": 0,
              "total_commits": 2,
              "html_url": "https://github.com/sharpemu/sharpemu/compare/d191aad...2f889a0",
              "commits": [
                {
                  "sha": "aa3e93c78aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                  "html_url": "https://github.com/sharpemu/sharpemu/commit/aa3e93c78aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                  "commit": {
                    "message": "[HLE/FileSystem] Run PS4 fake packages in place\n\nBody text",
                    "author": { "name": "Someone", "date": "2026-12-05T20:00:00Z" },
                    "committer": { "name": "GitHub", "date": "2026-12-05T21:00:00Z" }
                  }
                },
                {
                  "sha": "2f889a0849a02666502813627fe4cc5d094119e1",
                  "html_url": "https://github.com/sharpemu/sharpemu/commit/2f889a0849a02666502813627fe4cc5d094119e1",
                  "commit": {
                    "message": "[Tests] Fix the cache format refresh test",
                    "author": { "name": "Another", "date": "2026-12-05T22:00:00Z" },
                    "committer": { "name": "Another", "date": "2026-12-05T23:40:00Z" }
                  }
                }
              ]
            }
            """;

        var comparison = Updater.ParseComparison(json);

        Assert.Equal("ahead", comparison.Status);
        Assert.Equal(2, comparison.AheadBy);
        Assert.Equal(2, comparison.TotalCommits);
        Assert.Equal("https://github.com/sharpemu/sharpemu/compare/d191aad...2f889a0", comparison.HtmlUrl);
        Assert.Equal(2, comparison.Commits.Count);
        Assert.Equal("[HLE/FileSystem] Run PS4 fake packages in place", comparison.Commits[0].Subject);
        Assert.Equal("Someone", comparison.Commits[0].Author);
        Assert.Equal(DateTimeOffset.Parse("2026-12-05T21:00:00Z"), comparison.Commits[0].Date);
        Assert.Equal(
            "https://github.com/sharpemu/sharpemu/commit/aa3e93c78aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
            comparison.Commits[0].Url);
    }

    [Fact]
    public void ParseComparison_ReadsBehindStatus()
    {
        var json = """
            {
              "status": "behind",
              "ahead_by": 0,
              "behind_by": 3,
              "total_commits": 0,
              "html_url": "https://github.com/sharpemu/sharpemu/compare/a...b",
              "commits": []
            }
            """;

        var comparison = Updater.ParseComparison(json);

        Assert.Equal("behind", comparison.Status);
        Assert.Equal(3, comparison.BehindBy);
        Assert.Empty(comparison.Commits);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "0", true)]
    [InlineData(HttpStatusCode.TooManyRequests, null, true)]
    [InlineData(HttpStatusCode.Forbidden, null, false)]
    [InlineData(HttpStatusCode.NotFound, "0", false)]
    [InlineData(HttpStatusCode.OK, "0", false)]
    public void ThrowIfRateLimited_ThrowsForExhaustedLimit(HttpStatusCode status, string? remaining, bool throws)
    {
        using var response = new HttpResponseMessage(status);
        if (remaining is not null)
        {
            response.Headers.Add("X-RateLimit-Remaining", remaining);
        }

        var exception = Record.Exception(() => Updater.ThrowIfRateLimited(response));

        if (throws)
        {
            Assert.IsType<Updater.RateLimitedException>(exception);
        }
        else
        {
            Assert.Null(exception);
        }
    }

    private static string NightlyBody(string expires) =>
        $"Source: sharpemu/sharpemu\nCommit: {NightlySha}\nCommitted: 2026-12-05T23:40:00Z\nExpires: {expires}\nVersion: 0.0.9-violet\nRun: https://github.com/sharpemu/sharpemu/actions/runs/1";

    private static string NightlyJson(string tag, string assetName, string body) =>
        $$"""
        [
          {
            "tag_name": "{{tag}}",
            "draft": false,
            "published_at": "2026-12-06T00:10:00Z",
            "body": {{System.Text.Json.JsonSerializer.Serialize(body)}},
            "assets": [
              {
                "name": "{{assetName}}",
                "size": 86590283,
                "digest": "sha256:{{WinDigest}}",
                "browser_download_url": "https://example.invalid/{{assetName}}"
              }
            ]
          }
        ]
        """;
}
