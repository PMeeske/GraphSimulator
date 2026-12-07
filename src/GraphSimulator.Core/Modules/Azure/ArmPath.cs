using System.Text;

namespace GraphSimulator.Core.Modules.Azure;

public enum ArmTarget
{
    Tenants,
    SubscriptionList,
    Subscription,
    ResourceGroupList,
    ResourceGroup,
    ResourceList,
    ProviderList,
    Provider,
    ProviderAction,
    OperationStatus,
    Resource,
    ResourceCollection,
    ResourceAction,
}

/// <summary>
/// A parsed Azure Resource Manager URL. Handles the universal ARM grammar:
/// <c>/subscriptions/{s}[/resourceGroups/{rg}](/providers/{ns}/{type}/{name}(/{childType}/{childName})*)*[/{type}|/{action}]</c>,
/// including extension resources (a <c>providers</c> block nested under another resource, e.g. role assignments).
/// </summary>
public sealed record ArmPath(ArmTarget Target)
{
    public string? SubscriptionId { get; init; }

    public string? ResourceGroup { get; init; }

    /// <summary>The scope that contains the addressed resource (subscription, resource group or parent resource id).</summary>
    public string Scope { get; init; } = string.Empty;

    /// <summary>Full resource id (for Resource/ResourceAction) or the parent id (for ResourceCollection).</summary>
    public string Id { get; init; } = string.Empty;

    public string? Namespace { get; init; }

    /// <summary>Type segments after the namespace, e.g. <c>[storageAccounts, blobServices]</c>.</summary>
    public IReadOnlyList<string> Types { get; init; } = [];

    public IReadOnlyList<string> Names { get; init; } = [];

    /// <summary>Action name (ResourceAction, ProviderAction) or operation id (OperationStatus).</summary>
    public string? Action { get; init; }

    /// <summary><c>Microsoft.Storage/storageAccounts/blobServices</c>.</summary>
    public string FullType => Namespace is null ? string.Empty : $"{Namespace}/{string.Join('/', Types)}";

    public string? Name => Names.Count > 0 ? Names[^1] : null;

    /// <summary>Id of the parent resource for child types (null for top-level resources).</summary>
    public string? ParentId => Types.Count > 1 ? $"{Scope}/providers/{Namespace}/{Interleave(Types.Take(Types.Count - 1), Names.Take(Names.Count - 1))}" : null;

    public static ArmPath? Parse(string absolutePath, string method)
    {
        var s = absolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        if (s.Length == 0)
        {
            return null;
        }

        if (Is(s[0], "tenants") && s.Length == 1)
        {
            return new ArmPath(ArmTarget.Tenants);
        }

        if (!Is(s[0], "subscriptions"))
        {
            return null;
        }

        if (s.Length == 1)
        {
            return new ArmPath(ArmTarget.SubscriptionList);
        }

        var sub = s[1];
        var scope = $"/subscriptions/{sub}";
        if (s.Length == 2)
        {
            return new ArmPath(ArmTarget.Subscription) { SubscriptionId = sub, Scope = scope, Id = scope };
        }

        var i = 2;
        string? rg = null;
        if (Is(s[i], "resourceGroups"))
        {
            if (s.Length == 3)
            {
                return new ArmPath(ArmTarget.ResourceGroupList) { SubscriptionId = sub, Scope = scope, Id = scope };
            }

            rg = s[3];
            scope = $"{scope}/resourceGroups/{rg}";
            i = 4;
            if (s.Length == 4)
            {
                return new ArmPath(ArmTarget.ResourceGroup) { SubscriptionId = sub, ResourceGroup = rg, Scope = $"/subscriptions/{sub}", Id = scope };
            }
        }

        if (Is(s[i], "resources") && s.Length == i + 1)
        {
            return new ArmPath(ArmTarget.ResourceList) { SubscriptionId = sub, ResourceGroup = rg, Scope = scope, Id = scope };
        }

        if (!Is(s[i], "providers"))
        {
            return null;
        }

        if (rg is null)
        {
            if (s.Length == i + 1)
            {
                return new ArmPath(ArmTarget.ProviderList) { SubscriptionId = sub, Scope = scope, Id = scope };
            }

            if (s.Length == i + 2)
            {
                return new ArmPath(ArmTarget.Provider) { SubscriptionId = sub, Scope = scope, Namespace = s[i + 1], Id = $"{scope}/providers/{s[i + 1]}" };
            }

            if (s.Length == i + 3 && method == "POST" && (Is(s[i + 2], "register") || Is(s[i + 2], "unregister")))
            {
                return new ArmPath(ArmTarget.ProviderAction) { SubscriptionId = sub, Scope = scope, Namespace = s[i + 1], Action = s[i + 2].ToLowerInvariant() };
            }

            if (s.Length == i + 6 && Is(s[i + 2], "locations") &&
                (Is(s[i + 4], "asyncoperations") || Is(s[i + 4], "operationresults") || Is(s[i + 4], "operationstatuses")))
            {
                return new ArmPath(ArmTarget.OperationStatus) { SubscriptionId = sub, Scope = scope, Namespace = s[i + 1], Action = s[i + 5] };
            }
        }

        // Resource chains, possibly nested (extension resources).
        while (true)
        {
            var next = Array.FindIndex(s, i + 1, x => Is(x, "providers"));
            var end = next < 0 ? s.Length : next;
            if (end - i < 3)
            {
                return null; // providers/{ns} needs at least one type
            }

            var ns = s[i + 1];
            var rest = s[(i + 2)..end];
            if (next >= 0)
            {
                if (rest.Length % 2 != 0)
                {
                    return null;
                }

                scope = $"{scope}/providers/{ns}/{string.Join('/', rest)}";
                i = next;
                continue;
            }

            var even = rest.Length % 2 == 0;
            var pairs = even ? rest : rest[..^1];
            var types = pairs.Where((_, index) => index % 2 == 0).ToList();
            var names = pairs.Where((_, index) => index % 2 == 1).ToList();
            var id = types.Count == 0 ? scope : $"{scope}/providers/{ns}/{Interleave(types, names)}";
            if (even)
            {
                return new ArmPath(ArmTarget.Resource) { SubscriptionId = sub, ResourceGroup = rg, Scope = scope, Namespace = ns, Types = types, Names = names, Id = id };
            }

            if (method == "POST" && types.Count > 0)
            {
                return new ArmPath(ArmTarget.ResourceAction) { SubscriptionId = sub, ResourceGroup = rg, Scope = scope, Namespace = ns, Types = types, Names = names, Id = id, Action = rest[^1] };
            }

            return new ArmPath(ArmTarget.ResourceCollection)
            {
                SubscriptionId = sub,
                ResourceGroup = rg,
                Scope = scope,
                Namespace = ns,
                Types = [.. types, rest[^1]],
                Names = names,
                Id = id,
            };
        }
    }

    internal static string Interleave(IEnumerable<string> types, IEnumerable<string> names)
    {
        var builder = new StringBuilder();
        foreach (var (type, name) in types.Zip(names.Concat(Enumerable.Repeat(string.Empty, 1))))
        {
            builder.Append(builder.Length == 0 ? string.Empty : "/").Append(type);
            if (name.Length > 0)
            {
                builder.Append('/').Append(name);
            }
        }

        return builder.ToString();
    }

    private static bool Is(string segment, string expected) => segment.Equals(expected, StringComparison.OrdinalIgnoreCase);
}
