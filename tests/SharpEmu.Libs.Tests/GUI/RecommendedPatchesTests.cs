// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Net;
using System.Text;
using SharpEmu.Core.Patches;
using SharpEmu.GUI;
using Xunit;

namespace SharpEmu.Libs.Tests.GUI;

public sealed class RecommendedPatchesTests : IDisposable
{
    private const string TitleId = "PPSA00001";
    private readonly string _root = Directory.CreateTempSubdirectory("sharpemu-recommended-patches-").FullName;
    private readonly List<string> _warnings = [];
    private GamePatchRepository Repository => new(Path.Combine(_root, "patches"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Metadata(string name, string version) =>
        $"""<Metadata Name="{name}" AppVer="{version}" AppElf="eboot.bin"><PatchList><Line Type="bytes" Address="0x10" Value="90"/></PatchList></Metadata>""";

    private static string Xml(bool recommend = true) =>
        "<Patch><TitleID><ID>PPSA00001</ID></TitleID>" +
        (recommend ? """<Recommended Name="Faster" AppVer="01.004.000"/><Recommended Name="Smoother" AppVer="01.004.000"/><Recommended Name="Other version" AppVer="01.007.000"/>""" : "") +
        Metadata("Faster", "01.004.000") + Metadata("Smoother", "01.004.000") + Metadata("Debug Menu", "01.004.000") + Metadata("Other version", "01.007.000") + "</Patch>";

    private RecommendedPatches Recommendations(string version = "01.004.000") => new(Repository, TitleId, version, compatibilityMode: false);

    private Task<IReadOnlyList<GamePatch>> Find(HttpClient? client = null, bool download = true) =>
        Recommendations().FindAsync(download, _warnings.Add, client: client);

    private void Install(string xml)
    {
        Directory.CreateDirectory(Repository.DirectoryPath);
        File.WriteAllText(Path.Combine(Repository.DirectoryPath, "Game.xml"), xml);
    }

    [Fact]
    public void RecommendingAPatchKeepsItsIdentity()
    {
        static Dictionary<string, string> Ids(string xml) =>
            GamePatchRepository.Read("Game.xml", new MemoryStream(Encoding.UTF8.GetBytes(xml)), TitleId).ToDictionary(patch => patch.Name, patch => patch.Id);
        Assert.Equal(Ids(Xml(recommend: false)), Ids(Xml()));
    }

    [Fact]
    public async Task TheFirstLaunchDownloadsAndOffersEachRecommendationOnce()
    {
        var server = new Server(Xml());
        using var client = new HttpClient(server);
        var offered = await Find(client);
        Assert.Equal(["Faster", "Smoother"], offered.Select(patch => patch.Name));
        Assert.Empty(Repository.LoadEnabled(TitleId));

        Assert.Equal(2, (await Find(client)).Count);
        Recommendations().Answer(offered, [offered[0]]);
        Assert.Equal([offered[0].Id], Repository.LoadEnabled(TitleId));
        Assert.Empty(await Find(client));
        Assert.Equal(2, server.Requests);
        Assert.Empty(_warnings);
    }

    [Fact]
    public async Task InstalledFilesAndEnabledPatchesAreLeftAsTheyAre()
    {
        Install(Xml());
        var smoother = Repository.Load(TitleId).Single(patch => patch.Name == "Smoother");
        Repository.SetEnabled(TitleId, smoother, enabled: true);
        var server = new Server(Xml(recommend: false));
        using var client = new HttpClient(server);
        Assert.Equal(["Faster"], (await Find(client)).Select(patch => patch.Name));
        Assert.Equal(0, server.Requests);
    }

    [Fact]
    public async Task AGameWithoutPatchesIsNotLookedUpOnEveryLaunch()
    {
        var server = new Server(null);
        using var client = new HttpClient(server);
        Assert.Empty(await Find(client));
        Assert.Empty(await Find(client));
        Assert.Equal(1, server.Requests);
    }

    [Fact]
    public async Task AFailedLookupIsTriedAgainOnTheNextLaunch()
    {
        var server = new Server(Xml()) { Offline = true };
        using var client = new HttpClient(server);
        Assert.Empty(await Find(client));
        Assert.Single(_warnings);
        server.Offline = false;
        Assert.Equal(2, (await Find(client)).Count);
    }

    [Fact]
    public async Task NothingIsRequestedWhenOnlineChecksAreOff()
    {
        var server = new Server(Xml());
        using var client = new HttpClient(server);
        Assert.Empty(await Find(client, download: false));
        Assert.Equal(0, server.Requests);
    }

    private sealed class Server(string? xml) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        public bool Offline { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Offline) throw new HttpRequestException("offline");
            var files = xml is null ? "" : """{"file":"Game.xml","titleIds":["PPSA00001"],"versions":["01.004.000","01.007.000"]}""";
            var isIndex = request.RequestUri!.AbsolutePath.EndsWith("patches.json", StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(isIndex ? $$"""{"formatVersion":1,"files":[{{files}}]}""" : xml!, Encoding.UTF8),
            });
        }
    }
}
