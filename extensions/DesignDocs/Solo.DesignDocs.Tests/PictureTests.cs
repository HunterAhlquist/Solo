using System.IO.Compression;
using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using Solo.DesignDocs.Contracts;
using Solo.Shared.Dtos;
namespace Solo.DesignDocs.Tests;

public sealed partial class VaultTests
{
    private sealed record Drawing(string[] Updates, int Width, int Height, string Ink, string Words, Dictionary<string, string> Hostile);

    private static readonly Drawing Drawn = JsonSerializer.Deserialize<Drawing>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "sketch.json")), JsonSerializerOptions.Web)!;

    private static string PictureUrl(Guid note, string name) => $"{Docs}/notes/{NoteAddress.Encode(note)}/picture?name={Uri.EscapeDataString(name)}";
    private Task<NotePictureDto> Picture(Guid note, string name) => _reader.GetJson<NotePictureDto>(PictureUrl(note, name));

    private async Task<SketchDto> Sketched(VaultDto vault, NoteDto note, string name, params string[] updates)
    {
        var sketch = await _writer.PostJson<SketchDto>($"{Root}/{vault.Id}/sketches/notes/{note.Id}", new NameRequest(name));
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        foreach (var update in updates)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO ext_design_docs."DocUpdates" ("DocumentId", "SketchId", "IsSnapshot", "ThroughSeq", "Data", "UserId", "At")
                VALUES (@id, @id, false, 0, @data, @id, now())
                """, connection);
            insert.Parameters.AddWithValue("id", sketch.Id);
            insert.Parameters.AddWithValue("data", Convert.FromBase64String(update));
            await insert.ExecuteNonQueryAsync();
        }

        return sketch;
    }

    /// <summary>The colours of one of our own PNGs, which have no filters to undo.</summary>
    private static byte[] Pixels(NotePictureDto picture)
    {
        var png = picture.Data;
        Assert.Equal((picture.Width, picture.Height), (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20))));
        using var zlib = new ZLibStream(new MemoryStream(png, 41, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(33))), CompressionMode.Decompress);
        using var rows = new MemoryStream();
        zlib.CopyTo(rows);
        return rows.ToArray().Where((_, at) => at % (picture.Width * 3 + 1) != 0).ToArray();
    }

    [SkippableFact]
    public async Task A_sketch_is_drawn_on_the_server_exactly_as_its_preview_is()
    {
        postgres.SkipUnlessDockerAvailable(); var vault = await Vault(); var note = await NewNote(vault);
        var sketch = await Sketched(vault, note, "Arena", Drawn.Updates);

        var picture = await Picture(note.Id, sketch.Path);
        Assert.Equal(("Arena", "sketch", "image/png", _project.Id), (picture.Name, picture.Kind, picture.ContentType, picture.ProjectId));
        // The page the document names, and not the row's A4.
        Assert.Equal((Drawn.Width, Drawn.Height), (picture.Width, picture.Height));
        var inks = new Dictionary<int, byte> { [0xffffff] = 0, [0x111111] = 1, [0xb52c32] = 2, [0x2164b4] = 3, [0x23763e] = 4, [0x8043ad] = 5 };
        var raster = Pixels(picture).Chunk(3).Select(c => inks[c[0] << 16 | c[1] << 8 | c[2]]).ToArray();
        Assert.Equal(6, raster.Distinct().Count());
        Assert.Equal(Drawn.Ink, Convert.ToHexStringLower(SHA256.HashData(raster)));

        // By its name alone from its own note, and as the editor writes an embed with a width.
        Assert.Equal(picture.Data, (await Picture(note.Id, "Arena.sketch")).Data);
        Assert.Equal(picture.Data, (await Picture(note.Id, Uri.EscapeDataString(sketch.Path) + "|400")).Data);
    }

    // Whoever asked has gone. Anything but this is logged as a fault of the server's.
    [SkippableFact]
    public async Task A_drawing_nobody_waits_for_ends_as_a_cancellation()
    {
        // The host has the package loaded once it has answered, and the tests don't reference it.
        postgres.SkipUnlessDockerAvailable(); await Vault();
        var package = System.Runtime.Loader.AssemblyLoadContext.All.SelectMany(c => c.Assemblies).First(a => a.GetName().Name == "Solo.DesignDocs");
        var read = package.GetType("Solo.DesignDocs.Drawing.SketchReader", true)!.GetMethod("Read")!;
        var updates = Drawn.Updates.Select(Convert.FromBase64String).ToArray();
        Assert.ThrowsAny<OperationCanceledException>(() => read.Invoke(null, System.Reflection.BindingFlags.DoNotWrapExceptions, null,
            [updates, "A4", "portrait", "empty", TimeSpan.FromSeconds(10), new CancellationToken(true)], null));
    }

    [SkippableFact]
    public async Task What_a_sketch_says_is_drawn_and_told()
    {
        postgres.SkipUnlessDockerAvailable(); var vault = await Vault(); var note = await NewNote(vault);
        await Sketched(vault, note, "Words", Drawn.Words);
        await Sketched(vault, note, "Empty");
        var words = await Picture(note.Id, "Words.sketch");
        Assert.Equal(["Boss arena\n竜の巣"], words.Text);
        var pixels = Pixels(words);
        // Red where the first word is, and blue after it: its runs have their own colours.
        bool Has(int from, int to, Func<byte, byte, byte, bool> color) => Enumerable.Range(500, 40).Any(y => Enumerable.Range(from, to - from)
            .Any(x => (y * words.Width + x) * 3 is var at && color(pixels[at], pixels[at + 1], pixels[at + 2])));
        Assert.True(Has(60, 110, (r, g, b) => r > b + 80));
        Assert.True(Has(125, 200, (r, g, b) => b > r + 80));
        Assert.False(Has(300, 500, (r, g, b) => r != 255));

        var empty = await Picture(note.Id, "Empty.sketch");
        Assert.Equal((595, 842), (empty.Width, empty.Height));
        Assert.Empty(empty.Text);
        Assert.All(Pixels(empty), p => Assert.Equal(255, p));
    }

    [SkippableFact]
    public async Task Images_and_concept_art_come_as_they_are_stored()
    {
        postgres.SkipUnlessDockerAvailable(); var vault = await Vault(); var note = await NewNote(vault);
        var image = await (await _writer.PostAsync($"{Root}/{vault.Id}/images/notes/{note.Id}?path=map.png", new ByteArrayContent(Pixel))).Content.ReadFromJsonAsync<ImageDto>();
        var art = await NewArtOn(vault, note);
        var psd = await _writer.PostJson<ArtDto>($"{Root}/{vault.Id}/art/notes/{note.Id}", new NewArt(await Source(_writer, "Rig.blend"), null));

        var shown = await Picture(note.Id, image!.Path);
        Assert.Equal(("map.png", "image", "image/png", 1, 1), (shown.Name, shown.Kind, shown.ContentType, shown.Width, shown.Height));
        Assert.Equal(Pixel, shown.Data);
        Assert.Equal(Pixel, (await Picture(note.Id, "map.png")).Data);
        var preview = await Picture(note.Id, art.Path);
        Assert.Equal(("Boss sketch", "concept art", 1, 1), (preview.Name, preview.Kind, preview.Width, preview.Height));
        Assert.Equal(Pixel, preview.Data);
        var none = await _reader.GetAsync(PictureUrl(note.Id, psd.Path));
        Assert.Equal(HttpStatusCode.Conflict, none.StatusCode);
        Assert.Contains("Rig", await none.Content.ReadAsStringAsync());
    }

    [SkippableFact]
    public async Task A_picture_is_seen_by_those_who_can_open_its_note_and_a_wrong_name_is_told_the_right_ones()
    {
        postgres.SkipUnlessDockerAvailable(); var vault = await Vault();
        await Import(vault, ("Boss", "![[Arena.sketch]] `![[code.png]]` ![x](https://example.com/a.png)"));
        var id = (await _reader.GetJson<OutlineDto>($"{Project}/outline")).Vaults[0].Notes[0].Id;

        var wrong = await _reader.GetAsync(PictureUrl(id, "Arean.sketch"));
        Assert.Equal(HttpStatusCode.NotFound, wrong.StatusCode);
        var said = await wrong.Content.ReadAsStringAsync();
        Assert.Contains("Arena.sketch", said);
        Assert.DoesNotContain("code.png", said);
        // Never fetched, whoever's address it is.
        Assert.Equal(HttpStatusCode.NotFound, (await _reader.GetAsync(PictureUrl(id, "https://example.com/a.png"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _reader.GetAsync(PictureUrl(id, " "))).StatusCode);
        // A stranger is told nothing, not even that there is such a note.
        using var stranger = await Stranger();
        var refused = await stranger.GetAsync(PictureUrl(id, "Arean.sketch"));
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        Assert.DoesNotContain("Arena", await refused.Content.ReadAsStringAsync());
    }

    // A stack that runs out ends the process, and this test run with it.
    [SkippableFact]
    public async Task A_sketch_made_to_break_the_server_is_refused_and_the_next_is_drawn()
    {
        postgres.SkipUnlessDockerAvailable(); var vault = await Vault(); var note = await NewNote(vault);
        foreach (var name in new[] { "cycle", "deep", "nothing" })
        {
            await Sketched(vault, note, name, Drawn.Hostile[name]);
            var refused = await _reader.GetAsync(PictureUrl(note.Id, name + ".sketch"));
            Assert.Equal((name, HttpStatusCode.UnprocessableEntity), (name, refused.StatusCode));
        }

        await Sketched(vault, note, "garbage", "AQ==");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _reader.GetAsync(PictureUrl(note.Id, "garbage.sketch"))).StatusCode);
        await Sketched(vault, note, "page", Drawn.Hostile["page"]);
        var page = await Picture(note.Id, "page.sketch");
        Assert.Equal((842, 595), (page.Width, page.Height));
    }

    [SkippableFact]
    public async Task SketchPainter_clamps_out_of_range_inks_and_extreme_stroke_widths()
    {
        postgres.SkipUnlessDockerAvailable();
        await Vault();
        var package = System.Runtime.Loader.AssemblyLoadContext.All.SelectMany(c => c.Assemblies)
            .First(a => a.GetName().Name == "Solo.DesignDocs");
        var strokeType = package.GetType("Solo.DesignDocs.Drawing.SketchStroke", true)!;
        var textType = package.GetType("Solo.DesignDocs.Drawing.SketchText", true)!;
        var pageType = package.GetType("Solo.DesignDocs.Drawing.SketchPage", true)!;
        var paint = package.GetType("Solo.DesignDocs.Drawing.SketchPainter", true)!.GetMethod("Paint")!;

        double?[] points = [10.0, 10.0, 0.8, 30.0, 30.0, 0.9];
        var highInkStroke = Activator.CreateInstance(strokeType, 99, 50_000, 50_000, false, 7, points)!;
        var negativeInkStroke = Activator.CreateInstance(strokeType, -4, -10, -10, true, 3, points)!;
        var strokes = Array.CreateInstance(strokeType, 2);
        strokes.SetValue(highInkStroke, 0);
        strokes.SetValue(negativeInkStroke, 1);
        var texts = Array.CreateInstance(textType, 0);
        var sketchPage = Activator.CreateInstance(pageType, 64, 64, "empty", strokes, texts)!;

        var pixels = (byte[])paint.Invoke(null, [sketchPage, TimeSpan.FromSeconds(5), CancellationToken.None])!;
        Assert.Equal(64 * 64 * 3, pixels.Length);
    }
}
