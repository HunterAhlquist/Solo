namespace Solo.DesignDocs.Contracts;

public static class FolderTree
{
    /// <summary>A folder and every folder beneath it, from each folder's id and its parent's.</summary>
    public static HashSet<Guid> WithDescendants(Guid root, IEnumerable<(Guid Id, Guid? ParentId)> folders)
    {
        var children = folders.Where(f => f.ParentId is not null).ToLookup(f => f.ParentId!.Value, f => f.Id);
        var found = new HashSet<Guid> { root };
        var unvisited = new Stack<Guid>([root]);
        while (unvisited.TryPop(out var folder))
        {
            foreach (var child in children[folder])
            {
                // Already found means a cycle that got past the move check; it is not walked twice.
                if (found.Add(child)) unvisited.Push(child);
            }
        }

        return found;
    }
}
