using System.Net;
using System.Net.Http.Json;
using Solo.DesignDocs.Contracts;
using Solo.Shared.Dtos;
namespace Solo.DesignDocs.Tests;

public sealed partial class VaultTests
{
    private const string Docs = "/api/ext/design-docs";
    private string Project => $"{Docs}/projects/{_project.Id}";

    private async Task Import(VaultDto vault, params (string Path, string Markdown)[] notes) =>
        (await _writer.PostAsJsonAsync($"{Root}/{vault.Id}/import/notes",
            new { notes = notes.Select(n => new { path = n.Path + ".md", markdown = n.Markdown }) })).EnsureSuccessStatusCode();
    private Task<NoteSearchDto> Search(string q, string more = "") =>
        _reader.GetJson<NoteSearchDto>($"{Project}/search?q={Uri.EscapeDataString(q)}{more}");
    private static string[] Paths(NoteSearchDto found) => found.Notes.Select(n => n.Path).ToArray();
    private async Task<HttpClient> Stranger()
    {
        var other = await _admin.PostJson<ProjectDto>("/api/projects", new { name = "Other", alias = "OTHER" });
        await _admin.PostJson<ProjectMemberDto>($"/api/projects/{other.Id}/members", new { email = "stranger@example.com", role = "ReadWrite" });
        return _factory.As("stranger", "stranger@example.com");
    }

    [SkippableFact]
    public async Task The_outline_lists_every_note_by_path_and_marks_a_closed_design_doc()
    {
        postgres.SkipUnlessDockerAvailable(); var open = await Vault();
        await Import(open, ("Mechanics/Combat/Parry", "Twelve chars"), ("Art", ""));
        var closed = await _admin.PostJson<VaultDto>(Root, new NameRequest("Archive"));
        await Import(closed, ("Old", "x"));
        await _admin.PutJson<VaultDto>($"{Root}/{closed.Id}", new VaultChange(closed.Name, true, closed.Version));

        var outline = await _reader.GetJson<OutlineDto>($"{Project}/outline");
        Assert.Equal([("Archive", true), ("Design", false)], outline.Vaults.Select(v => (v.Name, v.IsClosed)));
        var notes = outline.Vaults[1].Notes;
        Assert.Equal(["Art", "Mechanics/Combat/Parry"], notes.Select(n => n.Path));
        Assert.Equal([0, 12], notes.Select(n => n.Length));
        Assert.Equal(NoteAddress.Url(notes[1].Id), notes[1].Url);

        using var stranger = await Stranger();
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync($"{Project}/outline")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync($"{Project}/search?q=x")).StatusCode);
    }

    [SkippableFact]
    public async Task Search_needs_every_word_ignores_case_and_puts_name_matches_first()
    {
        postgres.SkipUnlessDockerAvailable(); var vault = await Vault();
        await Import(vault, ("Notes", "The dragon guards a KEY."), ("Dragon", "Holds the key."), ("Goblin", "Has a key, no wings."));
        Assert.Equal(["Dragon", "Notes"], Paths(await Search("dragon key")));
        Assert.Equal(["Dragon", "Goblin", "Notes"], Paths(await Search("kEy")).Order());
        Assert.Empty((await Search("dragon goblin")).Notes);

        var limited = await Search("key", "&limit=1");
        Assert.Single(limited.Notes); Assert.True(limited.More); Assert.False((await Search("key")).More);

        var second = await _admin.PostJson<VaultDto>(Root, new NameRequest("Second")); await Import(second, ("Elsewhere", "key"));
        Assert.Equal(["Elsewhere"], Paths(await Search("key", $"&vaultId={second.Id}")));
        Assert.Equal(HttpStatusCode.NotFound, (await _reader.GetAsync($"{Project}/search?q=key&vaultId={Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _reader.GetAsync($"{Project}/search?q=%20")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _reader.GetAsync($"{Project}/search?q={Uri.EscapeDataString("a b c d e f g h i j k")}")).StatusCode);
    }

    // They are wildcards in the database's own matching, and all three turn up in design notes.
    [SkippableTheory, InlineData("50%", "Percent"), InlineData("max_hp", "Underscore"), InlineData(@"art\boss", "Backslash")]
    public async Task Search_takes_wildcards_literally(string q, string expected)
    {
        postgres.SkipUnlessDockerAvailable(); var vault = await Vault();
        await Import(vault, ("Percent", "Crits do 50% more"), ("Underscore", "Set max_hp to 3"), ("Backslash", @"Saved in art\boss"),
            ("Decoy", "Crits do 500 more, maxshp, art/boss"));
        Assert.Equal([expected], Paths(await Search(q)));
    }

    [SkippableFact]
    public async Task Snippets_show_each_word_and_say_where_they_start()
    {
        postgres.SkipUnlessDockerAvailable(); var vault = await Vault(); var gap = new string('.', 600);
        await Import(vault, ("Long", $"boss {gap} boss {gap} boss {gap} boss {gap} the secret\n  door"));
        var snippets = Assert.Single((await Search("boss secret")).Notes).Snippets;
        Assert.Equal(3, snippets.Count);
        // The common word comes first four times over, and still leaves room for the rare one.
        Assert.Contains(snippets, s => s.Text.Contains("the secret door"));
        Assert.Equal(snippets.Select(s => s.Offset).Order(), snippets.Select(s => s.Offset));
        var last = snippets[^1]; var id = (await Search("boss")).Notes[0].Id;
        var from = await _reader.GetJson<NoteTextDto>($"{Docs}/notes/{id}/text?offset={last.Offset}");
        Assert.Contains("the secret\n  door", from.Text); Assert.Null(from.NextOffset);
        // A match in the name alone has nothing to show.
        Assert.Empty(Assert.Single((await Search("long")).Notes).Snippets);
    }

    [SkippableFact]
    public async Task A_note_reads_by_id_or_link_key_with_headings_nobody_has_saved()
    {
        postgres.SkipUnlessDockerAvailable(); var vault = await Vault(); const string fenced = "```md\n# Not one\n```\n";
        var markdown = $"# Boss\n{fenced}Text\n## Phase *two* ##\n#no-space\n####### seven\n";
        await Import(vault, ("Bosses/Dragon", markdown)); var id = (await Search("dragon")).Notes[0].Id;
        Assert.Empty((await _reader.GetJson<NoteDto>($"{Root}/{vault.Id}/notes/{id}")).Headings);

        var note = await _reader.GetJson<NoteTextDto>($"{Docs}/notes/{id}/text");
        Assert.Equal(markdown, note.Text); Assert.Null(note.NextOffset); Assert.False(note.MayBeBehind);
        Assert.Equal(("Bosses/Dragon", "Design", "DOCS"), (note.Path, note.Vault, note.ProjectAlias));
        Assert.Equal([new(1, "Boss", 0), new(2, "Phase *two*", markdown.IndexOf("## Phase", StringComparison.Ordinal))], note.Headings);
        Assert.Equal(note.Text, (await _reader.GetJson<NoteTextDto>($"{Docs}/notes/{NoteAddress.Encode(id)}/text")).Text);

        Assert.Equal(HttpStatusCode.NotFound, (await _reader.GetAsync($"{Docs}/notes/{Guid.NewGuid()}/text")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _reader.GetAsync($"{Docs}/notes/not-a-note/text")).StatusCode);
        // Not even that it exists.
        using var stranger = await Stranger();
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"{Docs}/notes/{id}/text")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().GetAsync($"{Docs}/notes/{id}/text")).StatusCode);
    }

    [SkippableTheory, InlineData(50), InlineData(7), InlineData(1)]
    public async Task Following_the_pieces_of_a_note_gives_back_all_of_it(int length)
    {
        postgres.SkipUnlessDockerAvailable(); var vault = await Vault();
        var markdown = "Short line\r\n🐉🐉🐉🐉🐉🐉🐉🐉\n\n" + new string('x', 70) + "\nend 🐉";
        await Import(vault, ("Pieces", markdown)); var id = (await Search("pieces")).Notes[0].Id;
        var read = ""; int? offset = 0;
        for (var turns = 0; offset is not null; turns++)
        {
            Assert.True(turns <= markdown.Length, "the pieces never end");
            var piece = await _reader.GetJson<NoteTextDto>($"{Docs}/notes/{id}/text?offset={offset}&length={length}");
            Assert.False(char.IsLowSurrogate(piece.Text[0]) || char.IsHighSurrogate(piece.Text[^1]), "a character was cut in two");
            Assert.Equal(markdown.Length, piece.TotalLength); read += piece.Text; offset = piece.NextOffset;
        }
        Assert.Equal(markdown, read);
        Assert.Equal("", (await _reader.GetJson<NoteTextDto>($"{Docs}/notes/{id}/text?offset=999999")).Text);
    }

    [SkippableFact]
    public async Task A_note_says_when_its_saved_text_may_be_behind_and_compaction_is_not_that()
    {
        postgres.SkipUnlessDockerAvailable(); var vault = await Vault(); var note = await NewNote(vault);
        async Task<bool> Behind() => (await _reader.GetJson<NoteTextDto>($"{Docs}/notes/{note.Id}/text")).MayBeBehind;
        Assert.False(await Behind());
        await using var editor = await Connect(note.Id, "writer");
        await editor.Send("update", new { id = Guid.NewGuid(), data = Updates[0] });
        var seq = (await editor.Next("ack")).GetProperty("seq").GetString()!;
        Assert.True(await Behind());
        (await _writer.PutAsJsonAsync($"{Root}/{vault.Id}/notes/{note.Id}/copy", new CopyRequest("Hello", [], seq))).EnsureSuccessStatusCode();
        Assert.False(await Behind());
        // Compacting writes a row with a number past the saved text's, and nothing in it is new.
        await editor.Send("compact", new { uptoSeq = seq, data = Updates[0] });
        await editor.Send("sync", new { afterSeq = "0" });
        Assert.NotEqual(seq, (await editor.Next("synced")).GetProperty("seq").GetString());
        Assert.False(await Behind());
    }
}
