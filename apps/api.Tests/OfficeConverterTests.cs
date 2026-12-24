using System.Net.Sockets;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public sealed class OfficeConverterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "officeconv-" + Guid.NewGuid().ToString("N"));
    private readonly string _src;

    public OfficeConverterTests()
    {
        Directory.CreateDirectory(_dir);
        _src = Path.Combine(_dir, "src.docx");
        File.WriteAllText(_src, "PK-fake-docx");
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, true);
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static OfficeConverter Make(string? baseUrl, TimeSpan? timeout = null, long max = 50L * 1024 * 1024)
    {
        return new OfficeConverter(baseUrl, NullLogger<OfficeConverter>.Instance, timeout, max);
    }

    private sealed class StubServer : IDisposable
    {
        private readonly HttpListener _listener;
        private readonly List<(string Method, string Path, string Body)> _requests = new();
        private readonly object _lock = new();
        private readonly int _port;

        public string BaseUrl => "http://127.0.0.1:" + _port;

        public List<(string Method, string Path, string Body)> Requests => _requests.ToList();

        public StubServer(int port, Func<HttpListenerContext, Task> handler)
        {
            _port = port;
            _listener = new HttpListener();
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            Task.Run(async () =>
            {
                while (true)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = await _listener.GetContextAsync();
                    }
                    catch (Exception)
                    {
                        break;
                    }
                    _ = Task.Run(() => Handle(ctx, handler));
                }
            });
        }

        private async Task Handle(HttpListenerContext ctx, Func<HttpListenerContext, Task> handler)
        {
            var body = await new StreamReader(ctx.Request.InputStream, Encoding.UTF8).ReadToEndAsync();
            lock (_lock)
                _requests.Add((ctx.Request.HttpMethod, ctx.Request.Url!.AbsolutePath, body));
            try
            {
                await handler(ctx);
            }
            catch (Exception)
            {
                // Ignore exceptions from closed connections
            }
        }

        public void Dispose()
        {
            _listener.Close();
        }
    }

    private static async Task Reply(HttpListenerContext ctx, int status, string body)
    {
        ctx.Response.StatusCode = status;
        var bytes = Encoding.ASCII.GetBytes(body);
        ctx.Response.ContentLength64 = bytes.Length;
        await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length);
        ctx.Response.Close();
    }

    [Fact]
    public async Task Test_200_Pdf()
    {
        using var server = new StubServer(FreePort(), async ctx =>
        {
            await Reply(ctx, 200, "%PDF-1.7 test");
        });

        var url = server.BaseUrl;
        var conv = Make(url);
        var dst = Path.Combine(_dir, "out.pdf");
        var result = await conv.ConvertAsync(_src, "docx", dst, CancellationToken.None);
        Assert.True(result);
        Assert.Equal("%PDF-1.7 test", File.ReadAllText(dst, Encoding.ASCII));

        var requests = server.Requests;
        Assert.Single(requests);
        Assert.Equal("POST", requests[0].Method);
        Assert.Equal("/forms/libreoffice/convert", requests[0].Path);
        Assert.True(requests[0].Body.Contains("name=\"files\"") || requests[0].Body.Contains("name=files"));
        Assert.Contains("document.docx", requests[0].Body);

        server.Dispose();
    }

    [Fact]
    public async Task Test_400_Bad()
    {
        using var server = new StubServer(FreePort(), async ctx =>
        {
            await Reply(ctx, 400, "bad");
        });

        var url = server.BaseUrl;
        var conv = Make(url);
        var dst = Path.Combine(_dir, "out.pdf");
        var result = await conv.ConvertAsync(_src, "docx", dst, CancellationToken.None);
        Assert.False(result);
        Assert.False(File.Exists(dst));

        server.Dispose();
    }

    [Fact]
    public async Task Test_503()
    {
        using var server = new StubServer(FreePort(), async ctx =>
        {
            await Reply(ctx, 503, "");
        });

        var url = server.BaseUrl;
        var conv = Make(url);
        var dst = Path.Combine(_dir, "out.pdf");
        var result = await conv.ConvertAsync(_src, "docx", dst, CancellationToken.None);
        Assert.False(result);
        Assert.False(File.Exists(dst));

        server.Dispose();
    }

    [Fact]
    public async Task Test_200_Html()
    {
        using var server = new StubServer(FreePort(), async ctx =>
        {
            await Reply(ctx, 200, "<html>");
        });

        var url = server.BaseUrl;
        var conv = Make(url);
        var dst = Path.Combine(_dir, "out.pdf");
        var result = await conv.ConvertAsync(_src, "docx", dst, CancellationToken.None);
        Assert.False(result);
        Assert.False(File.Exists(dst));

        server.Dispose();
    }

    [Fact]
    public async Task Test_200_Empty()
    {
        using var server = new StubServer(FreePort(), async ctx =>
        {
            await Reply(ctx, 200, "");
        });

        var url = server.BaseUrl;
        var conv = Make(url);
        var dst = Path.Combine(_dir, "out.pdf");
        var result = await conv.ConvertAsync(_src, "docx", dst, CancellationToken.None);
        Assert.False(result);
        Assert.False(File.Exists(dst));

        server.Dispose();
    }

    [Fact]
    public async Task Test_200_TooBig()
    {
        using var server = new StubServer(FreePort(), async ctx =>
        {
            await Reply(ctx, 200, "%PDF-1.7 test");
        });

        var url = server.BaseUrl;
        var conv = Make(url, null, 10);
        var dst = Path.Combine(_dir, "out.pdf");
        var result = await conv.ConvertAsync(_src, "docx", dst, CancellationToken.None);
        Assert.False(result);
        Assert.False(File.Exists(dst));

        server.Dispose();
    }

    [Fact]
    public async Task Test_Timeout()
    {
        using var server = new StubServer(FreePort(), async ctx =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
        });

        var url = server.BaseUrl;
        var conv = Make(url, TimeSpan.FromMilliseconds(300));
        var dst = Path.Combine(_dir, "out.pdf");
        var sw = Stopwatch.StartNew();
        var result = await conv.ConvertAsync(_src, "docx", dst, CancellationToken.None);
        Assert.False(result);
        Assert.False(File.Exists(dst));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));

        server.Dispose();
    }

    [Fact]
    public async Task Test_NoStub()
    {
        var url = "http://127.0.0.1:" + FreePort();
        var conv = Make(url);
        var dst = Path.Combine(_dir, "out.pdf");
        var result = await conv.ConvertAsync(_src, "docx", dst, CancellationToken.None);
        Assert.False(result);
        Assert.False(File.Exists(dst));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Test_NullBaseUrl(string? baseUrl)
    {
        var conv = Make(baseUrl);
        var dst = Path.Combine(_dir, "out.pdf");
        var result = await conv.ConvertAsync(_src, "docx", dst, CancellationToken.None);
        Assert.False(result);
        Assert.False(File.Exists(dst));
    }

    [Fact]
    public async Task Test_Cancellation()
    {
        using var server = new StubServer(FreePort(), async ctx =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30));
        });

        var url = server.BaseUrl;
        var conv = Make(url);
        var dst = Path.Combine(_dir, "out.pdf");
        var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => conv.ConvertAsync(_src, "docx", dst, cts.Token));
        Assert.False(File.Exists(dst));

        server.Dispose();
    }

    [Fact]
    public async Task Test_Concurrency()
    {
        int inFlight = 0;
        int maxInFlight = 0;
        object gate = new();

        using var server = new StubServer(FreePort(), async ctx =>
        {
            var now = Interlocked.Increment(ref inFlight);
            lock (gate)
                maxInFlight = Math.Max(maxInFlight, now);
            await Task.Delay(200);
            Interlocked.Decrement(ref inFlight);
            await Reply(ctx, 200, "%PDF-1.7 ok");
        });

        var url = server.BaseUrl;
        var conv = Make(url);
        var dst1 = Path.Combine(_dir, "out1.pdf");
        var dst2 = Path.Combine(_dir, "out2.pdf");
        var dst3 = Path.Combine(_dir, "out3.pdf");
        var tasks = new List<Task<bool>>
        {
            conv.ConvertAsync(_src, "docx", dst1, CancellationToken.None),
            conv.ConvertAsync(_src, "docx", dst2, CancellationToken.None),
            conv.ConvertAsync(_src, "docx", dst3, CancellationToken.None)
        };
        await Task.WhenAll(tasks);
        Assert.All(tasks, t => Assert.True(t.Result));
        Assert.Equal(2, maxInFlight);

        server.Dispose();
    }
}
