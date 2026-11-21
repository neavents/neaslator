namespace Neaslator.Infrastructure.Access;

using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using StackExchange.Redis;

/// <summary>A person's compiled access in one organisation, as identity stores it and every service reads it.</summary>
public sealed record AccessSnapshotDocument(
    [property: JsonPropertyName("o")] string OrgId,
    [property: JsonPropertyName("u")] string UserId,
    [property: JsonPropertyName("v")] string Version,
    [property: JsonPropertyName("m")] string Mode,
    [property: JsonPropertyName("r")] string Role,
    [property: JsonPropertyName("p")] IReadOnlyList<string> Permissions,
    [property: JsonPropertyName("e")] IReadOnlyList<AccessEntryDocument> Entries,
    [property: JsonPropertyName("org")] int Org,
    [property: JsonPropertyName("ven")] IReadOnlyDictionary<string, int> Venues,
    [property: JsonPropertyName("evt")] IReadOnlyDictionary<string, int> Events,
    [property: JsonPropertyName("dev")] IReadOnlyDictionary<string, int> Devices,
    [property: JsonPropertyName("su")] IReadOnlyList<string> StepUp,
    [property: JsonPropertyName("f")] IReadOnlyList<string> Features);

/// <summary>The permissions held at one scope as a bitset over the snapshot's permission table, and their limits.</summary>
public sealed record AccessEntryDocument(
    [property: JsonPropertyName("b")] string Bits,
    [property: JsonPropertyName("l")] IReadOnlyDictionary<string, IReadOnlyDictionary<string, decimal>>? Limits);

public enum AccessTargetKind
{
    Org,
    Venue,
    Event,
    Device,
}

public readonly record struct AccessTarget(AccessTargetKind Kind, string? Id)
{
    public static readonly AccessTarget Org = new(AccessTargetKind.Org, null);

    public static AccessTarget Venue(string id) => new(AccessTargetKind.Venue, id);

    public static AccessTarget Event(string id) => new(AccessTargetKind.Event, id);

    public static AccessTarget Device(string id) => new(AccessTargetKind.Device, id);
}

public sealed record AccessCheck(bool Allowed, string Reason, IReadOnlyDictionary<string, decimal>? Limits, bool StepUp, decimal? Limit = null)
{
    public static AccessCheck Deny(string reason) => new(false, reason, null, false);
}

public sealed class AccessSnapshot
{
    private readonly Dictionary<string, int> _index;
    private readonly ulong[][] _bits;
    private readonly AccessSnapshotDocument _document;
    private readonly HashSet<string> _stepUp;

    private AccessSnapshot(AccessSnapshotDocument document)
    {
        _document = document;
        _index = new Dictionary<string, int>(document.Permissions.Count, StringComparer.Ordinal);
        for (var i = 0; i < document.Permissions.Count; i++) _index[document.Permissions[i]] = i;
        _bits = [.. document.Entries.Select(e => Decode(e.Bits, document.Permissions.Count))];
        _stepUp = new HashSet<string>(document.StepUp, StringComparer.Ordinal);
    }

    public string OrgId => _document.OrgId;
    public string UserId => _document.UserId;
    public string Version => _document.Version;
    public AccessSnapshotDocument Document => _document;

    public static AccessSnapshot From(AccessSnapshotDocument document) => new(document);

    public static AccessSnapshot? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<AccessSnapshotDocument>(json) is { } document ? new AccessSnapshot(document) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public AccessCheck Check(string permission, AccessTarget target, decimal? amount = null)
    {
        if (!_index.TryGetValue(permission, out var bit)) return AccessCheck.Deny("insufficient_role");

        var entry = EntryFor(target);
        if (entry < 0 || !Test(_bits[entry], bit))
            return AccessCheck.Deny(HeldAnywhere(bit) ? "out_of_scope" : "insufficient_role");

        IReadOnlyDictionary<string, decimal>? limits = null;
        _document.Entries[entry].Limits?.TryGetValue(permission, out limits);

        if (amount is { } value && limits is not null)
        {
            foreach (var (_, ceiling) in limits)
            {
                if (value > ceiling) return new AccessCheck(false, "limit_exceeded", limits, false, ceiling);
            }
        }

        return new AccessCheck(true, "allowed", limits, _stepUp.Contains(permission));
    }

    public bool Holds(string permission, AccessTarget target) => Check(permission, target).Allowed;

    private int EntryFor(AccessTarget target) => target.Kind switch
    {
        AccessTargetKind.Venue when target.Id is { } id && _document.Venues.TryGetValue(id, out var venue) => venue,
        AccessTargetKind.Event when target.Id is { } id && _document.Events.TryGetValue(id, out var orgEvent) => orgEvent,
        AccessTargetKind.Device when target.Id is { } id && _document.Devices.TryGetValue(id, out var device) => device,
        _ => _document.Org,
    };

    private bool HeldAnywhere(int bit)
    {
        foreach (var bits in _bits)
        {
            if (Test(bits, bit)) return true;
        }

        return false;
    }

    private static bool Test(ulong[] bits, int bit) => (bits[bit >> 6] & (1UL << (bit & 63))) != 0;

    public static string Encode(IReadOnlyList<string> table, IEnumerable<string> held)
    {
        var index = new Dictionary<string, int>(table.Count, StringComparer.Ordinal);
        for (var i = 0; i < table.Count; i++) index[table[i]] = i;
        var bytes = new byte[(table.Count + 7) / 8];
        foreach (var permission in held)
        {
            var i = index[permission];
            bytes[i >> 3] |= (byte)(1 << (i & 7));
        }

        return Convert.ToBase64String(bytes);
    }

    private static ulong[] Decode(string base64, int count)
    {
        var bytes = Convert.FromBase64String(base64);
        var words = new ulong[Math.Max(1, (count + 63) / 64)];
        for (var i = 0; i < bytes.Length; i++) words[i >> 3] |= (ulong)bytes[i] << ((i & 7) * 8);
        return words;
    }
}

public static class AccessSnapshotHeader
{
    public const string Name = "X-Access-Snapshot";

    public static string Format(string orgId, string userId, string version) => $"{orgId}:{userId}:{version}";

    public static bool TryParse(string? value, out string orgId, out string userId, out string version)
    {
        orgId = userId = version = string.Empty;
        var parts = value?.Split(':');
        if (parts is not { Length: 3 } || parts.Any(string.IsNullOrWhiteSpace)) return false;
        (orgId, userId, version) = (parts[0], parts[1], parts[2]);
        return true;
    }

    public static string GarnetKey(string orgId, string userId, string version) => $"access:snap:{orgId}:{userId}:{version}";

    /// <summary>identity's internal route for the person's current snapshot; a tablet session's names its device, so identity narrows it the same way.</summary>
    public static string FallbackPath(string orgId, string userId, string version) =>
        DeviceOf(version) is { } device ? $"internal/v1/access/snapshots/{orgId}/{userId}?device={Uri.EscapeDataString(device)}" : $"internal/v1/access/snapshots/{orgId}/{userId}";

    /// <summary>A tablet session's version names its device (<c>….d{deviceId}</c>): its access is narrowed to that device's modes.</summary>
    public static bool IsDeviceVersion(string version) => version.Contains(".d", StringComparison.Ordinal);

    public static string? DeviceOf(string version)
    {
        var at = version.IndexOf(".d", StringComparison.Ordinal);
        return at < 0 ? null : version[(at + 2)..];
    }

    /// <summary>
    /// Whether a version is the same as or newer than another, part by part, through the same device or none; anything
    /// unreadable is neither, and a person's full access never stands in for a tablet session's narrowed one.
    /// </summary>
    public static bool IsAtLeast(string candidate, string requested)
    {
        if (candidate == requested) return true;
        if (!string.Equals(DeviceOf(candidate), DeviceOf(requested), StringComparison.OrdinalIgnoreCase)) return false;
        var have = Person(candidate).Split('.');
        var want = Person(requested).Split('.');
        if (have.Length != want.Length) return false;
        for (var i = 0; i < have.Length; i++)
        {
            if (!long.TryParse(have[i], out var h) || !long.TryParse(want[i], out var w) || h < w) return false;
        }

        return true;
    }

    private static string Person(string version)
    {
        var at = version.IndexOf(".d", StringComparison.Ordinal);
        return at < 0 ? version : version[..at];
    }
}

public enum AccessSnapshotOutcome
{
    Found,
    NoHeader,
    Unavailable,
}

/// <summary>A snapshot read, telling a request that named none apart from one whose snapshot could not be read.</summary>
public sealed record AccessSnapshotLookup(AccessSnapshot? Snapshot, AccessSnapshotOutcome Outcome);

/// <summary>
/// Reads snapshots by the version the gateway forwards: in process first, then Garnet, then identity.
/// Identity answers with the person's current access, taken for an older header minted a moment before but never for a
/// newer one; a tablet session's narrowed version is taken only as itself. A snapshot that cannot be read is null, and
/// null denies.
/// </summary>
public sealed class AccessSnapshotClient
{
    private readonly IConnectionMultiplexer? _garnet;
    private readonly Func<string, string, string, CancellationToken, Task<string?>>? _fallback;
    private readonly int _capacity;
    private readonly ConcurrentDictionary<string, (AccessSnapshot Snapshot, long Used)> _cache = new(StringComparer.Ordinal);
    private long _clock;

    public AccessSnapshotClient(
        IConnectionMultiplexer? garnet, Func<string, string, string, CancellationToken, Task<string?>>? fallback = null, int capacity = 10_000)
    {
        _garnet = garnet;
        _fallback = fallback;
        _capacity = capacity;
    }

    public int Count => _cache.Count;

    public async Task<AccessSnapshot?> GetAsync(string? header, CancellationToken ct = default) => (await LookupAsync(header, ct)).Snapshot;

    public async Task<AccessSnapshotLookup> LookupAsync(string? header, CancellationToken ct = default)
    {
        if (!AccessSnapshotHeader.TryParse(header, out var orgId, out var userId, out var version)) return new AccessSnapshotLookup(null, AccessSnapshotOutcome.NoHeader);

        var key = AccessSnapshotHeader.GarnetKey(orgId, userId, version);
        if (_cache.TryGetValue(key, out var hit))
        {
            _cache[key] = (hit.Snapshot, Interlocked.Increment(ref _clock));
            return new AccessSnapshotLookup(hit.Snapshot, AccessSnapshotOutcome.Found);
        }

        var snapshot = await FetchAsync(key, orgId, userId, version, ct);
        if (snapshot is null) return new AccessSnapshotLookup(null, AccessSnapshotOutcome.Unavailable);

        Remember(key, snapshot);
        return new AccessSnapshotLookup(snapshot, AccessSnapshotOutcome.Found);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    public void Put(AccessSnapshot snapshot) =>
        Remember(AccessSnapshotHeader.GarnetKey(snapshot.OrgId, snapshot.UserId, snapshot.Version), snapshot);

    public bool TryGetCached(string orgId, string userId, string version, out AccessSnapshot? snapshot)
    {
        var found = _cache.TryGetValue(AccessSnapshotHeader.GarnetKey(orgId, userId, version), out var hit);
        snapshot = found ? hit.Snapshot : null;
        return found;
    }

    public void Invalidate(string orgId, string? userId = null)
    {
        var prefix = userId is null ? $"access:snap:{orgId}:" : $"access:snap:{orgId}:{userId}:";
        foreach (var key in _cache.Keys)
        {
            if (key.StartsWith(prefix, StringComparison.Ordinal)) _cache.TryRemove(key, out _);
        }
    }

    private async Task<AccessSnapshot?> FetchAsync(string key, string orgId, string userId, string version, CancellationToken ct)
    {
        try
        {
            if (_garnet is not null)
            {
                var value = await _garnet.GetDatabase().StringGetAsync(key);
                if (!value.IsNullOrEmpty && AccessSnapshot.Parse(value!) is { } stored
                    && stored.Version == version && Same(stored.OrgId, orgId) && Same(stored.UserId, userId)) return stored;
            }
        }
        catch (RedisException)
        {
        }
        catch (TimeoutException)
        {
        }

        if (_fallback is null) return null;
        try
        {
            var current = await _fallback(orgId, userId, version, ct) is { } json ? AccessSnapshot.Parse(json) : null;
            if (current is null || !Same(current.OrgId, orgId) || !Same(current.UserId, userId)) return null;
            return AccessSnapshotHeader.IsAtLeast(current.Version, version) ? current : null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private void Remember(string key, AccessSnapshot snapshot)
    {
        _cache[key] = (snapshot, Interlocked.Increment(ref _clock));
        if (_cache.Count <= _capacity) return;

        foreach (var stale in _cache.OrderBy(kv => kv.Value.Used).Take(Math.Max(1, _capacity / 10)).Select(kv => kv.Key).ToList())
        {
            _cache.TryRemove(stale, out _);
        }
    }
}
