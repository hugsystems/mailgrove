using System.Text.Json;

namespace Mailgrove.Contracts;

/// <summary>
/// Sets of addresses an email was delivered to (<see cref="MessageEnvelope.DeliveredTo"/>). The case of the letters says nothing. Null stands for none, so that an empty list is never written.
/// </summary>
public static class DeliveryAddresses
{
    public static StringComparer Comparer => StringComparer.OrdinalIgnoreCase;

    /// <summary>Those that are not in any of the other lists, each once, as they are written first.</summary>
    public static IReadOnlyList<string>? Without(IEnumerable<string>? addresses, params IEnumerable<string>?[] known)
    {
        var left = (addresses ?? []).Except(known.SelectMany(k => k ?? []), Comparer).ToList();
        return left.Count == 0 ? null : left;
    }

    public static IReadOnlyList<string>? Union(params IEnumerable<string>?[] lists) => Without(lists.SelectMany(l => l ?? []));

    /// <summary>For the local files.</summary>
    public static string? ToJson(IReadOnlyList<string>? addresses) => addresses is { Count: > 0 } ? JsonSerializer.Serialize(addresses) : null;
    public static IReadOnlyList<string> FromJson(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }
}
