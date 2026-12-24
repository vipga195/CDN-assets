using static AuthHelper;
using static Http;
using Npgsql;
using NpgsqlTypes;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

static class DocumentEndpoints
{
  // Below the global "document-upload" limit, so one user cannot take every slot.
  static readonly UserSlots Slots = new(2);

  public static void MapDocuments(this WebApplication app)
  {
    app.MapPost("/upload/document", async (HttpContext ctx, NpgsqlDataSource db, ImgOptions opt, OfficeConverter converter) =>
    {
      if (await AuthWriter(ctx, db) is not { } caller) return Err(401, "invalid token");
      var uid = caller.UserId;

      // Must be set before the body is read.
      ctx.Features.Get<IHttpMaxRequestBodySizeFeature>()!.MaxRequestBodySize = ImgOptions.MaxDocumentBytes + (1 << 20);
      if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var ct)
          || !ct.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
          || StringSegment.IsNullOrEmpty(ct.Boundary))
        return Err(400, "multipart/form-data required");

      var id = Guid.NewGuid();
      var dir = UserDir(opt, uid);
      var partPath = Path.Combine(dir, $"{id}.part");
      var previewPath = PreviewPath(dir, id);
      string? finalPath = null; // the extension is known only after detection
      string? fileName = null;
      long size = 0;
      var committed = false;
      if (!Slots.TryEnter(uid)) return Err(429, "too many uploads in progress");
      try
      {
        // Stream the body to a temp file: only the "file" part is read, never held in memory.
        var reader = new MultipartReader(HeaderUtilities.RemoveQuotes(ct.Boundary).Value!, ctx.Request.Body);
        MultipartSection? section;
        while ((section = await reader.ReadNextSectionAsync(ctx.RequestAborted)) is not null)
        {
          if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var cd)
              || !HeaderUtilities.RemoveQuotes(cd.Name).Equals("file", StringComparison.Ordinal)
              || !cd.FileName.HasValue)
            continue;

          Directory.CreateDirectory(dir);
          await using (var fs = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
          {
            var buf = new byte[81920];
            int r;
            while ((r = await section.Body.ReadAsync(buf, ctx.RequestAborted)) > 0)
            {
              size += r;
              if (size > ImgOptions.MaxDocumentBytes) return Err(413, "file too large");
              await fs.WriteAsync(buf.AsMemory(0, r), ctx.RequestAborted);
            }
          }
          // filename* (RFC 5987) carries non-ASCII names; prefer it when present.
          fileName = HeaderUtilities.RemoveQuotes(cd.FileNameStar.HasValue ? cd.FileNameStar : cd.FileName).Value;
          break;
        }
        if (size == 0) return Err(400, "field 'file' is required");

        // The type comes from the content; the input may be hostile.
        string? ext;
        try
        {
          await using var rs = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read);
          ext = DocumentInfo.Detect(fileName, rs);
        }
        catch (Exception) { ext = null; }
        if (ext is null) return Err(415, "only pdf, doc, docx, xls, xlsx, ppt, pptx are accepted");

        // Cheap early refusal so a full account cannot trigger conversions; the UPDATE below is the real check.
        await using (var pre = db.CreateCommand("SELECT used_bytes + $1 <= quota_bytes FROM users WHERE id = $2"))
        {
          pre.Parameters.AddWithValue(size);
          pre.Parameters.AddWithValue(uid);
          if (await pre.ExecuteScalarAsync() is not true) return Err(413, "quota exceeded");
        }

        finalPath = Path.Combine(dir, $"{id}.{ext}");
        File.Move(partPath, finalPath);

        // Runs before the transaction, so no connection or row lock is held while converting.
        // A failed conversion keeps the original without a preview.
        long? previewBytes = null;
        if (ext == "pdf") previewBytes = 0;
        else if (await converter.ConvertAsync(finalPath, ext, previewPath, ctx.RequestAborted))
          previewBytes = new FileInfo(previewPath).Length;

        var name = DocumentInfo.CleanName(fileName ?? "", ext); // stored in DB only, never used as a path
        var charged = size + (previewBytes ?? 0);               // delete gives back the same sum

        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        // Atomic quota check: the row lock serializes concurrent uploads of the same user.
        await using (var q = new NpgsqlCommand(
            "UPDATE users SET used_bytes = used_bytes + $1 WHERE id = $2 AND used_bytes + $1 <= quota_bytes",
            conn, tx))
        {
          q.Parameters.AddWithValue(charged);
          q.Parameters.AddWithValue(uid);
          if (await q.ExecuteNonQueryAsync() == 0)
          {
            if (previewBytes > 0)
            {
              // the original still fits, so keep it and drop the preview
              previewBytes = null;
              charged = size;
              q.Parameters[0].Value = charged;
              if (await q.ExecuteNonQueryAsync() == 0) return Err(413, "quota exceeded"); // tx rolls back on dispose
            }
            else return Err(413, "quota exceeded"); // tx rolls back on dispose
          }
        }

        long projectId, accountId;
        await using (var pq = new NpgsqlCommand(
            "SELECT p.id, p.account_id FROM projects p JOIN accounts a ON a.id = p.account_id " +
            "WHERE a.owner_user_id = $1 AND ($2::bigint IS NULL OR p.id = $2) ORDER BY p.id LIMIT 1", conn, tx))
        {
          pq.Parameters.AddWithValue(uid);
          pq.Parameters.Add(new NpgsqlParameter { Value = (object?)caller.ProjectId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint });
          await using var pr = await pq.ExecuteReaderAsync();
          if (!await pr.ReadAsync()) return Err(500, "user has no default project");
          projectId = pr.GetInt64(0);
          accountId = pr.GetInt64(1);
        }

        await using (var au = new NpgsqlCommand(
            "UPDATE accounts SET used_bytes = used_bytes + $1 WHERE id = $2", conn, tx))
        {
          au.Parameters.AddWithValue(charged);
          au.Parameters.AddWithValue(accountId);
          await au.ExecuteNonQueryAsync();
        }

        await using (var ins = new NpgsqlCommand(
            "INSERT INTO documents (id, user_id, project_id, filename, ext, size_bytes, preview_bytes) " +
            "VALUES ($1, $2, $3, $4, $5, $6, $7)", conn, tx))
        {
          ins.Parameters.AddWithValue(id);
          ins.Parameters.AddWithValue(uid);
          ins.Parameters.AddWithValue(projectId);
          ins.Parameters.AddWithValue(name);
          ins.Parameters.AddWithValue(ext);
          ins.Parameters.AddWithValue(size);
          ins.Parameters.Add(new NpgsqlParameter { Value = (object?)previewBytes ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint });
          await ins.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
        committed = true;

        if (previewBytes is null) { try { File.Delete(previewPath); } catch (Exception e) { app.Logger.LogWarning(e, "could not delete preview for document {Id}", id); } }

        return Results.Json(new
        {
          id,
          filename = name,
          ext,
          size_bytes = size,
          preview_bytes = previewBytes,
          has_preview = previewBytes is not null,
          url = $"/d/{id}"
        }, statusCode: 201);
      }
      catch (BadHttpRequestException) { return Err(413, "file too large"); }
      catch (InvalidDataException) { return Err(400, "invalid form"); }
      finally
      {
        Slots.Exit(uid);
        // Files are written before the DB commit; anything but a commit removes them.
        if (!committed)
          foreach (var p in new[] { partPath, finalPath, previewPath })
            if (p is not null)
              try { File.Delete(p); } catch { /* best effort */ }
      }
    }).RequireRateLimiting("document-upload").WithMetadata(new AcceptsApiKey());

    app.MapGet("/documents", async (HttpContext ctx, NpgsqlDataSource db, int? limit, string? before_created, Guid? before_id) =>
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

      await using (var cnt = db.CreateCommand("SELECT count(*) FROM documents WHERE user_id = $1"))
      {
        cnt.Parameters.AddWithValue(uid.Value);
        ctx.Response.Headers["X-Total-Count"] = ((long)(await cnt.ExecuteScalarAsync())!).ToString();
      }

      await using var cmd = db.CreateCommand(
          "SELECT id, filename, ext, size_bytes, preview_bytes, created_at FROM documents " +
          "WHERE user_id = $1 AND ($2::timestamptz IS NULL OR (created_at, id) < ($2, $3)) " +
          "ORDER BY created_at DESC, id DESC LIMIT $4");
      cmd.Parameters.AddWithValue(uid.Value);
      cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)cur ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.TimestampTz });
      cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)before_id ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Uuid });
      cmd.Parameters.AddWithValue(n);
      await using var r = await cmd.ExecuteReaderAsync();
      var list = new List<object>();
      while (await r.ReadAsync())
        list.Add(new
        {
          id = r.GetGuid(0),
          filename = r.GetString(1),
          ext = r.GetString(2),
          size_bytes = r.GetInt64(3),
          has_preview = !r.IsDBNull(4),
          created_at = r.GetDateTime(5)
        });
      return Results.Json(list);
    });

    // Public by UUID, inline: only ever a PDF (the original or the converted preview).
    app.MapGet("/d/{id:guid}", async (Guid id, HttpContext ctx, NpgsqlDataSource db, ImgOptions opt) =>
    {
      SetHeaders(ctx);
      if (await Find(db, id) is not { } doc) return Err(404, "not found");
      if (!doc.HasPreview) return Err(404, "no preview");

      var dir = UserDir(opt, doc.UserId);
      var path = doc.Ext == "pdf" ? Path.Combine(dir, $"{id}.pdf") : PreviewPath(dir, id);
      if (!File.Exists(path)) return Err(404, "not found");

      var cd = new ContentDispositionHeaderValue("inline");
      cd.SetHttpFileName(Path.ChangeExtension(doc.FileName, "pdf"));
      ctx.Response.Headers.ContentDisposition = cd.ToString();
      return Results.File(path, "application/pdf", enableRangeProcessing: true);
    });

    // Public by UUID: the original, always as an attachment.
    app.MapGet("/d/{id:guid}/download", async (Guid id, HttpContext ctx, NpgsqlDataSource db, ImgOptions opt) =>
    {
      SetHeaders(ctx);
      if (await Find(db, id) is not { } doc) return Err(404, "not found");

      var path = Path.Combine(UserDir(opt, doc.UserId), $"{id}.{doc.Ext}");
      if (!File.Exists(path)) return Err(404, "not found");
      return Results.File(path, "application/octet-stream", fileDownloadName: doc.FileName, enableRangeProcessing: true);
    });

    app.MapDelete("/documents/{id:guid}", async (Guid id, HttpContext ctx, NpgsqlDataSource db, ImgOptions opt) =>
    {
      if (await AuthWriter(ctx, db) is not { } caller) return Err(401, "invalid token");
      var uid = caller.UserId;

      await using var conn = await db.OpenConnectionAsync();
      await using var tx = await conn.BeginTransactionAsync();

      // The conditions make other users' documents, and for a key other projects' documents, look like "not found".
      long charged, projectId;
      string ext;
      await using (var del = new NpgsqlCommand(
          "DELETE FROM documents WHERE id = $1 AND user_id = $2 AND ($3::bigint IS NULL OR project_id = $3) " +
          "RETURNING size_bytes + COALESCE(preview_bytes, 0), project_id, ext", conn, tx))
      {
        del.Parameters.AddWithValue(id);
        del.Parameters.AddWithValue(uid);
        del.Parameters.Add(new NpgsqlParameter { Value = (object?)caller.ProjectId ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint });
        await using var r = await del.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return Err(404, "not found");
        charged = r.GetInt64(0);
        projectId = r.GetInt64(1);
        ext = r.GetString(2);
      }

      await using (var upd = new NpgsqlCommand(
          "UPDATE users SET used_bytes = GREATEST(used_bytes - $1, 0) WHERE id = $2", conn, tx))
      {
        upd.Parameters.AddWithValue(charged);
        upd.Parameters.AddWithValue(uid);
        await upd.ExecuteNonQueryAsync();
      }

      await using (var acc = new NpgsqlCommand(
          "UPDATE accounts SET used_bytes = GREATEST(used_bytes - $1, 0) " +
          "WHERE id = (SELECT account_id FROM projects WHERE id = $2)", conn, tx))
      {
        acc.Parameters.AddWithValue(charged);
        acc.Parameters.AddWithValue(projectId);
        await acc.ExecuteNonQueryAsync();
      }
      await tx.CommitAsync();

      // File removal after commit: a failure leaves an orphan file, never a row pointing to a missing file.
      var dir = UserDir(opt, uid);
      foreach (var p in new[] { Path.Combine(dir, $"{id}.{ext}"), PreviewPath(dir, id) })
        try { File.Delete(p); }
        catch (Exception e) { app.Logger.LogWarning(e, "could not delete file for document {Id}", id); }

      return Results.NoContent();
    }).WithMetadata(new AcceptsApiKey());
  }

  readonly record struct Doc(long UserId, string FileName, string Ext, bool HasPreview);

  static async Task<Doc?> Find(NpgsqlDataSource db, Guid id)
  {
    await using var cmd = db.CreateCommand("SELECT user_id, filename, ext, preview_bytes IS NOT NULL FROM documents WHERE id = $1");
    cmd.Parameters.AddWithValue(id);
    await using var r = await cmd.ExecuteReaderAsync();
    return await r.ReadAsync() ? new Doc(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetBoolean(3)) : null;
  }

  static string UserDir(ImgOptions opt, long userId) => Path.Combine(opt.DocumentDir, userId.ToString());
  static string PreviewPath(string dir, Guid id) => Path.Combine(dir, $"{id}.preview.pdf");

  static void SetHeaders(HttpContext ctx)
  {
    var h = ctx.Response.Headers;
    h.XContentTypeOptions = "nosniff";
    h.CacheControl = "private, no-store"; // a deleted document must stop being reachable
    h.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; object-src 'self'; frame-ancestors 'none'";
  }
}
