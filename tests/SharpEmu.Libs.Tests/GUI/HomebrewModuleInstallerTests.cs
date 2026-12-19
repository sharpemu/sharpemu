// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SharpEmu.Core.Runtime;
using SharpEmu.GUI;
using Xunit;

namespace SharpEmu.Libs.Tests.GUI;

public sealed class HomebrewModuleInstallerTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sharpemu-homebrew-test-");

    [Fact]
    public async Task ChecksTheReleaseWithoutDownloadingAnInstalledCommitAndUpdatesWhenItChanges()
    {
        var directory = Path.Combine(_root.FullName, "modules");
        var module = Path.Combine(directory, HomebrewSupport.LibcFileName);
        var service = new ModuleReleases("a12bcde", [1, 2, 3]);
        using var http = new HttpClient(service);

        await HomebrewModuleInstaller.InstallAsync(directory, null, CancellationToken.None, http);
        Assert.Equal("a12bcde", HomebrewModuleInstaller.InstalledVersion(directory));
        Assert.Equal<byte>([1, 2, 3], File.ReadAllBytes(module));
        Assert.Equal(1, service.Downloads);

        await HomebrewModuleInstaller.InstallAsync(directory, null, CancellationToken.None, http);
        Assert.Equal(2, service.ReleaseChecks);
        Assert.Equal(1, service.Downloads);

        service.SetRelease("f43edcb", [4, 5, 6]);
        await HomebrewModuleInstaller.InstallAsync(directory, null, CancellationToken.None, http);
        Assert.Equal("f43edcb", HomebrewModuleInstaller.InstalledVersion(directory));
        Assert.Equal<byte>([4, 5, 6], File.ReadAllBytes(module));
        Assert.Equal(2, service.Downloads);
        Assert.Equal(2, Directory.GetFiles(directory).Length);
        Assert.Single(_root.GetDirectories());
    }

    [Fact]
    public async Task ACorruptUpdatePreservesTheCurrentModuleAndCommit()
    {
        var directory = Path.Combine(_root.FullName, "modules");
        var module = Path.Combine(directory, HomebrewSupport.LibcFileName);
        var service = new ModuleReleases("f12bcde", [1, 2, 3]);
        using var http = new HttpClient(service);

        await HomebrewModuleInstaller.InstallAsync(directory, null, CancellationToken.None, http);
        service.SetRelease("d43edcb", [4, 5, 6]);
        service.CorruptDownload = true;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            HomebrewModuleInstaller.InstallAsync(directory, null, CancellationToken.None, http));

        Assert.Equal("f12bcde", HomebrewModuleInstaller.InstalledVersion(directory));
        Assert.Equal<byte>([1, 2, 3], File.ReadAllBytes(module));
        Assert.Single(_root.GetDirectories());
    }

    [Fact]
    public void DisabledHomebrewKeepsTheBundledDemoAndRetailAppsAvailable()
    {
        var otherPath = Path.Combine(_root.FullName, HomebrewSupport.DemoPackageName);
        Assert.False(new GuiSettings().HomebrewEnabled);
        Assert.False(HomebrewSupport.IsExecutionAllowed(true, false, otherPath));
        Assert.True(HomebrewSupport.IsExecutionAllowed(true, true, otherPath));
        var bundledDemo = HomebrewSupport.DemoPackagePath(AppContext.BaseDirectory);
        Assert.True(HomebrewSupport.IsExecutionAllowed(false, false, otherPath));
        Assert.True(HomebrewSupport.IsExecutionAllowed(true, false, bundledDemo));
        Assert.True(HomebrewSupport.RequiresSharedLibc(true, otherPath));
        Assert.False(HomebrewSupport.RequiresSharedLibc(false, otherPath));
        Assert.False(HomebrewSupport.RequiresSharedLibc(true, bundledDemo));
        Assert.Equal(Path.Combine(_root.FullName, "modules"),
            HomebrewSupport.ModulesDirectoryFor(_root.FullName, AppContext.BaseDirectory));
        Assert.Equal(Path.Combine(_root.FullName, "user", "modules"),
            HomebrewSupport.ModulesDirectoryFor(_root.FullName, _root.FullName + Path.DirectorySeparatorChar));
    }

    public void Dispose() => _root.Delete(recursive: true);

    private sealed class ModuleReleases : HttpMessageHandler
    {
        private string _tag = string.Empty;
        private byte[] _archive = [];

        public ModuleReleases(string tag, byte[] module) => SetRelease(tag, module);

        public int ReleaseChecks { get; private set; }
        public int Downloads { get; private set; }
        public bool CorruptDownload { get; set; }

        public void SetRelease(string tag, byte[] module)
        {
            _tag = tag;
            using var contents = new MemoryStream();
            using (var zip = new ZipArchive(contents, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var entry = zip.CreateEntry(HomebrewSupport.LibcFileName).Open();
                entry.Write(module);
            }

            _archive = contents.ToArray();
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpContent contents;
            if (request.RequestUri?.Host == "api.github.com")
            {
                ReleaseChecks++;
                contents = new StringContent(JsonSerializer.Serialize(new
                {
                    tag_name = _tag,
                    target_commitish = _tag,
                    assets = new[]
                    {
                        new
                        {
                            name = "libSceLibcInternal.zip",
                            size = _archive.Length,
                            digest = "sha256:" + Convert.ToHexString(SHA256.HashData(_archive)),
                        },
                    },
                }));
            }
            else
            {
                Assert.Equal($"/sharpemu/sharpemu-modules/releases/download/{_tag}/libSceLibcInternal.zip",
                    request.RequestUri?.AbsolutePath);
                Downloads++;
                contents = new ByteArrayContent(CorruptDownload ? new byte[_archive.Length] : _archive);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = contents });
        }
    }
}
