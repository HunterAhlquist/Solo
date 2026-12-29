using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Solo.Api.Files;
using Solo.Data;
using Solo.Extensions;
using Solo.Shared.Dtos;
using Xunit;

namespace Solo.Api.Tests.Integration;

/// <summary>File storage against a real folder: uploads in pieces, who may read what, and the sweep.</summary>
[Collection("postgres")]
public sealed class FilesApiTests(PostgresFixture postgres) : IAsyncLifetime
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"solo-files-{Guid.NewGuid():N}");
    private string _connectionString = null!;
    private Factory _factory = null!;
    private HttpClient _admin = null!;
    private ProjectDto _project = null!;

    private sealed class Factory(
        string connectionString, string? files, IReadOnlyList<string>? packages, params (string Key, string Value)[] settings)
        : SoloApiFactory(connectionString, packages)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Files:Directory", files ?? "");
            // The machine running the tests is not what they are about.
            builder.UseSetting("Files:MinimumFreeGB", "0");
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        }
    }

    public async Task InitializeAsync()
    {
        if (!postgres.DockerAvailable)
        {
            return;
        }

        _connectionString = await postgres.CreateDatabaseAsync("files");
        Start();
        await TestClients.CompleteSetupAsync(_admin);
        _project = await _admin.PostJson<ProjectDto>("/api/projects", new { name = "Art", alias = "ART" });
    }

    public Task DisposeAsync()
    {
        _factory?.Dispose();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
        return Task.CompletedTask;
    }

    private void Start(bool withFixture = true, params (string Key, string Value)[] settings)
    {
        _factory?.Dispose();
        _factory = new Factory(_connectionString, _folder, withFixture ? [SoloApiFactory.FixtureDirectory] : null, settings);
        _admin = _factory.As("admin", "admin@example.com", "Admin");
    }

    // ---------------------------------------------------------------- helpers

    private static byte[] Bytes(int length)
    {
        var bytes = new byte[length];
        new Random(length).NextBytes(bytes);
        return bytes;
    }

    private Task<HttpResponseMessage> TryBegin(HttpClient client, long size, string name = "Boss.psd", string extension = "fixture") =>
        client.PostAsJsonAsync("/api/files/uploads",
            new { projectId = _project.Id, extensionId = extension, name, size }, TestClients.Json);

    private async Task<FileUploadDto> Begin(HttpClient client, long size, string name = "Boss.psd")
    {
        var response = await TryBegin(client, size, name);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<FileUploadDto>(TestClients.Json))!;
    }

    private static Task<HttpResponseMessage> Send(HttpClient client, FileUploadDto upload, int piece, byte[] whole)
    {
        var start = piece * upload.PieceSize;
        return client.PutAsync($"/api/files/uploads/{upload.Id}/pieces/{piece}",
            new ByteArrayContent(whole, start, Math.Min(upload.PieceSize, whole.Length - start)));
    }

    private static Task<HttpResponseMessage> TryFinish(HttpClient client, FileUploadDto upload, byte[] whole) =>
        client.PostAsJsonAsync($"/api/files/uploads/{upload.Id}/complete",
            new { pieces = whole.Chunk(upload.PieceSize).Select(piece => Convert.ToHexStringLower(SHA256.HashData(piece))) }, TestClients.Json);

    private static async Task<SoloFileDto> Finish(HttpClient client, FileUploadDto upload, byte[] whole)
    {
        var response = await TryFinish(client, upload, whole);
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()} {TestLogCollector.Drain()}");
        return (await response.Content.ReadFromJsonAsync<SoloFileDto>(TestClients.Json))!;
    }

    private async Task<SoloFileDto> Store(HttpClient client, byte[] bytes, string name = "Boss.psd")
    {
        var upload = await Begin(client, bytes.Length, name);
        foreach (var piece in upload.Missing)
        {
            Assert.Equal(HttpStatusCode.OK, (await Send(client, upload, piece, bytes)).StatusCode);
        }
        return await Finish(client, upload, bytes);
    }

    private async Task<HttpClient> Member(string name, string role)
    {
        await _admin.PostJson<ProjectMemberDto>(
            $"/api/projects/{_project.Id}/members", new { email = $"{name}@example.com", role });
        var client = _factory.As(name, $"{name}@example.com", name);
        await client.GetJson<UserDto>("/api/users/me");
        return client;
    }

    private string ObjectPath(Guid id) => Path.Combine(_folder, "objects", id.ToString("N")[^2..], id.ToString("N"));
    private string TrashPath(Guid id) => Path.Combine(_folder, "trash", id.ToString("N"));
    private string UploadPath(Guid id) => Path.Combine(_folder, "uploads", id.ToString("N"));

    private Task Sweep(double daysFromNow) => _factory.Services.GetRequiredService<FileSweepService>()
        .RunAsync(DateTimeOffset.UtcNow.AddDays(daysFromNow), CancellationToken.None);

    private Task Attach(Guid fileId) => _admin.PostAsync($"/api/ext/fixture/api/tasks/milestones?name={fileId}", null);
    private Task Detach(Guid fileId) => _admin.DeleteAsync($"/api/ext/fixture/api/tasks/milestones?name={fileId}");

    private async Task<bool> HasRow(Guid id)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<SoloDbContext>().StoredFiles.AnyAsync(f => f.Id == id);
    }

    // ---------------------------------------------------------------- uploads

    [SkippableFact]
    public async Task Pieces_InAnyOrder_AtOnce_AndTwice_MakeTheFileThatWasSent()
    {
        postgres.SkipUnlessDockerAvailable();
        var bytes = Bytes(FileLimits.PieceBytes * 2 + 12345);
        var upload = await Begin(_admin, bytes.Length);
        Assert.Equal([0, 1, 2], upload.Missing);

        // The last first, then everything together, two of them a second time.
        Assert.Equal(HttpStatusCode.OK, (await Send(_admin, upload, 2, bytes)).StatusCode);
        var rest = await Task.WhenAll(new[] { 1, 0, 2, 1 }.Select(n => Send(_admin, upload, n, bytes)));
        Assert.All(rest, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));

        var file = await Finish(_admin, upload, bytes);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), file.Sha256);
        Assert.Equal(bytes.Length, file.Size);
        Assert.Equal("application/octet-stream", file.ContentType);
        Assert.Equal(bytes, await _admin.GetByteArrayAsync($"/api/files/{file.Id}"));
        Assert.False(Directory.Exists(UploadPath(upload.Id)));
    }

    [SkippableFact]
    public async Task AnInterruptedUpload_SaysWhatIsMissing_EvenAfterARestart()
    {
        postgres.SkipUnlessDockerAvailable();
        var bytes = Bytes(FileLimits.PieceBytes + 10);
        var upload = await Begin(_admin, bytes.Length);
        await Send(_admin, upload, 1, bytes);

        var early = await TryFinish(_admin, upload, bytes);
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);

        Start();
        var resumed = await _admin.GetJson<FileUploadDto>($"/api/files/uploads/{upload.Id}");
        Assert.Equal([0], resumed.Missing);
        // What is there is told by content, so that a file edited since isn't mixed with it.
        Assert.Equal([new FilePieceDto(1, Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan(FileLimits.PieceBytes))))], resumed.Held);
        await Send(_admin, upload, 0, bytes);
        Assert.Equal(bytes, await _admin.GetByteArrayAsync($"/api/files/{(await Finish(_admin, upload, bytes)).Id}"));
    }

    [SkippableFact]
    public async Task Completing_Twice_OrTwiceAtOnce_GivesTheSameFile()
    {
        postgres.SkipUnlessDockerAvailable();
        var bytes = Bytes(FileLimits.PieceBytes + 1);
        var upload = await Begin(_admin, bytes.Length);
        await Send(_admin, upload, 0, bytes);
        await Send(_admin, upload, 1, bytes);

        var together = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Finish(_admin, upload, bytes)));
        var again = await Finish(_admin, upload, bytes);
        Assert.All(together, f => Assert.Equal(again, f));
        Assert.Equal(bytes, await _admin.GetByteArrayAsync($"/api/files/{again.Id}"));

        // A piece that was still on its way has nothing left to write into.
        Assert.Equal(HttpStatusCode.NotFound, (await Send(_admin, upload, 0, Bytes(bytes.Length))).StatusCode);
    }

    [SkippableFact]
    public async Task TwoVersions_InOneUpload_NeverMakeAMixture_NorPassForEachOther()
    {
        postgres.SkipUnlessDockerAvailable();
        var mine = Bytes(FileLimits.PieceBytes + 10);
        var theirs = mine.ToArray();
        theirs[^1] ^= 1;
        var upload = await Begin(_admin, mine.Length);
        await Send(_admin, upload, 0, mine);
        await Send(_admin, upload, 1, mine);
        await Send(_admin, upload, 1, theirs);

        // Mine was replaced behind my back. Nothing is stored, and nothing is lost.
        Assert.Equal(HttpStatusCode.Conflict, (await TryFinish(_admin, upload, mine)).StatusCode);
        Assert.False(await HasRow(upload.Id));

        var both = await Task.WhenAll(TryFinish(_admin, upload, mine), TryFinish(_admin, upload, theirs), TryFinish(_admin, upload, mine));
        Assert.Equal([HttpStatusCode.Conflict, HttpStatusCode.OK, HttpStatusCode.Conflict], both.Select(r => r.StatusCode));
        Assert.Equal(HttpStatusCode.Conflict, (await TryFinish(_admin, upload, mine)).StatusCode);
        Assert.Equal(theirs, await _admin.GetByteArrayAsync($"/api/files/{upload.Id}"));

        Assert.Equal(HttpStatusCode.BadRequest, (await TryFinish(_admin, upload, mine[..10])).StatusCode);
    }

    [SkippableFact]
    public async Task DeletingAProject_WhileAnUploadFinishes_FailsNeither()
    {
        postgres.SkipUnlessDockerAvailable();
        var bytes = Bytes(3 * FileLimits.PieceBytes);
        var upload = await Begin(_admin, bytes.Length);
        foreach (var piece in upload.Missing)
        {
            await Send(_admin, upload, piece, bytes);
        }

        var finish = TryFinish(_admin, upload, bytes);
        await Task.Delay(15);
        var delete = await _admin.DeleteAsync($"/api/projects/{_project.Id}");
        Assert.True(delete.IsSuccessStatusCode, $"{delete.StatusCode} {TestLogCollector.Drain()}");
        Assert.Contains((await finish).StatusCode, new[] { HttpStatusCode.OK, HttpStatusCode.NotFound });
        Assert.False(await HasRow(upload.Id));
    }

    [SkippableFact]
    public async Task APieceOfTheWrongLength_OrThatDoesntExist_IsRefused()
    {
        postgres.SkipUnlessDockerAvailable();
        var upload = await Begin(_admin, 100);
        string Url(int n) => $"/api/files/uploads/{upload.Id}/pieces/{n}";

        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsync(Url(0), new ByteArrayContent(Bytes(99)))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PutAsync(Url(0), new ByteArrayContent(Bytes(101)))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PutAsync(Url(1), new ByteArrayContent(Bytes(1)))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.PutAsync(Url(-1), new ByteArrayContent(Bytes(1)))).StatusCode);
        Assert.Equal([0], (await _admin.GetJson<FileUploadDto>($"/api/files/uploads/{upload.Id}")).Missing);
        Assert.Empty(Directory.GetFiles(UploadPath(upload.Id)));
    }

    [SkippableFact]
    public async Task WhatCantBeStored_IsRefusedBeforeItIsSent()
    {
        postgres.SkipUnlessDockerAvailable();
        Start(settings: ("Files:MaxFileMB", "1"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await TryBegin(_admin, 1024 * 1024 + 1)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await TryBegin(_admin, 1024 * 1024)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await TryBegin(_admin, 0)).StatusCode);
        // Nobody would ever clean up after an extension that isn't here.
        Assert.Equal(HttpStatusCode.BadRequest, (await TryBegin(_admin, 1, extension: "nobody")).StatusCode);
        foreach (var name in new[] { "../../etc/passwd", "a\\b", "..", " ", "a\nb" })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await TryBegin(_admin, 1, name)).StatusCode);
        }

        Start(settings: ("Files:MinimumFreeGB", "1000000"));
        Assert.Equal(HttpStatusCode.InsufficientStorage, (await TryBegin(_admin, 1)).StatusCode);
    }

    [SkippableFact]
    public async Task ACancelledUpload_LeavesNothing()
    {
        postgres.SkipUnlessDockerAvailable();
        var bytes = Bytes(100);
        var upload = await Begin(_admin, bytes.Length);
        await Send(_admin, upload, 0, bytes);

        Assert.Equal(HttpStatusCode.NoContent, (await _admin.DeleteAsync($"/api/files/uploads/{upload.Id}")).StatusCode);
        Assert.False(Directory.Exists(UploadPath(upload.Id)));
        Assert.Equal(HttpStatusCode.NotFound,
            (await TryFinish(_admin, upload, bytes)).StatusCode);
    }

    // ----------------------------------------------------------------- access

    [SkippableFact]
    public async Task AReader_Downloads_ButDoesNotUpload_AndAStrangerSeesNothing()
    {
        postgres.SkipUnlessDockerAvailable();
        var file = await Store(_admin, Bytes(100));
        var reader = await Member("reader", "Read");
        var stranger = _factory.As("stranger", "stranger@example.com");
        // Somebody who has an account here, but not this project.
        var other = await _admin.PostJson<ProjectDto>("/api/projects", new { name = "Other", alias = "OTH" });
        await _admin.PostJson<ProjectMemberDto>($"/api/projects/{other.Id}/members", new { email = "outsider@example.com", role = "ReadWrite" });
        var outsider = _factory.As("outsider", "outsider@example.com");

        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync($"/api/files/{file.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await TryBegin(reader, 1)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"/api/files/{file.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.PostAsJsonAsync($"/api/files/{file.Id}/ticket", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await TryBegin(outsider, 1)).StatusCode);

        Assert.True((await stranger.GetAsync($"/api/files/{file.Id}")).StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().GetAsync($"/api/files/{file.Id}")).StatusCode);
    }

    [SkippableFact]
    public async Task AnUpload_IsItsUploadersAlone_AndEndsWhenTheyLoseTheProject()
    {
        postgres.SkipUnlessDockerAvailable();
        var bytes = Bytes(FileLimits.PieceBytes + 1);
        var writer = await Member("writer", "ReadWrite");
        var upload = await Begin(writer, bytes.Length);
        await Send(writer, upload, 0, bytes);

        Assert.Equal(HttpStatusCode.NotFound, (await Send(_admin, upload, 1, bytes)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"/api/files/uploads/{upload.Id}")).StatusCode);

        var member = (await _admin.GetJson<List<ProjectMemberDto>>($"/api/projects/{_project.Id}/members"))
            .Single(m => m.Email == "writer@example.com");
        Assert.True((await _admin.DeleteAsync($"/api/projects/{_project.Id}/members/{member.Id}")).IsSuccessStatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await Send(writer, upload, 1, bytes)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await TryFinish(writer, upload, bytes)).StatusCode);
    }

    [SkippableFact]
    public async Task ATicket_DownloadsOnce_UnderTheNameAskedFor_WithoutACredential()
    {
        postgres.SkipUnlessDockerAvailable();
        var bytes = Bytes(5000);
        var file = await Store(_admin, bytes, "boss_FINAL.psd");
        var ticket = await _admin.PostJson<FileTicketDto>($"/api/files/{file.Id}/ticket", new { name = "Böss sketch.psd" });

        var anyone = _factory.CreateClient();
        var download = await anyone.GetAsync("/" + ticket.Url);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal("Böss sketch.psd", download.Content.Headers.ContentDisposition?.FileNameStar);
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await anyone.GetAsync("/" + ticket.Url)).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest,
            (await _admin.PostAsJsonAsync($"/api/files/{file.Id}/ticket", new { name = "../x" })).StatusCode);
    }

    [SkippableFact]
    public async Task ATicket_IsWorthNothing_OnceItsHolderLosesTheProject()
    {
        postgres.SkipUnlessDockerAvailable();
        var file = await Store(_admin, Bytes(10));
        var reader = await Member("reader", "Read");
        var ticket = await reader.PostJson<FileTicketDto>($"/api/files/{file.Id}/ticket", new { });
        var member = (await _admin.GetJson<List<ProjectMemberDto>>($"/api/projects/{_project.Id}/members"))
            .Single(m => m.Email == "reader@example.com");
        await _admin.DeleteAsync($"/api/projects/{_project.Id}/members/{member.Id}");

        Assert.Equal(HttpStatusCode.NotFound, (await _factory.CreateClient().GetAsync("/" + ticket.Url)).StatusCode);
    }

    [Fact]
    public void ATicket_Expires()
    {
        var time = new Clock();
        var tickets = new FileTickets(time);
        var (token, _) = tickets.Issue(Guid.NewGuid(), Guid.NewGuid(), "a");
        var (late, _) = tickets.Issue(Guid.NewGuid(), Guid.NewGuid(), "a");
        Assert.NotNull(tickets.Redeem(token));
        time.Now += FileTickets.Lifetime;
        Assert.Null(tickets.Redeem(late));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // ---------------------------------------------------------------- serving

    [SkippableFact]
    public async Task AFile_IsServedInRanges_Revalidated_AndIsolated()
    {
        postgres.SkipUnlessDockerAvailable();
        var bytes = Bytes(1000);
        var file = await Store(_admin, bytes);

        var ranged = new HttpRequestMessage(HttpMethod.Get, $"/api/files/{file.Id}") { Headers = { Range = new RangeHeaderValue(990, null) } };
        var part = await _admin.SendAsync(ranged);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(bytes[990..], await part.Content.ReadAsByteArrayAsync());

        Assert.Contains("sandbox", part.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("nosniff", part.Headers.GetValues("X-Content-Type-Options").Single());

        var unchanged = new HttpRequestMessage(HttpMethod.Get, $"/api/files/{file.Id}") { Headers = { IfNoneMatch = { part.Headers.ETag! } } };
        Assert.Equal(HttpStatusCode.NotModified, (await _admin.SendAsync(unchanged)).StatusCode);
    }

    [SkippableFact]
    public async Task OnlyRealPictures_AreServedAsPictures()
    {
        postgres.SkipUnlessDockerAvailable();
        byte[] png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];

        Assert.Equal("image/png", (await Store(_admin, png, "a.psd")).ContentType);
        Assert.Equal("application/octet-stream", (await Store(_admin, "<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray(), "a.svg")).ContentType);
        Assert.Equal("application/octet-stream", (await Store(_admin, "<html><script>1</script>"u8.ToArray(), "a.png")).ContentType);
    }

    // -------------------------------------------------------------- extension

    [SkippableFact]
    public async Task AnExtension_ReadsItsFiles_ThroughTheCallersEyes()
    {
        postgres.SkipUnlessDockerAvailable();
        var file = await Store(_admin, Bytes(321));
        var other = await _admin.PostJson<ProjectDto>("/api/projects", new { name = "Other", alias = "OTH" });
        string Url(Guid project) => $"/api/ext/fixture/api/tasks/files/{project}/{file.Id}";

        var seen = await _admin.GetJson<Dictionary<string, object>>(Url(_project.Id));
        Assert.Equal("321", seen["length"].ToString());
        Assert.Equal("True", seen["isAvailable"].ToString());
        // Another project's id with this file's, and somebody who isn't in the project.
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync(Url(other.Id))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _factory.CreateClient().GetAsync(Url(_project.Id))).StatusCode);
    }

    // ------------------------------------------------------------------ sweep

    [SkippableFact]
    public async Task AFileNothingUses_GoesAfterAWeek_ThroughTheTrash()
    {
        postgres.SkipUnlessDockerAvailable();
        var used = await Store(_admin, Bytes(10));
        var unused = await Store(_admin, Bytes(11));
        await Attach(used.Id);

        await Sweep(0);
        await Sweep(6);
        Assert.True(await HasRow(unused.Id));

        await Sweep(8);
        Assert.False(await HasRow(unused.Id));
        Assert.False(File.Exists(ObjectPath(unused.Id)));
        Assert.True(File.Exists(TrashPath(unused.Id)));

        await Sweep(37);
        Assert.True(File.Exists(TrashPath(unused.Id)));
        await Sweep(39);
        Assert.False(File.Exists(TrashPath(unused.Id)));

        Assert.True(File.Exists(ObjectPath(used.Id)));
        Assert.True(await HasRow(used.Id));
    }

    [SkippableFact]
    public async Task AFileUsedAgain_OrJustLookedAt_StartsItsWeekOver()
    {
        postgres.SkipUnlessDockerAvailable();
        var reused = await Store(_admin, Bytes(10));
        var looked = await Store(_admin, Bytes(11));
        await Sweep(0);

        await Attach(reused.Id);
        await Sweep(5);
        await Detach(reused.Id);
        await _admin.GetAsync($"/api/ext/fixture/api/tasks/files/{_project.Id}/{looked.Id}");
        await Sweep(8);

        Assert.True(await HasRow(reused.Id));
        Assert.True(await HasRow(looked.Id));
    }

    [SkippableFact]
    public async Task NothingIsDeleted_WhileItsExtensionCantBeAsked()
    {
        postgres.SkipUnlessDockerAvailable();
        var file = await Store(_admin, Bytes(10));
        await Sweep(0);

        await _admin.PostAsync("/api/ext/fixture/api/tasks/milestones?name=broken-references", null);
        await Sweep(20);
        Assert.True(await HasRow(file.Id));
        await _admin.DeleteAsync("/api/ext/fixture/api/tasks/milestones?name=broken-references");

        var state = _factory.Services.GetRequiredService<ExtensionState>();
        state.Disable("fixture", "for the test");
        await Sweep(40);
        Assert.True(await HasRow(file.Id));

        Start(withFixture: false);
        await Sweep(60);
        Assert.True(await HasRow(file.Id));
        Assert.True(File.Exists(ObjectPath(file.Id)));
    }

    [SkippableFact]
    public async Task PurgingAnExtension_OrDeletingAProject_TakesTheFiles()
    {
        postgres.SkipUnlessDockerAvailable();
        var purged = await Store(_admin, Bytes(10));
        var home = _project;
        _project = await _admin.PostJson<ProjectDto>("/api/projects", new { name = "Gone", alias = "GONE" });
        var gone = await Store(_admin, Bytes(11));
        await Attach(gone.Id);
        await Attach(purged.Id);
        var deleted = await _admin.DeleteAsync($"/api/projects/{_project.Id}");
        Assert.True(deleted.IsSuccessStatusCode, $"{deleted.StatusCode}");
        _project = home;

        Start(withFixture: false);
        var purge = await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, "/api/extensions/fixture/data")
        {
            Content = JsonContent.Create(new { confirmExtensionId = "fixture" }, options: TestClients.Json),
        });
        Assert.Equal(HttpStatusCode.NoContent, purge.StatusCode);

        await Sweep(2);
        Assert.True(File.Exists(TrashPath(gone.Id)));
        Assert.True(File.Exists(TrashPath(purged.Id)));
    }

    [SkippableFact]
    public async Task ARestoredDatabase_FindsItsFilesInTheTrash()
    {
        postgres.SkipUnlessDockerAvailable();
        var bytes = Bytes(10);
        var read = await Store(_admin, bytes);
        var swept = await Store(_admin, Bytes(11));
        await Attach(read.Id);
        await Attach(swept.Id);
        // The rows are back, the files went after the backup was made.
        foreach (var id in new[] { read.Id, swept.Id })
        {
            File.Move(ObjectPath(id), TrashPath(id));
        }

        Assert.Equal(bytes, await _admin.GetByteArrayAsync($"/api/files/{read.Id}"));
        await Sweep(31);
        Assert.True(File.Exists(ObjectPath(swept.Id)));
    }

    [SkippableFact]
    public async Task AnAbandonedUpload_GoesAfterAWeek_AndAFileWithNoRowYetIsLeftAlone()
    {
        postgres.SkipUnlessDockerAvailable();
        var started = await Begin(_admin, 100);
        var halfway = await Begin(_admin, FileLimits.PieceBytes + 1);
        await Send(_admin, halfway, 0, Bytes(FileLimits.PieceBytes + 1));
        var landing = Guid.CreateVersion7();
        Directory.CreateDirectory(Path.GetDirectoryName(ObjectPath(landing))!);
        await File.WriteAllTextAsync(ObjectPath(landing), "row on its way");

        await Sweep(0);
        Assert.True(File.Exists(ObjectPath(landing)));
        Assert.Equal(HttpStatusCode.OK, (await _admin.GetAsync($"/api/files/uploads/{halfway.Id}")).StatusCode);

        // Carried on after the sweep made its list, it isn't what the list says any more.
        var store = _factory.Services.GetRequiredService<FileStore>();
        Directory.SetLastWriteTimeUtc(UploadPath(halfway.Id), DateTime.UtcNow.AddDays(-9));
        Assert.Contains(halfway.Id, store.IdleUploads(DateTimeOffset.UtcNow.AddDays(-7)));
        await Send(_admin, halfway, 0, Bytes(FileLimits.PieceBytes + 1));
        Assert.False(store.IsIdle(halfway.Id, DateTimeOffset.UtcNow.AddDays(-7)));

        await Sweep(8);
        Assert.False(Directory.Exists(UploadPath(halfway.Id)));
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"/api/files/uploads/{halfway.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"/api/files/uploads/{started.Id}")).StatusCode);
    }

    // ------------------------------------------------------------- the folder

    [SkippableFact]
    public async Task AnUnmountedFolder_IsNotMistakenForAnEmptyOne()
    {
        postgres.SkipUnlessDockerAvailable();
        var file = await Store(_admin, Bytes(10));

        // Gone under a running instance.
        var elsewhere = _folder + "-elsewhere";
        Directory.Move(_folder, elsewhere);
        try
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await TryBegin(_admin, 1)).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await _admin.GetAsync($"/api/files/{file.Id}")).StatusCode);
            await Sweep(60);

            // And at startup, when the mount point is there and empty.
            Directory.CreateDirectory(_folder);
            Start();
            var storage = await _admin.GetJson<FileStorageDto>("/api/files/storage");
            Assert.Contains(FileStore.MarkerName, storage.Problem);
            Assert.Equal(1, storage.FileCount);
            Assert.Empty(Directory.GetFileSystemEntries(_folder));
            Directory.Delete(_folder);
        }
        finally
        {
            Directory.Move(elsewhere, _folder);
        }

        // The volume is back, and nothing needs restarting for it.
        Assert.Equal(HttpStatusCode.OK, (await _admin.GetAsync($"/api/files/{file.Id}")).StatusCode);
        Assert.Null((await _admin.GetJson<FileStorageDto>("/api/files/storage")).Problem);
    }

    [SkippableFact]
    public async Task AnEmptyFolderGivenTheMarker_IsUsedWithoutARestart()
    {
        postgres.SkipUnlessDockerAvailable();
        await Store(_admin, Bytes(10));
        var marker = await File.ReadAllTextAsync(Path.Combine(_folder, FileStore.MarkerName));
        Directory.Delete(_folder, recursive: true);
        Directory.CreateDirectory(_folder);
        Assert.Contains(marker, (await _admin.GetJson<FileStorageDto>("/api/files/storage")).Problem);

        // What that says to do.
        await File.WriteAllTextAsync(Path.Combine(_folder, FileStore.MarkerName), marker);
        await Sweep(0);
        var file = await Store(_admin, Bytes(20));
        Assert.True(File.Exists(ObjectPath(file.Id)));
        await Sweep(1);
        await Sweep(9);
        Assert.True(File.Exists(TrashPath(file.Id)));
    }

    [SkippableFact]
    public async Task AnotherInstancesFolder_IsLeftAlone()
    {
        postgres.SkipUnlessDockerAvailable();
        var file = await Store(_admin, Bytes(10));

        using var second = new Factory(await postgres.CreateDatabaseAsync("files_second"), _folder, [SoloApiFactory.FixtureDirectory]);
        var admin = second.As("admin", "admin@example.com", "Admin");
        await TestClients.CompleteSetupAsync(admin);
        Assert.NotNull((await admin.GetJson<FileStorageDto>("/api/files/storage")).Problem);

        await second.Services.GetRequiredService<FileSweepService>().RunAsync(DateTimeOffset.UtcNow.AddDays(60), CancellationToken.None);
        Assert.True(File.Exists(ObjectPath(file.Id)));
    }

    [SkippableTheory]
    [InlineData("trash", "holiday.jpg")]
    [InlineData("objects", "ab/0123456789abcdef0123456789abcdef")]
    [InlineData("uploads", "0123456789abcdef0123456789abcdef/0")]
    public async Task AFolderAlreadyInUse_IsNotTakenOver_NorCleared(string folder, string name)
    {
        postgres.SkipUnlessDockerAvailable();
        var root = Directory.CreateTempSubdirectory("solo-files-used-").FullName;
        try
        {
            var theirs = Path.Combine(root, folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(theirs)!);
            await File.WriteAllTextAsync(theirs, "not Solo's");

            using var used = new Factory(await postgres.CreateDatabaseAsync("files_used"), root, [SoloApiFactory.FixtureDirectory]);
            var admin = used.As("admin", "admin@example.com", "Admin");
            await TestClients.CompleteSetupAsync(admin);
            Assert.Contains("already has files", (await admin.GetJson<FileStorageDto>("/api/files/storage")).Problem);

            await used.Services.GetRequiredService<FileSweepService>().RunAsync(DateTimeOffset.UtcNow.AddDays(60), CancellationToken.None);
            Assert.True(File.Exists(theirs));
            Assert.False(File.Exists(Path.Combine(root, FileStore.MarkerName)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [SkippableFact]
    public async Task EmptyingTheTrash_LeavesWhatSoloDidNotPutThere()
    {
        postgres.SkipUnlessDockerAvailable();
        var file = await Store(_admin, Bytes(10));
        var theirs = Path.Combine(_folder, "trash", "holiday.jpg");
        await File.WriteAllTextAsync(theirs, "not Solo's");

        await Sweep(0);
        await Sweep(8);
        Assert.False(File.Exists(ObjectPath(file.Id)));
        await Sweep(60);
        Assert.Equal([theirs], Directory.GetFiles(Path.Combine(_folder, "trash")));
    }

    [SkippableFact]
    public async Task WithoutAFolder_FileStorageIsOff_AndTheInstanceRuns()
    {
        postgres.SkipUnlessDockerAvailable();
        using var off = new Factory(await postgres.CreateDatabaseAsync("files_off"), null, [SoloApiFactory.FixtureDirectory]);
        var admin = off.As("admin", "admin@example.com", "Admin");
        await TestClients.CompleteSetupAsync(admin);
        _project = await admin.PostJson<ProjectDto>("/api/projects", new { name = "Art", alias = "ART" });

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await TryBegin(admin, 1)).StatusCode);
        var storage = await admin.GetJson<FileStorageDto>("/api/files/storage");
        Assert.Null(storage.Directory);
        Assert.Null(storage.Problem);
        await off.Services.GetRequiredService<FileSweepService>().RunAsync(DateTimeOffset.UtcNow, CancellationToken.None);
    }

    [SkippableFact]
    public async Task OnlyTheSuperAdmin_SeesWhereFilesAreKept()
    {
        postgres.SkipUnlessDockerAvailable();
        await Store(_admin, Bytes(10));
        var storage = await _admin.GetJson<FileStorageDto>("/api/files/storage");
        Assert.Equal((_folder, 1, 10L), (storage.Directory, storage.FileCount, storage.TotalBytes));

        var writer = await Member("writer", "ReadWrite");
        Assert.Equal(HttpStatusCode.Forbidden, (await writer.GetAsync("/api/files/storage")).StatusCode);
    }
}
