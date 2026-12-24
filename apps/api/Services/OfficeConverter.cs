using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

public sealed class OfficeConverter
{
  private readonly HttpClient _http;
  private readonly ILogger<OfficeConverter> _log;
  private readonly string? _baseUrl;
  private readonly TimeSpan _totalTimeout;
  private readonly long _maxPdfBytes;
  private readonly SemaphoreSlim _slots = new(2);

  [ActivatorUtilitiesConstructor]
  public OfficeConverter(IConfiguration cfg, ILogger<OfficeConverter> log) : this(cfg["OFFICE_CONVERTER_URL"], log) { }

  public OfficeConverter(string? baseUrl, ILogger<OfficeConverter> log, TimeSpan? totalTimeout = null, long maxPdfBytes = 50L * 1024 * 1024)
  {
    _baseUrl = baseUrl;
    _log = log;
    _totalTimeout = totalTimeout ?? TimeSpan.FromSeconds(60);
    _maxPdfBytes = maxPdfBytes;
    _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(3) }) { Timeout = Timeout.InfiniteTimeSpan };
  }

  public async Task<bool> ConvertAsync(string srcPath, string ext, string dstPath, CancellationToken ct)
  {
    if (string.IsNullOrWhiteSpace(_baseUrl)) return false;

    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    cts.CancelAfter(_totalTimeout);
    var token = cts.Token;

    Stopwatch sw = Stopwatch.StartNew();
    long srcSize = new FileInfo(srcPath).Length;
    bool slotTaken = false;
    string? failure = null;
    bool success = false;

    try
    {
      await _slots.WaitAsync(token);
      slotTaken = true;

      string url = $"{_baseUrl.Trim().TrimEnd('/')}/forms/libreoffice/convert";
      using var form = new MultipartFormDataContent();
      using var fs = File.OpenRead(srcPath);
      var content = new StreamContent(fs);
      content.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = "files", FileName = "document." + ext };
      form.Add(content, "files", "document." + ext);

      using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
      using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

      if (response.StatusCode != HttpStatusCode.OK)
      {
        failure = response.StatusCode.ToString();
        return false;
      }

      long total = 0;
      await using var input = await response.Content.ReadAsStreamAsync(token);
      await using var output = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

      byte[] buffer = new byte[81920];
      while (true)
      {
        int n = await input.ReadAsync(buffer, 0, buffer.Length, token);
        if (n == 0) break;
        total += n;
        if (total > _maxPdfBytes)
        {
          failure = "Too big";
          return false;
        }
        await output.WriteAsync(buffer, 0, n, token);
      }

      output.Close();

      using var fs2 = new FileStream(dstPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
      byte[] magic = new byte[5];
      int read = 0;
      while (read < 5)
      {
        int n = await fs2.ReadAsync(magic, read, 5 - read, token);
        if (n == 0) break;
        read += n;
      }

      if (read != 5 || !magic.SequenceEqual(Encoding.ASCII.GetBytes("%PDF-")) || total <= 0)
      {
        failure = "Bad magic";
        return false;
      }

      success = true;
      return true;
    }
    catch (OperationCanceledException) when (ct.IsCancellationRequested)
    {
      if (File.Exists(dstPath)) File.Delete(dstPath);
      throw;
    }
    catch (Exception ex)
    {
      failure = ex.GetType().Name;
      return false;
    }
    finally
    {
      if (slotTaken) _slots.Release();
      if (!success && failure != null)
        _log.LogWarning("Office conversion failed: ext={Ext} srcBytes={SrcBytes} elapsedMs={ElapsedMs} reason={Reason}", ext, srcSize, sw.ElapsedMilliseconds, failure);
      if (!success && File.Exists(dstPath)) File.Delete(dstPath);
    }
  }
}
