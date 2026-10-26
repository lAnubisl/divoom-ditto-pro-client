using System.Security.Cryptography;
using System.Text;
using Divoom;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Divoom.Api.Endpoints;
using Microsoft.OpenApi;

namespace Divoom.Api;

public static class ApiHost
{
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure)
    {
        var builder = WebApplication.CreateBuilder(args);
        var key = builder.Configuration["DIVOOM_API_KEY"];
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("DIVOOM_API_KEY must be configured.");
        var address = builder.Configuration["DIVOOM_ADDRESS"];
        if (string.IsNullOrWhiteSpace(address)) throw new InvalidOperationException("DIVOOM_ADDRESS must be configured.");
        builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = MediaUpload.MaxBytes);
        builder.Services.AddSingleton(new ApiKeyCredential(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
        builder.Services.AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, _ => { });
        builder.Services.AddAuthorization(options => options.FallbackPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser().Build());
        builder.Services.AddProblemDetails();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(options =>
        {
            options.SwaggerDoc("v1", new OpenApiInfo { Title = "Divoom API", Version = "v1" });
            options.AddSecurityDefinition(ApiKeyAuthenticationHandler.SchemeName, new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey,
                In = ParameterLocation.Header,
                Name = "X-Api-Key",
                Description = "Enter the configured DIVOOM_API_KEY to send API requests."
            });
            options.AddSecurityRequirement(document => new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference(ApiKeyAuthenticationHandler.SchemeName, document)] = []
            });
            options.OperationFilter<MediaUploadOperationFilter>();
        });
        builder.Services.AddSingleton<AudioStreamPolicy>();
        builder.Services.AddSingleton<IDivoomAudioPlayer>(services => AudioPlayerFactory.Create(builder.Configuration,
            services.GetRequiredService<ILogger<DivoomAudioPlayer>>()));
        builder.Services.AddHostedService<AudioPlaybackLifetime>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHostedService<DeviceTimeSyncService>();
        builder.Services.AddSingleton<IDittoProClient>(services =>
        {
            var directory = builder.Configuration["DIVOOM_STATE_DIRECTORY"] ?? (OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Divoom.Api")
                : "/data");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "controller-id.txt");
            var controllerId = File.Exists(path) ? Guid.Parse(File.ReadAllText(path)) : Guid.NewGuid();
            if (!File.Exists(path)) File.WriteAllText(path, controllerId.ToString());
            var logger = services.GetRequiredService<ILogger<DittoProClient>>();
            return new DittoProClient(DeviceTransportFactory.Create(address, builder.Configuration), new DittoProClientOptions
            {
                ControllerId = controllerId,
                TimeZone = TimeZoneInfo.FindSystemTimeZoneById(builder.Configuration["TZ"] ?? "Europe/Amsterdam"),
                Log = message => logger.LogInformation("{DeviceMessage}", message)
            });
        });
        // Hosts/tests can replace the client implementation without changing HTTP routes.
        configure?.Invoke(builder);
        var app = builder.Build();
        app.UseExceptionHandler(errors => errors.Run(ApiExceptionResponse.WriteAsync));
        // Documentation must load before a browser user can enter the API key.
        app.UseSwagger();
        app.UseSwaggerUI(options =>
        {
            options.SwaggerEndpoint("v1/swagger.json", "Divoom API v1");
            options.DocumentTitle = "Divoom API";
            options.EnableValidator(null);
        });
        app.UseAuthentication();
        app.UseAuthorization();
        var api = app.MapGroup("/api").RequireAuthorization();
        HealthEndpoints.Map(api);
        ImageEndpoints.Map(api);
        AnimationEndpoints.Map(api);
        TimeEndpoints.Map(api);
        DisplayEndpoints.Map(api);
        AudioEndpoints.Map(api);
        return app;
    }
}
