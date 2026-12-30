using Solo.DesignDocs.Contracts;
using Solo.DesignDocs.Data;

namespace Solo.DesignDocs.Tests;

public sealed class VaultPathTests
{
    [Fact]
    public void Relative_image_paths_disambiguate_repeated_filenames()
    {
        string[] paths = ["art/pixel.png", "design/assets/pixel.png", "design/assets/a b.png"];
        Assert.Equal("design/assets/pixel.png", VaultPaths.ResolveImage(paths, "../assets/pixel.png", "design/notes/Movement.md"));
        Assert.Equal("art/pixel.png", VaultPaths.ResolveImage(paths, "art/pixel.png", "design/notes/Movement.md"));
        Assert.Equal("design/assets/a b.png", VaultPaths.ResolveImage(paths, "../assets/a b.png", "design/notes/Movement.md"));
        Assert.Null(VaultPaths.ResolveImage(paths, "pixel.png", "Movement.md"));
        Assert.Null(VaultPaths.ResolveImage(paths, "https://outside.test/pixel.png", "design/notes/Movement.md"));
        Assert.Null(VaultPaths.ResolveImage(paths, "//outside.test/pixel.png", "Movement.md"));
    }

    [Theory]
    [InlineData("pixel.png")]
    [InlineData("design/assets/a b.png")]
    public void A_file_is_kept_at_a_path_inside_the_vault(string path) => Assert.True(VaultPaths.IsStorable(path));

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("/etc/pixel.png")]
    [InlineData("../pixel.png")]
    [InlineData("design/../../pixel.png")]
    [InlineData("design/./pixel.png")]
    [InlineData("design//pixel.png")]
    [InlineData("design\\pixel.png")]
    [InlineData("design/pi\nxel.png")]
    public void A_file_is_not_kept_at_a_path_that_leads_out_of_it(string? path) => Assert.False(VaultPaths.IsStorable(path));

    [Fact]
    public void A_path_can_only_be_so_long() =>
        Assert.False(VaultPaths.IsStorable(new string('a', 1025)));

    [Fact]
    public void A_folder_is_found_with_everything_beneath_it()
    {
        Guid root = Guid.NewGuid(), child = Guid.NewGuid(), grandchild = Guid.NewGuid(), sibling = Guid.NewGuid();
        (Guid, Guid?)[] folders = [(root, null), (child, root), (grandchild, child), (sibling, null)];

        Assert.Equal(new HashSet<Guid> { root, child, grandchild }, FolderTree.CollectDescendants(folders, root));
        Assert.Equal(new HashSet<Guid> { sibling }, FolderTree.CollectDescendants(folders, sibling));
    }

    [Fact]
    public void A_cycle_of_folders_is_walked_once()
    {
        Guid first = Guid.NewGuid(), second = Guid.NewGuid();
        (Guid, Guid?)[] folders = [(first, second), (second, first)];

        Assert.Equal(new HashSet<Guid> { first, second }, FolderTree.CollectDescendants(folders, first));
    }

    [Fact]
    public void Moving_a_folder_into_itself_or_a_descendant_is_detected()
    {
        Guid root = Guid.NewGuid(), child = Guid.NewGuid(), sibling = Guid.NewGuid();
        var parents = new Dictionary<Guid, Guid?> { [root] = null, [child] = root, [sibling] = null };

        Assert.True(FolderTree.WouldCreateCycle(parents, root, root));
        Assert.True(FolderTree.WouldCreateCycle(parents, root, child));
        Assert.False(FolderTree.WouldCreateCycle(parents, root, sibling));
        Assert.False(FolderTree.WouldCreateCycle(parents, root, null));
    }

    [Fact]
    public void A_sketch_is_drawn_only_on_a_page_the_dialog_offers()
    {
        Assert.True(SketchFormat.IsValid("A4", "portrait", "dots"));
        Assert.False(SketchFormat.IsValid("A2", "portrait", "dots"));
        Assert.False(SketchFormat.IsValid("A4", "sideways", "dots"));
        Assert.False(SketchFormat.IsValid("A4", "portrait", null));
    }
}
