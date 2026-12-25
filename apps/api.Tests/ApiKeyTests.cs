using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

public class ApiKeyTests
{
    // Nothing listens here: a request that reaches the DB fails with 500 instead of 401.
    const string DeadDb = "Host=127.0.0.1;Port=1;Username=x;Database=x;Timeout=2";

    // Routes that do not require a login, so a key makes no difference there.
    static readonly HashSet<string> PublicRoutes =
    [
        "POST /register", "POST /login", "POST /logout",
        "GET /i/{id:guid}", "GET /v/{id:guid}", "GET /d/{id:guid}", "GET /d/{id:guid}/download"
    ];

    [Fact]
    public void Generate_ReturnsUniqueWellFormedKeys()
    {
        var keys = Enumerable.Range(0, 100).Select(_ => ApiKey.Generate()).ToList();
        Assert.All(keys, k =>
        {
            Assert.Matches("^cdnk_[0-9a-f]{64}$", k);
            Assert.True(ApiKey.IsWellFormed(k));
        });
        Assert.Equal(keys.Count, keys.Distinct().Count());
    }

    [Fact]
    public void DisplayPrefix_IsMarkerPlusEightChars()
    {
        var key = ApiKey.Generate();
        Assert.Equal(key[..13], ApiKey.DisplayPrefix(key));
    }

    [Fact]
    public void IsWellFormed_RejectsOtherTokens()
    {
        string[] bad =
        [
            "", "cdnk_", "cdnk_abc",
            new string('a', 64),
            "cdnk_" + new string('a', 63),
            "cdnk_" + new string('a', 65),
            "cdnk_" + new string('A', 64),
            "cdnk_" + new string('a', 63) + "g",
            "CDNK_" + new string('a', 64)
        ];
        Assert.All(bad, t => Assert.False(ApiKey.IsWellFormed(t)));
    }

    [Fact]
    public void Sha256Hex_MatchesKnownVector() =>
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", AuthHelper.Sha256Hex("abc"));

    [Theory]
    [InlineData("Bearer abc", "abc")]
    [InlineData("", null)]
    [InlineData("Bearer ", null)]
    [InlineData("bearer abc", null)]
    [InlineData("Basic abc", null)]
    [InlineData("abc", null)]
    public void BearerToken_ParsesHeader(string header, string? expected) =>
        Assert.Equal(expected, AuthHelper.BearerToken(header));

    [Fact]
    public async Task OnlyImageAndDocumentUploadAndDelete_AcceptKeys()
    {
        await using var app = BuildApp();
        var names = Routes(app).Where(r => r.AcceptsKey).Select(r => r.Name).Order(StringComparer.Ordinal);
        Assert.Equal(["DELETE /documents/{id:guid}", "DELETE /images/{id:guid}", "POST /upload", "POST /upload/document"], names);
    }

    [Fact]
    public async Task OtherProtectedRoutes_RefuseKeyBeforeTheDb()
    {
        await using var app = BuildApp();
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        var all = Routes(app).ToList();
        Assert.Empty(PublicRoutes.Except(all.Select(r => r.Name)));
        var routes = all.Where(r => !r.AcceptsKey && !PublicRoutes.Contains(r.Name)).ToList();
        Assert.True(routes.Count > 20, $"only {routes.Count} routes checked");

        var failures = new List<string>();
        foreach (var r in routes)
        {
            var status = await Send(http, r.Method, r.Path, ApiKey.Generate());
            if (status != HttpStatusCode.Unauthorized) failures.Add($"{r.Name} -> {(int)status}");
        }
        Assert.Empty(failures);
    }

    [Fact]
    public async Task KeyRoutes_RefuseMalformedKey_AndLookUpWellFormedKey()
    {
        await using var app = BuildApp();
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        foreach (var r in Routes(app).Where(r => r.AcceptsKey))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await Send(http, r.Method, r.Path, "cdnk_abc"));
            Assert.Equal(HttpStatusCode.InternalServerError, await Send(http, r.Method, r.Path, ApiKey.Generate()));
        }
    }

    [Fact]
    public async Task AuthWriter_WithoutRouteMetadata_RefusesKey()
    {
        await using var db = NpgsqlDataSource.Create(DeadDb);
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Authorization = "Bearer " + ApiKey.Generate();
        Assert.Null(await AuthHelper.AuthWriter(ctx, db));
    }

    static async Task<HttpStatusCode> Send(HttpClient http, string method, string path, string token)
    {
        using var req = new HttpRequestMessage(new HttpMethod(method), path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (method != "GET") req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        // Headers only: an event stream that wrongly accepted the key would never end.
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        return res.StatusCode;
    }

    // The real endpoint mappings, as in Program.cs, without a DB.
    static WebApplication BuildApp()
    {
        var b = WebApplication.CreateBuilder();
        b.Logging.ClearProviders();
        b.Configuration["IMGPROXY_URL"] = "http://127.0.0.1:1";
        b.Services.AddSingleton(_ => NpgsqlDataSource.Create(DeadDb));
        b.Services.AddSingleton<UserEvents>();
        b.Services.AddSingleton<ImgOptions>();
        b.Services.AddSingleton<ImgproxySigner>();
        b.Services.AddSingleton<OfficeConverter>();

        var app = b.Build();
        app.Urls.Add("http://127.0.0.1:0");
        app.MapAuth();
        app.MapMe();
        app.MapApiKeys();
        app.MapImages();
        app.MapVideos();
        app.MapDocuments();
        app.MapAdmin();
        app.MapCms();
        app.MapEntries();
        return app;
    }

    static IEnumerable<(string Name, string Method, string Path, bool AcceptsKey)> Routes(IEndpointRouteBuilder app) =>
        from e in app.DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
        let route = "/" + e.RoutePattern.RawText!.Trim('/')
        let path = route.Replace("{id:guid}", Guid.NewGuid().ToString()).Replace("{id:long}", "1").Replace("{id}", "x")
        from method in e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods
        select ($"{method} {route}", method, path, e.Metadata.GetMetadata<AcceptsApiKey>() is not null);
}
