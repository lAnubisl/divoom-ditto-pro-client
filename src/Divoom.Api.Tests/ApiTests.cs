using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Divoom;
using Divoom.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using NUnit.Framework;

public sealed class ApiTests
{
    private const string key = "integration-test-key";
    private static readonly string[] settings = ["--environment", "Production", "--DIVOOM_API_KEY", key, "--DIVOOM_ADDRESS", "B1:21:81:4B:E6:42"];
    private static readonly string[] SwaggerPaths =
    [
        "/api/health", "/api/images", "/api/animations", "/api/time",
        "/api/time/current", "/api/display/clock", "/api/audio/playback"
    ];
    private FakeClient device = null!;
    private WebApplication app = null!;
    private HttpClient http = null!;
    private int creations;

    [SetUp]
    public async Task SetUp()
    {
        device = new FakeClient();
        creations = 0;
        app = ApiHost.Build(settings, builder =>
        {
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<IDittoProClient>(_ => { creations++; return device; });
        });
        await app.StartAsync();
        http = app.GetTestClient();
    }

    [TearDown]
    public async Task TearDown()
    {
        http.Dispose();
        await app.DisposeAsync();
        Assert.That(device.Disposals, Is.EqualTo(creations), "Host shutdown disposes the resolved device client exactly once.");
    }

    [Test]
    public async Task SwaggerLoadsWithoutKeyAndDescribesAuthenticatedRequests()
    {
        using var page = await http.GetAsync("/swagger/index.html");
        Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var html = await page.Content.ReadAsStringAsync();
        Assert.That(html, Does.Contain("swagger-ui").And.Contain("index.js"));
        using var configuration = await http.GetAsync("/swagger/index.js");
        Assert.That(configuration.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await configuration.Content.ReadAsStringAsync(), Does.Contain("v1/swagger.json"));
        foreach (var asset in new[] { "index.css", "swagger-ui.css", "swagger-ui-bundle.js", "swagger-ui-standalone-preset.js" })
        {
            using var response = await http.GetAsync("/swagger/" + asset);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), asset);
        }

        using var document = await http.GetAsync("/swagger/v1/swagger.json");
        Assert.That(document.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var json = await document.Content.ReadAsStringAsync();
        Assert.That(json, Does.Not.Contain(key).And.Not.Contain("B1:21:81:4B:E6:42"));
        using var parsed = System.Text.Json.JsonDocument.Parse(json);
        var root = parsed.RootElement;
        var scheme = root.GetProperty("components").GetProperty("securitySchemes").GetProperty("ApiKey");
        Assert.That(scheme.GetProperty("type").GetString(), Is.EqualTo("apiKey"));
        Assert.That(scheme.GetProperty("in").GetString(), Is.EqualTo("header"));
        Assert.That(scheme.GetProperty("name").GetString(), Is.EqualTo("X-Api-Key"));
        Assert.That(root.GetProperty("security")[0].GetProperty("ApiKey").GetArrayLength(), Is.Zero);
        var paths = root.GetProperty("paths");
        Assert.That(paths.EnumerateObject().Select(path => path.Name), Is.EquivalentTo(SwaggerPaths));
        foreach (var method in new[] { "get", "put", "patch", "delete" })
            Assert.That(paths.GetProperty("/api/audio/playback").TryGetProperty(method, out _), Is.True);
        var clockBody = paths.GetProperty("/api/display/clock").GetProperty("post").GetProperty("requestBody");
        Assert.That(clockBody.TryGetProperty("required", out var required) && required.GetBoolean(), Is.False);
        Assert.That(paths.GetProperty("/api/time").GetProperty("post").GetProperty("requestBody")
            .GetProperty("content").TryGetProperty("application/json", out _), Is.True);
        foreach (var route in new[] { "/api/images", "/api/animations" })
        {
            var body = paths.GetProperty(route).GetProperty("post").GetProperty("requestBody");
            Assert.That(body.GetProperty("required").GetBoolean(), Is.True);
            var content = body.GetProperty("content");
            Assert.That(content.TryGetProperty("multipart/form-data", out _), Is.False);
            foreach (var type in content.EnumerateObject())
            {
                var schema = type.Value.GetProperty("schema");
                Assert.That(schema.GetProperty("type").GetString(), Is.EqualTo("string"));
                Assert.That(schema.GetProperty("format").GetString(), Is.EqualTo("binary"));
            }
        }
        Assert.That(creations, Is.EqualTo(1), "Documentation must reuse the host's device client.");
        await Status(await http.GetAsync("/api/health"), HttpStatusCode.Unauthorized, forbidden: null);
        http.DefaultRequestHeaders.Add("X-Api-Key", key);
        await Status(await http.GetAsync("/api/health"), HttpStatusCode.OK, forbidden: null);
    }

    [Test]
    public async Task MissingApiKeyFailsStartup()
    {
        await Assert.ThatAsync(async () =>
        {
            await using var invalid = ApiHost.Build(["--DIVOOM_API_KEY", "", "--DIVOOM_ADDRESS", "B1:21:81:4B:E6:42"], configure: null);
        }, Throws.TypeOf<InvalidOperationException>().With.Message.Contains("DIVOOM_API_KEY"));
    }

    [Test]
    public async Task UnauthorizedRequestsDoNotResolveDevice()
    {
        foreach (var route in new[] { "/api/health", "/api/images", "/api/animations", "/api/time", "/api/time/current", "/api/display/clock", "/unknown" })
        {
            using var request = new HttpRequestMessage(route == "/api/health" || route == "/unknown" ? HttpMethod.Get : HttpMethod.Post, route);
            await Status(await http.SendAsync(request), HttpStatusCode.Unauthorized, forbidden: null);
        }
        using (var wrong = new HttpRequestMessage(HttpMethod.Get, "/api/health"))
        {
            wrong.Headers.Add("X-Api-Key", "wrong");
            await Status(await http.SendAsync(wrong), HttpStatusCode.Unauthorized, forbidden: null);
        }
        using (var duplicate = new HttpRequestMessage(HttpMethod.Get, "/api/health"))
        {
            duplicate.Headers.TryAddWithoutValidation("X-Api-Key", new[] { key, key });
            await Status(await http.SendAsync(duplicate), HttpStatusCode.Unauthorized, forbidden: null);
        }
        await Status(await http.GetAsync($"/api/health?api_key={key}"), HttpStatusCode.Unauthorized, forbidden: null);
        Assert.That(creations, Is.EqualTo(1), "Unauthorized calls must not create another device client.");
    }

    [Test]
    public async Task HealthAndUnknownRouteDoNotResolveDevice()
    {
        http.DefaultRequestHeaders.Add("X-Api-Key", key);
        await Status(await http.GetAsync("/api/health"), HttpStatusCode.OK, forbidden: null);
        Assert.That(creations, Is.EqualTo(1), "Health must not create another device client.");
        await Status(await http.GetAsync("/unknown"), HttpStatusCode.NotFound, forbidden: null);
    }

    [Test]
    public async Task ValidOperationsAreForwardedAndReuseDevice()
    {
        http.DefaultRequestHeaders.Add("X-Api-Key", key);
        await Upload("/api/images", File.ReadAllBytes(Fixture("demo.png")), "image/png", HttpStatusCode.OK);
        Assert.That(device.Images, Is.EqualTo(1), "Image was not sent.");
        await Upload("/api/animations", File.ReadAllBytes(Fixture("mail-14.gif")), "image/gif", HttpStatusCode.OK);
        Assert.That(device.Frames, Is.EqualTo(9), "GIF frames were not preserved.");
        await Status(await http.PostAsync("/api/time/current", null), HttpStatusCode.OK, forbidden: null);
        var value = DateTimeOffset.Parse("2026-10-06T12:34:56+02:00");
        await Status(await http.PostAsJsonAsync("/api/time", new { value }), HttpStatusCode.OK, forbidden: null);
        Assert.That(device.CurrentTimes == 1 && device.Time == value, Is.True, "Date/time operations were not forwarded.");
        using (var clock = await http.PostAsync("/api/display/clock", null))
        {
            Assert.That(clock.StatusCode, Is.EqualTo(HttpStatusCode.OK), "Clock selection failed.");
            var body = await clock.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            Assert.That(body.GetProperty("status").GetString() == "sent" && body.GetProperty("mode").GetString() == "clock", Is.True, "Clock response contract.");
        }
        Assert.That(device.Clocks == 1 && device.CurrentTimes == 1 && device.Time == value, Is.True, "Clock selection must be forwarded separately from time synchronization.");
        Assert.That(creations == 1 && device.Disposals == 0, Is.True, "The device client was not reused.");
    }

    [Test]
    [TestCase("", 0, 0x00FF00u)]
    [TestCase("{}", 0, 0x00FF00u)]
    [TestCase("{\"style\":15}", 15, 0x00FF00u)]
    [TestCase("{\"color\":\"#123aBc\"}", 0, 0x123ABCu)]
    [TestCase("{\"style\":1,\"color\":\"#000000\"}", 1, 0u)]
    public async Task ClockAppearanceDefaultsAndOverrides(string json, int style, uint color)
    {
        http.DefaultRequestHeaders.Add("X-Api-Key", key);
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("/api/display/clock", content);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("{\"status\":\"sent\",\"mode\":\"clock\"}"));
        Assert.That(device.ClockStyle, Is.EqualTo(style));
        Assert.That(device.ClockColor, Is.EqualTo(color));
        Assert.That(device.Clocks, Is.EqualTo(1));
    }

    [TestCase("{\"style\":-1}")]
    [TestCase("{\"style\":16}")]
    [TestCase("{\"style\":1.5}")]
    [TestCase("{\"color\":null}")]
    [TestCase("{\"color\":\"00FF00\"}")]
    [TestCase("{\"color\":\"#GGFF00\"}")]
    [TestCase("{\"color\":\"#123\"}")]
    [TestCase("{\"color\":\"#00000000\"}")]
    [TestCase("{\"color\":123}")]
    [TestCase("{")]
    public async Task InvalidClockAppearanceDoesNotSendCommands(string json)
    {
        http.DefaultRequestHeaders.Add("X-Api-Key", key);
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        await Status(await http.PostAsync("/api/display/clock", content), HttpStatusCode.BadRequest, forbidden: null);
        Assert.That(device.Clocks, Is.Zero);
    }

    [Test]
    public async Task InvalidRequestsDoNotReachDevice()
    {
        http.DefaultRequestHeaders.Add("X-Api-Key", key);
        await Status(await http.PostAsJsonAsync("/api/time", new { }), HttpStatusCode.BadRequest, forbidden: null);
        await Status(await http.PostAsync("/api/time", new StringContent("{broken", System.Text.Encoding.UTF8, "application/json")), HttpStatusCode.BadRequest, forbidden: null);
        await Upload("/api/images", [], "image/png", HttpStatusCode.BadRequest);
        await Upload("/api/images", [1, 2, 3], "image/png", HttpStatusCode.BadRequest);
        await Upload("/api/images", [1], "text/plain", HttpStatusCode.UnsupportedMediaType);
        await Upload("/api/animations", File.ReadAllBytes(Fixture("demo.png")), "image/gif", HttpStatusCode.BadRequest);
        await Upload("/api/images", new byte[2 * 1024 * 1024 + 1], "image/png", HttpStatusCode.RequestEntityTooLarge);
        var oversized = File.ReadAllBytes(Fixture("mail-14.gif"));
        oversized[6] = oversized[7] = oversized[8] = oversized[9] = 255;
        await Upload("/api/animations", oversized, "image/gif", HttpStatusCode.BadRequest);
        Assert.That(device.Images == 0 && device.Frames == 0, Is.True, "Invalid media reached the device.");
    }

    [Test]
    public async Task TransportErrorsReturnSanitizedResponses()
    {
        http.DefaultRequestHeaders.Add("X-Api-Key", key);
        device.Error = new IOException("private transport details");
        await Status(await http.PostAsync("/api/display/clock", null), HttpStatusCode.ServiceUnavailable, "private transport details");
        await Status(await http.PostAsync("/api/time/current", null), HttpStatusCode.ServiceUnavailable, "private transport details");
        device.Error = new TimeoutException("private timeout details");
        await Status(await http.PostAsync("/api/display/clock", null), HttpStatusCode.GatewayTimeout, "private timeout details");
        await Status(await http.PostAsync("/api/time/current", null), HttpStatusCode.GatewayTimeout, "private timeout details");
        device.Error = null;
    }

    [Test]
    public async Task KestrelEnforcesAuthenticationAndBodyLimit()
    {
        await using (var network = ApiHost.Build(settings, builder =>
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton<IDittoProClient>(_ => new FakeClient());
        }))
        {
            await network.StartAsync();
            var address = network.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var http = new HttpClient { BaseAddress = new Uri(address) };
            await Status(await http.GetAsync("/swagger/index.html"), HttpStatusCode.OK, forbidden: key);
            await Status(await http.GetAsync("/swagger/v1/swagger.json"), HttpStatusCode.OK, forbidden: key);
            await Status(await http.GetAsync("/api/health"), HttpStatusCode.Unauthorized, forbidden: null);
            http.DefaultRequestHeaders.Add("X-Api-Key", key);
            await Status(await http.GetAsync("/api/health"), HttpStatusCode.OK, forbidden: null);
            await Status(await http.PostAsync("/api/time/current", null), HttpStatusCode.OK, forbidden: null);
            using var large = new ByteArrayContent(new byte[2 * 1024 * 1024 + 1]);
            large.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            await Status(await http.PostAsync("/api/images", large), HttpStatusCode.RequestEntityTooLarge, forbidden: null);
            await network.StopAsync();
        }
    }

    private async Task Upload(string path, byte[] bytes, string contentType, HttpStatusCode expected)
    {
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        await Status(await http.PostAsync(path, content), expected, forbidden: null);
    }

    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "fixtures", name);
    private static async Task Status(HttpResponseMessage response, HttpStatusCode expected, string? forbidden)
    {
        using (response)
        {
            var body = await response.Content.ReadAsStringAsync();
            Assert.That(response.StatusCode, Is.EqualTo(expected), $"Expected {(int)expected}, got {(int)response.StatusCode}: {body}");
            Assert.That(forbidden is null || !body.Contains(forbidden), Is.True, "HTTP response leaked private exception details.");
        }
    }
}
