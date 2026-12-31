using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ReapOps.Api;

public sealed record Operator(string Name, bool NamedAccount);

public sealed record OperatorAccount(string Name, string PasswordHash);

public static class PasswordHasher
{
    public const string Scheme = "pbkdf2-sha256";
    public const int DefaultIterations = 600_000;
    const int SaltBytes = 16;
    const int HashBytes = 32;

    public static string Hash(string password, int iterations = DefaultIterations)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, HashBytes);
        return $"{Scheme}${iterations.ToString(CultureInfo.InvariantCulture)}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool IsWellFormed(string encoded) => TryParse(encoded, out _, out _, out _);

    public static bool Verify(string password, string encoded)
    {
        if (!TryParse(encoded, out var iterations, out var salt, out var expected)) return false;
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    static bool TryParse(string encoded, out int iterations, out byte[] salt, out byte[] hash)
    {
        iterations = 0;
        salt = hash = [];
        var parts = encoded.Split('$');
        if (parts.Length != 4 || parts[0] != Scheme) return false;
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out iterations) || iterations < 1) return false;
        try
        {
            salt = Convert.FromBase64String(parts[2]);
            hash = Convert.FromBase64String(parts[3]);
        }
        catch (FormatException)
        {
            return false;
        }
        return salt.Length >= 8 && hash.Length >= 16;
    }
}

public sealed class OperatorSessions
{
    public const string Cookie = "ro_session";
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(12);

    readonly byte[] _key;
    readonly byte[]? _password;
    readonly IReadOnlyList<OperatorAccount> _accounts;

    public OperatorSessions(IConfiguration cfg)
    {
        _key = Encoding.UTF8.GetBytes(cfg["Console:SigningKey"] ?? throw new InvalidOperationException("Console:SigningKey is not set"));
        _accounts = cfg.GetSection("Console:Operators").GetChildren()
            .Select(c => new OperatorAccount(c["Name"]?.Trim() ?? "", c["PasswordHash"]?.Trim() ?? ""))
            .Where(a => a.Name.Length > 0 && PasswordHasher.IsWellFormed(a.PasswordHash))
            .ToList();
        var password = cfg["Console:Password"];
        _password = string.IsNullOrEmpty(password) ? null : Encoding.UTF8.GetBytes(password);
        if (_accounts.Count == 0 && _password is null)
            throw new InvalidOperationException("Set Console:Password or at least one Console:Operators entry with a Name and PasswordHash");
    }

    public bool NamedAccounts => _accounts.Count > 0;

    public Operator? Login(string? name, string? password)
    {
        var who = name?.Trim();
        if (string.IsNullOrEmpty(who) || who.Length > 60 || password is null || Domain.Approvals.Proposal.IsSystemActor(who)) return null;
        if (NamedAccounts)
        {
            var account = _accounts.FirstOrDefault(a => string.Equals(a.Name, who, StringComparison.OrdinalIgnoreCase));
            var ok = PasswordHasher.Verify(password, account?.PasswordHash ?? _accounts[0].PasswordHash);
            return ok && account is not null ? new Operator(account.Name, true) : null;
        }
        return CheckPassword(password) ? new Operator(who, false) : null;
    }

    public bool CheckPassword(string password) =>
        !NamedAccounts && _password is not null &&
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(password)), SHA256.HashData(_password));

    public string Issue(Operator op, DateTime now)
    {
        var payload = $"{Convert.ToBase64String(Encoding.UTF8.GetBytes(op.Name))}|{(op.NamedAccount ? "n" : "s")}|{new DateTimeOffset(now + Lifetime).ToUnixTimeSeconds()}";
        return $"{payload}|{Sign(payload)}";
    }

    public Operator? Read(string? cookie, DateTime now)
    {
        if (string.IsNullOrEmpty(cookie)) return null;
        var parts = cookie.Split('|');
        if (parts.Length != 4) return null;
        var payload = $"{parts[0]}|{parts[1]}|{parts[2]}";
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(payload)), Encoding.ASCII.GetBytes(parts[3]))) return null;
        if (!long.TryParse(parts[2], out var expires) || DateTimeOffset.FromUnixTimeSeconds(expires) < now) return null;
        string name;
        try
        {
            name = Encoding.UTF8.GetString(Convert.FromBase64String(parts[0]));
        }
        catch (FormatException)
        {
            return null;
        }
        return parts[1] switch
        {
            "n" when _accounts.Any(a => a.Name == name) => new Operator(name, true),
            "s" when !NamedAccounts => new Operator(name, false),
            _ => null,
        };
    }

    string Sign(string payload) => Convert.ToHexStringLower(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(payload)));
}

public sealed class OperatorAuthMiddleware(RequestDelegate next, OperatorSessions sessions)
{
    static readonly string[] Open = ["/api/auth/login", "/livez", "/healthz"];

    public async Task InvokeAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "";
        if (path.StartsWith("/api/", StringComparison.Ordinal) && !Open.Contains(path))
        {
            if (sessions.Read(ctx.Request.Cookies[OperatorSessions.Cookie], DateTime.UtcNow) is not { } op)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            ctx.Items[nameof(Operator)] = op;
        }
        await next(ctx);
    }
}
