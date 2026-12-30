using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ScrunchNfoManager.Api;
using Jellyfin.Plugin.ScrunchNfoManager.Configuration;
using Jellyfin.Plugin.ScrunchNfoManager.ScheduledTasks;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// The server side of the new page: NFO-02 (a save goes only to the NFO
/// that was read), the write-only TMDB key, Test key, Run now, and the
/// mapping fields the page edits.
/// </summary>
[Collection(PluginInstance.Collection)]
public sealed class PageServerTests : IDisposable
{
    private readonly string _root;
    private readonly string _movies;
    private readonly List<BaseItem> _items = new();
    private readonly Mock<ITaskManager> _taskManager = new();
    private FakeTmdb _tmdb = new(_ => FakeTmdb.Json("{}"));
    private TimeSpan _tmdbTimeout = TimeSpan.FromSeconds(30);

    public PageServerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "nfo-page-" + Guid.NewGuid().ToString("N"));
        _movies = Path.Combine(_root, "Movies");
        Directory.CreateDirectory(_movies);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }

    [Fact]
    public void A_save_goes_to_the_nfo_that_was_read()
    {
        PluginInstance.Start(_root);
        var (filmA, nfoA) = Movie("Film A");
        var controller = Controller();

        var read = controller.GetNfoPreview(Path.GetDirectoryName(nfoA)!).Value!;
        Assert.Equal(filmA.Id, read.ItemId);

        var saved = controller.SaveNfo(new AdminController.NfoSaveRequest(read.ItemId, read.NfoPath, "<movie><title>Edited</title></movie>"));

        Assert.Equal(nfoA, saved.Value!.NfoPath);
        Assert.Equal("<movie><title>Edited</title></movie>", File.ReadAllText(nfoA));
    }

    [Fact]
    public void Text_read_from_one_title_is_never_saved_into_another()
    {
        PluginInstance.Start(_root);
        var (_, nfoA) = Movie("Film A");
        var (filmB, nfoB) = Movie("Film B");
        var before = File.ReadAllText(nfoB);
        var controller = Controller();
        var readA = controller.GetNfoPreview(Path.GetDirectoryName(nfoA)!).Value!;

        // The page has since moved on to Film B, but sends Film A's file.
        var result = controller.SaveNfo(new AdminController.NfoSaveRequest(filmB.Id, readA.NfoPath, readA.Raw));

        var refused = Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Contains("not the NFO file that was read", (string)refused.Value!, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(nfoB));
    }

    [Fact]
    public void A_save_of_invalid_xml_returns_the_reason()
    {
        PluginInstance.Start(_root);
        var (_, nfo) = Movie("Film A");
        var before = File.ReadAllText(nfo);
        var controller = Controller();
        var read = controller.GetNfoPreview(Path.GetDirectoryName(nfo)!).Value!;

        var result = controller.SaveNfo(new AdminController.NfoSaveRequest(read.ItemId, read.NfoPath, "<movie><title>Broken</movie>"));

        var refused = Assert.IsType<BadRequestObjectResult>(result.Result);
        Assert.StartsWith("That's not well-formed XML", (string)refused.Value!, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(nfo));
    }

    [Fact]
    public void A_save_for_a_title_no_longer_in_the_library_is_refused()
    {
        PluginInstance.Start(_root);
        var result = Controller().SaveNfo(new AdminController.NfoSaveRequest(Guid.NewGuid(), "/x/movie.nfo", "<movie/>"));
        Assert.IsType<NotFoundObjectResult>(result.Result);
    }

    [Fact]
    public void The_tmdb_key_is_write_only()
    {
        var settings = PluginInstance.Start(_root, new PluginConfiguration { TmdbApiKey = "saved-key" });
        var controller = Controller();

        Assert.True(controller.GetSettings().Value!.TmdbApiKeySet);
        Assert.Single(typeof(AdminController.PluginSettingsResponse).GetProperties());

        controller.SaveSettings(new AdminController.PluginSettingsRequest("  "));
        Assert.Equal("saved-key", settings.TmdbApiKey);

        controller.SaveSettings(new AdminController.PluginSettingsRequest(" new-key "));
        Assert.Equal("new-key", settings.TmdbApiKey);

        var cleared = controller.SaveSettings(new AdminController.PluginSettingsRequest(null, ClearTmdbApiKey: true));
        Assert.False(cleared.Value!.TmdbApiKeySet);
        Assert.Equal(string.Empty, settings.TmdbApiKey);
    }

    [Fact]
    public async Task Test_key_tries_the_typed_key_or_else_the_saved_one()
    {
        PluginInstance.Start(_root, new PluginConfiguration { TmdbApiKey = "saved-key" });
        _tmdb = new FakeTmdb(_ => FakeTmdb.Json("{}"));
        var controller = Controller();

        var saved = (await controller.TestTmdbKey(new AdminController.KeyTestRequest(null), CancellationToken.None)).Value!;
        var typed = (await controller.TestTmdbKey(new AdminController.KeyTestRequest("typed-key"), CancellationToken.None)).Value!;

        Assert.True(saved.Ok);
        Assert.Equal("Key accepted.", saved.Message);
        Assert.True(typed.Ok);
        Assert.Contains("api_key=saved-key", _tmdb.Requests[0].Query, StringComparison.Ordinal);
        Assert.Contains("api_key=typed-key", _tmdb.Requests[1].Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Test_key_says_plainly_when_the_key_is_rejected_or_tmdb_is_silent()
    {
        PluginInstance.Start(_root);
        _tmdb = new FakeTmdb(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        var rejected = (await Controller().TestTmdbKey(new AdminController.KeyTestRequest("bad"), CancellationToken.None)).Value!;

        _tmdb = new FakeTmdb((_, ct) => FakeTmdb.Hang(ct));
        _tmdbTimeout = TimeSpan.FromMilliseconds(300);
        var silent = (await Controller().TestTmdbKey(new AdminController.KeyTestRequest("any"), CancellationToken.None)).Value!;

        var none = (await Controller().TestTmdbKey(new AdminController.KeyTestRequest(null), CancellationToken.None)).Value!;

        Assert.Equal((false, "TMDB rejected the key."), (rejected.Ok, rejected.Message));
        Assert.Equal((false, "TMDB didn't answer. Try again later."), (silent.Ok, silent.Message));
        Assert.Equal((false, "No key set."), (none.Ok, none.Message));
    }

    [Fact]
    public void Run_now_queues_just_that_mapping()
    {
        var settings = PluginInstance.Start(_root);
        settings.Mappings.Add(new FolderTagMapping { Id = "t1", FolderPath = _movies, TagNames = ["Kids"] });

        var result = Controller().RunTagMappingNow("t1");

        Assert.IsType<AcceptedResult>(result);
        Assert.Equal(new[] { "t1" }, Plugin.Instance!.RunNow.Take(ApplyMappingsTask.TaskKey));
        _taskManager.Verify(t => t.QueueScheduledTask<ApplyMappingsTask>(), Times.Once);
        Assert.IsType<NotFoundResult>(Controller().RunTagMappingNow("nope"));
    }

    [Fact]
    public void Run_now_for_enrichment_needs_a_key()
    {
        var settings = PluginInstance.Start(_root);
        settings.EnrichmentMappings.Add(new FolderEnrichmentMapping { Id = "e1", FolderPath = _movies, Fields = ["plot"] });

        var result = Controller().RunEnrichmentMappingNow("e1");

        Assert.Equal("Set a TMDB API key in Settings first.", Assert.IsType<BadRequestObjectResult>(result).Value);
        _taskManager.Verify(t => t.QueueScheduledTask<ApplyEnrichmentTask>(), Times.Never);
    }

    [Fact]
    public async Task The_tag_task_runs_only_the_mapping_run_now_asked_for()
    {
        var settings = PluginInstance.Start(_root);
        var first = new FolderTagMapping { Id = "a", FolderPath = _movies, TagNames = ["Kids"], ScheduledRun = true };
        var second = new FolderTagMapping { Id = "b", FolderPath = _movies, TagNames = ["Christmas"], ScheduledRun = true, Action = "Remove" };
        settings.Mappings.AddRange([first, second]);
        var task = new ApplyMappingsTask(LibraryManager().Object, NullLogger<ApplyMappingsTask>.Instance);

        Plugin.Instance!.RunNow.Add(ApplyMappingsTask.TaskKey, "b");
        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        Assert.Null(first.LastRunAtUtc);
        Assert.NotNull(second.LastRunAtUtc);
        Assert.Equal("Remove", second.LastRunAction);

        // With nothing asked for, every scheduled mapping runs.
        second.LastRunAtUtc = null;
        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);
        Assert.NotNull(first.LastRunAtUtc);
        Assert.NotNull(second.LastRunAtUtc);
    }

    [Fact]
    public void Mappings_save_what_they_do_and_their_schedule()
    {
        var settings = PluginInstance.Start(_root);
        var controller = Controller();

        var tag = controller.AddMapping(new AdminController.MappingRequest(_movies, ["Kids"], "Remove", true)).Value!;
        Assert.Equal(("Remove", true), (tag.Action, tag.ScheduledRun));
        controller.EditMapping(tag.Id, new AdminController.MappingRequest(_movies, ["Kids", "Family"]));
        Assert.Equal(("Remove", true), (tag.Action, tag.ScheduledRun));

        var art = controller.AddImageResizeMapping(new AdminController.ImageResizeMappingRequest(_movies, null, 120)).Value!;
        Assert.Equal((120, 300, false), (art.TargetSizeKb, art.FanartTargetSizeKb, art.ScheduledRun));
        controller.EditImageResizeMapping(art.Id, new AdminController.ImageResizeMappingRequest(_movies, null, 150, 450, true));
        Assert.Equal((150, 450, true), (art.TargetSizeKb, art.FanartTargetSizeKb, art.ScheduledRun));
        controller.EditImageResizeMapping(art.Id, new AdminController.ImageResizeMappingRequest(_movies, null, 150));
        Assert.Equal((450, true), (art.FanartTargetSizeKb, art.ScheduledRun));
        Assert.IsType<BadRequestObjectResult>(
            controller.AddImageResizeMapping(new AdminController.ImageResizeMappingRequest(_movies, null, 100, 0)).Result);

        var enrich = controller.AddEnrichmentMapping(new AdminController.EnrichmentMappingRequest(_movies, ["plot"], false, true)).Value!;
        Assert.True(enrich.ScheduledRun);
        Assert.Equal(3, settings.Mappings.Count + settings.ImageResizeMappings.Count + settings.EnrichmentMappings.Count);
    }

    private (Movie Movie, string Nfo) Movie(string name)
    {
        var dir = Path.Combine(_movies, name);
        Directory.CreateDirectory(dir);
        var nfo = Path.Combine(dir, "movie.nfo");
        File.WriteAllText(nfo, $"<movie><title>{name}</title></movie>");
        var movie = new Movie { Id = Guid.NewGuid(), Name = name, Path = Path.Combine(dir, name + ".mkv") };
        File.WriteAllBytes(movie.Path, []);
        _items.Add(movie);
        return (movie, nfo);
    }

    [Fact]
    public async Task One_title_actions_without_a_key_point_to_Settings()
    {
        PluginInstance.Start(_root);
        var controller = Controller();

        var enrich = await controller.EnrichOne(new AdminController.EnrichOneRequest(_movies, ["plot"], false), CancellationToken.None);
        var fetch = await controller.ResizeOne(new AdminController.ResizeOneRequest(_movies, ["poster"], 100, 300), CancellationToken.None);

        Assert.Equal("Set a TMDB API key in Settings first.", Assert.IsType<BadRequestObjectResult>(enrich.Result).Value);
        Assert.Equal("Set a TMDB API key in Settings first.", Assert.IsType<BadRequestObjectResult>(fetch.Result).Value);
    }

    private Mock<ILibraryManager> LibraryManager()
    {
        var mock = new Mock<ILibraryManager>();
        mock.Setup(m => m.GetVirtualFolders()).Returns(
            [new VirtualFolderInfo { Name = "Movies", CollectionType = CollectionTypeOptions.movies, Locations = [_movies] }]);
        mock.Setup(m => m.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => _items.FirstOrDefault(i => i.Id == id));
        // As in Jellyfin: a movie's item is its video file; its folder has none.
        mock.Setup(m => m.FindByPath(It.IsAny<string>(), It.IsAny<bool?>()))
            .Returns((string path, bool? isFolder) => _items.FirstOrDefault(i =>
                string.Equals(i.Path, path, StringComparison.Ordinal) && (isFolder is null || i.IsFolder == isFolder)));
        return mock;
    }

    private AdminController Controller()
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => _tmdb.Client(_tmdbTimeout, disposeHandler: false));
        return new AdminController(
            LibraryManager().Object,
            _taskManager.Object,
            factory.Object,
            Mock.Of<IImageEncoder>(),
            NullLogger<AdminController>.Instance);
    }
}
