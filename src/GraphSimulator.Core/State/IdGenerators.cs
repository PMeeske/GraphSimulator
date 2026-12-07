using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace GraphSimulator.Core.State;

/// <summary>
/// Id generators addressed by name from the DSL (<c>idFormat:</c> on types, <c>newId('kind')</c> in expressions).
/// Shapes mimic the real services so client-side id validation and logging look natural.
/// </summary>
public static class IdGenerators
{
    private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private static long _counter;
    private static long _lastMessageId;

    private static long NextMessageId()
    {
        while (true)
        {
            var last = Interlocked.Read(ref _lastMessageId);
            var next = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), last + 1);
            if (Interlocked.CompareExchange(ref _lastMessageId, next, last) == last)
            {
                return next;
            }
        }
    }

    private static readonly ConcurrentDictionary<string, Func<string>> Generators = new(StringComparer.OrdinalIgnoreCase)
    {
        ["guid"] = static () => Guid.NewGuid().ToString(),
        ["exchange"] = static () => "AAMkAG" + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(30)),
        ["message"] = static () => "AAMkAG" + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(30)),
        ["event"] = static () => "AAMkAGEv" + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(30)),
        ["conversation"] = static () => "AAQkAG" + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(18)),
        ["ical"] = static () => "040000008200E00074C5B7101A82E008" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)),
        ["drive"] = static () => "01" + new string(RandomNumberGenerator.GetItems<char>(Base32Alphabet, 32)),
        ["driveid"] = static () => "b!" + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(48)),
        ["chat"] = static () => $"19:{Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()}@thread.v2",
        // Teams message ids are millisecond timestamps; keep them strictly increasing so bursts don't collide.
        ["teamsmessage"] = static () => NextMessageId().ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["hex"] = static () => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
        ["base64url"] = static () => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(24)),
        ["integer"] = static () => Interlocked.Increment(ref _counter).ToString(System.Globalization.CultureInfo.InvariantCulture),
        ["short"] = static () => Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant(),
        ["internetmessageid"] = static () => $"<{Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant()}@simulator.local>",
    };

    public static string New(string kind) =>
        Generators.TryGetValue(kind, out var generator) ? generator() : Guid.NewGuid().ToString();

    /// <summary>Registers or replaces a generator (modules can add service-specific id shapes).</summary>
    public static void Register(string kind, Func<string> generator) => Generators[kind] = generator;
}
