using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Solo.Shared.Dtos;

namespace Solo.AI.Assistant;

/// <summary>
/// What one question may reach, and what has been learned while answering it.
/// </summary>
/// <param name="projects">The caller's projects. Excluded ones among them are dropped here.</param>
public sealed class AssistantScope(IReadOnlyList<ProjectSummaryDto> projects, IReadOnlyCollection<Guid> excluded)
{
    public IReadOnlyList<ProjectSummaryDto> Projects { get; } = projects.Where(p => !excluded.Contains(p.Id)).ToList();

    /// <summary>
    /// Whether anything the caller can see is off limits here. When nothing is, core's own checks say all
    /// there is to say.
    /// </summary>
    public bool Restricted { get; } = projects.Any(p => excluded.Contains(p.Id));

    public bool Allows(Guid project) => Projects.Any(p => p.Id == project);
    public ProjectSummaryDto? Find(string alias) => Projects.FirstOrDefault(p => string.Equals(p.Alias, alias, StringComparison.OrdinalIgnoreCase));

    public ConcurrentDictionary<Guid, Guid> BoardProjects { get; } = new();

    private readonly ConcurrentDictionary<Guid, bool> _read = new();

    /// <summary>
    /// The projects that anything the model has in front of it came from, what was said earlier included.
    /// Kept with each message, for the day one of them is excluded or closed to the person who asked.
    /// </summary>
    public Guid[] Read => [.. _read.Keys.Order()];

    public void Reads(params IEnumerable<Guid> projects)
    {
        foreach (var project in projects)
        {
            _read[project] = true;
        }
    }

    // What things are called, by id, so that a line about a tool can name what it read.
    private readonly ConcurrentDictionary<string, string> _names = new(projects.Select(p => KeyValuePair.Create(p.Id.ToString(), p.Name)));

    public string? Name(string? id) => id is null ? null : _names.GetValueOrDefault(id);

    public void Learn(JsonNode? result)
    {
        switch (result)
        {
            case JsonObject item:
                if (item["id"] is JsonValue id && id.TryGetValue<string>(out var key) &&
                    item["name"] is JsonValue name && name.TryGetValue<string>(out var called))
                {
                    _names[key] = called;
                }

                foreach (var (_, value) in item)
                {
                    Learn(value);
                }

                break;
            case JsonArray items:
                foreach (var value in items)
                {
                    Learn(value);
                }

                break;
        }
    }
}
