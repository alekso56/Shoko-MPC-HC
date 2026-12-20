using System.Security.Cryptography;
using System.Text;

namespace ShokoMpc.Casting;

public sealed class HubSessions
{
    private const int MaxGrants = 1024;
    private readonly record struct Grant(int UserId, DateTimeOffset ExpiresAt);

    // Both credential types are stored as digests. Their input lengths distinguish codes from tokens.
    private readonly Dictionary<string, Grant> grants = new();
    private readonly object gate = new();
    private readonly TimeProvider clock;

    public HubSessions() : this(TimeProvider.System) { }
    public HubSessions(TimeProvider clock) => this.clock = clock;

    public string IssueCode(int userId)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            foreach (var (key, grant) in grants)
            {
                if (grant.UserId == userId || grant.ExpiresAt <= now)
                {
                    grants.Remove(key);
                }
            }

            if (grants.Count >= MaxGrants)
            {
                throw new InvalidOperationException("Hub session limit reached.");
            }

            return Issue(16, new Grant(userId, now.AddSeconds(60)));
        }
    }

    public string? Redeem(string? code)
    {
        if (Hash(code, 32) is not { } key)
        {
            return null;
        }

        lock (gate)
        {
            var now = clock.GetUtcNow();
            return grants.Remove(key, out var grant) && grant.ExpiresAt > now
                ? Issue(32, grant with { ExpiresAt = now.AddHours(4) })
                : null;
        }
    }

    public int? FindUser(string? token)
    {
        if (Hash(token, 64) is not { } key)
        {
            return null;
        }

        lock (gate)
        {
            if (!grants.TryGetValue(key, out var grant))
            {
                return null;
            }

            var now = clock.GetUtcNow();
            if (grant.ExpiresAt <= now)
            {
                grants.Remove(key);
                return null;
            }

            grants[key] = grant with { ExpiresAt = now.AddHours(4) };
            return grant.UserId;
        }
    }

    private string Issue(int byteLength, Grant grant)
    {
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(byteLength));
        grants.Add(Digest(secret), grant);
        return secret;
    }

    private static string? Hash(string? secret, int length)
        => secret?.Length == length && secret.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))
            ? Digest(secret)
            : null;

    private static string Digest(string secret) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(secret)));
}
