using System.Security.Cryptography;
using System.Text;
using Npgsql;
using static Http;

static class AuthHelper
{
  public static string Sha256Hex(string s) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

  public static string? BearerToken(string header) => header.StartsWith("Bearer ", StringComparison.Ordinal) && header.Length > 7 ? header[7..] : null;

  // Resolves "Authorization: Bearer <token>" to a user id, or null if missing/invalid/expired.
  public static async Task<long?> Auth(HttpContext ctx, NpgsqlDataSource db)
  {
    // API keys are never sessions; refuse them before touching the DB.
    if (BearerToken(ctx.Request.Headers.Authorization.ToString()) is not { } token || ApiKey.HasMarker(token)) return null;
    await using var cmd = db.CreateCommand(
        "SELECT s.user_id FROM sessions s JOIN users u ON u.id = s.user_id " +
        "WHERE s.token_hash = $1 AND s.expires_at > now() AND NOT u.disabled");
    cmd.Parameters.AddWithValue(Sha256Hex(token));
    return await cmd.ExecuteScalarAsync() as long?;
  }

  // Returns (adminId, null) or (null, error result). Role is read from the DB on every call.
  public static async Task<(long? uid, IResult? err)> RequireAdmin(HttpContext ctx, NpgsqlDataSource db)
  {
    var uid = await Auth(ctx, db);
    if (uid is null) return (null, Err(401, "invalid token"));
    await using var cmd = db.CreateCommand("SELECT role FROM users WHERE id = $1");
    cmd.Parameters.AddWithValue(uid.Value);
    return (await cmd.ExecuteScalarAsync() as string) == "admin"
        ? (uid, null)
        : (null, Err(403, "admin only"));
  }

  // ProjectId is set only when the caller used an API key.
  public readonly record struct Caller(long UserId, long? ProjectId);

  // Session or write-scoped API key. A key is accepted only on endpoints marked with AcceptsApiKey.
  // For a key, UserId is the owner of the account its project belongs to.
  public static async Task<Caller?> AuthWriter(HttpContext ctx, NpgsqlDataSource db)
  {
    if (BearerToken(ctx.Request.Headers.Authorization.ToString()) is not { } token) return null;
    if (!ApiKey.HasMarker(token)) return await Auth(ctx, db) is { } uid ? new Caller(uid, null) : null;
    if (ctx.GetEndpoint()?.Metadata.GetMetadata<AcceptsApiKey>() is null || !ApiKey.IsWellFormed(token)) return null;

    long keyId;
    Caller caller;
    bool touch;
    await using (var cmd = db.CreateCommand(
        "SELECT k.id, a.owner_user_id, k.project_id, " +
        "k.last_used_at IS NULL OR k.last_used_at < now() - interval '5 minutes' " +
        "FROM api_keys k JOIN projects p ON p.id = k.project_id " +
        "JOIN accounts a ON a.id = p.account_id JOIN users u ON u.id = a.owner_user_id " +
        "WHERE k.key_hash = $1 AND k.revoked_at IS NULL AND 'write' = ANY(k.scopes) AND NOT u.disabled"))
    {
      cmd.Parameters.AddWithValue(Sha256Hex(token));
      await using var r = await cmd.ExecuteReaderAsync();
      if (!await r.ReadAsync()) return null;
      keyId = r.GetInt64(0);
      caller = new Caller(r.GetInt64(1), r.GetInt64(2));
      touch = r.GetBoolean(3);
    }

    // At most one write per key every 5 minutes.
    if (touch)
    {
      await using var upd = db.CreateCommand("UPDATE api_keys SET last_used_at = now() WHERE id = $1");
      upd.Parameters.AddWithValue(keyId);
      await upd.ExecuteNonQueryAsync();
    }
    return caller;
  }
}

