using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace FootprintLinker;

public static class AppHost
{
    public const string Version = "1.6.0";
    public static WebApplication Build(string[] args, Action<IServiceCollection>? configure = null)
    {
        var port = 0;
        var portIndex = Array.IndexOf(args, "--port");
        if (portIndex >= 0 && (portIndex + 1 >= args.Length || !int.TryParse(args[portIndex + 1], out port) || port is < 0 or > 65535))
            throw new ArgumentException("Invalid --port value");
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FootprintLinker");
        var directoryIndex = Array.IndexOf(args, "--data-dir");
        if (directoryIndex >= 0)
        {
            if (directoryIndex + 1 >= args.Length || args[directoryIndex + 1].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException("Invalid --data-dir value");
            directory = Path.GetFullPath(args[directoryIndex + 1]);
        }
        var builder = WebApplication.CreateSlimBuilder([]);
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => { options.Listen(IPAddress.Loopback, port); options.Limits.MaxRequestBodySize = 12 * 1024 * 1024; });
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
        builder.Services.AddSingleton(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(90) });
        builder.Services.AddSingleton<AltiumClient>();
        builder.Services.AddSingleton<IDirectoryPicker, WindowsDirectoryPicker>();
        builder.Services.AddSingleton<FootprintPreview>();
        if (!args.Contains("--no-persistence")) builder.Services.AddSingleton(_ => new LocalStore(directory));
        builder.Services.AddSingleton<ImportSession>();
        configure?.Invoke(builder.Services);
        var app = builder.Build();
        var sessionKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        ((IApplicationBuilder)app).Properties["ImportSessionKey"] = sessionKey;
        _ = app.Services.GetRequiredService<ImportSession>();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["X-Frame-Options"] = "DENY";
            context.Response.Headers["Referrer-Policy"] = "no-referrer";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; connect-src 'self' data: blob:; font-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            if (context.Request.Host.Host != "127.0.0.1") { context.Response.StatusCode = 403; return; }
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                var provided = context.Request.Headers["X-Linker-Session"].ToString();
                var origin = context.Request.Headers.Origin.ToString();
                if (provided.Length != sessionKey.Length || !CryptographicOperations.FixedTimeEquals(System.Text.Encoding.UTF8.GetBytes(provided), System.Text.Encoding.UTF8.GetBytes(sessionKey)) ||
                    (origin.Length > 0 && origin != $"http://{context.Request.Host}"))
                { context.Response.StatusCode = 403; return; }
            }
            try { await next(); }
            catch (AppException error)
            {
                context.Response.StatusCode = error.Status;
                await context.Response.WriteAsJsonAsync(new { error = error.Code, detail = error.Detail });
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            catch (BadHttpRequestException) { context.Response.StatusCode = 400; await context.Response.WriteAsJsonAsync(new { error = "invalidRequest" }); }
            catch (Exception) { context.Response.StatusCode = 500; await context.Response.WriteAsJsonAsync(new { error = "unexpectedError" }); }
        });
        app.MapGet("/api/session", (ImportSession session) => session.Current());
        app.MapPost("/api/connect", async (ConnectRequest input, ImportSession session, CancellationToken ct) => await session.Connect(input, ct));
        app.MapPost("/api/preferences", async (PreferencesRequest input, ImportSession session, CancellationToken ct) => { await session.SetPreferences(input, ct); return Results.Ok(); });
        app.MapDelete("/api/local-data", async (ImportSession session, CancellationToken ct) => { await session.Forget(ct); return Results.Ok(); });
        app.MapPost("/api/analyze", async (AnalyzeRequest input, ImportSession session, CancellationToken ct) => await session.Analyze(input, ct));
        app.MapPost("/api/directory/pick", async (DirectoryPickRequest input, IDirectoryPicker picker, CancellationToken ct) => await picker.Pick(input.Directory, ct));
        app.MapPost("/api/preview", async (PreviewRequest input, ImportSession session, FootprintPreview preview, CancellationToken ct) => await preview.Render(session.PreviewRow(input), ct));
        app.MapGet("/api/australian/options", (ImportSession session) => session.AustralianOptions());
        app.MapPost("/api/australian/scan", async (AustralianScanRequest input, ImportSession session, CancellationToken ct) => await session.ScanAustralian(input, ct));
        app.MapPost("/api/australian/verify", async (AustralianApplyRequest input, ImportSession session, CancellationToken ct) => await session.VerifyAustralian(input, ct));
        app.MapPost("/api/australian/apply", async (AustralianApplyRequest input, ImportSession session, CancellationToken ct) => await session.ApplyAustralian(input, ct));
        app.MapPost("/api/australian/preview", async (PreviewRequest input, ImportSession session, FootprintPreview preview, CancellationToken ct) =>
            await preview.Render(session.AustralianPreview(input), ct));
        app.MapPost("/api/apply", async (ApplyRequest input, ImportSession session, CancellationToken ct) => await session.Apply(input, ct));
        app.MapPost("/api/recover", async (RecoveryRequest input, ImportSession session, CancellationToken ct) => { await session.Recover(input, ct); return Results.Ok(); });
        app.MapGet("/api/jobs/{id}", (string id, ImportSession session) => session.Job(id).Snapshot());
        app.MapPost("/api/jobs/{id}/cancel", (string id, ImportSession session) => { session.Job(id).Cancellation.Cancel(); return Results.Ok(); });
        app.MapPost("/api/quit", (IHostApplicationLifetime lifetime) =>
        {
            _ = Task.Run(async () => { await Task.Delay(300); lifetime.StopApplication(); }); return Results.Ok();
        });
        var assets = new Dictionary<string, (string Resource, string Mime)>
        {
            ["/australian"] = ("australian.html", "text/html; charset=utf-8"),
            ["/australian.mjs"] = ("australian.mjs", "text/javascript; charset=utf-8"),
            ["/australian.css"] = ("australian.css", "text/css; charset=utf-8"),
            ["/"] = ("index.html", "text/html; charset=utf-8"), ["/app.mjs"] = ("app.mjs", "text/javascript; charset=utf-8"),
            ["/core.mjs"] = ("core.mjs", "text/javascript; charset=utf-8"),
            ["/style.css"] = ("style.css", "text/css; charset=utf-8"), ["/favicon.svg"] = ("favicon.svg", "image/svg+xml"),
            ["/preview.mjs"] = ("preview.mjs", "text/javascript; charset=utf-8")
        };
        foreach (var file in new[] { "three.module.js", "three.core.js", "controls/OrbitControls.js", "loaders/GLTFLoader.js", "utils/BufferGeometryUtils.js", "utils/SkeletonUtils.js" })
            assets["/vendor/three/" + file] = ("vendor.three." + file.Replace('/', '.'), "text/javascript; charset=utf-8");
        foreach (var (path, asset) in assets)
            app.MapGet(path, () => Results.Stream(typeof(AppHost).Assembly.GetManifestResourceStream("FootprintLinker.Web." + asset.Resource)!, asset.Mime));
        return app;
    }
    public static string SessionKey(WebApplication app) => (string)((IApplicationBuilder)app).Properties["ImportSessionKey"]!;
}
