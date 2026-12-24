using static AuthHelper;
using static Http;
using Npgsql;

static class ApiKeyEndpoints
{
  // Same default project as an upload made with a session.
  const string DefaultProject =
    "(SELECT p.id FROM projects p JOIN accounts a ON a.id = p.account_id WHERE a.owner_user_id = $1 ORDER BY p.id LIMIT 1)";

  public static void MapApiKeys(this WebApplication app)
  {
    var g = app.MapGroup("/me/api-keys");
    g.MapPost("", async (ApiKeyCreate body, HttpContext ctx, NpgsqlDataSource db) =>
    {
      var uid = await Auth(ctx, db);
      if (uid is null) return Err(401, "invalid token");

      var name = body.Name?.Trim() ?? "";
      if (name.Length == 0 || name.Length > 100 || name.Any(char.IsControl)) return Err(400, "invalid name (1-100 chars)");

      var key = ApiKey.Generate();
      var prefix = ApiKey.DisplayPrefix(key);
      var hash = Sha256Hex(key);

      await using var cmd = db.CreateCommand(
        "INSERT INTO api_keys (project_id, name, prefix, key_hash, scopes, created_by) SELECT d.id, $2, $3, $4, '{write}'::text[], $1 FROM " + DefaultProject + " AS d(id) RETURNING id, created_at");
      cmd.Parameters.AddWithValue(uid.Value);
      cmd.Parameters.AddWithValue(name);
      cmd.Parameters.AddWithValue(prefix);
      cmd.Parameters.AddWithValue(hash);

      await using var r = await cmd.ExecuteReaderAsync();
      if (!await r.ReadAsync()) return Err(500, "user has no default project");

      // The only time the full key is returned.
      ctx.Response.Headers.CacheControl = "no-store";
      return Results.Json(new { id = r.GetInt64(0), name, prefix, key, created_at = r.GetDateTime(1) }, statusCode: 201);
    });

    g.MapGet("", async (HttpContext ctx, NpgsqlDataSource db) =>
    {
      var uid = await Auth(ctx, db);
      if (uid is null) return Err(401, "invalid token");

      await using var cmd = db.CreateCommand(
        "SELECT id, name, prefix, created_at, last_used_at, revoked_at FROM api_keys WHERE project_id = " + DefaultProject + " ORDER BY id DESC");
      cmd.Parameters.AddWithValue(uid.Value);

      await using var r = await cmd.ExecuteReaderAsync();
      var list = new List<object>();
      while (await r.ReadAsync())
      {
        list.Add(new
        {
          id = r.GetInt64(0),
          name = r.GetString(1),
          prefix = r.GetString(2),
          created_at = r.GetDateTime(3),
          last_used_at = r.IsDBNull(4) ? (DateTime?)null : r.GetDateTime(4),
          revoked_at = r.IsDBNull(5) ? (DateTime?)null : r.GetDateTime(5)
        });
      }

      return Results.Json(list);
    });

    // Revoked, not deleted, so the list keeps its history. Repeating the call is harmless.
    g.MapDelete("/{id:long}", async (long id, HttpContext ctx, NpgsqlDataSource db) =>
    {
      var uid = await Auth(ctx, db);
      if (uid is null) return Err(401, "invalid token");

      await using var cmd = db.CreateCommand(
        "UPDATE api_keys SET revoked_at = COALESCE(revoked_at, now()) WHERE id = $2 AND project_id = " + DefaultProject);
      cmd.Parameters.AddWithValue(uid.Value);
      cmd.Parameters.AddWithValue(id);

      var affected = await cmd.ExecuteNonQueryAsync();
      if (affected == 0) return Err(404, "not found");

      return Results.NoContent();
    });
  }
}

record ApiKeyCreate(string? Name);
