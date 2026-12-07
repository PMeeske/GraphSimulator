using System.Text.Json.Nodes;
using GraphSimulator.Core.Serialization;

namespace GraphSimulator.Core.State;

/// <summary>
/// Generic, path-addressed document store. Collections and singletons are keyed by canonical store
/// paths such as <c>graph:/users/{id}/messages</c>; entities are <see cref="JsonObject"/> documents.
/// Stored entities carry hidden bookkeeping fields <c>_path</c> (owning collection/singleton path)
/// and <c>_key</c>.
/// </summary>
/// <remarks>Not internally synchronized: <see cref="SimulationEngine"/> serializes access on its async <see cref="StoreGate"/>.</remarks>
public sealed class ResourceStore
{
    public const string PathField = "_path";
    public const string KeyField = "_key";

    private readonly Dictionary<string, OrderedDictionary<string, JsonObject>> _collections = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JsonObject> _singletons = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<string> CollectionPaths => _collections.Keys;

    public IEnumerable<string> SingletonPaths => _singletons.Keys;

    public int EntityCount => _collections.Values.Sum(c => c.Count) + _singletons.Count;

    public IReadOnlyList<JsonObject> List(string collectionPath) =>
        _collections.TryGetValue(collectionPath, out var items) ? [.. items.Values] : [];

    public JsonObject? Get(string collectionPath, string key) =>
        _collections.TryGetValue(collectionPath, out var items) && items.TryGetValue(key, out var entity) ? entity : null;

    /// <summary>Inserts or replaces an entity and stamps its bookkeeping fields.</summary>
    public JsonObject Put(string collectionPath, string key, JsonObject entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (!_collections.TryGetValue(collectionPath, out var items))
        {
            items = new OrderedDictionary<string, JsonObject>(StringComparer.Ordinal);
            _collections[collectionPath] = items;
        }

        entity[PathField] = collectionPath;
        entity[KeyField] = key;
        items[key] = entity;
        return entity;
    }

    public bool Remove(string collectionPath, string key) =>
        _collections.TryGetValue(collectionPath, out var items) && items.Remove(key);

    public JsonObject? GetSingleton(string path) => _singletons.GetValueOrDefault(path);

    public JsonObject SetSingleton(string path, JsonObject entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        entity[PathField] = path;
        entity.Remove(KeyField);
        _singletons[path] = entity;
        return entity;
    }

    public bool RemoveSingleton(string path) => _singletons.Remove(path);

    /// <summary>Canonical store path of an entity (collection path + key, or the singleton path).</summary>
    public static string? EntityPath(JsonObject entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var path = GraphJson.AsString(entity[PathField]);
        var key = GraphJson.AsString(entity[KeyField]);
        return path is null ? null : key is null ? path : $"{path}/{key}";
    }

    /// <summary>Removes an entity (collection item or singleton) and everything stored beneath it.</summary>
    public bool Delete(JsonObject entity)
    {
        var entityPath = EntityPath(entity);
        if (entityPath is null)
        {
            return false;
        }

        RemoveDescendants(entityPath);
        var path = GraphJson.AsString(entity[PathField])!;
        var key = GraphJson.AsString(entity[KeyField]);
        return key is null ? RemoveSingleton(path) : Remove(path, key);
    }

    /// <summary>Cascade delete: drops every collection/singleton whose path lies under <paramref name="entityPath"/>.</summary>
    public int RemoveDescendants(string entityPath)
    {
        var prefix = entityPath.EndsWith('/') ? entityPath : entityPath + "/";
        var collections = _collections.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        var singletons = _singletons.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var key in collections)
        {
            _collections.Remove(key);
        }

        foreach (var key in singletons)
        {
            _singletons.Remove(key);
        }

        return collections.Count + singletons.Count;
    }

    public void Clear()
    {
        _collections.Clear();
        _singletons.Clear();
    }

    /// <summary>Debug snapshot of the whole store (hidden fields stripped).</summary>
    public JsonObject Snapshot()
    {
        var collections = new JsonObject();
        foreach (var (path, items) in _collections.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            var array = new JsonArray();
            foreach (var entity in items.Values)
            {
                array.Add(GraphJson.PublicCopy(entity));
            }

            collections[path] = array;
        }

        var singletons = new JsonObject();
        foreach (var (path, entity) in _singletons.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            singletons[path] = GraphJson.PublicCopy(entity);
        }

        return new JsonObject { ["collections"] = collections, ["singletons"] = singletons };
    }
}
