namespace Solo.DesignDocs.Data;

/// <summary>
/// Tree queries over a vault's folder list: descendant expansion and cycle detection.
/// </summary>
internal static class FolderTree
{
    public static HashSet<Guid> CollectDescendants(IEnumerable<(Guid Id, Guid? ParentId)> folders, Guid rootId)
    {
        var childrenByParent = new Dictionary<Guid, List<Guid>>();
        foreach (var (id, parentId) in folders)
        {
            if (parentId is not { } parent)
            {
                continue;
            }

            if (!childrenByParent.TryGetValue(parent, out var children))
            {
                children = [];
                childrenByParent[parent] = children;
            }

            children.Add(id);
        }

        var visited = new HashSet<Guid> { rootId };
        var queue = new Queue<Guid>();
        queue.Enqueue(rootId);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!childrenByParent.TryGetValue(current, out var children))
            {
                continue;
            }

            foreach (var child in children)
            {
                if (visited.Add(child))
                {
                    queue.Enqueue(child);
                }
            }
        }

        return visited;
    }

    public static bool WouldCreateCycle(IReadOnlyDictionary<Guid, Guid?> parents, Guid folderId, Guid? targetParentId)
    {
        var current = targetParentId;
        while (current is { } id)
        {
            if (id == folderId)
            {
                return true;
            }

            current = parents.GetValueOrDefault(id);
        }

        return false;
    }
}
