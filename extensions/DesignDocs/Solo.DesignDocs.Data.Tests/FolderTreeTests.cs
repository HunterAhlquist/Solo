using Solo.DesignDocs.Data;

namespace Solo.DesignDocs.Data.Tests;

public sealed class FolderTreeTests
{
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
}
