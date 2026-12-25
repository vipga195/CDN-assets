using static AuthHelper;
using static Http;
using Npgsql;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

static class ImageEndpoints
{
  static readonly HttpClient imgHttp = new() { Timeout = TimeSpan.FromSeconds(30) };
  public static void MapImages(this WebApplication app)
  {
    app.MapPost("/upload", async (HttpContext ctx, NpgsqlDataSource db, ImgOptions opt) =>
    {
      if (await AuthWriter(ctx, db) is not { } caller) return Err(401, "invalid token");
      var uid = caller.UserId;

      // Must be set before the body is read.
      ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = ImgOptions.MaxUploadBytes + (1 << 20);
      if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var ct)
          || !ct.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
          || StringSegment.IsNullOrEmpty(ct.Boundary))
        return Err(400, "multipart/form-data required");

      const int HeaderBytes = 256 * 1024; // PNG IHDR and the usual JPEG headers (EXIF/ICC before SOF) fit here
      var id = Guid.NewGuid();
      var dir = Path.Combine(opt.UploadDir, uid.ToString());
      string? path = null, fileName = null;
      ImgMeta meta = default;
      long size = 0;
      var committed = false;
      try
      {
        // Stream the body: only the "file" part is read, never held whole in memory.
        var reader = new MultipartReader(HeaderUtilities.RemoveQuotes(ct.Boundary).Value!, ctx.Request.Body);
        MultipartSection? section;
        while ((section = await reader.ReadNextSectionAsync(ctx.RequestAborted)) is not null)
        {
          if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var cd)
              || !HeaderUtilities.RemoveQuotes(cd.Name).Equals("file", StringComparison.Ordinal)
              || !cd.FileName.HasValue)
            continue;

          var head = new byte[HeaderBytes];
          var n = 0;
          while (n < head.Length)
          {
            var r = await section.Body.ReadAsync(head.AsMemory(n), ctx.RequestAborted);
            if (r == 0) break;
            n += r;
          }
          if (n == 0) return Err(400, "field 'file' is required");

          // Trust the bytes, not the client-supplied content type or extension.
          var parsed = ImageInfo.Parse(head[..n]);
          if (parsed is null) return Err(415, "only png and jpeg are accepted");
          meta = parsed.Value;
          if ((long)meta.W * meta.H > 50_000_000) return Err(400, "image too large (max 50 megapixels)");

          Directory.CreateDirectory(dir);
          path = Path.Combine(dir, $"{id}.{meta.Ext}");
          await using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
          {
            await fs.WriteAsync(head.AsMemory(0, n), ctx.RequestAborted);
            size = n;
            var buf = new byte[81920];
            int r;
            while ((r = await section.Body.ReadAsync(buf, ctx.RequestAborted)) > 0)
            {
              size += r;
              if (size > ImgOptions.MaxUploadBytes) return Err(413, "file too large");
              await fs.WriteAsync(buf.AsMemory(0, r), ctx.RequestAborted);
            }
          }
          fileName = HeaderUtilities.RemoveQuotes(cd.FileName).Value;
          break;
        }
        if (path is null) return Err(400, "field 'file' is required");

        var name = Path.GetFileName(fileName ?? "");          // stored in DB only, never used as a path
        if (name.Length > 200) name = name[..200];

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // Atomic quota check: the row lock serializes concurrent uploads of the same user.
        await using (var q = new NpgsqlCommand(
            "UPDATE users SET used_bytes = used_bytes + $1 WHERE id = $2 AND used_bytes + $1 <= quota_bytes",
            conn, tx))
        {
          q.Parameters.AddWithValue(size);
          q.Parameters.AddWithValue(uid);
          if (await q.ExecuteNonQueryAsync() == 0) return Err(413, "quota exceeded"); // tx rolls back on dispose
        }

        long projectId, accountId;
        await using (var pq = new NpgsqlCommand(
            "SELECT p.id, p.account_id FROM projects p JOIN accounts a ON a.id = p.account_id " +
            "WHERE a.owner_user_id = $1 AND ($2::bigint IS NULL OR p.id = $2) ORDER BY p.id LIMIT 1", conn, tx))
        {
          pq.Parameters.AddWithValue(uid);
          pq.Parameters.Add(new NpgsqlParameter { Value = (object?)caller.ProjectId ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint });
          await using var pr = await pq.ExecuteReaderAsync();
          if (!await pr.ReadAsync()) return Err(500, "user has no default project");
          projectId = pr.GetInt64(0);
          accountId = pr.GetInt64(1);
        }

        await using (var au = new NpgsqlCommand(
            "UPDATE accounts SET used_bytes = used_bytes + $1 WHERE id = $2", conn, tx))
        {
          au.Parameters.AddWithValue(size);
          au.Parameters.AddWithValue(accountId);
          await au.ExecuteNonQueryAsync();
        }

        await using (var ins = new NpgsqlCommand(
            "INSERT INTO images (id, user_id, project_id, filename, mime, ext, size_bytes, width, height) " +
            "VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)", conn, tx))
        {
          ins.Parameters.AddWithValue(id);
          ins.Parameters.AddWithValue(uid);
          ins.Parameters.AddWithValue(projectId);
          ins.Parameters.AddWithValue(name);
          ins.Parameters.AddWithValue(meta.Mime);
          ins.Parameters.AddWithValue(meta.Ext);
          ins.Parameters.AddWithValue(size);
          ins.Parameters.AddWithValue(meta.W);
          ins.Parameters.AddWithValue(meta.H);
          await ins.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
        committed = true;

        return Results.Json(new { id, width = meta.W, height = meta.H, size_bytes = size, url = $"/i/{id}" },
            statusCode: 201);
      }
      catch (BadHttpRequestException) { return Err(413, "file too large"); }
      catch (InvalidDataException) { return Err(400, "invalid form"); }
      finally
      {
        // The file is written before the DB commit; anything but a commit removes it.
        if (!committed && path is not null)
        {
          try { File.Delete(path); } catch { /* best effort */ }
        }
      }
    }).RequireRateLimiting("upload").WithMetadata(new AcceptsApiKey());

    app.MapGet("/images", async (HttpContext ctx, NpgsqlDataSource db, int? limit, string? before_created, Guid? before_id) =>
    {
      var uid = await Auth(ctx, db);
      if (uid is null) return Err(401, "invalid token");

      var n = Math.Clamp(limit ?? 100, 1, 100);

      // The cursor is (created_at, id) of the last item on the previous page; both parts are required.
      DateTime? cur = null;
      if (before_created is not null || before_id is not null)
      {
        if (before_id is null || !DateTime.TryParse(before_created, null,
              System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t))
          return Err(400, "invalid cursor");
        cur = t;
      }

      await using (var cnt = db.CreateCommand("SELECT count(*) FROM images WHERE user_id = $1"))
      {
        cnt.Parameters.AddWithValue(uid.Value);
        ctx.Response.Headers["X-Total-Count"] = ((long)(await cnt.ExecuteScalarAsync())!).ToString();
      }

      await using var cmd = db.CreateCommand(
          "SELECT id, filename, size_bytes, width, height, created_at FROM images " +
          "WHERE user_id = $1 AND ($2::timestamptz IS NULL OR (created_at, id) < ($2, $3)) " +
          "ORDER BY created_at DESC, id DESC LIMIT $4");
      cmd.Parameters.AddWithValue(uid.Value);
      cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)cur ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
      cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)before_id ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
      cmd.Parameters.AddWithValue(n);
      await using var r = await cmd.ExecuteReaderAsync();
      var list = new List<object>();
      while (await r.ReadAsync())
        list.Add(new
        {
          id = r.GetGuid(0),
          filename = r.GetString(1),
          size_bytes = r.GetInt64(2),
          width = r.GetInt32(3),
          height = r.GetInt32(4),
          created_at = r.GetDateTime(5)
        });
      return Results.Json(list);
    });

    app.MapGet("/i/{id:guid}", async (Guid id, int? w, int? h, int? q, string? fit, string? fm, string? fmt, HttpContext ctx, NpgsqlDataSource db, ImgOptions opt, ImgproxySigner signer) =>
    {
      long userId = 0; string srcExt = ""; int srcW = 0, srcH = 0;
      await using (var cmd = db.CreateCommand("SELECT user_id, ext, width, height FROM images WHERE id = $1"))
      {
        cmd.Parameters.AddWithValue(id);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return Err(404, "not found");
        userId = r.GetInt64(0); srcExt = r.GetString(1); srcW = r.GetInt32(2); srcH = r.GetInt32(3);
      }

      fm ??= fmt; // keep the old ?fmt= working
      const int Max = 4000;
      if (w is < 1 or > Max) return Err(400, $"w must be 1-{Max}");
      if (h is < 1 or > Max) return Err(400, $"h must be 1-{Max}");
      if (q is < 1 or > 100) return Err(400, "q must be 1-100");
      if (fit is not (null or "scale" or "crop" or "pad")) return Err(400, "fit must be scale, crop or pad");
      if (fm is not (null or "avif" or "webp" or "orig")) return Err(400, "fm must be avif, webp or orig");

      // No upscaling; default width keeps the old behaviour.
      int? ow = w is null && h is null ? Math.Min(1024, srcW) : (w is null ? null : Math.Min(w.Value, srcW));
      int? oh = h is null ? null : Math.Min(h.Value, srcH);

      var resize = (ow, oh, fit) switch
      {
        (not null, not null, "crop") => $"/rs:fill:{ow}:{oh}",
        (not null, not null, "pad") => $"/rs:fit:{ow}:{oh}/ex:1:ce",
        (not null, not null, _) => $"/rs:force:{ow}:{oh}",       // scale
        _ => $"/rs:fit:{ow ?? 0}:{oh ?? 0}",
      };

      int quality = q ?? opt.NormalQuality;
      var want = (fm ?? ctx.Request.Headers["X-Img-Fmt"].ToString()).ToLowerInvariant();
      var outExt = want switch { "avif" => "avif", "webp" => "webp", _ => srcExt };
      if (outExt == "avif" && q is null) quality = Math.Max(1, quality - 10);

      var path = $"{resize}/el:0/q:{quality}/plain/local:///{userId}/{id}.{srcExt}@{outExt}";

      using var resp = await imgHttp.GetAsync($"{opt.ProxyUrl}/{signer.Sign(path)}{path}");
      if (!resp.IsSuccessStatusCode)
      {
        app.Logger.LogWarning("imgproxy returned {Status} for {Path}", (int)resp.StatusCode, path);
        return Err(502, "image processing failed");
      }

      var bytes = await resp.Content.ReadAsByteArrayAsync();
      ctx.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
      if (fmt is null) ctx.Response.Headers.Vary = "Accept";
      return Results.File(bytes, resp.Content.Headers.ContentType?.ToString() ?? "application/octet-stream");
    });

    app.MapDelete("/images/{id:guid}", async (Guid id, HttpContext ctx, NpgsqlDataSource db, ImgOptions opt) =>
    {
      if (await AuthWriter(ctx, db) is not { } caller) return Err(401, "invalid token");
      var uid = caller.UserId;

      await using var conn = await db.OpenConnectionAsync();
      await using var tx = await conn.BeginTransactionAsync();

      // The user_id condition makes other users' images look like "not found"; for a key, other projects' images look the same.
      long size, projectId; string ext;
      await using (var del = new NpgsqlCommand(
          "DELETE FROM images WHERE id = $1 AND user_id = $2 AND ($3::bigint IS NULL OR project_id = $3) RETURNING size_bytes, ext, project_id", conn, tx))
      {
        del.Parameters.AddWithValue(id);
        del.Parameters.AddWithValue(uid);
        del.Parameters.Add(new NpgsqlParameter { Value = (object?)caller.ProjectId ?? DBNull.Value, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Bigint });
        await using var r = await del.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return Err(404, "not found");
        size = r.GetInt64(0);
        ext = r.GetString(1);
        projectId = r.GetInt64(2);
      }

      await using (var upd = new NpgsqlCommand(
          "UPDATE users SET used_bytes = GREATEST(used_bytes - $1, 0) WHERE id = $2", conn, tx))
      {
        upd.Parameters.AddWithValue(size);
        upd.Parameters.AddWithValue(uid);
        await upd.ExecuteNonQueryAsync();
      }

      await using (var acc = new NpgsqlCommand(
      "UPDATE accounts SET used_bytes = GREATEST(used_bytes - $1, 0) " +
      "WHERE id = (SELECT account_id FROM projects WHERE id = $2)", conn, tx))
      {
        acc.Parameters.AddWithValue(size);
        acc.Parameters.AddWithValue(projectId);
        await acc.ExecuteNonQueryAsync();
      }
      await tx.CommitAsync();

      // File removal after commit: a failure leaves an orphan file (wasted space),
      // never a DB row that points to a missing file.
      try { File.Delete(Path.Combine(opt.UploadDir, uid.ToString(), $"{id}.{ext}")); }
      catch (Exception e) { app.Logger.LogWarning(e, "could not delete file for image {Id}", id); }

      return Results.NoContent();
    }).WithMetadata(new AcceptsApiKey());
  }
}